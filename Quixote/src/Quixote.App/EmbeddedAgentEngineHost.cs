using GroupChAIt.Core.Acp;
using GroupChAIt.Core.Connections;
using GroupChAIt.Core.Media;
using GroupChAIt.Core.Profiles;
using GroupChAIt.Core.Rooms;
using GroupChAIt.Core.Transport;
using GroupChAIt.Core.Web;

namespace Quixote.App;

internal sealed class EmbeddedAgentEngineHost : IAsyncDisposable
{
  private readonly SqliteProfileRepository _profiles =
    new(AgentEnginePaths.DatabasePath);
  private readonly SqliteRoomRepository _rooms =
    new(AgentEnginePaths.DatabasePath);
  private readonly RoomSignalWriter _signals =
    new(AgentEnginePaths.SignalDirectory);
  private readonly CancellationTokenSource _stop = new();
  private FileStream? _singleHostLock;
  private Task? _runTask;
  private LocalWebApiServer? _webServer;
  private AcpSessionManager? _acp;
  private RoomWakeCoordinator? _wake;

  public ProfileConnectionRegistry Connections { get; } = new();
  public RoomEventNotifier RoomChanged { get; } = new();
  public string? BaseUrl { get; private set; }

  public async Task StartAsync(CancellationToken cancellationToken = default)
  {
    if (!OperatingSystem.IsWindows())
    {
      throw new PlatformNotSupportedException(
        "The embedded AgentEngine named-pipe host requires Windows.");
    }

    Directory.CreateDirectory(AgentEnginePaths.DataDirectory);
    var lockPath = Path.Combine(AgentEnginePaths.DataDirectory, "host.lock");
    try
    {
      _singleHostLock = new FileStream(
        lockPath,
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
      _singleHostLock.Dispose();
      _singleHostLock = null;
      throw;
    }
  }

  private async Task StartCoreAsync(CancellationToken cancellationToken)
  {
    await _profiles.InitializeAsync(cancellationToken).ConfigureAwait(false);
    var seededLead =
      await _profiles.EnsureLeadProfileAsync(cancellationToken).ConfigureAwait(false);
    await _rooms.InitializeAsync(cancellationToken).ConfigureAwait(false);
    _signals.ReconcileWithHead(
      await _rooms.GetHeadCursorAsync(cancellationToken).ConfigureAwait(false));

    try
    {
      CopilotDoorbellExtensionInstaller.Install();
    }
    catch (Exception error) when (
      error is IOException or UnauthorizedAccessException)
    {
      Console.Error.WriteLine(error);
    }

    var mediaSearch = MediaSearchRegistry.CreateDefault();
    var pipeName =
      Environment.GetEnvironmentVariable("QUIXOTE_AGENTENGINE_PIPE_NAME")
      ?? PipeNameProvider.GetCurrentUserName();
    var pipeHost = new GroupChAItPipeHost(
      pipeName,
      new ProfileBridgeHandshakeValidator(_profiles, Connections),
      new ProfilePipeCommandHandler(
        Connections,
        _rooms,
        RoomChanged,
        _signals,
        mediaSearch,
        _profiles),
      error => Console.Error.WriteLine(error),
      Connections);
    _signals.UpdatePauseState(false);
    _runTask = Task.Run(
      () => pipeHost.RunAsync(_stop.Token),
      CancellationToken.None);

    var configWriter =
      new CopilotConnectionConfigWriter(AgentEnginePaths.ConfigDirectory);
    var mcpServers = new McpServerManager(
      Path.Combine(AgentEnginePaths.DataDirectory, "mcp-servers.json"),
      configWriter);
    if (seededLead is not null)
    {
      await configWriter.WriteAsync(
        seededLead.Profile.Id,
        AgentEnginePaths.McpBridgePath,
        seededLead.RawToken,
        cancellationToken).ConfigureAwait(false);
    }
    foreach (var profile in
      await _profiles.ListAsync(cancellationToken).ConfigureAwait(false))
    {
      await mcpServers.SyncProfileAsync(
        profile.Id,
        cancellationToken).ConfigureAwait(false);
    }

    _acp = new AcpSessionManager(_profiles, configWriter);
    _wake = new RoomWakeCoordinator(_signals, Connections, _acp);
    _webServer = new LocalWebApiServer(new LocalWebApiOptions(
      Path.Combine(AppContext.BaseDirectory, "agent-engine-wwwroot"),
      _profiles,
      _rooms,
      Connections,
      RoomChanged,
      _signals,
      configWriter,
      AgentEnginePaths.McpBridgePath,
      pipeName,
      AgentEnginePaths.DatabasePath,
      CopilotDoorbellExtensionInstaller.GetExtensionPath(),
      Acp: _acp,
      MediaSearch: mediaSearch,
      McpServers: mcpServers));
    _webServer.Start();
    BaseUrl = _webServer.BaseUrl
      ?? throw new InvalidOperationException(
        "The embedded AgentEngine did not expose a loopback URL.");
  }

  public async ValueTask DisposeAsync()
  {
    _stop.Cancel();
    BaseUrl = null;
    _wake?.Dispose();
    if (_acp is not null)
    {
      await _acp.DisposeAsync();
    }
    if (_webServer is not null)
    {
      await _webServer.DisposeAsync();
    }
    if (_runTask is not null)
    {
      try
      {
        await _runTask;
      }
      catch (OperationCanceledException)
      {
      }
    }
    _stop.Dispose();
    _singleHostLock?.Dispose();
  }
}

internal static class AgentEnginePaths
{
  public static string DataDirectory { get; } =
    Environment.GetEnvironmentVariable("QUIXOTE_AGENTENGINE_DATA_DIR")
    ?? Path.Combine(
      Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
      "GroupChAIt");

  public static string DatabasePath { get; } =
    Path.Combine(DataDirectory, "room.db");

  public static string ConfigDirectory { get; } =
    Path.Combine(DataDirectory, "configs");

  public static string SignalDirectory { get; } =
    Path.Combine(DataDirectory, "signals");

  public static string McpBridgePath { get; } =
    Path.Combine(AppContext.BaseDirectory, "GroupChAIt.McpBridge.exe");
}
