using GroupChAIt.Core.Acp;
using GroupChAIt.Core.Connections;
using GroupChAIt.Core.Media;
using GroupChAIt.Core.Profiles;
using GroupChAIt.Core.Rooms;
using GroupChAIt.Core.Transport;
using GroupChAIt.Core.Web;
using Microsoft.Data.Sqlite;

namespace Quixote.Host;

internal sealed record EmbeddedAgentEngineOptions(
  string DataDirectory,
  string PipeName,
  string AgentEngineWwwRootPath,
  string McpBridgePath,
  bool InstallExternalIntegrations,
  string? DoorbellExtensionPath = null,
  Action<Exception>? OnPipeError = null,
  IAcpSessionRunnerFactory? AcpSessionRunnerFactory = null)
{
  public string DatabasePath => Path.Combine(DataDirectory, "room.db");
  public string ConfigDirectory => Path.Combine(DataDirectory, "configs");
  public string SignalDirectory => Path.Combine(DataDirectory, "signals");
  public string LockFilePath => Path.Combine(DataDirectory, "host.lock");
}

internal sealed class EmbeddedAgentEngineHost : IAsyncDisposable
{
  private readonly EmbeddedAgentEngineOptions _options;
  private readonly SqliteProfileRepository _profiles;
  private readonly SqliteRoomRepository _rooms;
  private readonly RoomSignalWriter _signals;
  private readonly CancellationTokenSource _stop = new();
  private int _disposed;
  private FileStream? _singleHostLock;
  private GroupChAItPipeHost? _pipeHost;
  private Task? _runTask;
  private LocalWebApiServer? _webServer;
  private AcpSessionManager? _acp;
  private RoomWakeCoordinator? _wake;
  private McpServerManager? _mcpServers;
  private readonly ExternalIntegrationBootstrapper _externalBootstrapper;

  public EmbeddedAgentEngineHost(EmbeddedAgentEngineOptions options)
  {
    ArgumentNullException.ThrowIfNull(options);
    ArgumentException.ThrowIfNullOrWhiteSpace(options.DataDirectory);
    ArgumentException.ThrowIfNullOrWhiteSpace(options.PipeName);

    _options = options;
    _externalBootstrapper =
      new ExternalIntegrationBootstrapper(options.InstallExternalIntegrations);
    _profiles = new SqliteProfileRepository(options.DatabasePath);
    _rooms = new SqliteRoomRepository(options.DatabasePath);
    _signals = new RoomSignalWriter(options.SignalDirectory);
  }

  public ProfileConnectionRegistry Connections { get; } = new();
  public RoomEventNotifier RoomChanged { get; } = new();
  public string AssistantId { get; private set; } = "";
  public string? BaseUrl { get; private set; }
  public string PipeName => _options.PipeName;
  public string DataDirectory => _options.DataDirectory;
  public string DatabasePath => _options.DatabasePath;
  public string LockFilePath => _options.LockFilePath;
  public Exception? LastError { get; private set; }

  public async Task StartAsync(CancellationToken cancellationToken = default)
  {
    Directory.CreateDirectory(_options.DataDirectory);
    try
    {
      _singleHostLock = new FileStream(
        _options.LockFilePath,
        FileMode.OpenOrCreate,
        FileAccess.ReadWrite,
        FileShare.None);
    }
    catch (IOException error)
    {
      throw new InvalidOperationException(
        "Another process already owns the embedded AgentEngine host.",
        error);
    }

    try
    {
      await StartCoreAsync(cancellationToken).ConfigureAwait(false);
    }
    catch
    {
      await DisposeAsync().ConfigureAwait(false);
      throw;
    }
  }

  private async Task StartCoreAsync(CancellationToken cancellationToken)
  {
    await _profiles.InitializeAsync(cancellationToken).ConfigureAwait(false);
    var seededLead =
      await _profiles.EnsureLeadProfileAsync(cancellationToken).ConfigureAwait(false);
    // The host lead cannot start an ACP session. Give Chat a separate, persistent identity.
    var workspace = Path.Combine(_options.DataDirectory, "workspace");
    Directory.CreateDirectory(workspace);
    var assistant = await _profiles.EnsureAssistantAsync(workspace, cancellationToken);
    AssistantId = assistant?.Profile.Id ?? (await _profiles.ListAsync(cancellationToken))
      .Single(profile => profile.Role == ProfileRoles.Assistant).Id;
    await _rooms.InitializeAsync(cancellationToken).ConfigureAwait(false);
    _signals.ReconcileWithHead(
      await _rooms.GetHeadCursorAsync(cancellationToken).ConfigureAwait(false));

    string doorbellPath;
    try
    {
      _externalBootstrapper.Install();
    }
    catch (Exception error) when (
      error is IOException or UnauthorizedAccessException)
    {
      Console.Error.WriteLine(error);
    }
    if (_options.InstallExternalIntegrations)
    {
      doorbellPath = _options.DoorbellExtensionPath
        ?? CopilotDoorbellExtensionInstaller.GetExtensionPath();
    }
    else
    {
      doorbellPath = _options.DoorbellExtensionPath
        ?? Path.Combine(_options.DataDirectory, "extensions", "groupchait-doorbell");
    }

    var mediaSearch = MediaSearchRegistry.CreateDefault();
    _pipeHost = new GroupChAItPipeHost(
      _options.PipeName,
      new ProfileBridgeHandshakeValidator(_profiles, Connections),
      new ProfilePipeCommandHandler(
        Connections,
        _rooms,
        RoomChanged,
        _signals,
        mediaSearch,
        _profiles),
      error =>
      {
        LastError ??= error;
        _options.OnPipeError?.Invoke(error);
      },
      Connections);
    _signals.UpdatePauseState(false);
    _runTask = Task.Run(
      () => _pipeHost.RunAsync(_stop.Token),
      CancellationToken.None);

    var configWriter =
      new CopilotConnectionConfigWriter(_options.ConfigDirectory);
    _mcpServers = new McpServerManager(
      Path.Combine(_options.DataDirectory, "mcp-servers.json"),
      configWriter);
    foreach (var seeded in new[] { seededLead, assistant })
    {
      if (seeded is null) continue;
      await configWriter.WriteAsync(
        seeded.Profile.Id,
        _options.McpBridgePath,
        seeded.RawToken,
        cancellationToken,
        _options.PipeName,
        _signals.SignalPath).ConfigureAwait(false);
    }
    foreach (var profile in
      await _profiles.ListAsync(cancellationToken).ConfigureAwait(false))
    {
      await configWriter.RefreshBridgeConfigAsync(
        profile.Id,
        _options.McpBridgePath,
        _options.PipeName,
        _signals.SignalPath,
        cancellationToken).ConfigureAwait(false);
      await _mcpServers.SyncProfileAsync(
        profile.Id,
        cancellationToken).ConfigureAwait(false);
    }

    _acp = new AcpSessionManager(
      _profiles,
      configWriter,
      runnerFactory: _options.AcpSessionRunnerFactory,
      pipeName: _options.PipeName,
      signalPath: _signals.SignalPath);
    _wake = new RoomWakeCoordinator(_signals, Connections, _acp);
    _webServer = new LocalWebApiServer(new LocalWebApiOptions(
      _options.AgentEngineWwwRootPath,
      _profiles,
      _rooms,
      Connections,
      RoomChanged,
      _signals,
      configWriter,
      _options.McpBridgePath,
      _options.PipeName,
      _options.DatabasePath,
      doorbellPath,
      Acp: _acp,
      MediaSearch: mediaSearch,
      McpServers: _mcpServers));
    _webServer.Start();
    BaseUrl = _webServer.BaseUrl
      ?? throw new InvalidOperationException(
        "The embedded AgentEngine did not expose a loopback URL.");
  }

  public async ValueTask DisposeAsync()
  {
    await DisposeAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
  }

  public async Task<IReadOnlyList<Exception>> DisposeAsync(TimeSpan shutdownTimeout)
  {
    if (Interlocked.Exchange(ref _disposed, 1) != 0)
    {
      return [];
    }

    var errors = new List<Exception>();
    BaseUrl = null;

    try
    {
      _stop.Cancel();
    }
    catch (Exception error)
    {
      errors.Add(error);
    }

    try
    {
      _wake?.Dispose();
    }
    catch (Exception error)
    {
      errors.Add(error);
    }

    if (_acp is not null)
    {
      try
      {
        await _acp.DisposeAsync().ConfigureAwait(false);
      }
      catch (Exception error)
      {
        errors.Add(error);
      }
    }

    if (_webServer is not null)
    {
      try
      {
        await _webServer.DisposeAsync().ConfigureAwait(false);
      }
      catch (Exception error)
      {
        errors.Add(error);
      }
    }

    try
    {
      _mcpServers?.Dispose();
    }
    catch (Exception error)
    {
      errors.Add(error);
    }

    if (_pipeHost is not null)
    {
      try
      {
        using var stopCts = new CancellationTokenSource(shutdownTimeout);
        await _pipeHost.StopAsync(stopCts.Token).ConfigureAwait(false);
      }
      catch (OperationCanceledException)
      {
      }
      catch (Exception error)
      {
        errors.Add(error);
      }
    }

    if (_runTask is not null)
    {
      try
      {
        await _runTask.WaitAsync(shutdownTimeout).ConfigureAwait(false);
      }
      catch (OperationCanceledException)
      {
      }
      catch (Exception error)
      {
        errors.Add(error);
      }
    }

    try
    {
      ClearSqlitePool(_options.DatabasePath);
    }
    catch (Exception error)
    {
      errors.Add(error);
    }

    try
    {
      _stop.Dispose();
    }
    catch (Exception error)
    {
      errors.Add(error);
    }

    try
    {
      _singleHostLock?.Dispose();
      _singleHostLock = null;
    }
    catch (Exception error)
    {
      errors.Add(error);
    }

    return errors;
  }

  private static void ClearSqlitePool(string databasePath)
  {
    string[] connectionStrings =
    [
      new SqliteConnectionStringBuilder
      {
        DataSource = databasePath,
        Mode = SqliteOpenMode.ReadWriteCreate,
        DefaultTimeout = 5,
        ForeignKeys = true
      }.ToString(),
      new SqliteConnectionStringBuilder
      {
        DataSource = databasePath,
        Mode = SqliteOpenMode.ReadWriteCreate,
        DefaultTimeout = 5
      }.ToString(),
      new SqliteConnectionStringBuilder
      {
        DataSource = databasePath
      }.ToString()
    ];

    foreach (var connectionString in connectionStrings)
    {
      using var connection = new SqliteConnection(connectionString);
      SqliteConnection.ClearPool(connection);
    }
  }
}
