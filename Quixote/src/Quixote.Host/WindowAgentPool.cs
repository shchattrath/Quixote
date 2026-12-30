using System.Collections.Concurrent;
using Quixote.Engine;

namespace Quixote.Host;

/// <summary>What the app shows about one window's agent.</summary>
public sealed record WindowAgentView(
  bool HasAgent,
  bool Working,
  int Queued,
  string? Error,
  IReadOnlyList<ThreadMessage> Messages,
  IReadOnlyList<PermissionRequest> PendingPermissions)
{
  public static readonly WindowAgentView None = new(false, false, 0, null, [], []);
}

/// <summary>
/// Manages lazy-spawned per-window ACP subagents so interactive window actions
/// run in parallel without blocking the main chat thread.
/// </summary>
internal sealed class WindowAgentPool : IAsyncDisposable
{
  private sealed class WindowAgentEntry
  {
    public required AgentThreadService Thread { get; init; }
    public SemaphoreSlim Gate { get; } = new(1, 1);
    public DateTimeOffset LastUsedAt { get; set; } = DateTimeOffset.UtcNow;
    /// <summary>Turns running or waiting for the gate.</summary>
    public int Pending;
    public string? Error { get; set; }
    /// <summary>What the running provider was started with.</summary>
    public (string? ProviderId, string? Model) StartedWith;
    /// <summary>Replaced on Stop, so queued turns are dropped and later ones run.</summary>
    public CancellationTokenSource Stop { get; set; } = new();
  }

  private readonly Func<IProviderRuntime> _runtimeFactory;
  private readonly int _maxConcurrentAgents;
  private readonly ConcurrentDictionary<string, WindowAgentEntry> _entries = new(StringComparer.Ordinal);
  private readonly object _poolGate = new();
  private bool _disposed;
  private readonly Action<string>? _onChanged;

  private readonly TurnRunner _runTurn;
  private readonly bool _allowAll;

  /// <summary>Runs one turn of a window's agent; the host wraps it to check what the turn built.</summary>
  public delegate Task<TurnResult> TurnRunner(string windowId, AgentThreadService thread, string promptText, CancellationToken ct);

  public WindowAgentPool(Func<IProviderRuntime> runtimeFactory, int maxConcurrentAgents = 4, Action<string>? onChanged = null, TurnRunner? runTurn = null, bool allowAll = false)
  {
    _allowAll = allowAll;
    _runTurn = runTurn ?? ((_, thread, text, ct) => thread.SendPromptAsync([new PromptBlock("text", text)], ct));
    _onChanged = onChanged;
    _runtimeFactory = runtimeFactory ?? throw new ArgumentNullException(nameof(runtimeFactory));
    _maxConcurrentAgents = Math.Max(1, maxConcurrentAgents);
  }

  public int ActiveCount => _entries.Count;

  // Not async: the turn is registered (or refused) before this returns, so a full pool reaches the
  // caller and a Stop pressed right afterwards covers this turn.
  public Task<TurnResult> SendActionAsync(
    string windowId,
    string promptText,
    string cwd,
    RuntimeStartOptions startOptions,
    string? windowFraming,
    CancellationToken ct,
    out bool queued)
  {
    WindowAgentEntry entry;
    WindowAgentEntry? evicted;
    CancellationToken stop;
    lock (_poolGate)
    {
      (entry, evicted) = GetOrCreateEntry(windowId, windowFraming);
      queued = entry.Pending++ > 0;
      stop = entry.Stop.Token;
    }

    if (evicted is not null)
    {
      _ = DisposeEntrySafeAsync(evicted);
    }

    _onChanged?.Invoke(windowId);
    return Task.Run(() => RunTurnAsync(windowId, entry, promptText, cwd, startOptions, stop, ct), CancellationToken.None);
  }

  private async Task<TurnResult> RunTurnAsync(
    string windowId,
    WindowAgentEntry entry,
    string promptText,
    string cwd,
    RuntimeStartOptions startOptions,
    CancellationToken stop,
    CancellationToken ct)
  {
    using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, stop);
    try
    {
      await entry.Gate.WaitAsync(linked.Token).ConfigureAwait(false);
      try
      {
        entry.LastUsedAt = DateTimeOffset.UtcNow;
        entry.Error = null;
        var state = entry.Thread.GetSnapshot().State;
        // A null model means the main chat is stopped, not that the user picked another one.
        var switched = entry.StartedWith.ProviderId != startOptions.ProviderId ||
          (startOptions.Model is not null && entry.StartedWith.Model != startOptions.Model);
        if (switched || state is RuntimeConnectionState.Offline or RuntimeConnectionState.Error or RuntimeConnectionState.AuthRequired)
        {
          var history = entry.Thread.GetSnapshot().Messages.Count;
          await entry.Thread.StartAsync(cwd, mcpServers: null, startOptions, ct: linked.Token).ConfigureAwait(false);
          if (entry.Thread.GetSnapshot().State == RuntimeConnectionState.AuthRequired)
          {
            throw new InvalidOperationException("This agent needs you to sign in to its provider. Sign in, then send again.");
          }

          entry.StartedWith = (startOptions.ProviderId, startOptions.Model);

          // A provider switch already leaves its own note.
          if (history > 0 && entry.Thread.GetSnapshot().Messages.Count == history)
          {
            entry.Thread.AddSystemNote("This agent restarted. It does not remember the messages above.");
          }
        }

        linked.Token.ThrowIfCancellationRequested();
        var send = _runTurn(windowId, entry.Thread, promptText, ct);
        // A Stop can arrive before the provider has begun the turn, so cancel again if it is still
        // running. Spaced out so the provider's own cancel timeout is not restarted each time.
        var nextCancel = DateTimeOffset.MinValue;
        while (await Task.WhenAny(send, Task.Delay(200, CancellationToken.None)).ConfigureAwait(false) != send)
        {
          if (stop.IsCancellationRequested && DateTimeOffset.UtcNow >= nextCancel)
          {
            nextCancel = DateTimeOffset.UtcNow.AddSeconds(3);
            await entry.Thread.CancelTurnAsync(ct).ConfigureAwait(false);
          }
        }

        var result = await send.ConfigureAwait(false);
        entry.Error = stop.IsCancellationRequested ? null : result.Error;
        return result;
      }
      catch (Exception error) when (error is not OperationCanceledException)
      {
        // A runtime stopped while starting reports it as a failure; it was a Stop.
        if (linked.IsCancellationRequested)
        {
          throw new OperationCanceledException(linked.Token);
        }

        entry.Error = error.Message;
        throw;
      }
      finally
      {
        entry.LastUsedAt = DateTimeOffset.UtcNow;
        entry.Gate.Release();
      }
    }
    finally
    {
      lock (_poolGate) entry.Pending--;
      _onChanged?.Invoke(windowId);
    }
  }

  public WindowAgentView View(string windowId)
  {
    if (!_entries.TryGetValue(windowId, out var entry))
    {
      return WindowAgentView.None;
    }

    var snapshot = entry.Thread.GetSnapshot();
    var pending = Volatile.Read(ref entry.Pending);
    return new WindowAgentView(
      true,
      pending > 0,
      Math.Max(0, pending - 1),
      entry.Error,
      [.. snapshot.Messages.TakeLast(100)],
      snapshot.PendingPermissions);
  }

  public async Task StopTurnsAsync(string windowId, CancellationToken ct = default)
  {
    if (!_entries.TryGetValue(windowId, out var entry))
    {
      return;
    }

    CancellationTokenSource stop;
    lock (_poolGate)
    {
      stop = entry.Stop;
      entry.Stop = new CancellationTokenSource();
    }

    stop.Cancel();
    await entry.Thread.CancelTurnAsync(ct).ConfigureAwait(false);
  }

  /// <summary>Stops these windows' turns; one provider failing to cancel does not spare the others.</summary>
  public Task StopAllTurnsAsync(IReadOnlyList<string> ids, CancellationToken ct = default) =>
    Task.WhenAll(ids.Select(async id =>
    {
      try
      {
        await StopTurnsAsync(id, ct).ConfigureAwait(false);
      }
      catch (Exception)
      {
        // Its queued turns are already dropped.
      }
    }).ToArray());

  public Task RespondPermissionAsync(string windowId, string requestId, string? optionId, CancellationToken ct = default) =>
    _entries.TryGetValue(windowId, out var entry)
      ? entry.Thread.RespondPermissionAsync(requestId, optionId, ct)
      : throw new KeyNotFoundException($"Window '{windowId}' has no agent.");

  // Says "something changed" at most every 150 ms, so a chatty agent cannot crowd the app's event stream.
  private async Task WatchAsync(string windowId, AgentThreadService thread)
  {
    var (_, reader) = thread.Subscribe();
    while (await reader.WaitToReadAsync().ConfigureAwait(false))
    {
      while (reader.TryRead(out _))
      {
      }

      _onChanged?.Invoke(windowId);
      await Task.Delay(150).ConfigureAwait(false);
    }

    // The agent is gone (closed or evicted), so what the app shows for it is out of date.
    _onChanged?.Invoke(windowId);
  }

  public async Task CloseWindowAsync(string windowId)
  {
    WindowAgentEntry? entry;
    lock (_poolGate) _entries.TryRemove(windowId, out entry);
    if (entry is not null)
    {
      await DisposeEntrySafeAsync(entry).ConfigureAwait(false);
    }
  }

  public async ValueTask DisposeAsync()
  {
    List<WindowAgentEntry> toDispose;
    lock (_poolGate)
    {
      if (_disposed) return;
      _disposed = true;
      toDispose = [.. _entries.Values];
      _entries.Clear();
    }

    foreach (var entry in toDispose)
    {
      await DisposeEntrySafeAsync(entry).ConfigureAwait(false);
    }
  }

  private (WindowAgentEntry Entry, WindowAgentEntry? Evicted) GetOrCreateEntry(string windowId, string? windowFraming)
  {
    lock (_poolGate)
    {
      if (_disposed)
      {
        throw new ObjectDisposedException(nameof(WindowAgentPool));
      }

      if (_entries.TryGetValue(windowId, out var existing))
      {
        existing.LastUsedAt = DateTimeOffset.UtcNow;
        return (existing, null);
      }

      WindowAgentEntry? evicted = null;
      if (_entries.Count >= _maxConcurrentAgents)
      {
        var lru = _entries
          .Where(kv => kv.Value.Pending == 0)
          .OrderBy(kv => kv.Value.LastUsedAt)
          .FirstOrDefault();
        if (lru.Key is not null && _entries.TryRemove(lru.Key, out var removed))
        {
          evicted = removed;
        }
        else
        {
          throw new WindowBridgeException(
            "POOL_EXHAUSTED",
            $"Maximum concurrent window agents ({_maxConcurrentAgents}) are busy.",
            503);
        }
      }

      var created = new WindowAgentEntry
      {
        Thread = new AgentThreadService(_runtimeFactory(), windowFraming, allowAll: _allowAll),
        LastUsedAt = DateTimeOffset.UtcNow
      };
      _entries[windowId] = created;
      if (_onChanged is not null)
      {
        _ = WatchAsync(windowId, created.Thread);
      }

      return (created, evicted);
    }
  }

  private static async Task DisposeEntrySafeAsync(WindowAgentEntry entry)
  {
    try
    {
      // Drops queued turns and ends the running one. The gate is left for them to release.
      await entry.Stop.CancelAsync().ConfigureAwait(false);
      if (entry.Pending > 0)
      {
        await entry.Thread.CancelTurnAsync().ConfigureAwait(false);
      }

      await entry.Thread.DisposeAsync().ConfigureAwait(false);
    }
    catch
    {
      // Best-effort teardown of per-window subagent.
    }
  }
}
