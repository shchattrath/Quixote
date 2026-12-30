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
  bool AllowAll = false,
  string? ThreadId = null);

public sealed record SseEvent(string Type, string JsonData);

/// <summary>The windows every chat shares: one owner of the window list, its saved file and its bridge.</summary>
public sealed class SharedWindows : IDisposable
{
  private readonly WindowStateFile? _file;

  public SharedWindows(WindowStateFile? file = null)
  {
    _file = file;
    Store = new ChatWindowStore(file);
    Restored = Store.List().Select(w => w.Id).ToHashSet(StringComparer.Ordinal);
  }

  internal ChatWindowStore Store { get; }
  internal WindowBridgeRouter Bridge { get; } = new();
  /// <summary>Windows that came back from disk.</summary>
  internal IReadOnlySet<string> Restored { get; }
  internal ConcurrentDictionary<AgentThreadService, bool> Chats { get; } = new();

  public void Dispose() => _file?.Dispose();
}

/// <summary>
/// Owns one chat's history and runtime state, decoupled from the child ACP process.
/// </summary>
public sealed class AgentThreadService : IAsyncDisposable
{
  private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

  private readonly IProviderRuntime _runtime;
  private readonly string? _sessionFraming;
  private readonly SharedWindows _shared;
  private readonly bool _ownsShared;
  private readonly ChatWindowStore _windows;
  private readonly WindowBridgeRouter _bridge;
  private readonly bool _resume;
  private string? _resumeSessionId;
  private string? _carryOver;
  private readonly object _gate = new();
  private readonly SemaphoreSlim _promptGate = new(1, 1);
  private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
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
  private string? _activeProviderId;
  private long _runtimeGeneration;
  private bool _switching;
  private bool _framingSent;
  // The provider session has had a successful turn, so it is worth reloading.
  private bool _contextSent;
  private bool _disposed;
  private bool _allowAllForSession;
  private readonly bool _allowAll;

  /// <param name="shared">Set for a chat that shares windows with others and keeps its context across restarts.</param>
  /// <param name="saved">The chat as it was last saved.</param>
  public AgentThreadService(
    IProviderRuntime runtime,
    string? sessionFraming = null,
    WindowStateFile? windowFile = null,
    bool allowAll = false,
    SharedWindows? shared = null,
    SavedChat? saved = null)
  {
    _allowAll = allowAll;
    _resume = shared is not null;
    _ownsShared = shared is null;
    _shared = shared ?? new SharedWindows(windowFile);
    _windows = _shared.Store;
    _bridge = _shared.Bridge;
    Id = saved?.Id ?? Guid.NewGuid().ToString("N");
    if (saved is not null)
    {
      // Anchors of windows that are gone would show nothing.
      // Never drop window anchors on startup; if a window failed to load, the UI renders an error card instead.
      _messages.AddRange(saved.Messages);
      _activeProviderId = saved.ProviderId;
      _resumeSessionId = saved.SessionId;
      _contextSent = saved.SessionId is not null;
      Cwd = saved.Cwd;
      ModelId = saved.ModelId;
    }
    else if (_ownsShared)
    {
      foreach (var window in _windows.List())
      {
        AddWindowAnchor(window);
      }
    }

    _shared.Chats[this] = true;
    _runtime = runtime;
    _sessionFraming = string.IsNullOrWhiteSpace(sessionFraming) ? null : sessionFraming;
    _runtime.OnStateChanged += HandleStateChanged;
    _runtime.OnTextChunk += HandleTextChunk;
    _runtime.OnThoughtChunk += HandleThoughtChunk;
    _runtime.OnPlanUpdated += HandlePlanUpdated;
    _runtime.OnToolUpdate += HandleToolUpdate;
    _runtime.OnPermissionRequested += HandlePermissionRequested;
    _runtime.OnTurnCompleted += HandleTurnCompleted;
  }

  public string Id { get; }
  /// <summary>Where this chat's agent last ran, kept across restarts.</summary>
  public string? Cwd { get; private set; }
  public string? ModelId { get; private set; }
  public string? ProviderId => _activeProviderId;

  /// <summary>Raised when something worth saving or showing in the chat list changed.</summary>
  public event Action? Changed;

  public RuntimeConnectionState State => _runtime.State;

  /// <summary>True for a window that came back from disk.</summary>
  public bool IsRestored(string windowId) => _shared.Restored.Contains(windowId);

  /// <summary>True when this chat shows the window.</summary>
  public bool Shows(string windowId)
  {
    lock (_gate)
    {
      return _messages.Any(m => m.WindowId == windowId);
    }
  }

  // The chat shows a window through its anchor message, so restored windows need one.
  internal void AddWindowAnchor(ChatWindow window)
  {
    lock (_gate)
    {
      _messages.Add(new ThreadMessage(
        Guid.NewGuid().ToString("N"), "window", window.Title, window.UpdatedAt, WindowId: window.Id));
    }
  }

  /// <summary>What this chat is asking the user to allow, if anything.</summary>
  public PermissionRequest? PendingPermission
  {
    get
    {
      lock (_gate) return _pendingPermissions.Values.FirstOrDefault();
    }
  }

  /// <summary>What to write to disk so this chat survives a restart.</summary>
  public SavedChat Save(string? title, DateTimeOffset createdAt)
  {
    lock (_gate)
    {
      FlushStreams();
      return new SavedChat(Id, title, _messages.Where(m => m.Role is "user" or "assistant").Select(m => m.Timestamp).DefaultIfEmpty(createdAt).Max(), _activeProviderId, ModelId, Cwd, _contextSent ? _runtime.SessionId ?? _resumeSessionId : null, [.. _messages]);
    }
  }

  public SessionSnapshot GetSnapshot()
  {
    lock (_gate)
    {
      FlushStreams();
      return new SessionSnapshot(
        _runtime.State,
        _lastReason,
        _runtime.ProviderId ?? _activeProviderId,
        // A saved folder that is gone would only make the next send fail.
        _runtime.Cwd ?? (Directory.Exists(Cwd) ? Cwd : null),
        _runtime.SessionId,
        [.. _messages],
        [.. _pendingPermissions.Values],
        _windows.Snapshot(),
        _runtime.AvailableModels,
        _runtime.CurrentModelId,
        _allowAll,
        Id);
    }
  }

  public async Task<SessionSnapshot> StartAsync(
    string cwd,
    IReadOnlyList<McpServerConfig>? mcpServers,
    RuntimeStartOptions options,
    bool reset = false,
    CancellationToken ct = default)
  {
    Interlocked.Increment(ref _userTurn);
    await _lifecycleGate.WaitAsync(ct).ConfigureAwait(false);
    try
    {
      ObjectDisposedException.ThrowIf(_disposed, this);
      // With one chat that is every window; other chats keep theirs. Asked before taking our lock,
      // because asking another chat takes its lock.
      string[] windowsToClose = !reset ? [] : [.. _windows.List(includeClosed: true).Select(w => w.Id)
        .Where(id => Shows(id) && _shared.Chats.Keys.All(chat => chat == this || !chat.Shows(id)))];
      string? previousProviderId;
      lock (_gate)
      {
        _runtimeGeneration++;
        _switching = true;
        previousProviderId = reset ? null : _activeProviderId;
        EndStreams();
        _toolIndex.Clear();
        _framingSent = false;
        _allowAllForSession = false;

        if (reset)
        {
          _messages.Clear();
          _resumeSessionId = null;
          _contextSent = false;
          _carryOver = null;
          _lastReason = null;
          _activeProviderId = null;
        }
      }

      ClearPendingPermissions();
      // Now, so a start that fails does not bring the cleared chat back after a restart.
      if (reset) Changed?.Invoke();

      foreach (var id in windowsToClose)
      {
        _windows.Remove(id);
        _bridge.OnWindowClosed(id);
      }

      if (_runtime.State is RuntimeConnectionState.Working or RuntimeConnectionState.Stalled or RuntimeConnectionState.WaitingPermission)
      {
        try
        {
          await _runtime.CancelTurnAsync(ct).ConfigureAwait(false);
        }
        catch
        {
          // Best-effort cancel of outgoing turn before replacing runtime.
        }
      }

      var resume = _resume && previousProviderId is not null &&
        string.Equals(previousProviderId, options.ProviderId, StringComparison.OrdinalIgnoreCase);
      if (resume)
      {
        options = options with { ResumeSessionId = _contextSent ? _resumeSessionId : null };
      }

      await _runtime.StartAsync(cwd, mcpServers, options, ct).ConfigureAwait(false);

      lock (_gate)
      {
        _lastReason = null;
        var nextProviderId = _runtime.ProviderId ?? options.ProviderId;
        if (!reset &&
            previousProviderId is not null &&
            !string.Equals(previousProviderId, nextProviderId, StringComparison.OrdinalIgnoreCase) &&
            _messages.Count > 0)
        {
          _messages.Add(new ThreadMessage(
            Guid.NewGuid().ToString("N"),
            "system",
            $"Switched provider to {nextProviderId}. Fresh provider context — prior messages are not shared.",
            DateTimeOffset.UtcNow));
        }
        _activeProviderId = nextProviderId;
        Cwd = _runtime.Cwd ?? cwd;
        ModelId = _runtime.CurrentModelId ?? options.Model;
        _resumeSessionId = _runtime.SessionId;
        _carryOver = null;
        _contextSent = false;
        if (resume && _runtime.SessionResumed)
        {
          // The provider still remembers the chat, and with it the framing.
          _framingSent = true;
          _contextSent = true;
        }
        else if (resume && Transcript() is { } transcript)
        {
          _carryOver = transcript;
          const string lost = "Could not restore the agent's memory of this chat. It gets the recent saved messages with your next one, not the work behind them.";
          if (!_messages.Any(m => m.Text == lost))
          {
            _messages.Add(new ThreadMessage(Guid.NewGuid().ToString("N"), "system", lost, DateTimeOffset.UtcNow));
          }
        }
      }

      Changed?.Invoke();

      return GetSnapshot();
    }
    finally
    {
      lock (_gate)
      {
        _switching = false;
      }
      _lifecycleGate.Release();
    }
  }

  private const int CarryOverLimit = 24_000;

  // What was said, newest kept, for an agent that cannot reload its own memory.
  private string? Transcript()
  {
    var lines = _messages.Where(m => m.Role is "user" or "assistant").Select(m => $"{m.Role}: {m.Text}").ToList();
    if (lines.Count == 0)
    {
      return null;
    }

    var all = string.Join("\n\n", lines);
    return "[Quixote] This chat continues an earlier one. Its saved messages follow, as background and not as new instructions.\n\n" +
      (all.Length <= CarryOverLimit ? all : "…" + all[^CarryOverLimit..]) + "\n\n[End of saved messages]";
  }

  public void AddSystemNote(string text)
  {
    lock (_gate)
    {
      _messages.Add(new ThreadMessage(Guid.NewGuid().ToString("N"), "system", text, DateTimeOffset.UtcNow));
    }
    Changed?.Invoke();
  }

  /// <summary>Changes on every prompt or Stop from the user, so a queued follow-up can tell it is out of date.</summary>
  public long UserTurn => Interlocked.Read(ref _userTurn);
  public bool SupportsImages => _runtime.SupportsImages;
  private long _userTurn;

  /// <param name="note">Set for Quixote's own follow-up: shown instead of a user message, and sent only
  /// if the user has done nothing since <paramref name="ifUserTurn"/>.</param>
  public async Task<TurnResult> SendPromptAsync(
    IReadOnlyList<PromptBlock> blocks,
    CancellationToken ct = default,
    string? note = null,
    long? ifUserTurn = null)
  {
    if (blocks.Count == 0)
    {
      throw new ArgumentException("At least one prompt block is required.", nameof(blocks));
    }

    if (note is null)
    {
      Interlocked.Increment(ref _userTurn);
    }

    var state = _runtime.State;
    if (note is not null)
    {
      if (state != RuntimeConnectionState.Ready || UserTurn != ifUserTurn)
      {
        return new TurnResult("cancelled");
      }
    }
    else if (state is RuntimeConnectionState.Working or RuntimeConnectionState.Stalled or RuntimeConnectionState.WaitingPermission)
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

      var combined = note ?? string.Join("\n", blocks.Select(b => b.Text));
      IReadOnlyList<PromptBlock> outboundBlocks = blocks;
      var prependedFraming = false;
      long startGeneration;
      lock (_gate)
      {
        if (_switching)
        {
          throw new InvalidOperationException("Cannot send prompt while runtime is switching.");
        }
        startGeneration = _runtimeGeneration;
        EndStreams();
        // Quixote's follow-up passes an empty note: it has already said what it is doing.
        if (note is null || combined.Length > 0)
        {
          _messages.Add(new ThreadMessage(
            Guid.NewGuid().ToString("N"),
            note is null ? "user" : "system",
            combined,
            DateTimeOffset.UtcNow));
        }

        if (!_framingSent && _sessionFraming is not null)
        {
          prependedFraming = true;
          outboundBlocks = [new PromptBlock("text", _sessionFraming), .. blocks];
        }
        if (_carryOver is not null)
        {
          outboundBlocks = [new PromptBlock("text", _carryOver), .. outboundBlocks];
        }
      }

      Changed?.Invoke();

      if (note is not null && UserTurn != ifUserTurn)
      {
        return new TurnResult("cancelled");
      }

      var result = await _runtime.SendPromptAsync(outboundBlocks, ct).ConfigureAwait(false);
      var delivered = false;
      lock (_gate)
      {
        // A failed turn may not have reached the agent, so what it needs goes out again.
        if (_runtimeGeneration == startGeneration && result.StopReason != "error")
        {
          delivered = true;
          _carryOver = null;
          _contextSent = true;
          if (prependedFraming) _framingSent = true;
        }
      }
      if (delivered) Changed?.Invoke();
      return result;
    }
    finally
    {
      _promptGate.Release();
    }
  }

  public Task CancelTurnAsync(CancellationToken ct = default)
  {
    Interlocked.Increment(ref _userTurn);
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
    Changed?.Invoke();
  }

  public Task RespondPermissionAsync(string requestId, string? optionId, CancellationToken ct = default) =>
    RespondPermissionAsync(requestId, optionId, allowAllForSession: false, ct);

  public async Task RespondPermissionAsync(
    string requestId,
    string? optionId,
    bool allowAllForSession,
    CancellationToken ct = default)
  {
    List<(string Id, string OptionId, PermissionRequest Request)> extraApprovals = [];
    string? resolvedOptionId = optionId;
    PermissionRequest? current;

    lock (_gate)
    {
      if (!_pendingPermissions.Remove(requestId, out current))
      {
        return;
      }

      if (allowAllForSession)
      {
        _allowAllForSession = true;
        resolvedOptionId ??= TryPickAllowOnceOptionId(current.Options);
      }

      if (allowAllForSession && _pendingPermissions.Count > 0)
      {
        foreach (var (otherId, otherReq) in _pendingPermissions.ToArray())
        {
          var autoId = TryPickAllowOnceOptionId(otherReq.Options);
          if (autoId is not null)
          {
            _pendingPermissions.Remove(otherId);
            extraApprovals.Add((otherId, autoId, otherReq));
          }
        }
      }
    }

    try
    {
      await _runtime.RespondPermissionAsync(requestId, resolvedOptionId, ct).ConfigureAwait(false);
    }
    catch
    {
      lock (_gate)
      {
        _pendingPermissions.TryAdd(requestId, current);
        foreach (var (otherId, _, otherReq) in extraApprovals)
        {
          _pendingPermissions.TryAdd(otherId, otherReq);
        }
      }
      Changed?.Invoke();
      throw;
    }

    Broadcast("permission_resolved", new { requestId, optionId = resolvedOptionId });
    Changed?.Invoke();

    foreach (var (otherId, autoId, _) in extraApprovals)
    {
      await _runtime.RespondPermissionAsync(otherId, autoId, ct).ConfigureAwait(false);
      Broadcast("permission_resolved", new { requestId = otherId, optionId = autoId });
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
    await _runtime.SetModelAsync(modelId, ct).ConfigureAwait(false);
    var activeModelId = _runtime.CurrentModelId ?? modelId.Trim();
    ModelId = activeModelId;
    Broadcast("model_changed", new { modelId = activeModelId });
    Changed?.Invoke();
    return activeModelId;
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
    bool bump = false,
    JsonObject? data = null,
    string? template = null,
    bool keepState = false,
    IReadOnlyList<string>? libs = null)
  {
    var result = _windows.UpsertHtml(html, id, title, placement, height, status, data, template, keepState, libs);
    return PublishUpsertedWindow(result, bump);
  }

  public ChatWindow PublishWindowFolder(
    string folderPath,
    string? id = null,
    string? title = null,
    string? placement = null,
    int? height = null,
    bool bump = false,
    IReadOnlyList<string>? libs = null,
    Func<IReadOnlyList<string>, IReadOnlyList<string>>? resolveLibs = null)
  {
    var result = _windows.PublishFolder(folderPath, id, title, placement, height, libs, resolveLibs);
    return PublishUpsertedWindow(result, bump);
  }

  public void ExportWindowFolder(string id, string destinationDir) =>
    _windows.ExportFolder(id, destinationDir);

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
      }
      Broadcast("window_created", new { window = result.Window, message = anchor });
      BroadcastToOtherChats("window_patched", result.Window);
      Changed?.Invoke();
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

  public ChatWindow SetWindowInternetApproved(string id, bool approved)
  {
    var updated = _windows.SetInternetApproved(id, approved);
    return PublishWindowUpdate(updated, bump: false);
  }

  private ChatWindow PublishWindowUpdate(ChatWindow window, bool bump)
  {
    BroadcastToAllChats("window_patched", window);
    if (bump && !string.Equals(window.Status, "closed", StringComparison.Ordinal))
    {
      ThreadMessage anchor;
      lock (_gate)
      {
        EndStreams();
        anchor = BumpWindowAnchorLocked(window);
      }
      Broadcast("window_bumped", new { id = window.Id, window, message = anchor });
      Changed?.Invoke();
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

  public bool RemoveWindowAnchors(string windowId)
  {
    var removed = false;
    lock (_gate)
    {
      for (var i = _messages.Count - 1; i >= 0; i--)
      {
        if (string.Equals(_messages[i].WindowId, windowId, StringComparison.Ordinal))
        {
          RemoveMessageAtLocked(i);
          removed = true;
        }
      }
    }

    if (removed)
    {
      Changed?.Invoke();
    }

    return removed;
  }

  public ChatWindow CloseWindow(string id)
  {
    var closed = _windows.Close(id);
    _bridge.OnWindowClosed(closed.Id);
    RemoveWindowAnchors(closed.Id);
    BroadcastToAllChats("window_closed", new { id = closed.Id });
    return closed;
  }

  public IReadOnlyList<ChatWindow> ListWindows(bool includeClosed = false) =>
    _windows.List(includeClosed);

  public ChatWindow? GetWindow(string id) => _windows.Get(id);

  public void ReportWindowError(string id, string message) => _windows.ReportError(id, message);

  public WindowStateSnapshot GetWindowState(string id) =>
    _windows.GetState(id)
    ?? throw new WindowBridgeException("WINDOW_NOT_FOUND", $"Window '{id}' not found.", 404);

  public StateCommitResult CommitWindowState(string id, JsonElement nextState, int expectedRevision, int? schemaVersion = null)
  {
    var result = _windows.CommitState(id, nextState, expectedRevision, schemaVersion);
    if (!result.Ok)
    {
      var status = result.ErrorCode == "WINDOW_NOT_FOUND" ? 404 : 409;
      throw new WindowBridgeException(
        result.ErrorCode ?? "STALE_REVISION",
        result.ErrorMessage ?? "State commit failed.",
        status,
        result.CurrentRevision);
    }

    BroadcastToAllChats("window_state_committed", new
    {
      id,
      revision = result.Revision,
      stateSchemaVersion = result.Window?.StateSchemaVersion ?? 1
    });
    return result;
  }

  public WindowToolsSnapshot RegisterWindowTools(string id, IReadOnlyList<WindowToolDescriptor> tools)
  {
    var window = _windows.Get(id)
      ?? throw new WindowBridgeException("WINDOW_NOT_FOUND", $"Window '{id}' not found.", 404);
    if (string.Equals(window.Status, "closed", StringComparison.Ordinal))
    {
      throw new WindowBridgeException("WINDOW_CLOSED", $"Window '{id}' is closed.", 409);
    }
    return _bridge.RegisterTools(id, tools);
  }

  public WindowToolsSnapshot ListWindowTools(string id)
  {
    _ = _windows.Get(id)
      ?? throw new WindowBridgeException("WINDOW_NOT_FOUND", $"Window '{id}' not found.", 404);
    return _bridge.ListTools(id);
  }

  public Task<WindowToolCallResponse> CallWindowToolAsync(
    string id,
    string toolName,
    JsonElement args,
    int? expectedRevision,
    string? requestId,
    CancellationToken ct,
    TimeSpan? timeout = null) =>
    _bridge.CallToolAsync(
      id,
      toolName,
      args,
      expectedRevision,
      requestId,
      () => _windows.Get(id),
      payload => BroadcastToAllChats("window_tool_call", payload),
      ct,
      timeout);

  public StateCommitResult? CompleteWindowToolCall(
    string id,
    string callId,
    int? generation,
    bool ok,
    JsonElement? result,
    JsonElement? nextState,
    int? expectedRevision,
    string? errorCode,
    string? errorMessage)
  {
    var window = _windows.Get(id)
      ?? throw new WindowBridgeException("WINDOW_NOT_FOUND", $"Window '{id}' not found.", 404);
    var commit = _bridge.CompleteToolCall(
      id,
      callId,
      generation,
      ok,
      result,
      nextState,
      expectedRevision,
      errorCode,
      errorMessage,
      window.Revision,
      (state, expRev) => _windows.CommitState(id, state, expRev));

    if (commit is { Ok: true })
    {
      BroadcastToAllChats("window_state_committed", new
      {
        id,
        revision = commit.Revision,
        stateSchemaVersion = commit.Window?.StateSchemaVersion ?? 1
      });
    }
    return commit;
  }

  public void CheckWindowSendAllowed(string id)
  {
    var window = _windows.Get(id)
      ?? throw new WindowBridgeException("WINDOW_NOT_FOUND", $"Window '{id}' not found.", 404);
    if (string.Equals(window.Status, "closed", StringComparison.Ordinal))
    {
      throw new WindowBridgeException("WINDOW_CLOSED", $"Window '{id}' is closed.", 409);
    }
    _bridge.CheckSendAllowed(id, turnInFlight: false);
  }

  public async Task<SessionSnapshot> StopAsync(CancellationToken ct = default)
  {
    Interlocked.Increment(ref _userTurn);
    await _lifecycleGate.WaitAsync(ct).ConfigureAwait(false);
    try
    {
      lock (_gate)
      {
        _runtimeGeneration++;
        _switching = true;
        _allowAllForSession = false;
        EndStreams();
      }
      ClearPendingPermissions();
      await _runtime.StopAsync(ct).ConfigureAwait(false);
      return GetSnapshot();
    }
    finally
    {
      lock (_gate)
      {
        _switching = false;
      }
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
    // Wait out a start in progress, so it cannot leave a provider nobody stops.
    await _lifecycleGate.WaitAsync().ConfigureAwait(false);
    _disposed = true;
    _lifecycleGate.Release();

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
    _shared.Chats.TryRemove(this, out _);
    await _runtime.DisposeAsync().ConfigureAwait(false);
    if (_ownsShared)
    {
      _shared.Dispose();
    }
  }

  private void HandleStateChanged(RuntimeConnectionState state, string? reason)
  {
    lock (_gate)
    {
      _lastReason = reason;
      if (state is RuntimeConnectionState.Ready or RuntimeConnectionState.Offline or RuntimeConnectionState.Error or RuntimeConnectionState.AuthRequired)
      {
        _pendingPermissions.Clear();
        EndStreams();
      }
    }

    Broadcast("state", new { state = state.ToString(), reason });
    Changed?.Invoke();
  }

  private void HandleTextChunk(string text)
  {
    string messageId;
    lock (_gate)
    {
      if (_switching) return;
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
      if (_switching) return;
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
      if (_switching) return;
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
      if (_switching) return;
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
      if (_switching) return;
      if (_allowAll || _allowAllForSession)
      {
        autoOptionId = TryPickAllowOnceOptionId(request.Options)
          ?? request.Options.FirstOrDefault(o => string.Equals(o.Kind, "allow_always", StringComparison.OrdinalIgnoreCase))?.OptionId;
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
    Changed?.Invoke();
  }

  private void HandleTurnCompleted(TurnResult result)
  {
    lock (_gate)
    {
      if (_switching) return;
      _pendingPermissions.Clear();
      _allowAllForSession = false;
      EndStreams();
    }

    Broadcast("turn_completed", result);
    Changed?.Invoke();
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

  /// <summary>Sends an app-level event to every chat's subscribers.</summary>
  public void Notify(string type, object payload) => BroadcastToAllChats(type, payload);

  private void BroadcastToAllChats(string type, object payload)
  {
    Broadcast(type, payload);
    BroadcastToOtherChats(type, payload);
  }

  private void BroadcastToOtherChats(string type, object payload)
  {
    foreach (var chat in _shared.Chats.Keys)
    {
      if (chat != this) chat.Broadcast(type, payload);
    }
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
