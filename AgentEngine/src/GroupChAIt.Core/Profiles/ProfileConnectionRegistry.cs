using GroupChAIt.Core.Transport;

namespace GroupChAIt.Core.Profiles;

/// <summary>
/// Tracks pipe connections per profile. Invariant: at most one live connection per profile,
/// enforced under <c>_gate</c>; a second reservation for the same profile is refused.
/// </summary>
public sealed class ProfileConnectionRegistry : IPipeConnectionObserver
{
  private readonly object _gate = new();
  private readonly Dictionary<string, ProfileConnectionState> _connections =
    new(StringComparer.Ordinal);
  private readonly Dictionary<string, string> _profileConnections =
    new(StringComparer.Ordinal);
  private readonly Dictionary<string, long> _lastReadCursors =
    new(StringComparer.Ordinal);
  private readonly Dictionary<string, DateTimeOffset> _respondingUntil =
    new(StringComparer.Ordinal);
  private readonly HashSet<string> _instructionsDirty = new(StringComparer.Ordinal);
  private static readonly TimeSpan DefaultRespondingTtl = TimeSpan.FromSeconds(20);

  public event EventHandler? Changed;

  public bool TryReserve(
    AgentProfile profile,
    PipeConnectionInfo connection)
  {
    lock (_gate)
    {
      if (_profileConnections.ContainsKey(profile.Id))
      {
        return false;
      }

      _profileConnections.Add(profile.Id, connection.ConnectionId);
      _connections.Add(
        connection.ConnectionId,
        new ProfileConnectionState(
          profile,
          connection,
          false,
          null,
          null,
          null,
          null,
          null));
      return true;
    }
  }

  public bool TryJoin(
    PipeConnectionInfo connection,
    string cwd,
    string? status,
    long initialCursor)
  {
    bool changed;
    lock (_gate)
    {
      if (!_connections.TryGetValue(connection.ConnectionId, out var state))
      {
        return false;
      }

      changed = !state.Joined ||
        state.Cwd != cwd ||
        state.Status != status;
      _lastReadCursors.TryAdd(state.Profile.Id, initialCursor);
      _connections[connection.ConnectionId] =
        state with
        {
          Joined = true,
          Cwd = cwd,
          Status = status,
          JoinedAt = DateTimeOffset.UtcNow,
          InitialCursor = initialCursor
        };
    }

    if (changed)
    {
      Changed?.Invoke(this, EventArgs.Empty);
    }

    return true;
  }

  public bool TryUpdate(
    PipeConnectionInfo connection,
    string? cwd,
    string? status)
  {
    bool changed;
    lock (_gate)
    {
      if (!_connections.TryGetValue(connection.ConnectionId, out var state) ||
          !state.Joined)
      {
        return false;
      }

      changed = (cwd is not null && cwd != state.Cwd) ||
        (status is not null && status != state.Status);
      _connections[connection.ConnectionId] =
        state with
        {
          Cwd = cwd ?? state.Cwd,
          Status = status ?? state.Status
        };
    }

    if (changed)
    {
      Changed?.Invoke(this, EventArgs.Empty);
    }

    return true;
  }

  public void UpdateReadCursor(PipeConnectionInfo connection, long cursor)
  {
    lock (_gate)
    {
      if (!_connections.TryGetValue(connection.ConnectionId, out var state))
      {
        return;
      }

      var current = _lastReadCursors.GetValueOrDefault(state.Profile.Id);
      var next = Math.Max(current, cursor);
      _lastReadCursors[state.Profile.Id] = next;
      _connections[connection.ConnectionId] = state with { LastReadCursor = next };
    }
  }

  public long? GetLastReadCursor(string profileId)
  {
    lock (_gate)
    {
      return _lastReadCursors.TryGetValue(profileId, out var cursor)
        ? cursor
        : null;
    }
  }

  public void UpdateProfile(AgentProfile updated)
  {
    var changed = false;
    lock (_gate)
    {
      if (_profileConnections.TryGetValue(updated.Id, out var connectionId) &&
          _connections.TryGetValue(connectionId, out var state))
      {
        _connections[connectionId] = state with { Profile = updated };
        changed = true;
      }
    }

    if (changed)
    {
      Changed?.Invoke(this, EventArgs.Empty);
    }
  }

  public void MarkInstructionsDirty(string profileId)
  {
    lock (_gate)
    {
      if (_profileConnections.ContainsKey(profileId))
      {
        _instructionsDirty.Add(profileId);
      }
    }
  }

  public bool ConsumeInstructionsDirty(string profileId)
  {
    lock (_gate)
    {
      return _instructionsDirty.Remove(profileId);
    }
  }

  public AgentProfile? GetProfile(PipeConnectionInfo connection)
  {
    lock (_gate)
    {
      return _connections.TryGetValue(connection.ConnectionId, out var state)
        ? state.Profile
        : null;
    }
  }

  public bool IsJoined(PipeConnectionInfo connection)
  {
    lock (_gate)
    {
      return _connections.TryGetValue(connection.ConnectionId, out var state) &&
        state.Joined;
    }
  }

  public ProfileConnectionState? GetState(PipeConnectionInfo connection)
  {
    lock (_gate)
    {
      return _connections.GetValueOrDefault(connection.ConnectionId);
    }
  }

  public IReadOnlyList<ProfileConnectionState> GetJoinedConnections()
  {
    lock (_gate)
    {
      return _connections.Values
        .Where(connection => connection.Joined)
        .OrderBy(connection => connection.Profile.DisplayName)
        .ToArray();
    }
  }

  public bool Revoke(string profileId)
  {
    var changed = false;
    lock (_gate)
    {
      _lastReadCursors.Remove(profileId);
      _respondingUntil.Remove(profileId);
      if (!_profileConnections.Remove(profileId, out var connectionId))
      {
        return false;
      }

      _connections.Remove(connectionId);
      changed = true;
    }

    if (changed)
    {
      Changed?.Invoke(this, EventArgs.Empty);
    }

    return changed;
  }

  public void OnConnected(PipeConnectionInfo connection)
  {
  }

  public void OnDisconnected(PipeConnectionInfo connection)
  {
    bool changed;
    lock (_gate)
    {
      if (!_connections.Remove(connection.ConnectionId, out var state))
      {
        return;
      }

      _profileConnections.Remove(state.Profile.Id);
      _respondingUntil.Remove(state.Profile.Id);
      changed = true;
    }

    if (changed)
    {
      Changed?.Invoke(this, EventArgs.Empty);
    }
  }

  // Soft state indicating an agent is currently preparing a response; expires automatically.
  public void MarkResponding(string profileId, TimeSpan? ttl = null)
  {
    var now = DateTimeOffset.UtcNow;
    bool changed;
    lock (_gate)
    {
      var wasActive = _respondingUntil.TryGetValue(profileId, out var existing) && existing > now;
      _respondingUntil[profileId] = now + (ttl ?? DefaultRespondingTtl);
      changed = !wasActive;
    }

    if (changed)
    {
      Changed?.Invoke(this, EventArgs.Empty);
    }
  }

  public void ClearResponding(string profileId)
  {
    bool changed;
    lock (_gate)
    {
      changed = _respondingUntil.Remove(profileId);
    }

    if (changed)
    {
      Changed?.Invoke(this, EventArgs.Empty);
    }
  }

  public bool IsResponding(string profileId)
  {
    var now = DateTimeOffset.UtcNow;
    lock (_gate)
    {
      if (!_respondingUntil.TryGetValue(profileId, out var until))
      {
        return false;
      }

      if (until <= now)
      {
        _respondingUntil.Remove(profileId);
        return false;
      }

      return true;
    }
  }

  public IReadOnlyList<string> GetRespondingNames(string? excludeProfileId = null)
  {
    var now = DateTimeOffset.UtcNow;
    lock (_gate)
    {
      var names = new List<string>();
      foreach (var (profileId, until) in _respondingUntil.ToArray())
      {
        if (until <= now)
        {
          _respondingUntil.Remove(profileId);
          continue;
        }

        if (profileId == excludeProfileId)
        {
          continue;
        }

        if (_profileConnections.TryGetValue(profileId, out var connId) &&
            _connections.TryGetValue(connId, out var state))
        {
          names.Add(state.Profile.DisplayName);
        }
      }

      names.Sort(StringComparer.OrdinalIgnoreCase);
      return names;
    }
  }

  public sealed record ProfileConnectionState(
    AgentProfile Profile,
    PipeConnectionInfo Connection,
    bool Joined,
    string? Cwd,
    string? Status,
    DateTimeOffset? JoinedAt,
    long? InitialCursor,
    long? LastReadCursor);
}
