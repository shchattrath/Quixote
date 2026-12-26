using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using Quixote.Engine;

namespace Quixote.Host;

public sealed record ThreadMessage(
  string Id,
  string Role,
  string Text,
  DateTimeOffset Timestamp,
  [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ToolCallId = null,
  [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ToolStatus = null,
  [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ToolKind = null,
  [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? WindowId = null);

public sealed record SessionSnapshot(
  RuntimeConnectionState State,
  string? Reason,
  string? ProviderId,
  string? Cwd,
  string? SessionId,
  IReadOnlyList<ThreadMessage> Messages,
  IReadOnlyList<PermissionRequest> PendingPermissions,
  IReadOnlyDictionary<string, ChatWindow> Windows,
  IReadOnlyList<ModelOption> AvailableModels,
  string? CurrentModelId,
  string? ActiveThreadId = null,
  long EventSeq = 0);

public sealed record SseEvent(string Type, string JsonData);

/// <summary>
/// Coordinates conversation threads. Each thread owns its own runtime session
/// (<see cref="ThreadSession"/>), so any number of conversations can run concurrently;
/// switching threads only changes which conversation is active, never stops another.
/// </summary>
public sealed class AgentThreadService : IAsyncDisposable
{
  private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

  private readonly Func<IProviderRuntime> _runtimeFactory;
  private readonly string? _sessionFraming;
  private readonly ThreadStore? _threadStore;
  private readonly object _gate = new();
  private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
  private readonly Dictionary<string, ThreadSession> _sessions = new(StringComparer.Ordinal);
  private readonly ConcurrentDictionary<Guid, Channel<SseEvent>> _subscribers = new();
  private string? _activeThreadId;

  public AgentThreadService(
    Func<IProviderRuntime> runtimeFactory,
    string? sessionFraming = null,
    ThreadStore? threadStore = null)
  {
    _runtimeFactory = runtimeFactory ?? throw new ArgumentNullException(nameof(runtimeFactory));
    _sessionFraming = string.IsNullOrWhiteSpace(sessionFraming) ? null : sessionFraming;
    _threadStore = threadStore;
    HydrateMostRecentThread();
  }

  /// <summary>
  /// Convenience overload for single-session usage/tests: the supplied runtime instance
  /// backs the first (and only) thread session. Multi-session hosts must use the factory overload.
  /// </summary>
  public AgentThreadService(
    IProviderRuntime runtime,
    string? sessionFraming = null,
    ThreadStore? threadStore = null)
    : this(() => runtime ?? throw new ArgumentNullException(nameof(runtime)), sessionFraming, threadStore)
  {
  }

  private static SessionSnapshot EmptySnapshot() => new(
    RuntimeConnectionState.Offline,
    null,
    null,
    null,
    null,
    [],
    [],
    new Dictionary<string, ChatWindow>(),
    [],
    null,
    null,
    0);

  public SessionSnapshot GetSnapshot()
  {
    ThreadSession? session;
    lock (_gate)
    {
      if (_threadStore is null)
      {
        session = GetOrCreateSessionLocked(string.Empty);
      }
      else if (_activeThreadId is null)
      {
        return EmptySnapshot();
      }
      else
      {
        session = GetOrCreateSessionLocked(_activeThreadId);
      }
    }
    return session.GetSnapshot();
  }

  public SessionSnapshot GetSnapshot(string threadId)
  {
    ThreadSession session;
    lock (_gate)
    {
      session = GetExistingSessionLocked(threadId);
    }
    return session.GetSnapshot();
  }

  public IReadOnlyList<ThreadSummary> ListThreads() =>
    _threadStore?.List() ?? [];

  /// <summary>Runtime state per thread that currently has a live (non-Offline) session.</summary>
  public IReadOnlyDictionary<string, string> GetThreadStates()
  {
    var result = new Dictionary<string, string>(StringComparer.Ordinal);
    List<ThreadSession> sessions;
    lock (_gate)
    {
      sessions = [.. _sessions.Values];
    }
    foreach (var session in sessions)
    {
      if (string.IsNullOrEmpty(session.Key))
      {
        continue;
      }
      var state = session.RuntimeStateName;
      if (!string.Equals(state, nameof(RuntimeConnectionState.Offline), StringComparison.Ordinal))
      {
        result[session.Key] = state;
      }
    }
    return result;
  }

  public async Task<(ThreadSummary Thread, SessionSnapshot Snapshot)> CreateNewThreadAsync(
    string? title = null,
    string? providerId = null,
    string? cwd = null,
    CancellationToken ct = default)
  {
    if (_threadStore is null)
    {
      throw new InvalidOperationException("Thread persistence is disabled.");
    }

    await _lifecycleGate.WaitAsync(ct).ConfigureAwait(false);
    try
    {
      var now = DateTimeOffset.UtcNow;
      var normalizedTitle = string.IsNullOrWhiteSpace(title)
        ? "New chat"
        : ThreadStore.NormalizeTitle(title);
      var isCustom = !string.IsNullOrWhiteSpace(title);
      var id = CreateThreadId();
      var session = ThreadSession.CreateNew(
        this,
        id,
        normalizedTitle,
        isCustom,
        providerId,
        cwd,
        now,
        _runtimeFactory,
        _sessionFraming,
        _threadStore);

      lock (_gate)
      {
        _sessions[id] = session;
        _activeThreadId = id;
      }

      session.TryPersist();
      var snapshot = session.GetSnapshot();
      Broadcast("thread_snapshot", snapshot);
      BroadcastThreadsChanged();
      return (session.ToSummary(), snapshot);
    }
    finally
    {
      _lifecycleGate.Release();
    }
  }

  public async Task<SessionSnapshot> SelectThreadAsync(string threadId, CancellationToken ct = default)
  {
    ThreadStore.ValidateId(threadId);
    if (_threadStore is null)
    {
      throw new KeyNotFoundException($"Thread '{threadId}' not found.");
    }

    await _lifecycleGate.WaitAsync(ct).ConfigureAwait(false);
    try
    {
      bool changed;
      ThreadSession session;
      lock (_gate)
      {
        if (string.Equals(_activeThreadId, threadId, StringComparison.Ordinal))
        {
          changed = false;
          session = GetOrCreateSessionLocked(threadId);
        }
        else
        {
          session = GetOrCreateSessionLocked(threadId);
          _activeThreadId = threadId;
          changed = true;
        }
      }

      if (!changed)
      {
        return session.GetSnapshot();
      }

      var snapshot = session.GetSnapshot();
      Broadcast("thread_snapshot", snapshot);
      BroadcastThreadsChanged();
      return snapshot;
    }
    finally
    {
      _lifecycleGate.Release();
    }
  }

  public ThreadSummary RenameThread(string threadId, string title)
  {
    ThreadStore.ValidateId(threadId);
    if (_threadStore is null)
    {
      throw new KeyNotFoundException($"Thread '{threadId}' not found.");
    }

    var normalized = ThreadStore.NormalizeTitle(title);
    _lifecycleGate.Wait();
    try
    {
      ThreadSession? session;
      lock (_gate)
      {
        _sessions.TryGetValue(threadId, out session);
      }

      ThreadSummary result = session is not null
        ? session.Rename(normalized)
        : _threadStore.Rename(threadId, normalized);
      BroadcastThreadsChanged();
      return result;
    }
    finally
    {
      _lifecycleGate.Release();
    }
  }

  public async Task<(string DeletedId, SessionSnapshot Snapshot)> DeleteThreadAsync(
    string threadId,
    CancellationToken ct = default)
  {
    ThreadStore.ValidateId(threadId);
    if (_threadStore is null)
    {
      throw new KeyNotFoundException($"Thread '{threadId}' not found.");
    }

    await _lifecycleGate.WaitAsync(ct).ConfigureAwait(false);
    try
    {
      ThreadSession? session;
      bool wasActive;
      lock (_gate)
      {
        _sessions.TryGetValue(threadId, out session);
        wasActive = string.Equals(_activeThreadId, threadId, StringComparison.Ordinal);
        if (session is null && _threadStore.Load(threadId) is null)
        {
          throw new KeyNotFoundException($"Thread '{threadId}' not found.");
        }
      }

      if (session is not null)
      {
        lock (_gate)
        {
          _sessions.Remove(threadId);
        }
        // Stops only this thread's runtime; other conversations keep running.
        await session.DisposeAsync().ConfigureAwait(false);
      }

      if (!_threadStore.Delete(threadId))
      {
        throw new KeyNotFoundException($"Thread '{threadId}' not found.");
      }

      SessionSnapshot snapshot;
      lock (_gate)
      {
        if (wasActive)
        {
          var replacement = _threadStore.List().FirstOrDefault();
          if (replacement is not null)
          {
            _activeThreadId = replacement.Id;
            var nextSession = GetOrCreateSessionLocked(replacement.Id);
            snapshot = nextSession.GetSnapshot();
          }
          else
          {
            _activeThreadId = null;
            snapshot = EmptySnapshot();
          }
        }
        else if (_activeThreadId is not null)
        {
          snapshot = GetOrCreateSessionLocked(_activeThreadId).GetSnapshot();
        }
        else
        {
          snapshot = EmptySnapshot();
        }
      }

      Broadcast("thread_snapshot", snapshot);
      BroadcastThreadsChanged();
      return (threadId, snapshot);
    }
    finally
    {
      _lifecycleGate.Release();
    }
  }

  /// <summary>
  /// Resolves (and, for the active thread, lazily creates) a thread session for a runtime
  /// start so the host can pass its id to the child process environment before starting.
  /// </summary>
  public string? PrepareThreadForStart(string? requestedThreadId = null)
  {
    var session = ResolveSessionForStart(requestedThreadId);
    return session.ThreadId;
  }

  private ThreadSession ResolveSessionForStart(string? requestedThreadId)
  {
    lock (_gate)
    {
      if (!string.IsNullOrWhiteSpace(requestedThreadId))
      {
        return GetExistingSessionLocked(requestedThreadId);
      }

      if (_threadStore is null)
      {
        return GetOrCreateSessionLocked(string.Empty);
      }

      if (_activeThreadId is not null)
      {
        return GetOrCreateSessionLocked(_activeThreadId);
      }

      var now = DateTimeOffset.UtcNow;
      var id = CreateThreadId();
      var session = ThreadSession.CreateNew(
        this,
        id,
        "New chat",
        false,
        null,
        null,
        now,
        _runtimeFactory,
        _sessionFraming,
        _threadStore);
      _sessions[id] = session;
      _activeThreadId = id;
      return session;
    }
  }

  public Task<SessionSnapshot> StartAsync(
    string cwd,
    IReadOnlyList<McpServerConfig>? mcpServers,
    RuntimeStartOptions options,
    CancellationToken ct = default) =>
    ResolveSessionForStart(null).StartAsync(cwd, mcpServers, options, ct);

  public Task<SessionSnapshot> StartAsync(
    string? threadId,
    string cwd,
    IReadOnlyList<McpServerConfig>? mcpServers,
    RuntimeStartOptions options,
    CancellationToken ct = default) =>
    ResolveSessionForStart(threadId).StartAsync(cwd, mcpServers, options, ct);

  public Task<TurnResult> SendPromptAsync(IReadOnlyList<PromptBlock> blocks, CancellationToken ct = default) =>
    ResolveActiveSessionForAction().SendPromptAsync(blocks, ct);

  public Task<TurnResult> SendPromptAsync(
    string threadId,
    IReadOnlyList<PromptBlock> blocks,
    CancellationToken ct = default)
  {
    ThreadSession session;
    lock (_gate)
    {
      session = GetExistingSessionLocked(threadId);
    }
    return session.SendPromptAsync(blocks, ct);
  }

  public Task CancelTurnAsync(CancellationToken ct = default)
  {
    ThreadSession? session;
    lock (_gate)
    {
      session = TryResolveActiveSessionLocked();
    }
    return session is null ? Task.CompletedTask : session.CancelTurnAsync(ct);
  }

  public Task CancelTurnAsync(string threadId, CancellationToken ct = default)
  {
    ThreadSession session;
    lock (_gate)
    {
      session = GetExistingSessionLocked(threadId);
    }
    return session.CancelTurnAsync(ct);
  }

  public Task RespondPermissionAsync(string requestId, string? optionId, CancellationToken ct = default) =>
    ResolveActiveSessionForAction().RespondPermissionAsync(requestId, optionId, false, ct);

  public Task RespondPermissionAsync(
    string requestId,
    string? optionId,
    bool allowAllForSession,
    CancellationToken ct = default) =>
    ResolveActiveSessionForAction().RespondPermissionAsync(requestId, optionId, allowAllForSession, ct);

  public Task RespondPermissionAsync(
    string threadId,
    string requestId,
    string? optionId,
    bool allowAllForSession,
    CancellationToken ct = default)
  {
    ThreadSession session;
    lock (_gate)
    {
      session = GetExistingSessionLocked(threadId);
    }
    return session.RespondPermissionAsync(requestId, optionId, allowAllForSession, ct);
  }

  public Task SetConfigOptionAsync(string key, string value, CancellationToken ct = default) =>
    ResolveActiveSessionForAction().SetConfigOptionAsync(key, value, ct);

  public Task SetConfigOptionAsync(string threadId, string key, string value, CancellationToken ct = default)
  {
    ThreadSession session;
    lock (_gate)
    {
      session = GetExistingSessionLocked(threadId);
    }
    return session.SetConfigOptionAsync(key, value, ct);
  }

  public Task<string> SetModelAsync(string modelId, CancellationToken ct = default) =>
    ResolveActiveSessionForAction().SetModelAsync(modelId, ct);

  public Task<string> SetModelAsync(string threadId, string modelId, CancellationToken ct = default)
  {
    ThreadSession session;
    lock (_gate)
    {
      session = GetExistingSessionLocked(threadId);
    }
    return session.SetModelAsync(modelId, ct);
  }

  public ChatWindow CreateOrUpsertWindow(JsonObject body, bool bump = false, string? threadId = null) =>
    ResolveSessionForWindowAction(threadId).CreateOrUpsertWindow(body, bump);

  public ChatWindow UpsertHtmlWindow(
    string html,
    string? id = null,
    string? title = null,
    string? placement = null,
    int? height = null,
    string? status = null,
    bool bump = false,
    string? threadId = null) =>
    ResolveSessionForWindowAction(threadId).UpsertHtmlWindow(html, id, title, placement, height, status, bump);

  public ChatWindow PatchWindow(string id, JsonObject patch, bool bump = false, string? threadId = null) =>
    ResolveSessionForWindowAction(threadId).PatchWindow(id, patch, bump);

  public ChatWindow CloseWindow(string id, string? threadId = null) =>
    ResolveSessionForWindowAction(threadId).CloseWindow(id);

  public IReadOnlyList<ChatWindow> ListWindows(bool includeClosed = false, string? threadId = null) =>
    ResolveSessionForWindowAction(threadId).ListWindows(includeClosed);

  public ChatWindow? GetWindow(string id, string? threadId = null)
  {
    if (threadId is not null)
    {
      ThreadSession session;
      lock (_gate)
      {
        session = GetExistingSessionLocked(threadId);
      }
      return session.GetWindow(id);
    }

    ThreadSession? active;
    lock (_gate)
    {
      if (_threadStore is null)
      {
        active = GetOrCreateSessionLocked(string.Empty);
      }
      else if (_activeThreadId is not null)
      {
        active = GetOrCreateSessionLocked(_activeThreadId);
      }
      else
      {
        active = null;
      }
    }
    return active?.GetWindow(id);
  }

  /// <summary>
  /// Resolves an HTML window for a frame request. When no thread id is supplied, the active
  /// thread is checked first and then every live session is searched by frame token so
  /// iframes keep working after switching conversations.
  /// </summary>
  public ChatWindow? GetWindowForFrame(string id, string? threadId, string? token)
  {
    List<ThreadSession> sessions;
    ThreadSession? active = null;
    lock (_gate)
    {
      if (!string.IsNullOrWhiteSpace(threadId))
      {
        try
        {
          return GetExistingSessionLocked(threadId).GetWindow(id);
        }
        catch (KeyNotFoundException)
        {
          return null;
        }
      }

      if (_threadStore is null)
      {
        active = GetOrCreateSessionLocked(string.Empty);
      }
      else if (_activeThreadId is not null)
      {
        active = GetOrCreateSessionLocked(_activeThreadId);
      }
      sessions = [.. _sessions.Values];
    }

    if (active is not null)
    {
      var activeWindow = active.GetWindow(id);
      if (activeWindow is not null &&
          (string.IsNullOrEmpty(token) ||
           string.Equals(activeWindow.FrameToken, token, StringComparison.Ordinal)))
      {
        return activeWindow;
      }
    }

    if (!string.IsNullOrEmpty(token))
    {
      foreach (var session in sessions)
      {
        var window = session.GetWindow(id);
        if (window is not null &&
            !string.IsNullOrEmpty(window.FrameToken) &&
            string.Equals(window.FrameToken, token, StringComparison.Ordinal))
        {
          return window;
        }
      }
    }

    if (active is not null)
    {
      var activeWindow = active.GetWindow(id);
      if (activeWindow is not null)
      {
        return activeWindow;
      }
    }

    foreach (var session in sessions)
    {
      var window = session.GetWindow(id);
      if (window is not null)
      {
        return window;
      }
    }

    return null;
  }

  public async Task<SessionSnapshot> StopAsync(CancellationToken ct = default)
  {
    ThreadSession? session;
    lock (_gate)
    {
      session = TryResolveActiveSessionLocked();
    }
    return session is null ? EmptySnapshot() : await session.StopAsync(ct).ConfigureAwait(false);
  }

  public async Task<SessionSnapshot> StopAsync(string threadId, CancellationToken ct = default)
  {
    ThreadSession session;
    lock (_gate)
    {
      session = GetExistingSessionLocked(threadId);
    }
    return await session.StopAsync(ct).ConfigureAwait(false);
  }

  public static string? BuildPriorConversationContext(
    IReadOnlyList<ThreadMessage> messages,
    int maxTurns = 20,
    int maxChars = 6000) =>
    ThreadSession.BuildPriorConversationContext(messages, maxTurns, maxChars);

  public (Guid Id, ChannelReader<SseEvent> Reader) Subscribe()
  {
    var id = Guid.NewGuid();
    var channel = Channel.CreateBounded<SseEvent>(new BoundedChannelOptions(256)
    {
      FullMode = BoundedChannelFullMode.DropOldest
    });
    _subscribers[id] = channel;
    return (id, channel.Reader);
  }

  public void Unsubscribe(Guid id)
  {
    if (_subscribers.TryRemove(id, out var channel))
    {
      channel.Writer.TryComplete();
    }
  }

  public async ValueTask DisposeAsync()
  {
    List<ThreadSession> sessions;
    lock (_gate)
    {
      sessions = [.. _sessions.Values];
      _sessions.Clear();
    }

    foreach (var (_, channel) in _subscribers)
    {
      channel.Writer.TryComplete();
    }
    _subscribers.Clear();

    foreach (var session in sessions)
    {
      try
      {
        await session.DisposeAsync().ConfigureAwait(false);
      }
      catch
      {
        // Best effort teardown of every thread runtime.
      }
    }

    _lifecycleGate.Dispose();
  }

  internal void NotifyThreadsChanged()
  {
    BroadcastThreadsChanged();
  }

  internal void BroadcastThreadEvent(string? threadId, string type, object payload, long seq)
  {
    var node = JsonSerializer.SerializeToNode(payload, JsonOptions) as JsonObject ?? new JsonObject();
    node["threadId"] = threadId;
    node["seq"] = seq;
    BroadcastEvent(new SseEvent(type, node.ToJsonString()));
  }

  private ThreadSession ResolveActiveSessionForAction()
  {
    lock (_gate)
    {
      if (_threadStore is null)
      {
        return GetOrCreateSessionLocked(string.Empty);
      }
      if (_activeThreadId is null)
      {
        var now = DateTimeOffset.UtcNow;
        var id = CreateThreadId();
        var session = ThreadSession.CreateNew(
          this,
          id,
          "New chat",
          false,
          null,
          null,
          now,
          _runtimeFactory,
          _sessionFraming,
          _threadStore);
        _sessions[id] = session;
        _activeThreadId = id;
        return session;
      }
      return GetOrCreateSessionLocked(_activeThreadId);
    }
  }

  private ThreadSession? TryResolveActiveSessionLocked()
  {
    if (_threadStore is null)
    {
      return GetOrCreateSessionLocked(string.Empty);
    }
    return _activeThreadId is null ? null : GetOrCreateSessionLocked(_activeThreadId);
  }

  private ThreadSession ResolveSessionForWindowAction(string? threadId)
  {
    lock (_gate)
    {
      if (!string.IsNullOrWhiteSpace(threadId))
      {
        return GetExistingSessionLocked(threadId);
      }

      if (_threadStore is null)
      {
        return GetOrCreateSessionLocked(string.Empty);
      }

      if (_activeThreadId is not null)
      {
        return GetOrCreateSessionLocked(_activeThreadId);
      }

      return ResolveSessionForStart(null);
    }
  }

  private ThreadSession GetOrCreateSessionLocked(string key)
  {
    if (_sessions.TryGetValue(key, out var existing))
    {
      return existing;
    }

    if (key.Length == 0)
    {
      var ephemeral = ThreadSession.CreateNew(
        this,
        null,
        "New chat",
        false,
        null,
        null,
        DateTimeOffset.UtcNow,
        _runtimeFactory,
        _sessionFraming,
        null);
      _sessions[key] = ephemeral;
      return ephemeral;
    }

    var loaded = _threadStore?.Load(key)
      ?? throw new KeyNotFoundException($"Thread '{key}' not found.");
    var session = ThreadSession.FromPersisted(
      this,
      key,
      _runtimeFactory,
      _sessionFraming,
      _threadStore,
      loaded);
    _sessions[key] = session;
    return session;
  }

  private ThreadSession GetExistingSessionLocked(string threadId)
  {
    ThreadStore.ValidateId(threadId);
    return GetOrCreateSessionLocked(threadId);
  }

  private void BroadcastThreadsChanged()
  {
    if (_threadStore is null)
    {
      return;
    }

    string? activeId;
    lock (_gate)
    {
      activeId = _activeThreadId;
    }

    var threads = _threadStore.List();
    var threadStates = GetThreadStates();

    Broadcast("threads_changed", new
    {
      activeThreadId = activeId,
      threads,
      threadStates
    });
  }

  private void Broadcast(string type, object payload)
  {
    var evt = new SseEvent(type, JsonSerializer.Serialize(payload, JsonOptions));
    BroadcastEvent(evt);
  }

  private void BroadcastEvent(SseEvent evt)
  {
    foreach (var (_, channel) in _subscribers)
    {
      channel.Writer.TryWrite(evt);
    }
  }

  private void HydrateMostRecentThread()
  {
    if (_threadStore is null)
    {
      return;
    }

    foreach (var summary in _threadStore.List())
    {
      var loaded = _threadStore.Load(summary.Id);
      if (loaded is null)
      {
        continue;
      }

      lock (_gate)
      {
        _sessions[summary.Id] = ThreadSession.FromPersisted(
          this,
          summary.Id,
          _runtimeFactory,
          _sessionFraming,
          _threadStore,
          loaded);
        _activeThreadId = summary.Id;
      }
      return;
    }
  }

  private static string CreateThreadId() => $"thr_{Guid.NewGuid():N}"[..16];
}
