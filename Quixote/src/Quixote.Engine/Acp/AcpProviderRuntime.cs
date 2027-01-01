using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text;

namespace Quixote.Engine.Acp;

public interface IAcpTransport : IAsyncDisposable
{
  TextReader Reader { get; }
  TextWriter Writer { get; }
  string GetTrailingStderr();
}

public interface IAcpTransportFactory
{
  IAcpTransport Create(ProviderDescriptor provider, string cwd, RuntimeStartOptions options);
}

public sealed class ProcessAcpTransportFactory(Runtimes.AgentRuntimes? runtimes = null) : IAcpTransportFactory
{
  public IAcpTransport Create(ProviderDescriptor provider, string cwd, RuntimeStartOptions options)
  {
    // What Quixote downloaded comes first; otherwise what is on PATH.
    var managed = (runtimes ?? Runtimes.AgentRuntimes.Shared).Launch(provider.Id);
    var executable = managed?.File ?? ResolveExecutable(provider.ExecutableNames) ??
      throw new InvalidOperationException(
        $"Executable for {provider.DisplayName} ({string.Join(", ", provider.ExecutableNames)}) was not found on PATH.");

    var info = new ProcessStartInfo(executable)
    {
      RedirectStandardInput = true,
      RedirectStandardOutput = true,
      RedirectStandardError = true,
      UseShellExecute = false,
      CreateNoWindow = true,
      WorkingDirectory = cwd,
      StandardInputEncoding = new UTF8Encoding(false),
      StandardOutputEncoding = Encoding.UTF8,
      StandardErrorEncoding = Encoding.UTF8
    };

    if (!OperatingSystem.IsWindows())
    {
      EnsureUnixToolPath(info, Path.GetDirectoryName(executable), options.PrependPathDirectory);
    }
    else if (!string.IsNullOrWhiteSpace(options.PrependPathDirectory) && Directory.Exists(options.PrependPathDirectory))
    {
      var existingPath = (info.Environment.TryGetValue("PATH", out var p) ? p : Environment.GetEnvironmentVariable("PATH")) ?? "";
      info.Environment["PATH"] = options.PrependPathDirectory + Path.PathSeparator + existingPath;
    }

    if (options.Environment is not null)
    {
      foreach (var (key, value) in options.Environment)
      {
        info.Environment[key] = value;
      }
    }

    foreach (var (key, value) in managed?.Env ?? new Dictionary<string, string>())
    {
      info.Environment[key] = value;
    }

    foreach (var arg in (managed?.Args ?? []).Concat(provider.BuildArgs(options)))
    {
      info.ArgumentList.Add(arg);
    }

    var process = Process.Start(info) ??
      throw new InvalidOperationException($"Failed to start {provider.DisplayName} process.");

    return new ProcessAcpTransport(process);
  }

  internal static string? ResolveExecutable(IEnumerable<string> names)
  {
    var rawPath = Environment.GetEnvironmentVariable("PATH") ?? "";
    var directories = rawPath
      .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
      .Concat(DefaultFallbackDirectories())
      .Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    foreach (var name in names)
    {
      foreach (var dir in directories)
      {
        try
        {
          var candidate = Path.Combine(dir, name);
          if (File.Exists(candidate) && (OperatingSystem.IsWindows() || IsUnixExecutable(candidate)))
          {
            return candidate;
          }
        }
        catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException)
        {
        }
      }
    }

    return null;
  }

  private static IEnumerable<string> DefaultFallbackDirectories()
  {
    if (OperatingSystem.IsWindows())
    {
      return [];
    }

    var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    var dirs = new List<string> { "/opt/homebrew/bin", "/usr/local/bin", "/opt/local/bin" };
    if (!string.IsNullOrWhiteSpace(home))
    {
      dirs.Add(Path.Combine(home, ".local", "bin"));
      dirs.Add(Path.Combine(home, ".npm-global", "bin"));
      dirs.Add(Path.Combine(home, ".volta", "bin"));
      dirs.Add(Path.Combine(home, ".asdf", "shims"));
      dirs.Add(Path.Combine(home, ".nvm", "current", "bin"));
    }
    return dirs;
  }

  [UnsupportedOSPlatform("windows")]
  private static bool IsUnixExecutable(string path)
  {
    var mode = File.GetUnixFileMode(path);
    return (mode & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0;
  }

  private static void EnsureUnixToolPath(ProcessStartInfo info, string? executableDirectory, string? prependDirectory = null)
  {
    var existing = (info.Environment.TryGetValue("PATH", out var value)
      ? value
      : Environment.GetEnvironmentVariable("PATH")) ?? "";
    var parts = new List<string>();
    var seen = new HashSet<string>(StringComparer.Ordinal);

    void AddIfPresent(string? dir)
    {
      if (!string.IsNullOrWhiteSpace(dir) && seen.Add(dir) && Directory.Exists(dir))
      {
        parts.Add(dir);
      }
    }

    AddIfPresent(prependDirectory);
    foreach (var dir in existing.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
    {
      if (seen.Add(dir))
      {
        parts.Add(dir);
      }
    }
    AddIfPresent(executableDirectory);
    foreach (var dir in DefaultFallbackDirectories())
    {
      AddIfPresent(dir);
    }

    if (parts.Count > 0)
    {
      info.Environment["PATH"] = string.Join(Path.PathSeparator, parts);
    }
  }

  private sealed class ProcessAcpTransport : IAcpTransport
  {
    private readonly Process _process;
    private readonly StringBuilder _stderr = new();

    public ProcessAcpTransport(Process process)
    {
      _process = process;
      _process.ErrorDataReceived += (_, args) =>
      {
        if (args.Data is null)
        {
          return;
        }
        lock (_stderr)
        {
          _stderr.AppendLine(args.Data);
          if (_stderr.Length > 2000)
          {
            _stderr.Remove(0, _stderr.Length - 2000);
          }
        }
      };
      _process.BeginErrorReadLine();
    }

    public TextReader Reader => _process.StandardOutput;
    public TextWriter Writer => _process.StandardInput;

    public string GetTrailingStderr()
    {
      lock (_stderr)
      {
        return _stderr.ToString().Trim();
      }
    }

    public async ValueTask DisposeAsync()
    {
      try
      {
        if (!_process.HasExited)
        {
          using var grace = new CancellationTokenSource(TimeSpan.FromSeconds(2));
          try
          {
            await _process.WaitForExitAsync(grace.Token).ConfigureAwait(false);
          }
          catch (OperationCanceledException)
          {
            _process.Kill(entireProcessTree: true);
            await _process.WaitForExitAsync()
              .WaitAsync(TimeSpan.FromSeconds(2))
              .ConfigureAwait(false);
          }
        }
      }
      catch (Exception error) when (
        error is InvalidOperationException or TimeoutException or System.ComponentModel.Win32Exception)
      {
      }
      finally
      {
        _process.Dispose();
      }
    }
  }
}

public sealed class AcpProviderRuntime(
  IAcpTransportFactory? transportFactory = null,
  TimeSpan? defaultInactivityTimeout = null,
  IReadOnlyDictionary<string, ProviderDescriptor>? providers = null,
  Func<PermissionRequest, string?>? autoApprovePermission = null,
  TimeSpan? cancelAckTimeout = null) : IProviderRuntime
{
  private const int AuthRequiredErrorCode = -32000;
  private const int MethodNotFoundErrorCode = -32601;
  private static readonly TimeSpan DefaultInactivityTimeout = TimeSpan.FromSeconds(45);
  private static readonly TimeSpan DefaultCancelAckTimeout = TimeSpan.FromSeconds(1);

  private readonly IAcpTransportFactory _transportFactory = transportFactory ?? new ProcessAcpTransportFactory();
  private readonly TimeSpan _defaultInactivityTimeout = defaultInactivityTimeout ?? DefaultInactivityTimeout;
  private readonly TimeSpan _cancelAckTimeout = cancelAckTimeout ?? DefaultCancelAckTimeout;
  private readonly IReadOnlyDictionary<string, ProviderDescriptor> _providers = providers ?? ProviderCatalog.BuiltIn;
  private readonly object _gate = new();
  private readonly ConcurrentDictionary<string, TaskCompletionSource<string?>> _permissions = new(StringComparer.Ordinal);

  private IAcpTransport? _transport;
  private AcpTransportClient? _client;
  private ProviderDescriptor? _provider;
  private TimeSpan _inactivityTimeout;
  private CancellationTokenSource? _activeTurnCts;
  private long _lastActivityTicks;
  private volatile bool _stopping;
  private volatile bool _suppressReplay;

  public RuntimeConnectionState State { get; private set; } = RuntimeConnectionState.Offline;
  public string? SessionId { get; private set; }
  public string? ProviderId { get; private set; }
  public string? Cwd { get; private set; }
  public IReadOnlyList<ModelOption> AvailableModels { get; private set; } = [];
  public string? CurrentModelId { get; private set; }
  public bool SupportsImages { get; private set; }
  public bool SessionResumed { get; private set; }

  public event Action<RuntimeConnectionState, string?>? OnStateChanged;
  public event Action<string>? OnTextChunk;
  public event Action<string>? OnThoughtChunk;
  public event Action<string?>? OnPlanUpdated;
  public event Action<ToolUpdate>? OnToolUpdate;
  public event Action<PermissionRequest>? OnPermissionRequested;
  public event Action<TurnResult>? OnTurnCompleted;

  public async Task<string> StartAsync(
    string cwd,
    IReadOnlyList<McpServerConfig>? mcpServers,
    RuntimeStartOptions options,
    CancellationToken ct = default)
  {
    if (string.IsNullOrWhiteSpace(cwd) || !Directory.Exists(cwd))
    {
      throw new ArgumentException("cwd must be an existing local directory.", nameof(cwd));
    }

    await StopAsync(ct).ConfigureAwait(false);

    var provider = ProviderCatalog.GetRequired(options.ProviderId, _providers);
    _provider = provider;
    ProviderId = provider.Id;
    Cwd = Path.GetFullPath(cwd);
    _inactivityTimeout = options.InactivityTimeout ?? _defaultInactivityTimeout;
    _stopping = false;
    _suppressReplay = false;
    SessionResumed = false;
    Transition(RuntimeConnectionState.Starting, $"Starting {provider.DisplayName}...");

    try
    {
      _transport = _transportFactory.Create(provider, Cwd, options);
      _client = new AcpTransportClient(_transport.Reader, _transport.Writer)
      {
        OnActivity = RecordActivity,
        OnTextChunk = text => { if (!_suppressReplay) OnTextChunk?.Invoke(text); },
        OnThoughtChunk = thought => { if (!_suppressReplay) OnThoughtChunk?.Invoke(thought); },
        OnPlanUpdated = plan => { if (!_suppressReplay) OnPlanUpdated?.Invoke(plan); },
        OnToolUpdate = tool => { if (!_suppressReplay) OnToolUpdate?.Invoke(tool); },
        OnPermissionRequested = HandlePermissionAsync,
        OnClosed = HandleClosed
      };
      _client.Start();
      RecordActivity();

      using var startTimeoutCts = _inactivityTimeout > TimeSpan.Zero && _inactivityTimeout != Timeout.InfiniteTimeSpan
        ? CancellationTokenSource.CreateLinkedTokenSource(ct)
        : null;
      startTimeoutCts?.CancelAfter(_inactivityTimeout);
      var startToken = startTimeoutCts?.Token ?? ct;

      var initialized = await _client.InitializeAsync(ct: startToken).ConfigureAwait(false);
      SupportsImages = initialized.ValueKind == System.Text.Json.JsonValueKind.Object &&
        initialized.TryGetProperty("agentCapabilities", out var capabilities) &&
        capabilities.TryGetProperty("promptCapabilities", out var prompts) &&
        prompts.TryGetProperty("image", out var image) &&
        image.ValueKind == System.Text.Json.JsonValueKind.True;
      AcpSessionResult session;
      if (!string.IsNullOrWhiteSpace(options.ResumeSessionId))
      {
        try
        {
          _suppressReplay = true;
          session = await _client.LoadSessionAsync(
            options.ResumeSessionId.Trim(),
            Cwd,
            mcpServers,
            startToken).ConfigureAwait(false);
          SessionResumed = true;
        }
        catch (AcpRpcException error) when (error.Code != AuthRequiredErrorCode)
        {
          _suppressReplay = false;
          session = await _client.NewSessionAsync(Cwd, mcpServers, startToken).ConfigureAwait(false);
        }
        finally
        {
          _suppressReplay = false;
        }
      }
      else
      {
        session = await _client.NewSessionAsync(Cwd, mcpServers, startToken).ConfigureAwait(false);
      }

      SessionId = session.SessionId;
      AvailableModels = session.AvailableModels;
      CurrentModelId = session.CurrentModelId;

      if (provider.SupportsConfigOptions)
      {
        await ApplyBestEffortConfigAsync(options, startToken).ConfigureAwait(false);
      }

      Transition(RuntimeConnectionState.Ready);
      return SessionId;
    }
    catch (AcpRpcException error) when (error.Code == AuthRequiredErrorCode)
    {
      await DisposeTransportAsync().ConfigureAwait(false);
      SessionId = null;
      AvailableModels = [];
      CurrentModelId = null;
      SessionResumed = false;
      Transition(RuntimeConnectionState.AuthRequired, provider.AuthHint);
      throw new InvalidOperationException(provider.AuthHint, error);
    }
    catch (Exception error) when (error is not OutOfMemoryException)
    {
      var message = AppendStderr(error.Message);
      await DisposeTransportAsync().ConfigureAwait(false);
      SessionId = null;
      AvailableModels = [];
      CurrentModelId = null;
      SessionResumed = false;
      Transition(RuntimeConnectionState.Error, message);
      throw new InvalidOperationException(message, error);
    }
  }

  public async Task<TurnResult> SendPromptAsync(
    IReadOnlyList<PromptBlock> blocks,
    CancellationToken ct = default)
  {
    if (blocks.Count == 0)
    {
      throw new ArgumentException("At least one prompt block is required.", nameof(blocks));
    }

    var (client, sessionId) = RequireReadyForPrompt();
    using var turnCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
    lock (_gate)
    {
      if (State != RuntimeConnectionState.Ready || _activeTurnCts is not null)
      {
        throw new InvalidOperationException("A turn is already in progress.");
      }
      _activeTurnCts = turnCts;
    }

    RecordActivity();
    Transition(RuntimeConnectionState.Working);

    using var watchdogCts = CancellationTokenSource.CreateLinkedTokenSource(turnCts.Token);
    var watchdogTask = RunInactivityWatchdogAsync(watchdogCts.Token);

    try
    {
      var stopReason = await client.PromptAsync(sessionId, blocks, turnCts.Token).ConfigureAwait(false);
      await StopWatchdogAsync(watchdogCts, watchdogTask).ConfigureAwait(false);

      var result = new TurnResult(stopReason);
      Transition(RuntimeConnectionState.Ready);
      OnTurnCompleted?.Invoke(result);
      return result;
    }
    catch (AcpRpcException error) when (error.Code == AuthRequiredErrorCode)
    {
      await StopWatchdogAsync(watchdogCts, watchdogTask).ConfigureAwait(false);
      var reason = _provider?.AuthHint ?? error.Message;
      Transition(RuntimeConnectionState.AuthRequired, reason);
      var result = new TurnResult("error", reason, error.Code);
      OnTurnCompleted?.Invoke(result);
      return result;
    }
    catch (AcpRpcException error)
    {
      await StopWatchdogAsync(watchdogCts, watchdogTask).ConfigureAwait(false);
      var reason = AppendStderr(error.Message);
      Transition(RuntimeConnectionState.Error, reason);
      var result = new TurnResult("error", reason, error.Code);
      OnTurnCompleted?.Invoke(result);
      return result;
    }
    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
    {
      await StopWatchdogAsync(watchdogCts, watchdogTask).ConfigureAwait(false);
      var result = new TurnResult("cancelled");
      if (State is RuntimeConnectionState.Working or RuntimeConnectionState.Stalled or RuntimeConnectionState.WaitingPermission)
      {
        Transition(RuntimeConnectionState.Ready);
      }
      OnTurnCompleted?.Invoke(result);
      return result;
    }
    catch (IOException error)
    {
      await StopWatchdogAsync(watchdogCts, watchdogTask).ConfigureAwait(false);
      var reason = AppendStderr(error.Message);
      Transition(RuntimeConnectionState.Error, reason);
      var result = new TurnResult("error", reason);
      OnTurnCompleted?.Invoke(result);
      return result;
    }
    finally
    {
      lock (_gate)
      {
        if (ReferenceEquals(_activeTurnCts, turnCts))
        {
          _activeTurnCts = null;
        }
      }
    }
  }

  public async Task CancelTurnAsync(CancellationToken ct = default)
  {
    AcpTransportClient? client;
    string? sessionId;
    CancellationTokenSource? turnCts;
    lock (_gate)
    {
      client = _client;
      sessionId = SessionId;
      turnCts = _activeTurnCts;
    }

    CancelPendingPermissions();

    if (client is not null && sessionId is not null)
    {
      try
      {
        await client.CancelAsync(sessionId, ct).ConfigureAwait(false);
      }
      catch (Exception error) when (error is IOException or ObjectDisposedException)
      {
      }
    }

    // Keep the in-flight prompt RPC tracked until the provider acknowledges cancellation,
    // falling back to a bounded local cancel timeout if the provider never responds.
    try
    {
      if (turnCts is not null)
      {
        if (_cancelAckTimeout > TimeSpan.Zero && _cancelAckTimeout != Timeout.InfiniteTimeSpan)
        {
          turnCts.CancelAfter(_cancelAckTimeout);
        }
        else
        {
          turnCts.Cancel();
        }
      }
    }
    catch (ObjectDisposedException)
    {
    }
  }

  public Task RespondPermissionAsync(
    string requestId,
    string? optionId,
    CancellationToken ct = default)
  {
    if (!_permissions.TryRemove(requestId, out var completion))
    {
      throw new KeyNotFoundException($"Permission request '{requestId}' was not found.");
    }

    RecordActivity();
    if (_permissions.IsEmpty && State == RuntimeConnectionState.WaitingPermission)
    {
      Transition(RuntimeConnectionState.Working);
    }

    completion.TrySetResult(optionId);
    return Task.CompletedTask;
  }

  public async Task SetConfigOptionAsync(
    string key,
    string value,
    CancellationToken ct = default)
  {
    if (_provider is not null && !_provider.SupportsConfigOptions)
    {
      throw new InvalidOperationException(
        $"{_provider.DisplayName} does not support runtime config option updates.");
    }
    var (client, sessionId) = RequireActiveSession();
    await client.SetConfigOptionAsync(sessionId, key, value, ct).ConfigureAwait(false);
  }

  public async Task SetModelAsync(string modelId, CancellationToken ct = default)
  {
    if (string.IsNullOrWhiteSpace(modelId))
    {
      throw new ArgumentException("modelId is required.", nameof(modelId));
    }

    if (State is RuntimeConnectionState.Working or RuntimeConnectionState.Stalled or RuntimeConnectionState.WaitingPermission)
    {
      throw new InvalidOperationException("Cannot switch models while a turn is in progress.");
    }

    var (client, sessionId) = RequireActiveSession();
    if (State != RuntimeConnectionState.Ready)
    {
      throw new InvalidOperationException("No active session.");
    }

    var trimmed = modelId.Trim();
    try
    {
      await client.SetModelAsync(sessionId, trimmed, ct).ConfigureAwait(false);
    }
    catch (AcpRpcException error) when (error.Code == MethodNotFoundErrorCode)
    {
      if (_provider?.SupportsConfigOptions == true)
      {
        await client.SetConfigOptionAsync(sessionId, _provider.ModelConfigKey, trimmed, ct).ConfigureAwait(false);
      }
      else
      {
        throw new InvalidOperationException(
          $"{_provider?.DisplayName ?? "Provider"} does not support live model switching.",
          error);
      }
    }

    CurrentModelId = trimmed;
  }

  public async Task StopAsync(CancellationToken ct = default)
  {
    _stopping = true;
    CancelPendingPermissions();
    CancellationTokenSource? turnCts;
    lock (_gate)
    {
      turnCts = _activeTurnCts;
    }
    try
    {
      turnCts?.Cancel();
    }
    catch (ObjectDisposedException)
    {
    }

    await DisposeTransportAsync().ConfigureAwait(false);
    SessionId = null;
    AvailableModels = [];
    CurrentModelId = null;
    SessionResumed = false;
    if (State != RuntimeConnectionState.Offline)
    {
      Transition(RuntimeConnectionState.Offline);
    }
  }

  public async ValueTask DisposeAsync()
  {
    await StopAsync().ConfigureAwait(false);
  }

  private async Task RunInactivityWatchdogAsync(CancellationToken ct)
  {
    if (_inactivityTimeout <= TimeSpan.Zero || _inactivityTimeout == Timeout.InfiniteTimeSpan)
    {
      return;
    }

    var pollInterval = TimeSpan.FromMilliseconds(Math.Clamp(_inactivityTimeout.TotalMilliseconds / 4, 25, 1000));
    try
    {
      while (!ct.IsCancellationRequested)
      {
        await Task.Delay(pollInterval, ct).ConfigureAwait(false);
        if (State != RuntimeConnectionState.Working)
        {
          continue;
        }

        var elapsed = TimeSpan.FromTicks(DateTime.UtcNow.Ticks - Volatile.Read(ref _lastActivityTicks));
        if (elapsed >= _inactivityTimeout)
        {
          Transition(
            RuntimeConnectionState.Stalled,
            $"No response from {_provider?.DisplayName ?? "agent"} for {(int)_inactivityTimeout.TotalSeconds}s. Check your connection, cancel, or retry.");
        }
      }
    }
    catch (OperationCanceledException)
    {
    }
  }

  private static async Task StopWatchdogAsync(CancellationTokenSource cts, Task watchdogTask)
  {
    cts.Cancel();
    try
    {
      await watchdogTask.ConfigureAwait(false);
    }
    catch (OperationCanceledException)
    {
    }
  }

  private async Task<string?> HandlePermissionAsync(PermissionRequest request, CancellationToken ct)
  {
    if (autoApprovePermission is not null)
    {
      var autoOption = autoApprovePermission(request);
      if (!string.IsNullOrWhiteSpace(autoOption))
      {
        RecordActivity();
        return autoOption;
      }
    }

    var completion = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
    _permissions[request.RequestId] = completion;
    Transition(RuntimeConnectionState.WaitingPermission, request.Title);
    OnPermissionRequested?.Invoke(request);

    using var reg = ct.Register(() => completion.TrySetResult(null));
    try
    {
      return await completion.Task.ConfigureAwait(false);
    }
    finally
    {
      _permissions.TryRemove(request.RequestId, out _);
    }
  }

  private void HandleClosed(Exception? error)
  {
    CancelPendingPermissions();
    if (_stopping || State is RuntimeConnectionState.Offline or RuntimeConnectionState.AuthRequired or RuntimeConnectionState.Error)
    {
      return;
    }

    var reason = AppendStderr(error?.Message ?? $"{_provider?.DisplayName ?? "ACP"} process exited unexpectedly.");
    Transition(RuntimeConnectionState.Error, reason);
  }

  private void RecordActivity()
  {
    Volatile.Write(ref _lastActivityTicks, DateTime.UtcNow.Ticks);
    if (State == RuntimeConnectionState.Stalled)
    {
      Transition(RuntimeConnectionState.Working);
    }
  }

  private async Task ApplyBestEffortConfigAsync(RuntimeStartOptions options, CancellationToken ct)
  {
    if (_client is null || SessionId is null)
    {
      return;
    }

    if (!string.IsNullOrWhiteSpace(options.Model) && _provider is not null)
    {
      try
      {
        await _client.SetConfigOptionAsync(SessionId, _provider.ModelConfigKey, options.Model, ct).ConfigureAwait(false);
        CurrentModelId = options.Model.Trim();
      }
      catch (AcpRpcException)
      {
      }
    }

    if (!string.IsNullOrWhiteSpace(options.ReasoningEffort) && _provider is not null)
    {
      try
      {
        await _client.SetConfigOptionAsync(SessionId, _provider.ReasoningConfigKey, options.ReasoningEffort, ct).ConfigureAwait(false);
      }
      catch (AcpRpcException)
      {
      }
    }
  }

  private (AcpTransportClient Client, string SessionId) RequireReadyForPrompt()
  {
    var (client, sessionId) = RequireActiveSession();
    if (State != RuntimeConnectionState.Ready)
    {
      throw new InvalidOperationException($"Provider runtime is not ready (current state: {State}).");
    }
    return (client, sessionId);
  }

  private (AcpTransportClient Client, string SessionId) RequireActiveSession()
  {
    if (_client is null || SessionId is null || State is RuntimeConnectionState.Offline or RuntimeConnectionState.Error or RuntimeConnectionState.AuthRequired)
    {
      throw new InvalidOperationException("Provider runtime is not started.");
    }
    return (_client, SessionId);
  }

  private void CancelPendingPermissions()
  {
    foreach (var (_, completion) in _permissions)
    {
      completion.TrySetResult(null);
    }
    _permissions.Clear();
  }

  private string AppendStderr(string message)
  {
    var stderr = _transport?.GetTrailingStderr();
    return string.IsNullOrWhiteSpace(stderr) ? message : $"{message} ({stderr})";
  }

  private void Transition(RuntimeConnectionState next, string? reason = null)
  {
    lock (_gate)
    {
      if (State == next && reason is null)
      {
        return;
      }
      State = next;
    }
    OnStateChanged?.Invoke(next, reason);
  }

  private async Task DisposeTransportAsync()
  {
    var client = _client;
    _client = null;
    if (client is not null)
    {
      await client.DisposeAsync().ConfigureAwait(false);
    }

    var transport = _transport;
    _transport = null;
    if (transport is not null)
    {
      await transport.DisposeAsync().ConfigureAwait(false);
    }
  }
}
