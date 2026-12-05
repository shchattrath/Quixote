using System.Text.Json;
using GroupChAIt.Core.Profiles;

namespace GroupChAIt.Core.Rooms;

public sealed record RoomSignal(
  long Seq,
  string? AuthorProfileId,
  string Kind,
  IReadOnlyList<string> TargetProfileIds,
  DateTimeOffset UpdatedAt,
  bool RoomPaused = false,
  IReadOnlyList<string>? PausedProfileIds = null,
  bool IsBroadcast = false,
  IReadOnlyDictionary<string, long>? LastTargetedSeq = null,
  AgentFraming? Framing = null);

/// <summary>Writes the room signal file. All state is guarded by <c>_gate</c>; the file is the cross-process contract, so writes must stay inside the lock.</summary>
public sealed class RoomSignalWriter(string signalDirectory)
{
  public const string SignalFileName = "room.json";

  private readonly object _gate = new();
  private readonly Dictionary<string, long> _lastTargetedSeq =
    new(StringComparer.Ordinal);
  private RoomSignal? _last;
  private bool _loaded;
  private bool _pauseKnown;
  private bool _roomPaused;
  private IReadOnlyList<string> _pausedProfileIds = [];

  public string SignalPath { get; } = Path.Combine(signalDirectory, SignalFileName);

  // Raised after every signal file write, outside the writer lock.
  public event Action<RoomSignal>? Written;

  public RoomSignal? Current
  {
    get
    {
      lock (_gate)
      {
        return _last;
      }
    }
  }

  public bool IsRoomPaused
  {
    get
    {
      lock (_gate)
      {
        return _roomPaused;
      }
    }
  }

  public IReadOnlyList<string> PausedProfileIds
  {
    get
    {
      lock (_gate)
      {
        return _pausedProfileIds;
      }
    }
  }

  public void Write(RoomSignal signal)
  {
    lock (_gate)
    {
      EnsureLoaded();

      // Once the app has set pause state it owns those fields; message signals must not reset them.
      if (_pauseKnown)
      {
        signal = signal with
        {
          RoomPaused = _roomPaused,
          PausedProfileIds = _pausedProfileIds
        };
      }

      // Per-profile high-water marks let a busy agent notice a message that a later send to someone else overwrote.
      var lastTargetedSeq = new Dictionary<string, long>(
        _lastTargetedSeq,
        StringComparer.Ordinal);
      foreach (var targetId in signal.TargetProfileIds)
      {
        lastTargetedSeq[targetId] = lastTargetedSeq.TryGetValue(targetId, out var seen)
          ? Math.Max(seen, signal.Seq)
          : signal.Seq;
      }

      signal = signal with
      {
        LastTargetedSeq = lastTargetedSeq
      };
      WriteFile(signal);
      _last = signal;
      _lastTargetedSeq.Clear();
      foreach (var pair in lastTargetedSeq)
      {
        _lastTargetedSeq[pair.Key] = pair.Value;
      }
    }

    Raise(signal);
  }

  // Updates only the pause fields; seq is unchanged so the doorbell does not treat it as a new message.
  public void UpdatePauseState(
    bool roomPaused,
    IReadOnlyList<string>? pausedProfileIds = null)
  {
    RoomSignal updated;
    lock (_gate)
    {
      EnsureLoaded();
      var nextPausedProfileIds =
        pausedProfileIds?.Distinct(StringComparer.Ordinal).ToArray() ?? [];
      var baseSignal = _last ??
        new RoomSignal(0, null, RoomEventKinds.Message, [], DateTimeOffset.UtcNow);
      updated = baseSignal with
      {
        RoomPaused = roomPaused,
        PausedProfileIds = nextPausedProfileIds
      };
      WriteFile(updated);
      _last = updated;
      _pauseKnown = true;
      _roomPaused = roomPaused;
      _pausedProfileIds = nextPausedProfileIds;
    }

    Raise(updated);
  }

  // Resets a stale signal left over from a deleted/recreated database so agents don't wait for a seq the room never reaches.
  public void ReconcileWithHead(long headCursor)
  {
    RoomSignal reset;
    lock (_gate)
    {
      EnsureLoaded();
      if (_last is null ||
        (_last.Seq <= headCursor && _lastTargetedSeq.Values.All(seq => seq <= headCursor)))
      {
        return;
      }

      reset = _last with
      {
        Seq = headCursor,
        AuthorProfileId = null,
        Kind = RoomEventKinds.Message,
        TargetProfileIds = [],
        UpdatedAt = DateTimeOffset.UtcNow,
        IsBroadcast = false,
        LastTargetedSeq = new Dictionary<string, long>()
      };
      WriteFile(reset);
      _last = reset;
      _lastTargetedSeq.Clear();
    }

    Raise(reset);
  }

  private void EnsureLoaded()
  {
    if (_loaded)
    {
      return;
    }

    var last = _last ?? LoadExisting();
    _last = last;
    if (_last?.LastTargetedSeq is { } known)
    {
      foreach (var (profileId, seq) in known)
      {
        _lastTargetedSeq[profileId] = seq;
      }
    }
    _loaded = true;
  }

  private void Raise(RoomSignal signal)
  {
    var handlers = Written;
    if (handlers is null)
    {
      return;
    }

    foreach (var handler in handlers.GetInvocationList().Cast<Action<RoomSignal>>())
    {
      try
      {
        handler(signal);
      }
      catch (Exception)
      {
        // A faulty subscriber must not fail the send that produced the signal.
      }
    }
  }

  private RoomSignal? LoadExisting()
  {
    try
    {
      if (!File.Exists(SignalPath))
      {
        return null;
      }

      var signal = JsonSerializer.Deserialize<RoomSignal>(
        File.ReadAllText(SignalPath),
        JsonSerializerOptions.Web);
      if (signal is null ||
          string.IsNullOrWhiteSpace(signal.Kind) ||
          signal.TargetProfileIds is null)
      {
        throw new InvalidDataException($"Room signal file is invalid: {SignalPath}");
      }

      return signal;
    }
    catch (JsonException error)
    {
      throw new InvalidDataException($"Room signal file is invalid: {SignalPath}", error);
    }
  }

  private void WriteFile(RoomSignal signal)
  {
    Directory.CreateDirectory(signalDirectory);
    var tempPath = $"{SignalPath}.{Guid.NewGuid():N}.tmp";
    var json = JsonSerializer.Serialize(signal, JsonSerializerOptions.Web);

    try
    {
      File.WriteAllText(tempPath, json);
      File.Move(tempPath, SignalPath, overwrite: true);
    }
    finally
    {
      if (File.Exists(tempPath))
      {
        File.Delete(tempPath);
      }
    }
  }
}
