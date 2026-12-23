using System.Collections.Concurrent;
using System.Diagnostics;

namespace Quixote.Host;

public sealed record QuixoteHostTeardownReport(
  bool Succeeded,
  bool LocalHostStopped,
  bool AgentEngineStopped,
  bool LockFileReleased,
  bool TempDirectoryRemoved,
  bool TempDirectoryPreserved,
  int TerminatedChildProcessCount,
  IReadOnlyList<string> LeakedResources,
  IReadOnlyList<string> Errors);

public sealed class QuixoteHostStartupException : Exception
{
  public QuixoteHostStartupException(
    string message,
    bool timedOut,
    QuixoteHostTeardownReport teardownReport,
    Exception? innerException = null)
    : base(message, innerException)
  {
    TimedOut = timedOut;
    TeardownReport = teardownReport;
  }

  public bool TimedOut { get; }
  public QuixoteHostTeardownReport TeardownReport { get; }
}

public sealed class QuixoteHostSession : IAsyncDisposable
{
  private readonly QuixoteHostOptions _options;
  private readonly EmbeddedAgentEngineHost _agentEngine;
  private readonly ConcurrentBag<Process> _ownedProcesses = new();
  private readonly ConcurrentQueue<Exception> _lifecycleErrors;
  private readonly object _teardownGate = new();
  private LocalAppHost? _localHost;
  private Task<QuixoteHostTeardownReport>? _teardownTask;
  private volatile bool _preserveEvidence;

  private QuixoteHostSession(
    QuixoteHostOptions options,
    EmbeddedAgentEngineHost agentEngine,
    ConcurrentQueue<Exception> lifecycleErrors)
  {
    _options = options;
    _agentEngine = agentEngine;
    _lifecycleErrors = lifecycleErrors;
  }

  public string WebUiUrl => _localHost?.WebUiUrl
    ?? throw new InvalidOperationException("The Quixote host has not started or has already stopped.");
  public string AgentEngineBaseUrl => _agentEngine.BaseUrl
    ?? throw new InvalidOperationException("The embedded AgentEngine host has not started or has already stopped.");
  public string PipeName => _agentEngine.PipeName;
  public string QuixoteDataDirectory => _options.QuixoteDataDirectory;
  public string AgentEngineDataDirectory => _options.AgentEngineDataDirectory;
  public string? OwnedTempRoot => _options.OwnedTempRoot;
  public QuixoteHostTeardownReport? LastTeardownReport { get; private set; }
  public IReadOnlyList<Exception> LifecycleErrors => _lifecycleErrors.ToArray();

  public static async Task<QuixoteHostSession> StartAsync(
    QuixoteHostOptions options,
    CancellationToken cancellationToken = default)
  {
    ArgumentNullException.ThrowIfNull(options);
    if (options.StartupTimeout <= TimeSpan.Zero)
    {
      throw new ArgumentOutOfRangeException(nameof(options), "StartupTimeout must be positive.");
    }
    if (options.ShutdownTimeout <= TimeSpan.Zero)
    {
      throw new ArgumentOutOfRangeException(nameof(options), "ShutdownTimeout must be positive.");
    }

    var lifecycleErrors = new ConcurrentQueue<Exception>();
    var agentEngine = new EmbeddedAgentEngineHost(new EmbeddedAgentEngineOptions(
      options.AgentEngineDataDirectory,
      options.PipeName,
      options.AgentEngineWwwRootPath,
      options.McpBridgePath,
      options.InstallExternalIntegrations,
      options.DoorbellExtensionPath,
      error => lifecycleErrors.Enqueue(error),
      options.AcpSessionRunnerFactory));

    var session = new QuixoteHostSession(options, agentEngine, lifecycleErrors);

    using var timeoutCts = new CancellationTokenSource(options.StartupTimeout);
    using var startupCts = CancellationTokenSource.CreateLinkedTokenSource(
      cancellationToken,
      timeoutCts.Token);
    var startupToken = startupCts.Token;

    try
    {
      Directory.CreateDirectory(options.QuixoteDataDirectory);
      await InvokeFaultInjectorAsync(
        options,
        QuixoteHostStartupStage.BeforeAgentEngineStart,
        startupToken).ConfigureAwait(false);

      await agentEngine.StartAsync(startupToken).ConfigureAwait(false);

      await InvokeFaultInjectorAsync(
        options,
        QuixoteHostStartupStage.AfterAgentEngineStart,
        startupToken).ConfigureAwait(false);

      var engineBaseUrl = agentEngine.BaseUrl
        ?? throw new InvalidOperationException("Embedded AgentEngine did not report a base URL.");

      var localHost = new LocalAppHost(new LocalAppHostOptions(
        engineBaseUrl,
        agentEngine.AssistantId,
        options.QuixoteDataDirectory,
        options.WwwRootPath,
        options.RequireWebUi,
        error => session._lifecycleErrors.Enqueue(error)));
      session._localHost = localHost;

      await InvokeFaultInjectorAsync(
        options,
        QuixoteHostStartupStage.BeforeLocalHostStart,
        startupToken).ConfigureAwait(false);

      await localHost.StartAsync(startupToken).ConfigureAwait(false);

      await InvokeFaultInjectorAsync(
        options,
        QuixoteHostStartupStage.AfterLocalHostStart,
        startupToken).ConfigureAwait(false);

      await InvokeFaultInjectorAsync(
        options,
        QuixoteHostStartupStage.BeforeReadinessCheck,
        startupToken).ConfigureAwait(false);

      await VerifyReadinessAsync(localHost.WebUiUrl!, startupToken).ConfigureAwait(false);
      return session;
    }
    catch (Exception error)
    {
      var timedOut = timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested;
      var teardownReport = await session.StopAsync().ConfigureAwait(false);
      var message = timedOut
        ? $"Quixote host startup timed out after {options.StartupTimeout.TotalSeconds:0.##}s."
        : $"Quixote host failed to start: {error.Message}";
      throw new QuixoteHostStartupException(message, timedOut, teardownReport, error);
    }
  }

  public void RegisterOwnedProcess(Process process)
  {
    ArgumentNullException.ThrowIfNull(process);
    _ownedProcesses.Add(process);
  }

  public void PreserveEvidence()
  {
    _preserveEvidence = true;
  }

  public Task<QuixoteHostTeardownReport> StopAsync()
  {
    lock (_teardownGate)
    {
      _teardownTask ??= StopCoreAsync();
      return _teardownTask;
    }
  }

  public async ValueTask DisposeAsync()
  {
    await StopAsync().ConfigureAwait(false);
  }

  private async Task<QuixoteHostTeardownReport> StopCoreAsync()
  {
    var errors = new List<string>();
    var leakedResources = new List<string>();
    var localHostStopped = true;
    var agentEngineStopped = true;
    var terminatedChildProcessCount = 0;

    foreach (var process in _ownedProcesses)
    {
      try
      {
        if (!process.HasExited)
        {
          process.Kill(entireProcessTree: true);
          var exited = process.WaitForExit((int)Math.Min(int.MaxValue, _options.ShutdownTimeout.TotalMilliseconds));
          if (exited)
          {
            terminatedChildProcessCount++;
          }
          else
          {
            leakedResources.Add($"process:{process.Id}");
            errors.Add($"Owned child process {process.Id} did not exit within shutdown timeout.");
          }
        }
      }
      catch (InvalidOperationException)
      {
      }
      catch (Exception error)
      {
        errors.Add($"Failed to terminate owned process: {error.Message}");
      }
      finally
      {
        process.Dispose();
      }
    }

    if (_localHost is not null)
    {
      var hostErrors = await _localHost.DisposeAsync(_options.ShutdownTimeout).ConfigureAwait(false);
      if (_localHost.LastError is not null)
      {
        errors.Add($"LocalAppHost error: {_localHost.LastError.Message}");
      }
      foreach (var error in hostErrors)
      {
        localHostStopped = false;
        errors.Add($"LocalAppHost teardown error: {error.Message}");
      }
    }

    var engineErrors = await _agentEngine.DisposeAsync(_options.ShutdownTimeout).ConfigureAwait(false);
    if (_agentEngine.LastError is not null)
    {
      errors.Add($"EmbeddedAgentEngineHost error: {_agentEngine.LastError.Message}");
    }
    foreach (var error in engineErrors)
    {
      agentEngineStopped = false;
      errors.Add($"EmbeddedAgentEngineHost teardown error: {error.Message}");
    }

    while (_lifecycleErrors.TryDequeue(out var lifecycleError))
    {
      errors.Add($"Lifecycle error: {lifecycleError.Message}");
    }

    var lockFileReleased = IsLockFileReleased(_agentEngine.LockFilePath);
    if (!lockFileReleased)
    {
      leakedResources.Add($"lock:{_agentEngine.LockFilePath}");
      errors.Add($"Host lock file is still held: {_agentEngine.LockFilePath}");
    }

    var tempDirectoryRemoved = false;
    var tempDirectoryPreserved = false;
    if (!string.IsNullOrWhiteSpace(_options.OwnedTempRoot))
    {
      if (_preserveEvidence || !_options.DeleteOwnedTempRootOnDispose)
      {
        tempDirectoryPreserved = Directory.Exists(_options.OwnedTempRoot);
      }
      else
      {
        tempDirectoryRemoved = await TryDeleteDirectoryWithRetryAsync(
          _options.OwnedTempRoot,
          errors).ConfigureAwait(false);
        if (!tempDirectoryRemoved && Directory.Exists(_options.OwnedTempRoot))
        {
          leakedResources.Add($"temp-dir:{_options.OwnedTempRoot}");
        }
      }
    }

    var report = new QuixoteHostTeardownReport(
      Succeeded: localHostStopped && agentEngineStopped && lockFileReleased && leakedResources.Count == 0 && errors.Count == 0,
      LocalHostStopped: localHostStopped,
      AgentEngineStopped: agentEngineStopped,
      LockFileReleased: lockFileReleased,
      TempDirectoryRemoved: tempDirectoryRemoved,
      TempDirectoryPreserved: tempDirectoryPreserved,
      TerminatedChildProcessCount: terminatedChildProcessCount,
      LeakedResources: leakedResources,
      Errors: errors);

    LastTeardownReport = report;
    return report;
  }

  private static async Task InvokeFaultInjectorAsync(
    QuixoteHostOptions options,
    QuixoteHostStartupStage stage,
    CancellationToken cancellationToken)
  {
    if (options.FaultInjector is not null)
    {
      await options.FaultInjector(stage, cancellationToken).ConfigureAwait(false);
    }
  }

  private static async Task VerifyReadinessAsync(string webUiUrl, CancellationToken cancellationToken)
  {
    using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
    using var response = await client.GetAsync(
      new Uri(new Uri(webUiUrl), "/api/state"),
      cancellationToken).ConfigureAwait(false);
    if (!response.IsSuccessStatusCode)
    {
      throw new InvalidOperationException(
        $"Quixote host readiness probe failed with HTTP {(int)response.StatusCode}.");
    }
  }

  private static bool IsLockFileReleased(string lockFilePath)
  {
    if (!File.Exists(lockFilePath))
    {
      return true;
    }

    try
    {
      using var stream = new FileStream(
        lockFilePath,
        FileMode.Open,
        FileAccess.ReadWrite,
        FileShare.None);
      return true;
    }
    catch (IOException)
    {
      return false;
    }
  }

  private static async Task<bool> TryDeleteDirectoryWithRetryAsync(
    string directoryPath,
    List<string> errors)
  {
    if (!Directory.Exists(directoryPath))
    {
      return true;
    }

    Exception? lastError = null;
    for (var attempt = 0; attempt < 10; attempt++)
    {
      try
      {
        Directory.Delete(directoryPath, recursive: true);
        return true;
      }
      catch (DirectoryNotFoundException)
      {
        return true;
      }
      catch (Exception error) when (error is IOException or UnauthorizedAccessException)
      {
        lastError = error;
        await Task.Delay(50).ConfigureAwait(false);
      }
    }

    if (lastError is not null)
    {
      errors.Add($"Failed to delete temp directory '{directoryPath}': {lastError.Message}");
    }
    return false;
  }
}
