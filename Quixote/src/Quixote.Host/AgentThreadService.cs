using System.Collections.Concurrent;
using System.Text;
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
  string? ActiveThreadId = null);

public sealed record SseEvent(string Type, string JsonData);

/// <summary>
/// Owns the single-agent thread history and runtime state, decoupled from the child ACP process.
/// </summary>
public sealed class AgentThreadService : IAsyncDisposable
{
  private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

  private readonly IProviderRuntime _runtime;
  private readonly string? _sessionFraming;
  private readonly ThreadStore? _threadStore;
  private readonly ChatWindowStore _windows = new();
  private readonly object _gate = new();
  private readonly object _persistGate = new();
  private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
  private readonly SemaphoreSlim _promptGate = new(1, 1);
  private readonly List<ThreadMessage> _messages = [];
  private readonly Dictionary<string, int> _toolIndex = new(StringComparer.Ordinal);
  private readonly Dictionary<string, PermissionRequest> _pendingPermissions = new(StringComparer.Ordinal);
  private readonly ConcurrentDictionary<Guid, Channel<SseEvent>> _subscribers = new();
  private readonly StringBuilder _streamText = new();
  private readonly StringBuilder _streamThought = new();

  private int _streamTextIndex = -1;
  private int _streamThoughtIndex = -1;
  private int _activePlanIndex = -1;
  private string? _lastReason;
  private bool _framingSent;
  private bool _allowAllForSession;
  private bool _acceptingRuntimeEvents = true;
  private bool _needsContextHydration;

  private string? _activeThreadId;
  private string _activeThreadTitle = "New chat";
  private bool _isCustomTitle;
  private string? _threadProviderId;
  private string? _threadModelId;
  private string? _threadCwd;
  private string? _threadAcpSessionId;
  private DateTimeOffset _threadCreatedAt;
  private DateTimeOffset _threadUpdatedAt;

  public AgentThreadService(
    IProviderRuntime runtime,
    string? sessionFraming = null,
    ThreadStore? threadStore = null)
  {
    _runtime = runtime;
    _sessionFraming = string.IsNullOrWhiteSpace(sessionFraming) ? null : sessionFraming;
    _threadStore = threadStore;
    HydrateMostRecentThread();

    _runtime.OnStateChanged += HandleStateChanged;
    _runtime.OnTextChunk += HandleTextChunk;
    _runtime.OnThoughtChunk += HandleThoughtChunk;
    _runtime.OnPlanUpdated += HandlePlanUpdated;
    _runtime.OnToolUpdate += HandleToolUpdate;
    _runtime.OnPermissionRequested += HandlePermissionRequested;
    _runtime.OnTurnCompleted += HandleTurnCompleted;
  }

  public SessionSnapshot GetSnapshot()
  {
    lock (_gate)
    {
      FlushStreams();
      var isOffline = _runtime.State == RuntimeConnectionState.Offline;
      return new SessionSnapshot(
        _runtime.State,
        _lastReason,
        isOffline ? _threadProviderId : (_runtime.ProviderId ?? _threadProviderId),
        isOffline ? _threadCwd : (_runtime.Cwd ?? _threadCwd),
        _runtime.SessionId,
        [.. _messages],
        [.. _pendingPermissions.Values],
        _windows.Snapshot(),
        _runtime.AvailableModels,
        isOffline ? _threadModelId : (_runtime.CurrentModelId ?? _threadModelId),
        _activeThreadId);
    }
  }

  public IReadOnlyList<ThreadSummary> ListThreads() =>
    _threadStore?.List() ?? [];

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
      await StopRuntimeAndWaitForPromptAsync(ct).ConfigureAwait(false);
      TryPersistActiveThread();

      var now = DateTimeOffset.UtcNow;
      var normalizedTitle = string.IsNullOrWhiteSpace(title)
        ? "New chat"
        : ThreadStore.NormalizeTitle(title);
      var isCustom = !string.IsNullOrWhiteSpace(title);

      PersistedThread persisted;
      lock (_persistGate)
      {
        lock (_gate)
        {
          ClearConversationStateLocked();
          _activeThreadId = CreateThreadId();
          _activeThreadTitle = normalizedTitle;
          _isCustomTitle = isCustom;
          _threadProviderId = string.IsNullOrWhiteSpace(providerId) ? null : providerId.Trim();
          _threadModelId = null;
          _threadCwd = string.IsNullOrWhiteSpace(cwd) ? null : cwd.Trim();
          _threadAcpSessionId = null;
          _threadCreatedAt = now;
          _threadUpdatedAt = now;
          persisted = BuildPersistedThreadLocked()!;
        }

        _threadStore.Save(persisted);
      }

      var snapshot = GetSnapshot();
      BroadcastThreadSnapshot(snapshot);
      BroadcastThreadsChanged();
      return (persisted.ToSummary(), snapshot);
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
      lock (_gate)
      {
        if (string.Equals(_activeThreadId, threadId, StringComparison.Ordinal))
        {
          return GetSnapshot();
        }
      }

      var target = _threadStore.Load(threadId)
        ?? throw new KeyNotFoundException($"Thread '{threadId}' not found.");

      await StopRuntimeAndWaitForPromptAsync(ct).ConfigureAwait(false);
      TryPersistActiveThread();

      lock (_gate)
      {
        HydrateThreadLocked(target);
      }

      var snapshot = GetSnapshot();
      BroadcastThreadSnapshot(snapshot);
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
    ThreadSummary result;
    lock (_persistGate)
    {
      PersistedThread? activeSnapshot = null;
      lock (_gate)
      {
        if (string.Equals(_activeThreadId, threadId, StringComparison.Ordinal))
        {
          _activeThreadTitle = normalized;
          _isCustomTitle = true;
          _threadUpdatedAt = DateTimeOffset.UtcNow;
          activeSnapshot = BuildPersistedThreadLocked();
        }
      }

      if (activeSnapshot is not null)
      {
        _threadStore.Save(activeSnapshot);
        result = activeSnapshot.ToSummary();
      }
      else
      {
        result = _threadStore.Rename(threadId, normalized);
      }
    }

    BroadcastThreadsChanged();
    return result;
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
      bool isActive;
      lock (_gate)
      {
        isActive = string.Equals(_activeThreadId, threadId, StringComparison.Ordinal);
      }

      if (!isActive)
      {
        lock (_persistGate)
        {
          if (!_threadStore.Delete(threadId))
          {
            throw new KeyNotFoundException($"Thread '{threadId}' not found.");
          }
        }
        BroadcastThreadsChanged();
        return (threadId, GetSnapshot());
      }

      await StopRuntimeAndWaitForPromptAsync(ct).ConfigureAwait(false);

      lock (_persistGate)
      {
        if (!_threadStore.Delete(threadId))
        {
          throw new KeyNotFoundException($"Thread '{threadId}' not found.");
        }

        PersistedThread? replacement = null;
        foreach (var candidate in _threadStore.List())
        {
          replacement = _threadStore.Load(candidate.Id);
          if (replacement is not null)
          {
            break;
          }
        }

        lock (_gate)
        {
          if (replacement is not null)
          {
            HydrateThreadLocked(replacement);
          }
          else
          {
            ResetToEmptyLocked();
          }
        }
      }

      var snapshot = GetSnapshot();
      BroadcastThreadSnapshot(snapshot);
      BroadcastThreadsChanged();
      return (threadId, snapshot);
    }
    finally
    {
      _lifecycleGate.Release();
    }
  }

  public async Task<SessionSnapshot> StartAsync(
    string cwd,
    IReadOnlyList<McpServerConfig>? mcpServers,
    RuntimeStartOptions options,
    CancellationToken ct = default)
  {
    await _lifecycleGate.WaitAsync(ct).ConfigureAwait(false);
    try
    {
      await StopRuntimeAndWaitForPromptAsync(ct).ConfigureAwait(false);

      RuntimeStartOptions effectiveOptions;
      bool hasPriorTurns;
      lock (_gate)
      {
        _toolIndex.Clear();
        _pendingPermissions.Clear();
        ResetStreams();
        _lastReason = null;
        _framingSent = false;
        _allowAllForSession = false;
        _acceptingRuntimeEvents = true;

        var normalizedCwd = Path.TrimEndingDirectorySeparator(Path.GetFullPath(cwd));
        var sameProvider = !string.IsNullOrWhiteSpace(_threadProviderId) &&
                           string.Equals(_threadProviderId, options.ProviderId, StringComparison.OrdinalIgnoreCase);
        var pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var sameCwd = string.IsNullOrWhiteSpace(_threadCwd) ||
                      string.Equals(
                        Path.TrimEndingDirectorySeparator(Path.GetFullPath(_threadCwd)),
                        normalizedCwd,
                        pathComparison);
        var canAutoResume = string.IsNullOrWhiteSpace(options.ResumeSessionId) &&
                            !string.IsNullOrWhiteSpace(_threadAcpSessionId) &&
                            sameProvider &&
                            sameCwd;

        effectiveOptions = canAutoResume
          ? options with { ResumeSessionId = _threadAcpSessionId }
          : options;
        hasPriorTurns = _messages.Any(m => m.Role is "user" or "assistant" && !string.IsNullOrWhiteSpace(m.Text));
      }

      await _runtime.StartAsync(cwd, mcpServers, effectiveOptions, ct).ConfigureAwait(false);

      lock (_gate)
      {
        EnsureActiveThreadLocked();

        if (_activeThreadId is not null)
        {
          if (_threadProviderId is not null &&
              !string.Equals(_threadProviderId, options.ProviderId, StringComparison.OrdinalIgnoreCase))
          {
            _threadModelId = null;
          }

          _threadProviderId = _runtime.ProviderId ?? options.ProviderId;
          _threadCwd = _runtime.Cwd ?? Path.GetFullPath(cwd);
          _threadModelId = _runtime.CurrentModelId ?? options.Model ?? _threadModelId;
          _threadAcpSessionId = _runtime.SessionId;
          _threadUpdatedAt = DateTimeOffset.UtcNow;
        }

        if (_activeThreadId is null || !hasPriorTurns)
        {
          _needsContextHydration = false;
        }
        else if (!_runtime.SessionResumed)
        {
          _needsContextHydration = true;
        }
      }

      TryPersistActiveThread();
      BroadcastThreadsChanged(requireActive: true);
      return GetSnapshot();
    }
    finally
    {
      _lifecycleGate.Release();
    }
  }

  public async Task<TurnResult> SendPromptAsync(IReadOnlyList<PromptBlock> blocks, CancellationToken ct = default)
  {
    if (blocks.Count == 0)
    {
      throw new ArgumentException("At least one prompt block is required.", nameof(blocks));
    }

    string? expectedThreadId;
    lock (_gate)
    {
      expectedThreadId = _activeThreadId;
    }

    var state = _runtime.State;
    if (state is RuntimeConnectionState.Working or RuntimeConnectionState.Stalled or RuntimeConnectionState.WaitingPermission)
    {
      await CancelTurnAsync(ct).ConfigureAwait(false);
    }
    else if (state != RuntimeConnectionState.Ready)
    {
      throw new InvalidOperationException($"Cannot send prompt while runtime is {state}.");
    }

    await _promptGate.WaitAsync(ct).ConfigureAwait(false);
    try
    {
      if (_runtime.State != RuntimeConnectionState.Ready)
      {
        throw new InvalidOperationException($"Cannot send prompt while runtime is {_runtime.State}.");
      }

      var combined = string.Join("\n", blocks.Select(b => b.Text));
      IReadOnlyList<PromptBlock> outboundBlocks = blocks;
      var prependedFraming = false;
      var prependedContext = false;
      lock (_gate)
      {
        if (!string.Equals(_activeThreadId, expectedThreadId, StringComparison.Ordinal))
        {
          throw new InvalidOperationException("Active thread changed before prompt could be sent.");
        }

        EnsureActiveThreadLocked();

        EndStreams();
        string? priorContext = _needsContextHydration ? BuildPriorConversationContext(_messages) : null;
        if (_needsContextHydration && priorContext is null)
        {
          _needsContextHydration = false;
        }

        var hasPriorUserMessage = _messages.Any(m => string.Equals(m.Role, "user", StringComparison.Ordinal));
        var msgTime = DateTimeOffset.UtcNow;
        _messages.Add(new ThreadMessage(
          Guid.NewGuid().ToString("N"),
          "user",
          combined,
          msgTime));

        if (!_isCustomTitle && !hasPriorUserMessage)
        {
          _activeThreadTitle = ThreadStore.BuildAutoTitle(combined);
        }
        _threadUpdatedAt = msgTime;

        if ((!_framingSent && _sessionFraming is not null) || priorContext is not null)
        {
          var list = new List<PromptBlock>(blocks.Count + 2);
          if (!_framingSent && _sessionFraming is not null)
          {
            prependedFraming = true;
            list.Add(new PromptBlock("text", _sessionFraming));
          }
          if (priorContext is not null)
          {
            prependedContext = true;
            list.Add(new PromptBlock("text", priorContext));
          }
          list.AddRange(blocks);
          outboundBlocks = list;
        }
      }

      TryPersistActiveThread();
      BroadcastThreadsChanged(requireActive: true);

      var result = await _runtime.SendPromptAsync(outboundBlocks, ct).ConfigureAwait(false);
      var succeeded = !string.Equals(result.StopReason, "error", StringComparison.OrdinalIgnoreCase) &&
                      !string.Equals(result.StopReason, "cancelled", StringComparison.OrdinalIgnoreCase);
      if (prependedFraming || (prependedContext && succeeded))
      {
        lock (_gate)
        {
          if (prependedFraming)
          {
            _framingSent = true;
          }
          if (prependedContext && succeeded)
          {
            _needsContextHydration = false;
          }
        }
        if (prependedContext && succeeded)
        {
          TryPersistActiveThread();
        }
      }
      return result;
    }
    finally
    {
      _promptGate.Release();
    }
  }

  public Task CancelTurnAsync(CancellationToken ct = default)
  {
    ClearPendingPermissions();
    return _runtime.CancelTurnAsync(ct);
  }

  private void ClearPendingPermissions()
  {
    string[] pendingIds;
    lock (_gate)
    {
      if (_pendingPermissions.Count == 0)
      {
        return;
      }
      pendingIds = [.. _pendingPermissions.Keys];
      _pendingPermissions.Clear();
    }

    foreach (var requestId in pendingIds)
    {
      Broadcast("permission_resolved", new { requestId, optionId = (string?)null });
    }
  }

  public Task RespondPermissionAsync(string requestId, string? optionId, CancellationToken ct = default) =>
    RespondPermissionAsync(requestId, optionId, allowAllForSession: false, ct);

  public async Task RespondPermissionAsync(
    string requestId,
    string? optionId,
    bool allowAllForSession,
    CancellationToken ct = default)
  {
    List<(string Id, string OptionId)> extraApprovals = [];
    string? resolvedOptionId = optionId;

    lock (_gate)
    {
      if (allowAllForSession)
      {
        _allowAllForSession = true;
        if (resolvedOptionId is null && _pendingPermissions.TryGetValue(requestId, out var current))
        {
          resolvedOptionId = TryPickAllowOnceOptionId(current.Options);
        }
      }

      _pendingPermissions.Remove(requestId);

      if (allowAllForSession && _pendingPermissions.Count > 0)
      {
        foreach (var (otherId, otherReq) in _pendingPermissions.ToArray())
        {
          var autoId = TryPickAllowOnceOptionId(otherReq.Options);
          if (autoId is not null)
          {
            _pendingPermissions.Remove(otherId);
            extraApprovals.Add((otherId, autoId));
          }
        }
      }
    }

    Broadcast("permission_resolved", new { requestId, optionId = resolvedOptionId });
    await _runtime.RespondPermissionAsync(requestId, resolvedOptionId, ct).ConfigureAwait(false);

    foreach (var (otherId, autoId) in extraApprovals)
    {
      Broadcast("permission_resolved", new { requestId = otherId, optionId = autoId });
      await _runtime.RespondPermissionAsync(otherId, autoId, ct).ConfigureAwait(false);
    }
  }

  private static string? TryPickAllowOnceOptionId(IReadOnlyList<PermissionOption> options)
  {
    foreach (var option in options)
    {
      if (string.Equals(option.Kind, "allow_once", StringComparison.OrdinalIgnoreCase))
      {
        return option.OptionId;
      }
    }
    return null;
  }

  private async Task AutoApprovePermissionAsync(string requestId, string optionId)
  {
    try
    {
      Broadcast("permission_resolved", new { requestId, optionId });
      await _runtime.RespondPermissionAsync(requestId, optionId, CancellationToken.None).ConfigureAwait(false);
    }
    catch
    {
      // Ignore failures if the turn or session has already ended.
    }
  }

  public Task SetConfigOptionAsync(string key, string value, CancellationToken ct = default) =>
    _runtime.SetConfigOptionAsync(key, value, ct);

  public async Task<string> SetModelAsync(string modelId, CancellationToken ct = default)
  {
    await _lifecycleGate.WaitAsync(ct).ConfigureAwait(false);
    try
    {
      await _runtime.SetModelAsync(modelId, ct).ConfigureAwait(false);
      var activeModelId = _runtime.CurrentModelId ?? modelId.Trim();
      lock (_gate)
      {
        if (_activeThreadId is not null)
        {
          _threadModelId = activeModelId;
          _threadUpdatedAt = DateTimeOffset.UtcNow;
        }
      }
      TryPersistActiveThread();
      BroadcastThreadsChanged(requireActive: true);
      Broadcast("model_changed", new { modelId = activeModelId });
      return activeModelId;
    }
    finally
    {
      _lifecycleGate.Release();
    }
  }

  public ChatWindow CreateOrUpsertWindow(JsonObject body, bool bump = false)
  {
    var shouldBump = bump || ReadOptionalBool(body, "bump");
    var result = _windows.CreateOrUpsert(body);
    return PublishUpsertedWindow(result, shouldBump);
  }

  public ChatWindow UpsertHtmlWindow(
    string html,
    string? id = null,
    string? title = null,
    string? placement = null,
    int? height = null,
    string? status = null,
    bool bump = false)
  {
    var result = _windows.UpsertHtml(html, id, title, placement, height, status);
    return PublishUpsertedWindow(result, bump);
  }

  private ChatWindow PublishUpsertedWindow(CreateWindowResult result, bool bump)
  {
    if (result.Created)
    {
      ThreadMessage anchor;
      lock (_gate)
      {
        EndStreams();
        anchor = new ThreadMessage(
          Guid.NewGuid().ToString("N"),
          "window",
          result.Window.Title,
          result.Window.UpdatedAt,
          WindowId: result.Window.Id);
        _messages.Add(anchor);
        _threadUpdatedAt = result.Window.UpdatedAt;
      }
      TryPersistActiveThread();
      Broadcast("window_created", new { window = result.Window, message = anchor });
      BroadcastThreadsChanged(requireActive: true);
      return result.Window;
    }

    return PublishWindowUpdate(result.Window, bump);
  }

  public ChatWindow PatchWindow(string id, JsonObject patch, bool bump = false)
  {
    var shouldBump = bump || ReadOptionalBool(patch, "bump");
    var updated = _windows.Patch(id, patch);
    return PublishWindowUpdate(updated, shouldBump);
  }

  private ChatWindow PublishWindowUpdate(ChatWindow window, bool bump)
  {
    Broadcast("window_patched", window);
    var didBump = bump && !string.Equals(window.Status, "closed", StringComparison.Ordinal);
    if (didBump)
    {
      ThreadMessage anchor;
      lock (_gate)
      {
        EndStreams();
        anchor = BumpWindowAnchorLocked(window);
        _threadUpdatedAt = window.UpdatedAt;
      }
      Broadcast("window_bumped", new { id = window.Id, window, message = anchor });
    }
    TryPersistActiveThread();
    if (didBump)
    {
      BroadcastThreadsChanged(requireActive: true);
    }
    return window;
  }

  private ThreadMessage BumpWindowAnchorLocked(ChatWindow window)
  {
    ThreadMessage? existingAnchor = null;
    for (var i = _messages.Count - 1; i >= 0; i--)
    {
      if (string.Equals(_messages[i].Role, "window", StringComparison.Ordinal) &&
          string.Equals(_messages[i].WindowId, window.Id, StringComparison.Ordinal))
      {
        existingAnchor = _messages[i];
        RemoveMessageAtLocked(i);
        break;
      }
    }

    var moved = existingAnchor is not null
      ? existingAnchor with { Text = window.Title, Timestamp = window.UpdatedAt }
      : new ThreadMessage(
          Guid.NewGuid().ToString("N"),
          "window",
          window.Title,
          window.UpdatedAt,
          WindowId: window.Id);
    _messages.Add(moved);
    return moved;
  }

  private void RemoveMessageAtLocked(int index)
  {
    _messages.RemoveAt(index);
    if (_streamTextIndex > index) _streamTextIndex--;
    if (_streamThoughtIndex > index) _streamThoughtIndex--;
    if (_activePlanIndex > index) _activePlanIndex--;
    foreach (var key in _toolIndex.Keys.ToArray())
    {
      if (_toolIndex[key] > index) _toolIndex[key]--;
    }
  }

  private static bool ReadOptionalBool(JsonObject obj, string propertyName)
  {
    if (!obj.TryGetPropertyValue(propertyName, out var node) || node is null)
    {
      return false;
    }

    if (node is JsonValue val && val.TryGetValue<bool>(out var b))
    {
      return b;
    }

    throw new ArgumentException($"Window field '{propertyName}' must be a boolean.");
  }

  public ChatWindow CloseWindow(string id)
  {
    var closed = _windows.Close(id);
    TryPersistActiveThread();
    Broadcast("window_closed", new { id = closed.Id });
    return closed;
  }

  public IReadOnlyList<ChatWindow> ListWindows(bool includeClosed = false) =>
    _windows.List(includeClosed);

  public ChatWindow? GetWindow(string id) => _windows.Get(id);

  public async Task<SessionSnapshot> StopAsync(CancellationToken ct = default)
  {
    await _lifecycleGate.WaitAsync(ct).ConfigureAwait(false);
    try
    {
      await StopRuntimeAndWaitForPromptAsync(ct).ConfigureAwait(false);
      TryPersistActiveThread();
      BroadcastThreadsChanged(requireActive: true);
      return GetSnapshot();
    }
    finally
    {
      _lifecycleGate.Release();
    }
  }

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
    TryPersistActiveThread();

    _runtime.OnStateChanged -= HandleStateChanged;
    _runtime.OnTextChunk -= HandleTextChunk;
    _runtime.OnThoughtChunk -= HandleThoughtChunk;
    _runtime.OnPlanUpdated -= HandlePlanUpdated;
    _runtime.OnToolUpdate -= HandleToolUpdate;
    _runtime.OnPermissionRequested -= HandlePermissionRequested;
    _runtime.OnTurnCompleted -= HandleTurnCompleted;

    foreach (var (_, channel) in _subscribers)
    {
      channel.Writer.TryComplete();
    }
    _subscribers.Clear();
    await _runtime.DisposeAsync().ConfigureAwait(false);
    _lifecycleGate.Dispose();
    _promptGate.Dispose();
  }

  private void HandleStateChanged(RuntimeConnectionState state, string? reason)
  {
    var shouldPersist = false;
    lock (_gate)
    {
      if (!_acceptingRuntimeEvents) return;
      _lastReason = reason;
      if (state is RuntimeConnectionState.Ready or RuntimeConnectionState.Offline or RuntimeConnectionState.Error or RuntimeConnectionState.AuthRequired)
      {
        _pendingPermissions.Clear();
        EndStreams();
        shouldPersist = state is RuntimeConnectionState.Offline or RuntimeConnectionState.Error or RuntimeConnectionState.AuthRequired;
      }
    }

    if (shouldPersist)
    {
      TryPersistActiveThread();
      BroadcastThreadsChanged(requireActive: true);
    }

    Broadcast("state", new { state = state.ToString(), reason });
  }

  private void HandleTextChunk(string text)
  {
    string messageId;
    lock (_gate)
    {
      if (!_acceptingRuntimeEvents) return;
      if (_streamTextIndex < 0)
      {
        _streamText.Clear();
        _streamText.Append(text);
        messageId = Guid.NewGuid().ToString("N");
        _messages.Add(new ThreadMessage(
          messageId,
          "assistant",
          text,
          DateTimeOffset.UtcNow));
        _streamTextIndex = _messages.Count - 1;
      }
      else
      {
        _streamText.Append(text);
        messageId = _messages[_streamTextIndex].Id;
      }
    }

    Broadcast("text_chunk", new { messageId, text });
  }

  private void HandleThoughtChunk(string text)
  {
    string messageId;
    lock (_gate)
    {
      if (!_acceptingRuntimeEvents) return;
      if (_streamThoughtIndex < 0)
      {
        _streamThought.Clear();
        _streamThought.Append(text);
        messageId = Guid.NewGuid().ToString("N");
        _messages.Add(new ThreadMessage(
          messageId,
          "thought",
          text,
          DateTimeOffset.UtcNow));
        _streamThoughtIndex = _messages.Count - 1;
      }
      else
      {
        _streamThought.Append(text);
        messageId = _messages[_streamThoughtIndex].Id;
      }
    }

    Broadcast("thought_chunk", new { messageId, text });
  }

  private void HandlePlanUpdated(string? planText)
  {
    lock (_gate)
    {
      if (!_acceptingRuntimeEvents) return;
      if (string.IsNullOrWhiteSpace(planText))
      {
        if (_activePlanIndex >= 0 && _activePlanIndex < _messages.Count)
        {
          RemoveMessageAtLocked(_activePlanIndex);
        }
        _activePlanIndex = -1;
      }
      else if (_activePlanIndex >= 0 && _activePlanIndex < _messages.Count)
      {
        _messages[_activePlanIndex] = _messages[_activePlanIndex] with
        {
          Text = planText,
          Timestamp = DateTimeOffset.UtcNow
        };
      }
      else
      {
        _messages.Add(new ThreadMessage(
          Guid.NewGuid().ToString("N"),
          "thought",
          planText,
          DateTimeOffset.UtcNow));
        _activePlanIndex = _messages.Count - 1;
      }
    }

    Broadcast("plan_updated", new { text = planText });
  }

  private void HandleToolUpdate(ToolUpdate tool)
  {
    lock (_gate)
    {
      if (!_acceptingRuntimeEvents) return;
      EndStreams();
      if (_toolIndex.TryGetValue(tool.Id, out var index) && index < _messages.Count)
      {
        var existing = _messages[index];
        _messages[index] = existing with
        {
          Text = tool.Title ?? existing.Text,
          ToolStatus = tool.Status ?? existing.ToolStatus,
          ToolKind = tool.Kind ?? existing.ToolKind
        };
      }
      else
      {
        _messages.Add(new ThreadMessage(
          Guid.NewGuid().ToString("N"),
          "tool",
          tool.Title ?? "Tool call",
          DateTimeOffset.UtcNow,
          ToolCallId: tool.Id,
          ToolStatus: tool.Status,
          ToolKind: tool.Kind));
        _toolIndex[tool.Id] = _messages.Count - 1;
      }
    }

    Broadcast("tool_update", tool);
  }

  private void HandlePermissionRequested(PermissionRequest request)
  {
    string? autoOptionId = null;
    lock (_gate)
    {
      if (!_acceptingRuntimeEvents) return;
      if (_allowAllForSession)
      {
        autoOptionId = TryPickAllowOnceOptionId(request.Options);
      }

      if (autoOptionId is null)
      {
        _pendingPermissions[request.RequestId] = request;
      }
    }

    if (autoOptionId is not null)
    {
      _ = AutoApprovePermissionAsync(request.RequestId, autoOptionId);
      return;
    }

    Broadcast("permission_requested", request);
  }

  private void HandleTurnCompleted(TurnResult result)
  {
    lock (_gate)
    {
      if (!_acceptingRuntimeEvents) return;
      _pendingPermissions.Clear();
      _allowAllForSession = false;
      EndStreams();
      if (_activeThreadId is not null)
      {
        _threadUpdatedAt = DateTimeOffset.UtcNow;
      }
    }

    TryPersistActiveThread();
    BroadcastThreadsChanged(requireActive: true);
    Broadcast("turn_completed", result);
  }

  private void BroadcastThreadsChanged(bool requireActive = false)
  {
    if (_threadStore is null)
    {
      return;
    }

    string? activeId;
    IReadOnlyList<ThreadSummary> threads;
    lock (_persistGate)
    {
      lock (_gate)
      {
        activeId = _activeThreadId;
      }
      if (requireActive && activeId is null)
      {
        return;
      }
      threads = _threadStore.List();
    }

    Broadcast("threads_changed", new
    {
      activeThreadId = activeId,
      threads
    });
  }

  private void BroadcastThreadSnapshot(SessionSnapshot snapshot) =>
    Broadcast("thread_snapshot", snapshot);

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
        HydrateThreadLocked(loaded);
      }
      return;
    }
  }

  private void HydrateThreadLocked(PersistedThread thread)
  {
    ClearConversationStateLocked();
    _activeThreadId = thread.Id;
    _activeThreadTitle = string.IsNullOrWhiteSpace(thread.Title) ? "New chat" : thread.Title;
    _isCustomTitle = thread.IsCustomTitle;
    _threadProviderId = thread.ProviderId;
    _threadModelId = thread.ModelId;
    _threadCwd = thread.Cwd;
    _threadAcpSessionId = thread.AcpSessionId;
    _threadCreatedAt = thread.CreatedAt;
    _threadUpdatedAt = thread.UpdatedAt;
    _needsContextHydration = thread.NeedsContextHydration;

    if (thread.Messages is not null)
    {
      foreach (var msg in thread.Messages)
      {
        if (msg is not null && !string.IsNullOrWhiteSpace(msg.Role))
        {
          _messages.Add(msg);
        }
      }
    }
    _windows.Restore(thread.Windows);
  }

  private void EnsureActiveThreadLocked()
  {
    if (_threadStore is not null && _activeThreadId is null)
    {
      var now = DateTimeOffset.UtcNow;
      _activeThreadId = CreateThreadId();
      _activeThreadTitle = "New chat";
      _isCustomTitle = false;
      _threadCreatedAt = now;
    }
  }

  private void ResetToEmptyLocked()
  {
    ClearConversationStateLocked();
    _activeThreadId = null;
    _activeThreadTitle = "New chat";
    _isCustomTitle = false;
    _threadProviderId = null;
    _threadModelId = null;
    _threadCwd = null;
    _threadAcpSessionId = null;
    _threadCreatedAt = default;
    _threadUpdatedAt = default;
  }

  private void ClearConversationStateLocked()
  {
    _messages.Clear();
    _toolIndex.Clear();
    _pendingPermissions.Clear();
    _windows.Clear();
    ResetStreams();
    _lastReason = null;
    _framingSent = false;
    _allowAllForSession = false;
    _needsContextHydration = false;
  }

  private async Task StopRuntimeAndWaitForPromptAsync(CancellationToken ct)
  {
    ClearPendingPermissions();
    lock (_gate)
    {
      _allowAllForSession = false;
      EndStreams();
    }

    if (_runtime.State != RuntimeConnectionState.Offline)
    {
      await _runtime.StopAsync(ct).ConfigureAwait(false);
    }
    await _promptGate.WaitAsync(ct).ConfigureAwait(false);
    _promptGate.Release();
    lock (_gate)
    {
      _acceptingRuntimeEvents = false;
    }
  }

  private PersistedThread? SnapshotActiveThread()
  {
    lock (_gate)
    {
      return BuildPersistedThreadLocked();
    }
  }

  private PersistedThread? BuildPersistedThreadLocked()
  {
    if (_activeThreadId is null)
    {
      return null;
    }

    FlushStreams();
    var messages = _messages.ToArray();
    var windows = _windows.Snapshot();
    var preview = ThreadStore.BuildPreview(messages);
    return new PersistedThread(
      _activeThreadId,
      _activeThreadTitle,
      _threadProviderId,
      _threadModelId,
      _threadCwd,
      _threadAcpSessionId,
      _threadCreatedAt == default ? DateTimeOffset.UtcNow : _threadCreatedAt,
      _threadUpdatedAt == default ? DateTimeOffset.UtcNow : _threadUpdatedAt,
      preview,
      messages.Length,
      messages,
      windows,
      _isCustomTitle,
      _needsContextHydration);
  }

  internal static string? BuildPriorConversationContext(
    IReadOnlyList<ThreadMessage> messages,
    int maxTurns = 20,
    int maxChars = 6000)
  {
    if (messages.Count == 0 || maxTurns <= 0 || maxChars <= 0)
    {
      return null;
    }

    var selected = new List<string>();
    var totalChars = 0;

    for (var i = messages.Count - 1; i >= 0 && selected.Count < maxTurns; i--)
    {
      var msg = messages[i];
      if (msg is null || msg.Role is not ("user" or "assistant") || string.IsNullOrWhiteSpace(msg.Text))
      {
        continue;
      }

      var prefix = string.Equals(msg.Role, "user", StringComparison.Ordinal) ? "User: " : "Assistant: ";
      var line = prefix + msg.Text.Trim();

      if (selected.Count == 0 && line.Length > maxChars)
      {
        var truncated = ThreadStore.TruncateClean(line, maxChars);
        if (!string.IsNullOrEmpty(truncated))
        {
          selected.Add(truncated);
        }
        break;
      }

      var addedLength = line.Length + (selected.Count > 0 ? 1 : 0);
      if (totalChars + addedLength > maxChars)
      {
        break;
      }

      selected.Add(line);
      totalChars += addedLength;
    }

    if (selected.Count == 0)
    {
      return null;
    }

    selected.Reverse();
    return $"<prior_conversation_context>\n{string.Join("\n", selected)}\n</prior_conversation_context>";
  }

  private void TryPersistActiveThread()
  {
    if (_threadStore is null)
    {
      return;
    }

    try
    {
      lock (_persistGate)
      {
        var snapshot = SnapshotActiveThread();
        if (snapshot is not null)
        {
          _threadStore.Save(snapshot);
        }
      }
    }
    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
    {
    }
  }

  private static string CreateThreadId() => $"thr_{Guid.NewGuid():N}"[..16];

  private void FlushStreams()
  {
    if (_streamTextIndex >= 0 && _streamTextIndex < _messages.Count)
    {
      _messages[_streamTextIndex] = _messages[_streamTextIndex] with { Text = _streamText.ToString() };
    }
    if (_streamThoughtIndex >= 0 && _streamThoughtIndex < _messages.Count)
    {
      _messages[_streamThoughtIndex] = _messages[_streamThoughtIndex] with { Text = _streamThought.ToString() };
    }
  }

  private void EndStreams()
  {
    FlushStreams();
    ResetStreams();
  }

  private void ResetStreams()
  {
    _streamTextIndex = -1;
    _streamThoughtIndex = -1;
    _activePlanIndex = -1;
    _streamText.Clear();
    _streamThought.Clear();
  }

  private void Broadcast(string type, object payload)
  {
    var evt = new SseEvent(type, JsonSerializer.Serialize(payload, JsonOptions));
    foreach (var (_, channel) in _subscribers)
    {
      channel.Writer.TryWrite(evt);
    }
  }
}
