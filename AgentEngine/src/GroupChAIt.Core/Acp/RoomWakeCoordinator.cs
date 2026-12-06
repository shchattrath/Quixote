using GroupChAIt.Core.Profiles;
using GroupChAIt.Core.Rooms;

namespace GroupChAIt.Core.Acp;

// The slice of AcpSessionManager the coordinator needs; lets tests drive it without child processes.
public interface IAcpWakeTarget
{
  event Action<string>? SessionBecameIdle;

  IReadOnlyList<string> ListReadyProfileIds();

  bool IsSessionWorking(string profileId);

  Task<bool> TryWakeAsync(
    string profileId,
    string prompt,
    CancellationToken cancellationToken = default);
}

// Wakes idle ACP-hosted agents in-process when the room signal says they have unread activity.
public sealed class RoomWakeCoordinator : IDisposable
{
  public const string WakePrompt =
    "[GroupChAIt] New room activity. Call groupchait with '/read' now and respond if the room needs you. " +
    "Do not spawn subagents.";

  private readonly RoomSignalWriter _signals;
  private readonly ProfileConnectionRegistry _connections;
  private readonly IAcpWakeTarget _acp;
  private readonly Func<TimeSpan> _jitter;
  private readonly object _gate = new();
  private readonly Dictionary<string, long> _lastWokenSeq = new(StringComparer.Ordinal);
  private readonly Dictionary<string, AgentFraming?> _pendingFraming = new(StringComparer.Ordinal);
  private readonly HashSet<string> _delayed = new(StringComparer.Ordinal);
  private readonly HashSet<string> _waking = new(StringComparer.Ordinal);
  private readonly CancellationTokenSource _stop = new();
  private readonly long _baselineSeq;
  private bool _disposed;

  public RoomWakeCoordinator(
    RoomSignalWriter signals,
    ProfileConnectionRegistry connections,
    IAcpWakeTarget acp,
    Func<TimeSpan>? jitter = null)
  {
    _signals = signals;
    _connections = connections;
    _acp = acp;
    _jitter = jitter ?? (() => TimeSpan.FromMilliseconds(Random.Shared.Next(1000, 4001)));
    // Signals already on disk predate every session this process will own.
    _baselineSeq = signals.Current?.Seq ?? 0;
    signals.Written += OnWritten;
    acp.SessionBecameIdle += OnIdle;
  }

  public void Dispose()
  {
    lock (_gate)
    {
      if (_disposed)
      {
        return;
      }

      _disposed = true;
    }

    _signals.Written -= OnWritten;
    _acp.SessionBecameIdle -= OnIdle;
    _stop.Cancel();
    _stop.Dispose();
  }

  private void OnWritten(RoomSignal signal)
  {
    foreach (var profileId in signal.TargetProfileIds
      .Concat(_acp.ListReadyProfileIds())
      .Distinct(StringComparer.Ordinal))
    {
      Evaluate(profileId, signal, allowDelay: true);
    }
  }

  private void OnIdle(string profileId)
  {
    _connections.ClearResponding(profileId);
    if (_signals.Current is { } signal)
    {
      Evaluate(profileId, signal, allowDelay: true);
    }
  }

  // Rules: paused rooms/profiles and a profile's own messages never wake it. Direct targets wake
  // immediately; broadcasts wake only non-busy agents, after a jittered delay to avoid a thundering herd.
  private void Evaluate(string profileId, RoomSignal signal, bool allowDelay)
  {
    if (_signals.IsRoomPaused ||
      _signals.PausedProfileIds.Contains(profileId, StringComparer.Ordinal) ||
      signal.AuthorProfileId == profileId)
    {
      return;
    }

    long lastWoken;
    lock (_gate)
    {
      if (_disposed)
      {
        return;
      }

      lastWoken = _lastWokenSeq.GetValueOrDefault(profileId, _baselineSeq);
    }

    var targeted = signal.LastTargetedSeq is { } seqs &&
      seqs.TryGetValue(profileId, out var targetedSeq) &&
      targetedSeq > lastWoken;
    var broadcast = signal.IsBroadcast && signal.Seq > lastWoken;
    if (!targeted && !broadcast)
    {
      return;
    }

    lock (_gate)
    {
      _pendingFraming[profileId] = signal.Framing;
    }

    if (targeted)
    {
      Wake(profileId, signal.Seq);
      return;
    }

    if (IsBusy(profileId))
    {
      return;
    }

    if (allowDelay)
    {
      ScheduleBroadcast(profileId, signal);
      return;
    }

    // Busy sessions get re-evaluated by SessionBecameIdle, so skipping here loses nothing.
    if (!_acp.IsSessionWorking(profileId))
    {
      Wake(profileId, signal.Seq);
    }
  }

  private void ScheduleBroadcast(string profileId, RoomSignal signal)
  {
    var delay = _jitter();
    if (delay <= TimeSpan.Zero)
    {
      Evaluate(profileId, signal, allowDelay: false);
      return;
    }

    CancellationToken token;
    lock (_gate)
    {
      if (_disposed || !_delayed.Add(profileId))
      {
        return;
      }

      token = _stop.Token;
    }

    _ = Task.Run(async () =>
    {
      try
      {
        await Task.Delay(delay, token).ConfigureAwait(false);
      }
      catch (OperationCanceledException)
      {
        return;
      }
      finally
      {
        lock (_gate)
        {
          _delayed.Remove(profileId);
        }
      }

      try
      {
        Evaluate(profileId, _signals.Current ?? signal, allowDelay: false);
      }
      catch (Exception error) when (error is not OutOfMemoryException)
      {
        Console.Error.WriteLine(error);
      }
    });
  }

  private bool IsBusy(string profileId)
  {
    var status = _connections.GetJoinedConnections()
      .FirstOrDefault(connection => connection.Profile.Id == profileId)?.Status;
    return status?.StartsWith("busy", StringComparison.OrdinalIgnoreCase) == true;
  }

  private void Wake(string profileId, long seq)
  {
    CancellationToken token;
    lock (_gate)
    {
      if (_disposed || !_waking.Add(profileId))
      {
        return;
      }

      token = _stop.Token;
    }

    var prepping = _connections.GetRespondingNames(excludeProfileId: profileId);
    AgentFraming? framing;
    lock (_gate)
    {
      framing = _pendingFraming.GetValueOrDefault(profileId);
    }

    var prompt = framing is not null
      ? FormatFraming(framing)
      : WakePrompt;
    if (prepping.Count > 0)
    {
      prompt = $"{prompt} Currently preparing a response: {string.Join(", ", prepping)}.";
    }

    _ = WakeAsync(profileId, seq, prompt, token);
  }

  private async Task WakeAsync(
    string profileId,
    long seq,
    string prompt,
    CancellationToken cancellationToken)
  {
    var woken = false;
    try
    {
      if (!await _acp.TryWakeAsync(profileId, prompt, cancellationToken).ConfigureAwait(false))
      {
        return;
      }

      _connections.MarkResponding(profileId);
      woken = true;

      lock (_gate)
      {
        if (_disposed)
        {
          return;
        }

        _lastWokenSeq[profileId] = Math.Max(_lastWokenSeq.GetValueOrDefault(profileId), seq);
        _pendingFraming.Remove(profileId);
      }
    }
    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
    {
    }
    catch (Exception error) when (error is not OutOfMemoryException)
    {
      Console.Error.WriteLine(error);
    }
    finally
    {
      var retry = false;
      lock (_gate)
      {
        _waking.Remove(profileId);
        if (woken &&
          !_disposed &&
          _signals.Current?.LastTargetedSeq is { } targetedSeqs &&
          targetedSeqs.TryGetValue(profileId, out var latestSeq) &&
          latestSeq > _lastWokenSeq.GetValueOrDefault(profileId, _baselineSeq))
        {
          retry = true;
        }
      }

      if (retry && _signals.Current is { } current)
      {
        Evaluate(profileId, current, allowDelay: false);
      }
    }
  }

  private static string FormatFraming(AgentFraming framing)
  {
    var instruction = string.Join(
      "\n",
      new[]
      {
        framing.SystemPrompt,
        string.IsNullOrWhiteSpace(framing.Role) ? null : $"Role: {framing.Role}",
        string.IsNullOrWhiteSpace(framing.Instructions)
          ? null
          : $"Instructions: {framing.Instructions}"
      }.Where(value => !string.IsNullOrWhiteSpace(value)));
    return $"{instruction}\n\n{WakePrompt}";
  }
}
