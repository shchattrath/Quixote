using System.Text;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Quixote.Engine;

namespace Quixote.Host;

/// <summary>
/// Owns one conversation thread: its runtime, transcript, windows, permissions and
/// persistence. Each thread has an independent runtime so background conversations
/// keep running while another thread is selected in the UI.
/// </summary>
internal sealed class ThreadSession : IAsyncDisposable
{
  private readonly AgentThreadService _owner;
  private readonly Func<IProviderRuntime> _runtimeFactory;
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
  private readonly StringBuilder _streamText = new();
  private readonly StringBuilder _streamThought = new();

  private IProviderRuntime? _runtime;
  private long _eventSeq;
  private int _streamTextIndex = -1;
  private int _streamThoughtIndex = -1;
  private int _activePlanIndex = -1;
  private string? _lastReason;
  private bool _framingSent;
  private bool _allowAllForSession;
  private bool _acceptingRuntimeEvents = true;
  private bool _needsContextHydration;
  private bool _disposed;
  private string? _inFlightUserMessageId;

  private string _title = "New chat";
  private bool _isCustomTitle;
  private string? _providerId;
  private string? _modelId;
  private string? _cwd;
  private string? _acpSessionId;
  private DateTimeOffset _createdAt;
  private DateTimeOffset _updatedAt;

  private ThreadSession(
    AgentThreadService owner,
    string key,
    string? threadId,
    Func<IProviderRuntime> runtimeFactory,
    string? sessionFraming,
    ThreadStore? threadStore)
  {
    _owner = owner;
    Key = key;
    ThreadId = threadId;
    _runtimeFactory = runtimeFactory;
    _sessionFraming = sessionFraming;
    _threadStore = threadStore;
  }

  /// <summary>Dictionary key for the session; empty string for the ephemeral store-less session.</summary>
  public string Key { get; }

  /// <summary>Persisted thread id, or null for the ephemeral store-less session.</summary>
  public string? ThreadId { get; }

  public RuntimeConnectionState RuntimeState => _runtime?.State ?? RuntimeConnectionState.Offline;

  public string RuntimeStateName => RuntimeState.ToString();

  public static ThreadSession FromPersisted(
    AgentThreadService owner,
    string threadId,
    Func<IProviderRuntime> runtimeFactory,
    string? sessionFraming,
    ThreadStore? threadStore,
    PersistedThread thread)
  {
    var session = new ThreadSession(owner, threadId, threadId, runtimeFactory, sessionFraming, threadStore);
    session.Hydrate(thread);
    return session;
  }

  public static ThreadSession CreateNew(
    AgentThreadService owner,
    string? threadId,
    string title,
    bool isCustomTitle,
    string? providerId,
    string? cwd,
    DateTimeOffset now,
    Func<IProviderRuntime> runtimeFactory,
    string? sessionFraming,
    ThreadStore? threadStore)
  {
    var key = threadId ?? string.Empty;
    var session = new ThreadSession(owner, key, threadId, runtimeFactory, sessionFraming, threadStore);
    session._title = string.IsNullOrWhiteSpace(title) ? "New chat" : title;
    session._isCustomTitle = isCustomTitle;
    session._providerId = string.IsNullOrWhiteSpace(providerId) ? null : providerId.Trim();
    session._cwd = string.IsNullOrWhiteSpace(cwd) ? null : cwd.Trim();
    session._createdAt = now;
    session._updatedAt = now;
    return session;
  }

  private void Hydrate(PersistedThread thread)
  {
    lock (_gate)
    {
      _title = string.IsNullOrWhiteSpace(thread.Title) ? "New chat" : thread.Title;
      _isCustomTitle = thread.IsCustomTitle;
      _providerId = thread.ProviderId;
      _modelId = thread.ModelId;
      _cwd = thread.Cwd;
      _acpSessionId = thread.AcpSessionId;
      _createdAt = thread.CreatedAt;
      _updatedAt = thread.UpdatedAt;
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
  }

  public SessionSnapshot GetSnapshot()
  {
    lock (_gate)
    {
      FlushStreams();
      var runtime = _runtime;
      var state = runtime?.State ?? RuntimeConnectionState.Offline;
      var isOffline = state == RuntimeConnectionState.Offline;
      return new SessionSnapshot(
        state,
        _lastReason,
        isOffline ? _providerId : (runtime?.ProviderId ?? _providerId),
        isOffline ? _cwd : (runtime?.Cwd ?? _cwd),
        runtime?.SessionId,
        [.. _messages],
        [.. _pendingPermissions.Values],
        _windows.Snapshot(),
        runtime?.AvailableModels ?? Array.Empty<ModelOption>(),
        isOffline ? (ThreadId is null ? null : _modelId) : (runtime?.CurrentModelId ?? (ThreadId is null ? null : _modelId)),
        ThreadId,
        _eventSeq);
    }
  }

  public ThreadSummary ToSummary()
  {
    lock (_gate)
    {
      var messages = _messages.ToArray();
      return new ThreadSummary(
        ThreadId ?? string.Empty,
        _title,
        _providerId,
        _modelId,
        _cwd,
        _acpSessionId,
        _createdAt == default ? DateTimeOffset.UtcNow : _createdAt,
        _updatedAt == default ? DateTimeOffset.UtcNow : _updatedAt,
        ThreadStore.BuildPreview(messages),
        messages.Length,
        _isCustomTitle);
    }
  }

  public ThreadSummary Rename(string title)
  {
    var normalized = ThreadStore.NormalizeTitle(title);
    if (_threadStore is null || ThreadId is null)
    {
      lock (_gate)
      {
        _title = normalized;
        _isCustomTitle = true;
        _updatedAt = DateTimeOffset.UtcNow;
        return ToSummary();
      }
    }

    lock (_persistGate)
    {
      lock (_gate)
      {
        _title = normalized;
        _isCustomTitle = true;
        _updatedAt = DateTimeOffset.UtcNow;
      }
      var snapshot = BuildPersistedThread();
      if (snapshot is not null)
      {
        _threadStore.Save(snapshot);
        return snapshot.ToSummary();
      }
    }
    return ToSummary();
  }

  private IProviderRuntime EnsureRuntime()
  {
    lock (_gate)
    {
      if (_runtime is not null)
      {
        return _runtime;
      }
    }

    var created = _runtimeFactory();
    lock (_gate)
    {
      _runtime = created;
    }

    created.OnStateChanged += HandleStateChanged;
    created.OnTextChunk += HandleTextChunk;
    created.OnThoughtChunk += HandleThoughtChunk;
    created.OnPlanUpdated += HandlePlanUpdated;
    created.OnToolUpdate += HandleToolUpdate;
    created.OnPermissionRequested += HandlePermissionRequested;
    created.OnTurnCompleted += HandleTurnCompleted;
    return created;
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
      if (_disposed)
      {
        throw new ObjectDisposedException(nameof(ThreadSession));
      }
      await StopRuntimeAndWaitForPromptAsync(ct).ConfigureAwait(false);
      var runtime = EnsureRuntime();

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
        _inFlightUserMessageId = null;

        var normalizedCwd = Path.TrimEndingDirectorySeparator(Path.GetFullPath(cwd));
        var sameProvider = !string.IsNullOrWhiteSpace(_providerId) &&
                           string.Equals(_providerId, options.ProviderId, StringComparison.OrdinalIgnoreCase);
        var pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var sameCwd = string.IsNullOrWhiteSpace(_cwd) ||
                      string.Equals(
                        Path.TrimEndingDirectorySeparator(Path.GetFullPath(_cwd)),
                        normalizedCwd,
                        pathComparison);
        var canAutoResume = string.IsNullOrWhiteSpace(options.ResumeSessionId) &&
                            !string.IsNullOrWhiteSpace(_acpSessionId) &&
                            sameProvider &&
                            sameCwd;

        effectiveOptions = canAutoResume
          ? options with { ResumeSessionId = _acpSessionId }
          : options;
        hasPriorTurns = _messages.Any(m => m.Role is "user" or "assistant" && !string.IsNullOrWhiteSpace(m.Text));
      }

      await runtime.StartAsync(cwd, mcpServers, effectiveOptions, ct).ConfigureAwait(false);

      lock (_gate)
      {
        if (_providerId is not null &&
            !string.Equals(_providerId, options.ProviderId, StringComparison.OrdinalIgnoreCase))
        {
          _modelId = null;
        }

        _providerId = runtime.ProviderId ?? options.ProviderId;
        _cwd = runtime.Cwd ?? Path.GetFullPath(cwd);
        if (ThreadId is not null)
        {
          _modelId = runtime.CurrentModelId ?? options.Model ?? _modelId;
        }
        else
        {
          _modelId = null;
        }
        _acpSessionId = runtime.SessionId;
        _updatedAt = DateTimeOffset.UtcNow;
        _pendingPermissions.Clear();
        _lastReason = null;

        if (ThreadId is null || !hasPriorTurns)
        {
          _needsContextHydration = false;
        }
        else if (!runtime.SessionResumed)
        {
          _needsContextHydration = true;
        }
      }

      TryPersist();
      _owner.NotifyThreadsChanged();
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

    var runtime = _runtime;
    var state = runtime?.State ?? RuntimeConnectionState.Offline;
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
      runtime = _runtime;
      if (runtime is null || runtime.State != RuntimeConnectionState.Ready)
      {
        throw new InvalidOperationException($"Cannot send prompt while runtime is {runtime?.State ?? RuntimeConnectionState.Offline}.");
      }

      var combined = string.Join("\n", blocks.Select(b => b.Text));
      IReadOnlyList<PromptBlock> outboundBlocks = blocks;
      var prependedFraming = false;
      var prependedContext = false;
      string userMessageId;
      lock (_gate)
      {
        EndStreams();
        string? priorContext = _needsContextHydration ? BuildPriorConversationContext(_messages) : null;
        if (_needsContextHydration && priorContext is null)
        {
          _needsContextHydration = false;
        }

        var hasPriorUserMessage = _messages.Any(m => string.Equals(m.Role, "user", StringComparison.Ordinal));
        var msgTime = DateTimeOffset.UtcNow;
        userMessageId = Guid.NewGuid().ToString("N");
        var userMessage = new ThreadMessage(
          userMessageId,
          "user",
          combined,
          msgTime);
        _messages.Add(userMessage);
        _inFlightUserMessageId = userMessageId;

        if (!_isCustomTitle && !hasPriorUserMessage)
        {
          _title = ThreadStore.BuildAutoTitle(combined);
        }
        _updatedAt = msgTime;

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

        EmitLocked("user_message", new { message = userMessage });
      }

      TryPersist();
      _owner.NotifyThreadsChanged();

      TurnResult result;
      try
      {
        result = await runtime.SendPromptAsync(outboundBlocks, ct).ConfigureAwait(false);
      }
      catch
      {
        bool removedAny;
        lock (_gate)
        {
          removedAny = _inFlightUserMessageId == userMessageId;
          if (removedAny)
          {
            RollbackFailedTurnLocked();
          }
        }
        if (removedAny)
        {
          TryPersist();
          _owner.NotifyThreadsChanged();
        }
        throw;
      }

      var succeeded = !string.Equals(result.StopReason, "error", StringComparison.OrdinalIgnoreCase) &&
                      !string.Equals(result.StopReason, "cancelled", StringComparison.OrdinalIgnoreCase);
      var failed = !succeeded && !string.Equals(result.StopReason, "cancelled", StringComparison.OrdinalIgnoreCase);
      bool rolledBack = false;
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
          TryPersist();
        }
      }

      if (failed)
      {
        lock (_gate)
        {
          if (_inFlightUserMessageId == userMessageId)
          {
            RollbackFailedTurnLocked();
            rolledBack = true;
          }
        }
        if (rolledBack)
        {
          TryPersist();
          _owner.NotifyThreadsChanged();
        }
      }
      else
      {
        lock (_gate)
        {
          if (_inFlightUserMessageId == userMessageId)
          {
            _inFlightUserMessageId = null;
          }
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
    var runtime = _runtime;
    return runtime is null ? Task.CompletedTask : runtime.CancelTurnAsync(ct);
  }

  private void ClearPendingPermissions()
  {
    lock (_gate)
    {
      if (_pendingPermissions.Count == 0)
      {
        return;
      }
      var pendingIds = _pendingPermissions.Keys.ToArray();
      _pendingPermissions.Clear();
      foreach (var requestId in pendingIds)
      {
        EmitLocked("permission_resolved", new { requestId, optionId = (string?)null });
      }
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

      EmitLocked("permission_resolved", new { requestId, optionId = resolvedOptionId });
      foreach (var (otherId, autoId) in extraApprovals)
      {
        EmitLocked("permission_resolved", new { requestId = otherId, optionId = autoId });
      }
    }

    var runtime = _runtime ?? throw new InvalidOperationException("No session runtime is active.");
    await runtime.RespondPermissionAsync(requestId, resolvedOptionId, ct).ConfigureAwait(false);

    foreach (var (otherId, autoId) in extraApprovals)
    {
      await runtime.RespondPermissionAsync(otherId, autoId, ct).ConfigureAwait(false);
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
      lock (_gate)
      {
        if (!_acceptingRuntimeEvents) return;
        EmitLocked("permission_resolved", new { requestId, optionId });
      }
      var runtime = _runtime;
      if (runtime is not null)
      {
        await runtime.RespondPermissionAsync(requestId, optionId, CancellationToken.None).ConfigureAwait(false);
      }
    }
    catch
    {
      // Ignore failures if the turn or session has already ended.
    }
  }

  public Task SetConfigOptionAsync(string key, string value, CancellationToken ct = default)
  {
    var runtime = _runtime ?? throw new InvalidOperationException("No session runtime is active.");
    return runtime.SetConfigOptionAsync(key, value, ct);
  }

  public async Task<string> SetModelAsync(string modelId, CancellationToken ct = default)
  {
    await _lifecycleGate.WaitAsync(ct).ConfigureAwait(false);
    try
    {
      var runtime = _runtime ?? throw new InvalidOperationException("No session runtime is active.");
      await runtime.SetModelAsync(modelId, ct).ConfigureAwait(false);
      var activeModelId = runtime.CurrentModelId ?? modelId.Trim();
      lock (_gate)
      {
        if (ThreadId is not null)
        {
          _modelId = activeModelId;
        }
        _updatedAt = DateTimeOffset.UtcNow;
        EmitLocked("model_changed", new { modelId = activeModelId });
      }
      TryPersist();
      _owner.NotifyThreadsChanged();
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
      lock (_gate)
      {
        EndStreams();
        var anchor = new ThreadMessage(
          Guid.NewGuid().ToString("N"),
          "window",
          result.Window.Title,
          result.Window.UpdatedAt,
          WindowId: result.Window.Id);
        _messages.Add(anchor);
        _updatedAt = result.Window.UpdatedAt;
        EmitLocked("window_created", new { window = result.Window, message = anchor });
      }
      TryPersist();
      _owner.NotifyThreadsChanged();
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
    var didBump = false;
    lock (_gate)
    {
      EmitLocked("window_patched", window);
      didBump = bump && !string.Equals(window.Status, "closed", StringComparison.Ordinal);
      if (didBump)
      {
        EndStreams();
        var anchor = BumpWindowAnchorLocked(window);
        _updatedAt = window.UpdatedAt;
        EmitLocked("window_bumped", new { id = window.Id, window, message = anchor });
      }
    }
    TryPersist();
    if (didBump)
    {
      _owner.NotifyThreadsChanged();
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
    ChatWindow closed;
    lock (_gate)
    {
      closed = _windows.Close(id);
      EmitLocked("window_closed", new { id = closed.Id });
    }
    TryPersist();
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
      if (_disposed)
      {
        throw new ObjectDisposedException(nameof(ThreadSession));
      }
      await StopRuntimeAndWaitForPromptAsync(ct).ConfigureAwait(false);
      TryPersist();
      _owner.NotifyThreadsChanged();
      return GetSnapshot();
    }
    finally
    {
      _lifecycleGate.Release();
    }
  }

  public async ValueTask DisposeAsync()
  {
    await _lifecycleGate.WaitAsync().ConfigureAwait(false);
    try
    {
      if (_disposed)
      {
        return;
      }
      _disposed = true;
      TryPersist();
      await ShutdownRuntimeAsync(stopFirst: true).ConfigureAwait(false);
    }
    finally
    {
      _lifecycleGate.Release();
    }

    _lifecycleGate.Dispose();
    _promptGate.Dispose();
  }

  private async Task ShutdownRuntimeAsync(bool stopFirst = false)
  {
    IProviderRuntime? runtime;
    lock (_gate)
    {
      runtime = _runtime;
      _runtime = null;
      _acceptingRuntimeEvents = false;
      _pendingPermissions.Clear();
    }
    if (runtime is null)
    {
      return;
    }

    runtime.OnStateChanged -= HandleStateChanged;
    runtime.OnTextChunk -= HandleTextChunk;
    runtime.OnThoughtChunk -= HandleThoughtChunk;
    runtime.OnPlanUpdated -= HandlePlanUpdated;
    runtime.OnToolUpdate -= HandleToolUpdate;
    runtime.OnPermissionRequested -= HandlePermissionRequested;
    runtime.OnTurnCompleted -= HandleTurnCompleted;
    if (stopFirst && runtime.State != RuntimeConnectionState.Offline)
    {
      try
      {
        using var stopCts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        await runtime.StopAsync(stopCts.Token).ConfigureAwait(false);
      }
      catch
      {
        // Best effort during teardown; DisposeAsync below kills the process.
      }
    }
    try
    {
      await runtime.DisposeAsync().ConfigureAwait(false);
    }
    catch
    {
      // Best effort during teardown.
    }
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

      EmitLocked("state", new { state = state.ToString(), reason });
    }

    if (shouldPersist)
    {
      TryPersist();
      _owner.NotifyThreadsChanged();
    }
  }

  private void HandleTextChunk(string text)
  {
    lock (_gate)
    {
      if (!_acceptingRuntimeEvents) return;
      string messageId;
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

      EmitLocked("text_chunk", new { messageId, text });
    }
  }

  private void HandleThoughtChunk(string text)
  {
    lock (_gate)
    {
      if (!_acceptingRuntimeEvents) return;
      string messageId;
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

      EmitLocked("thought_chunk", new { messageId, text });
    }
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

      EmitLocked("plan_updated", new { text = planText });
    }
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

      EmitLocked("tool_update", tool);
    }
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
        EmitLocked("permission_requested", request);
      }
    }

    if (autoOptionId is not null)
    {
      _ = AutoApprovePermissionAsync(request.RequestId, autoOptionId);
    }
  }

  private void HandleTurnCompleted(TurnResult result)
  {
    var failed = !string.Equals(result.StopReason, "cancelled", StringComparison.OrdinalIgnoreCase) &&
                 (string.Equals(result.StopReason, "error", StringComparison.OrdinalIgnoreCase) ||
                  result.Error is not null);
    lock (_gate)
    {
      if (!_acceptingRuntimeEvents) return;
      _pendingPermissions.Clear();
      _allowAllForSession = false;
      if (failed)
      {
        RollbackFailedTurnLocked();
      }
      else
      {
        EndStreams();
        _inFlightUserMessageId = null;
      }
      if (ThreadId is not null)
      {
        _updatedAt = DateTimeOffset.UtcNow;
      }

      EmitLocked("turn_completed", result);
    }

    TryPersist();
    _owner.NotifyThreadsChanged();
  }

  /// <summary>
  /// Removes a failed prompt turn (the optimistic user message and any partial output)
  /// so restoring the draft and retrying does not duplicate the user's message.
  /// </summary>
  private void RollbackFailedTurnLocked()
  {
    var userId = _inFlightUserMessageId;
    _inFlightUserMessageId = null;
    EndStreams();
    if (userId is null)
    {
      return;
    }

    var start = _messages.FindIndex(m => string.Equals(m.Id, userId, StringComparison.Ordinal));
    if (start < 0)
    {
      return;
    }

    var removedIds = new List<string>();
    for (var i = start; i < _messages.Count; i++)
    {
      removedIds.Add(_messages[i].Id);
    }
    _messages.RemoveRange(start, _messages.Count - start);
    RebuildToolIndexLocked();
    foreach (var id in removedIds)
    {
      EmitLocked("message_removed", new { messageId = id });
    }
  }

  private void RebuildToolIndexLocked()
  {
    _toolIndex.Clear();
    for (var i = 0; i < _messages.Count; i++)
    {
      var msg = _messages[i];
      if (msg.Role == "tool" && !string.IsNullOrWhiteSpace(msg.ToolCallId))
      {
        _toolIndex[msg.ToolCallId] = i;
      }
    }
  }

  private async Task StopRuntimeAndWaitForPromptAsync(CancellationToken ct)
  {
    ClearPendingPermissions();
    lock (_gate)
    {
      _allowAllForSession = false;
      EndStreams();
    }

    var runtime = _runtime;
    if (runtime is not null && runtime.State != RuntimeConnectionState.Offline)
    {
      await runtime.StopAsync(ct).ConfigureAwait(false);
    }
    await _promptGate.WaitAsync(ct).ConfigureAwait(false);
    _promptGate.Release();
    lock (_gate)
    {
      _acceptingRuntimeEvents = false;
      _inFlightUserMessageId = null;
    }
  }

  private PersistedThread? BuildPersistedThread()
  {
    lock (_gate)
    {
      return BuildPersistedThreadLocked();
    }
  }

  private PersistedThread? BuildPersistedThreadLocked()
  {
    if (ThreadId is null)
    {
      return null;
    }

    FlushStreams();
    var messages = _messages.ToArray();
    var windows = _windows.Snapshot();
    var preview = ThreadStore.BuildPreview(messages);
    return new PersistedThread(
      ThreadId,
      _title,
      _providerId,
      _modelId,
      _cwd,
      _acpSessionId,
      _createdAt == default ? DateTimeOffset.UtcNow : _createdAt,
      _updatedAt == default ? DateTimeOffset.UtcNow : _updatedAt,
      preview,
      messages.Length,
      messages,
      windows,
      _isCustomTitle,
      _needsContextHydration);
  }

  public void TryPersist()
  {
    if (_threadStore is null || ThreadId is null)
    {
      return;
    }

    try
    {
      lock (_persistGate)
      {
        var snapshot = SnapshotPersisted();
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

  private PersistedThread? SnapshotPersisted()
  {
    lock (_gate)
    {
      return BuildPersistedThreadLocked();
    }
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

  private void EmitLocked(string type, object payload)
  {
    _eventSeq++;
    _owner.BroadcastThreadEvent(ThreadId, type, payload, _eventSeq);
  }
}
