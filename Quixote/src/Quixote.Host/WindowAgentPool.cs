using System.Collections.Concurrent;
using Quixote.Engine;

namespace Quixote.Host;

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
  }

  private readonly Func<IProviderRuntime> _runtimeFactory;
  private readonly int _maxConcurrentAgents;
  private readonly ConcurrentDictionary<string, WindowAgentEntry> _entries = new(StringComparer.Ordinal);
  private readonly object _poolGate = new();
  private bool _disposed;

  public WindowAgentPool(Func<IProviderRuntime> runtimeFactory, int maxConcurrentAgents = 4)
  {
    _runtimeFactory = runtimeFactory ?? throw new ArgumentNullException(nameof(runtimeFactory));
    _maxConcurrentAgents = Math.Max(1, maxConcurrentAgents);
  }

  public int ActiveCount => _entries.Count;

  public async Task<TurnResult> SendActionAsync(
    string windowId,
    string promptText,
    string cwd,
    RuntimeStartOptions startOptions,
    string? windowFraming,
    CancellationToken ct)
  {
    var (entry, evicted) = GetOrCreateEntry(windowId, windowFraming);
    if (evicted is not null)
    {
      _ = DisposeEntrySafeAsync(evicted);
    }

    await entry.Gate.WaitAsync(ct).ConfigureAwait(false);
    try
    {
      entry.LastUsedAt = DateTimeOffset.UtcNow;
      var state = entry.Thread.GetSnapshot().State;
      if (state is RuntimeConnectionState.Offline or RuntimeConnectionState.Error)
      {
        await entry.Thread.StartAsync(cwd, mcpServers: null, startOptions, ct: ct).ConfigureAwait(false);
      }

      return await entry.Thread.SendPromptAsync([new PromptBlock("text", promptText)], ct).ConfigureAwait(false);
    }
    finally
    {
      entry.LastUsedAt = DateTimeOffset.UtcNow;
      entry.Gate.Release();
    }
  }

  public async Task CloseWindowAsync(string windowId)
  {
    if (_entries.TryRemove(windowId, out var entry))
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
          .Where(kv => kv.Value.Gate.CurrentCount > 0)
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
        Thread = new AgentThreadService(_runtimeFactory(), windowFraming),
        LastUsedAt = DateTimeOffset.UtcNow
      };
      _entries[windowId] = created;
      return (created, evicted);
    }
  }

  private static async Task DisposeEntrySafeAsync(WindowAgentEntry entry)
  {
    try
    {
      await entry.Thread.DisposeAsync().ConfigureAwait(false);
    }
    catch
    {
      // Best-effort teardown of per-window subagent.
    }
    finally
    {
      entry.Gate.Dispose();
    }
  }
}
