using System.Collections.Concurrent;
using System.Text;
using System.Threading.Channels;
using GroupChAIt.Core.Connections;
using GroupChAIt.Core.Profiles;

namespace GroupChAIt.Core.Acp;

public enum AcpErrorKind
{
  Conflict,
  NotFound
}

public sealed class AcpSessionException(string message, AcpErrorKind kind = AcpErrorKind.Conflict)
  : Exception(message)
{
  public AcpErrorKind Kind { get; } = kind;
}

// Owns at most one `copilot --acp --stdio` child process per profile; children are bound to a
// Job Object so teardown kills the whole process tree. Wake prompts are coalesced to one queued per session.
public sealed class AcpSessionManager(
  IProfileRepository profiles,
  CopilotConnectionConfigWriter configWriter,
  string? copilotPath = null,
  IAcpSessionRunnerFactory? runnerFactory = null,
  string? pipeName = null,
  string? signalPath = null) : IAsyncDisposable, IAcpWakeTarget
{
  public const int MaxPromptBytes = 16 * 1024;
  public const int MaxMessages = 200;
  private const int MaxMessageChars = 100_000;
  private const int MaxQueuedPrompts = 20;
  private static readonly TimeSpan ChangeThrottle = TimeSpan.FromMilliseconds(100);
  private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(60);
  private static readonly TimeSpan ExitGrace = TimeSpan.FromSeconds(2);

  private readonly object _gate = new();
  private readonly Dictionary<string, AcpSession> _sessions = new(StringComparer.Ordinal);
  private readonly ConcurrentDictionary<string, Lazy<Task<AcpSessionSnapshot>>> _coldStarts =
    new(StringComparer.Ordinal);
  private readonly IAcpSessionRunnerFactory _runnerFactory =
    runnerFactory ?? new CopilotAcpSessionRunnerFactory(configWriter, copilotPath);
  private volatile bool _disposed;

  // Raised with the profile id whose session changed.
  public event Action<string>? Changed;

  // Raised with the profile id after each queued prompt finishes.
  public event Action<string>? SessionBecameIdle;

  public static bool IsValidCwd(string? cwd)
  {
    return !string.IsNullOrWhiteSpace(cwd) &&
      cwd.IndexOf('\0') < 0 &&
      Path.IsPathFullyQualified(cwd) &&
      !cwd.StartsWith(@"\\", StringComparison.Ordinal) &&
      Directory.Exists(cwd);
  }

  public async Task<AcpSessionSnapshot> StartAsync(
    string profileId,
    string cwd,
    bool allowGroupChaitTool,
    CancellationToken cancellationToken = default,
    bool? allowAllActions = null)
  {
    ObjectDisposedException.ThrowIf(_disposed, this);
    if (!IsValidCwd(cwd))
    {
      throw new ArgumentException("cwd must be an existing local directory.");
    }

    var configPath = configWriter.GetPath(profileId);
    var profile = (await profiles.ListAsync(cancellationToken).ConfigureAwait(false))
      .FirstOrDefault(item => item.Id == profileId) ??
      throw new AcpSessionException("Profile not found.", AcpErrorKind.NotFound);

    var effectiveAllowAll = allowAllActions ?? profile.AllowAllActions;
    var permissionMode = effectiveAllowAll
      ? AgentPermissionMode.AllowAllActions
      : allowGroupChaitTool
        ? AgentPermissionMode.AllowRoomTool
        : AgentPermissionMode.Manual;

    if (!File.Exists(configPath))
    {
      throw new AcpSessionException(
        "The MCP config for this profile is missing. Regenerate the connection config and try again.");
    }

    var session = new AcpSession(
      profileId,
      Path.GetFullPath(cwd),
      allowGroupChaitTool,
      effectiveAllowAll);
    AcpSession? previous;
    lock (_gate)
    {
      _sessions.TryGetValue(profileId, out previous);
      if (previous is not null && previous.Status is "starting" or "ready")
      {
        throw new AcpSessionException("An ACP session is already running for this profile.");
      }

      _sessions[profileId] = session;
    }

    if (previous is not null)
    {
      await TerminateAsync(previous).ConfigureAwait(false);
      previous.Dispose();
    }

    RaiseChanged(session);
    try
    {
      using var timeout = CancellationTokenSource.CreateLinkedTokenSource(
        cancellationToken,
        session.Stop.Token);
      timeout.CancelAfter(StartTimeout);
      await LaunchAsync(
        session,
        configPath,
        permissionMode,
        profile.Model,
        profile.ReasoningEffort,
        profile.Provider,
        timeout.Token)
        .ConfigureAwait(false);
    }
    catch (Exception error) when (error is not OutOfMemoryException)
    {
      var stopRequested = session.Stop.IsCancellationRequested;
      await TerminateAsync(session).ConfigureAwait(false);
      if (stopRequested)
      {
        RaiseChanged(session);
        return BuildSnapshot(session);
      }

      lock (session)
      {
        session.Status = "error";
        session.Error = $"Failed to start Copilot ACP: {error.Message}";
        session.UpdatedAt = DateTimeOffset.UtcNow;
      }

      RaiseChanged(session);
      throw new AcpSessionException(session.Error!);
    }

    var stoppedWhileStarting = false;
    lock (session)
    {
      if (session.Stop.IsCancellationRequested)
      {
        stoppedWhileStarting = true;
      }
      else
      {
        session.Status = "ready";
        session.UpdatedAt = DateTimeOffset.UtcNow;
      }
    }

    if (stoppedWhileStarting)
    {
      await TerminateAsync(session).ConfigureAwait(false);
      RaiseChanged(session);
      return BuildSnapshot(session);
    }

    session.PromptLoop = Task.Run(() => RunPromptsAsync(session));
    session.Prompts.Writer.TryWrite(new QueuedPrompt(
      $"Call the groupchait MCP tool with input '/join' and cwd '{session.Cwd}', " +
      "then follow the returned personality instructions. Do not spawn subagents.",
      false));
    RaiseChanged(session);
    return BuildSnapshot(session);
  }

  public IReadOnlyList<string> ListReadyProfileIds()
  {
    AcpSession[] all;
    lock (_gate)
    {
      all = [.. _sessions.Values];
    }

    return [.. all
      .Where(session =>
      {
        lock (session)
        {
          return session.Status == "ready";
        }
      })
      .Select(session => session.ProfileId)];
  }

  public int CountActiveWorkers(IEnumerable<string> leadProfileIds)
  {
    var leads = leadProfileIds.ToHashSet(StringComparer.Ordinal);
    AcpSession[] all;
    lock (_gate)
    {
      all = [.. _sessions.Values];
    }

    return all.Count(session =>
    {
      if (leads.Contains(session.ProfileId))
      {
        return false;
      }

      lock (session)
      {
        return session.Status is "starting" or "ready";
      }
    });
  }

  public async Task<bool> TryWakeAsync(
    string profileId,
    string prompt,
    CancellationToken cancellationToken = default)
  {
    var session = await EnsureReadyAsync(profileId, cancellationToken).ConfigureAwait(false);
    cancellationToken.ThrowIfCancellationRequested();
    return session.Status == "ready" && TryEnqueueWake(profileId, prompt);
  }

  public Task<AcpSessionSnapshot> EnsureReadyAsync(
    string profileId,
    CancellationToken cancellationToken = default)
  {
    ObjectDisposedException.ThrowIf(_disposed, this);
    var existing = Find(profileId);
    if (existing is not null)
    {
      lock (existing)
      {
        if (existing.Status == "ready")
        {
          return Task.FromResult(BuildSnapshot(existing));
        }
      }
    }

    var start = _coldStarts.GetOrAdd(
      profileId,
      id => new Lazy<Task<AcpSessionSnapshot>>(
        () => StartColdAsync(id),
        LazyThreadSafetyMode.ExecutionAndPublication));
    var task = start.Value;
    _ = task.ContinueWith(
      _ =>
      {
        if (_coldStarts.TryGetValue(profileId, out var current) &&
          ReferenceEquals(current, start))
        {
          _coldStarts.TryRemove(profileId, out var removed);
        }
      },
      CancellationToken.None,
      TaskContinuationOptions.ExecuteSynchronously,
      TaskScheduler.Default);
    return task.WaitAsync(cancellationToken);
  }

  public bool IsSessionWorking(string profileId)
  {
    var session = Find(profileId);
    if (session is null)
    {
      return false;
    }

    lock (session)
    {
      return session.IsWorking;
    }
  }

  // Queues at most one body-less wake prompt per session; returns false if not ready or one is already queued.
  public bool TryEnqueueWake(string profileId, string prompt)
  {
    var session = Find(profileId);
    if (session is null)
    {
      return false;
    }

    lock (session)
    {
      if (session.Status != "ready" || session.Runner is null || session.SessionId is null ||
        session.PendingWake || !session.Prompts.Writer.TryWrite(new QueuedPrompt(prompt, true)))
      {
        return false;
      }

      session.PendingWake = true;
    }

    RaiseChanged(session);
    return true;
  }

  private async Task<AcpSessionSnapshot> StartColdAsync(string profileId)
  {
    var profile = (await profiles.ListAsync(CancellationToken.None).ConfigureAwait(false))
      .FirstOrDefault(item => item.Id == profileId) ??
      throw new AcpSessionException("Profile not found.", AcpErrorKind.NotFound);
    if (profile.Role == ProfileRoles.Lead)
    {
      throw new AcpSessionException("The host lead is managed by Quixote, not an ACP session.");
    }
    if (!IsValidCwd(profile.WorkingDirectory))
    {
      var error = new AcpSessionException(
        "This agent needs a valid working directory before it can start. " +
        "Open Agent Management, set its workspace, then retry.");
      RecordColdStartError(profile, error);
      throw error;
    }

    try
    {
      return await StartAsync(
        profileId,
        profile.WorkingDirectory!,
        allowGroupChaitTool: true,
        CancellationToken.None).ConfigureAwait(false);
    }
    catch (Exception error) when (error is not OutOfMemoryException)
    {
      RecordColdStartError(profile, error);
      throw;
    }
  }

  private void RecordColdStartError(AgentProfile profile, Exception error)
  {
    var failed = new AcpSession(
      profile.Id,
      profile.WorkingDirectory ?? "",
      allowGroupChaitTool: true,
      profile.AllowAllActions)
    {
      Status = "error",
      Error = error.Message,
      UpdatedAt = DateTimeOffset.UtcNow,
    };
    AcpSession? previous = null;
    lock (_gate)
    {
      if (_sessions.TryGetValue(profile.Id, out var current))
      {
        lock (current)
        {
          if (current.Status is "starting" or "ready" or "error")
          {
            return;
          }
        }
        previous = current;
      }
      _sessions[profile.Id] = failed;
    }
    previous?.Dispose();
    RaiseChanged(failed);
  }

  public Task<AcpSessionSnapshot> SendPromptAsync(string profileId, string text)
  {
    if (string.IsNullOrWhiteSpace(text))
    {
      throw new ArgumentException("Prompt text is required.");
    }

    if (Encoding.UTF8.GetByteCount(text) > MaxPromptBytes)
    {
      throw new ArgumentException($"Prompt is too large (max {MaxPromptBytes} bytes).");
    }

    var session = RequireRunning(profileId);
    var messageId = AddMessage(session, "user", text);
    if (!session.Prompts.Writer.TryWrite(new QueuedPrompt(text, false)))
    {
      lock (session)
      {
        session.Messages.RemoveAll(message => message.Id == messageId);
      }

      throw new AcpSessionException(
        session.Stop.IsCancellationRequested
          ? "The ACP session is not running."
          : "Too many prompts are queued.");
    }

    RaiseChanged(session);
    return Task.FromResult(BuildSnapshot(session));
  }

  public Task<AcpSessionSnapshot> ResolvePermissionAsync(
    string profileId,
    string requestId,
    string? optionId)
  {
    var session = Find(profileId) ??
      throw new AcpSessionException("No ACP session for this profile.", AcpErrorKind.NotFound);
    PendingPermission pending;
    lock (session)
    {
      if (!session.Permissions.TryGetValue(requestId, out pending!))
      {
        throw new AcpSessionException("Permission request not found.", AcpErrorKind.NotFound);
      }

      if (optionId is not null &&
        !pending.Info.Options.Any(option => option.OptionId == optionId))
      {
        throw new ArgumentException("optionId is not one of the offered options.");
      }

      session.Permissions.Remove(requestId);
      session.UpdatedAt = DateTimeOffset.UtcNow;
    }

    pending.Completion.TrySetResult(optionId);
    RaiseChanged(session);
    return Task.FromResult(BuildSnapshot(session));
  }

  public async Task<AcpSessionSnapshot> CancelTurnAsync(string profileId)
  {
    var session = RequireRunning(profileId);
    CancelPermissions(session);
    while (session.Prompts.Reader.TryRead(out _))
    {
    }

    lock (session)
    {
      session.PendingWake = false;
    }

    try
    {
      await session.Runner!.CancelAsync(cancellationToken: CancellationToken.None)
        .ConfigureAwait(false);
    }
    catch (Exception error) when (error is IOException or ObjectDisposedException)
    {
    }

    RaiseChanged(session);
    return BuildSnapshot(session);
  }

  public async Task<AcpSessionSnapshot> StopAsync(string profileId)
  {
    var session = Find(profileId);
    if (session is null)
    {
      return StoppedSnapshot(profileId);
    }

    await TerminateAsync(session).ConfigureAwait(false);
    session.Dispose();
    lock (session)
    {
      session.Status = "stopped";
      session.UpdatedAt = DateTimeOffset.UtcNow;
    }

    RaiseChanged(session);
    return BuildSnapshot(session);
  }

  public async Task<AcpSessionSnapshot> ClearContextAsync(
    string profileId,
    CancellationToken cancellationToken = default)
  {
    var session = Find(profileId) ??
      throw new AcpSessionException("No ACP session is running for this profile.", AcpErrorKind.NotFound);
    string cwd;
    bool allowGroupChaitTool;
    bool allowAllActions;
    lock (session)
    {
      cwd = session.Cwd;
      allowGroupChaitTool = session.AllowGroupChaitTool;
      allowAllActions = session.AllowAllActions;
    }

    await StopAsync(profileId);
    return await StartAsync(
      profileId,
      cwd,
      allowGroupChaitTool,
      cancellationToken,
      allowAllActions);
  }

  public IReadOnlyList<AcpSessionSummary> ListSummaries()
  {
    AcpSession[] all;
    lock (_gate)
    {
      all = [.. _sessions.Values];
    }

    return all
      .OrderBy(session => session.ProfileId, StringComparer.Ordinal)
      .Select(session =>
      {
        lock (session)
        {
          return new AcpSessionSummary(
            session.ProfileId,
            session.Status,
            session.Cwd,
            session.IsWorking,
            session.Permissions.Count,
            session.Permissions.Values.Select(pending => pending.Info).ToArray(),
            session.UpdatedAt);
        }
      })
      .ToArray();
  }

  public AcpSessionSnapshot GetSnapshot(string profileId)
  {
    var session = Find(profileId);
    return session is null ? StoppedSnapshot(profileId) : BuildSnapshot(session);
  }

  public async ValueTask DisposeAsync()
  {
    if (_disposed)
    {
      return;
    }

    _disposed = true;
    AcpSession[] all;
    lock (_gate)
    {
      all = [.. _sessions.Values];
    }

    await Task.WhenAll(all.Select(TerminateAsync)).ConfigureAwait(false);
    foreach (var session in all)
    {
      session.Dispose();
    }

  }

  private async Task LaunchAsync(
    AcpSession session,
    string configPath,
    AgentPermissionMode permissionMode,
    string? model,
    string? reasoningEffort,
    string provider,
    CancellationToken ct)
  {
    var runner = _runnerFactory.Create(new AcpSessionLaunch(
      session.ProfileId,
      session.Cwd,
      configPath,
      permissionMode,
      text => OnChunk(session, text),
      tool => OnTool(session, tool),
      type => OnSessionEvent(session, type),
      (request, token) => OnPermissionAsync(session, request, token),
      _ => OnClosed(session),
      model,
      reasoningEffort,
      pipeName,
      signalPath,
      provider));
    session.Runner = runner;
    try
    {
      session.SessionId = await runner.StartAsync(ct).ConfigureAwait(false);
    }
    catch
    {
      session.Runner = null;
      await runner.DisposeAsync().ConfigureAwait(false);
      throw;
    }
  }

  private async Task RunPromptsAsync(AcpSession session)
  {
    try
    {
      var ct = session.Stop.Token;
      await foreach (var prompt in session.Prompts.Reader.ReadAllAsync(ct).ConfigureAwait(false))
      {
        lock (session)
        {
          session.PromptActive = true;
          EndStream(session);
        }

        RaiseChanged(session);
        try
        {
          await session.Runner!.PromptAsync(prompt.Text, ct).ConfigureAwait(false);
        }
        catch (Exception error) when (error is AcpRpcException or AcpReplayException)
        {
          AddMessage(session, "system", $"Error: {error.Message}");
          if (error is AcpReplayException)
          {
            lock (session)
            {
              session.Status = "error";
              session.Error = error.Message;
            }
          }
        }
        finally
        {
          lock (session)
          {
            session.PromptActive = false;
            session.EventWorking = false;
            session.PendingWake &= !prompt.IsWake;
            EndStream(session);
            session.UpdatedAt = DateTimeOffset.UtcNow;
          }

          RaiseChanged(session);
          RaiseIdle(session);
        }
      }
    }
    catch (Exception error) when (
      error is OperationCanceledException or IOException or ObjectDisposedException)
    {
    }
  }

  // Chunks append to a StringBuilder under the session lock; the string is built only when a snapshot is taken.
  private void OnChunk(AcpSession session, string text)
  {
    lock (session)
    {
      if (session.StreamIndex < 0)
      {
        session.StreamText.Clear();
        session.StreamText.Append(text, 0, Math.Min(text.Length, MaxMessageChars));
        AppendMessage(session, "assistant", "");
        session.StreamIndex = session.Messages.Count - 1;
      }
      else if (session.StreamText.Length < MaxMessageChars)
      {
        session.StreamText.Append(
          text,
          0,
          Math.Min(text.Length, MaxMessageChars - session.StreamText.Length));
      }

      session.StreamDirty = true;
      session.UpdatedAt = DateTimeOffset.UtcNow;
    }

    RaiseThrottled(session);
  }

  // Materializes the streaming StringBuilder into its message; called once per snapshot, not per chunk.
  private static void FlushStream(AcpSession session)
  {
    if (session.StreamIndex >= 0 && session.StreamDirty)
    {
      session.Messages[session.StreamIndex] =
        session.Messages[session.StreamIndex] with { Text = session.StreamText.ToString() };
      session.StreamDirty = false;
    }
  }

  private static void EndStream(AcpSession session)
  {
    FlushStream(session);
    session.StreamIndex = -1;
    session.StreamText.Clear();
  }

  private void OnTool(AcpSession session, AcpToolCallUpdate tool)
  {
    lock (session)
    {
      EndStream(session);
      var previous = session.Tools.GetValueOrDefault(tool.ToolCallId);
      var title = tool.Title ?? previous.Title ?? "Tool call";
      var text = string.IsNullOrEmpty(tool.Status) ? title : $"{title} [{tool.Status}]";
      var index = previous.MessageId is null
        ? -1
        : session.Messages.FindIndex(message => message.Id == previous.MessageId);
      if (index >= 0)
      {
        session.Messages[index] = session.Messages[index] with { Text = text };
        session.Tools[tool.ToolCallId] = (previous.MessageId!, title);
      }
      else
      {
        session.Tools[tool.ToolCallId] = (AppendMessage(session, "tool", text), title);
      }

      session.UpdatedAt = DateTimeOffset.UtcNow;
    }

    RaiseThrottled(session);
  }

  private void OnSessionEvent(AcpSession session, string type)
  {
    lock (session)
    {
      switch (type)
      {
        case "assistant.turn_start":
          session.EventWorking = true;
          break;
        case "assistant.idle":
        case "session.idle":
          session.EventWorking = false;
          break;
        default:
          return;
      }

      session.UpdatedAt = DateTimeOffset.UtcNow;
    }

    RaiseChanged(session);
  }

  private async Task<string?> OnPermissionAsync(
    AcpSession session,
    AcpPermissionRequest request,
    CancellationToken ct)
  {
    var pending = new PendingPermission(
      new AcpPendingPermission(
        request.RequestId,
        request.ToolCallId,
        request.Title,
        request.Detail,
        request.Options,
        DateTimeOffset.UtcNow),
      new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously));
    lock (session)
    {
      session.Permissions[request.RequestId] = pending;
      session.UpdatedAt = DateTimeOffset.UtcNow;
    }

    RaiseChanged(session);
    using var registration = ct.Register(() => pending.Completion.TrySetResult(null));
    try
    {
      return await pending.Completion.Task.ConfigureAwait(false);
    }
    finally
    {
      lock (session)
      {
        session.Permissions.Remove(request.RequestId);
      }

      RaiseChanged(session);
    }
  }

  private void OnClosed(AcpSession session)
  {
    lock (session)
    {
      if (session.Status is "stopped" or "error" or "starting")
      {
        return;
      }

      session.Status = "stopped";
      session.Error = "Copilot ACP process exited.";
      session.PromptActive = false;
      session.EventWorking = false;
      session.UpdatedAt = DateTimeOffset.UtcNow;
    }

    CancelPermissions(session);
    session.Prompts.Writer.TryComplete();
    session.CancelStop();
    RaiseChanged(session);
  }

  private static void CancelPermissions(AcpSession session)
  {
    PendingPermission[] all;
    lock (session)
    {
      all = [.. session.Permissions.Values];
      session.Permissions.Clear();
    }

    foreach (var pending in all)
    {
      pending.Completion.TrySetResult(null);
    }
  }

  private static async Task TerminateAsync(AcpSession session)
  {
    session.Prompts.Writer.TryComplete();
    session.CancelStop();

    CancelPermissions(session);
    lock (session)
    {
      if (session.Status is "ready" or "starting")
      {
        session.Status = "stopped";
      }

      session.PromptActive = false;
      session.EventWorking = false;
    }

    var runner = session.Runner;
    if (runner is not null)
    {
      await runner.DisposeAsync().ConfigureAwait(false);
      session.Runner = null;
    }

    if (session.PromptLoop is { } loop)
    {
      try
      {
        await loop.WaitAsync(ExitGrace).ConfigureAwait(false);
      }
      catch (Exception error) when (error is TimeoutException or OperationCanceledException)
      {
      }
    }
  }

  private AcpSession RequireRunning(string profileId)
  {
    var session = Find(profileId);
    if (session is null)
    {
      throw new AcpSessionException("No ACP session is running for this profile.");
    }

    lock (session)
    {
      if (session.Status != "ready" || session.Runner is null || session.SessionId is null)
      {
        throw new AcpSessionException("The ACP session for this profile is not running.");
      }
    }

    return session;
  }

  private AcpSession? Find(string profileId)
  {
    lock (_gate)
    {
      return _sessions.GetValueOrDefault(profileId);
    }
  }

  private static string AppendMessage(AcpSession session, string role, string text)
  {
    var id = Guid.NewGuid().ToString("N");
    session.Messages.Add(new AcpChatMessage(
      id,
      role,
      text.Length > MaxMessageChars ? text[..MaxMessageChars] : text,
      DateTimeOffset.UtcNow));
    if (session.Messages.Count > MaxMessages)
    {
      session.Messages.RemoveRange(0, session.Messages.Count - MaxMessages);
    }

    return id;
  }

  private static string AddMessage(AcpSession session, string role, string text)
  {
    lock (session)
    {
      EndStream(session);
      var id = AppendMessage(session, role, text);
      session.UpdatedAt = DateTimeOffset.UtcNow;
      return id;
    }
  }

  private static AcpSessionSnapshot BuildSnapshot(AcpSession session)
  {
    lock (session)
    {
      FlushStream(session);
      return new AcpSessionSnapshot(
        session.ProfileId,
        session.Status,
        session.Cwd,
        session.SessionId,
        session.IsWorking,
        session.Error,
        [.. session.Messages],
        [.. session.Permissions.Values.Select(pending => pending.Info)],
        session.StartedAt,
        session.UpdatedAt);
    }
  }

  private static AcpSessionSnapshot StoppedSnapshot(string profileId)
  {
    return new AcpSessionSnapshot(
      profileId,
      "stopped",
      null,
      null,
      false,
      null,
      [],
      [],
      null,
      DateTimeOffset.UtcNow);
  }

  private void RaiseChanged(AcpSession session)
  {
    if (_disposed)
    {
      return;
    }

    lock (session.ThrottleGate)
    {
      session.LastChange = DateTime.UtcNow;
    }

    Changed?.Invoke(session.ProfileId);
  }

  private void RaiseIdle(AcpSession session)
  {
    if (_disposed)
    {
      return;
    }

    try
    {
      SessionBecameIdle?.Invoke(session.ProfileId);
    }
    catch (Exception error) when (error is not OutOfMemoryException)
    {
      Console.Error.WriteLine(error);
    }
  }

  // Coalesces streaming bursts to one event per throttle window (trailing edge included).
  private void RaiseThrottled(AcpSession session)
  {
    TimeSpan wait;
    lock (session.ThrottleGate)
    {
      if (session.ChangePending)
      {
        return;
      }

      wait = ChangeThrottle - (DateTime.UtcNow - session.LastChange);
      if (wait <= TimeSpan.Zero)
      {
        session.LastChange = DateTime.UtcNow;
        wait = TimeSpan.Zero;
      }
      else
      {
        session.ChangePending = true;
      }
    }

    if (wait == TimeSpan.Zero)
    {
      if (!_disposed)
      {
        Changed?.Invoke(session.ProfileId);
      }

      return;
    }

    _ = Task.Delay(wait).ContinueWith(
      _ =>
      {
        lock (session.ThrottleGate)
        {
          session.ChangePending = false;
        }

        RaiseChanged(session);
      },
      TaskScheduler.Default);
  }

  private sealed record PendingPermission(
    AcpPendingPermission Info,
    TaskCompletionSource<string?> Completion);

  private sealed class AcpSession(
    string profileId,
    string cwd,
    bool allowGroupChaitTool,
    bool allowAllActions)
  {
    public string ProfileId { get; } = profileId;
    public string Cwd { get; } = cwd;
    public bool AllowGroupChaitTool { get; } = allowGroupChaitTool;
    public bool AllowAllActions { get; } = allowAllActions;
    public string Status { get; set; } = "starting";
    public string? Error { get; set; }
    public string? SessionId { get; set; }
    public bool PromptActive { get; set; }
    public bool EventWorking { get; set; }
    public bool IsWorking => PromptActive || EventWorking;
    public DateTimeOffset StartedAt { get; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    public List<AcpChatMessage> Messages { get; } = [];
    public Dictionary<string, PendingPermission> Permissions { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, (string MessageId, string Title)> Tools { get; } = new(StringComparer.Ordinal);
    public int StreamIndex { get; set; } = -1;
    public StringBuilder StreamText { get; } = new();
    public bool StreamDirty { get; set; }
    public bool PendingWake { get; set; }
    public object ThrottleGate { get; } = new();
    public DateTime LastChange { get; set; } = DateTime.MinValue;
    public bool ChangePending { get; set; }
    public IAcpSessionRunner? Runner { get; set; }
    public Task? PromptLoop { get; set; }
    public CancellationTokenSource Stop { get; } = new();

    public Channel<QueuedPrompt> Prompts { get; } = Channel.CreateBounded<QueuedPrompt>(
      new BoundedChannelOptions(MaxQueuedPrompts)
      {
        SingleReader = false,
        FullMode = BoundedChannelFullMode.Wait
      });

    public void CancelStop()
    {
      try
      {
        Stop.Cancel();
      }
      catch (ObjectDisposedException)
      {
      }
    }

    public void Dispose()
    {
      Stop.Dispose();
    }
  }

  private readonly record struct QueuedPrompt(string Text, bool IsWake);
}
