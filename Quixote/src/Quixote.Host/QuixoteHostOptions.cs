using GroupChAIt.Core.Acp;
using GroupChAIt.Core.Transport;

namespace Quixote.Host;

public enum QuixoteHostStartupStage
{
  BeforeAgentEngineStart,
  AfterAgentEngineStart,
  BeforeLocalHostStart,
  AfterLocalHostStart,
  BeforeReadinessCheck,
}

public sealed record QuixoteHostOptions
{
  public static string McpBridgeFileName =>
    OperatingSystem.IsWindows() ? "GroupChAIt.McpBridge.exe" : "GroupChAIt.McpBridge";

  public required string QuixoteDataDirectory { get; init; }
  public required string AgentEngineDataDirectory { get; init; }
  public required string PipeName { get; init; }
  public string? WwwRootPath { get; init; }
  public string AgentEngineWwwRootPath { get; init; } =
    Path.Combine(AppContext.BaseDirectory, "agent-engine-wwwroot");
  public string McpBridgePath { get; init; } =
    Path.Combine(AppContext.BaseDirectory, "mcp-bridge", McpBridgeFileName);
  public bool RequireWebUi { get; init; } = true;
  public bool InstallExternalIntegrations { get; init; } = true;
  public string? DoorbellExtensionPath { get; init; }
  public IAcpSessionRunnerFactory? AcpSessionRunnerFactory { get; init; }
  public TimeSpan StartupTimeout { get; init; } = TimeSpan.FromSeconds(30);
  public TimeSpan ShutdownTimeout { get; init; } = TimeSpan.FromSeconds(10);
  public string? OwnedTempRoot { get; init; }
  public bool DeleteOwnedTempRootOnDispose { get; init; } = true;
  public Func<QuixoteHostStartupStage, CancellationToken, Task>? FaultInjector { get; init; }

  public static QuixoteHostOptions CreateDefault(string? baseDirectory = null)
  {
    var appBase = baseDirectory ?? AppContext.BaseDirectory;
    var stateBase = GetDefaultStateBaseDirectory();
    var quixoteDataDir =
      NonEmptyEnv("QUIXOTE_DATA_DIR")
      ?? Path.Combine(stateBase, "Quixote");
    var agentEngineDataDir =
      NonEmptyEnv("QUIXOTE_AGENTENGINE_DATA_DIR")
      ?? Path.Combine(stateBase, "GroupChAIt");
    var pipeName =
      NonEmptyEnv("QUIXOTE_AGENTENGINE_PIPE_NAME")
      ?? PipeNameProvider.GetCurrentUserName();
    var wwwRootPath =
      NonEmptyEnv("QUIXOTE_WWWROOT_PATH")
      ?? Path.Combine(appBase, "wwwroot");
    var mcpBridgePath =
      NonEmptyEnv("QUIXOTE_MCP_BRIDGE_PATH")
      ?? Path.Combine(appBase, "mcp-bridge", McpBridgeFileName);

    return new QuixoteHostOptions
    {
      QuixoteDataDirectory = quixoteDataDir,
      AgentEngineDataDirectory = agentEngineDataDir,
      PipeName = pipeName,
      WwwRootPath = wwwRootPath,
      AgentEngineWwwRootPath = Path.Combine(appBase, "agent-engine-wwwroot"),
      McpBridgePath = mcpBridgePath,
      RequireWebUi = true,
      InstallExternalIntegrations = true,
      OwnedTempRoot = null,
      DeleteOwnedTempRootOnDispose = false,
    };
  }

  public static QuixoteHostOptions CreateIsolated(
    string? wwwRootPath = null,
    bool requireWebUi = false,
    string? tempBaseDirectory = null,
    TimeSpan? startupTimeout = null,
    TimeSpan? shutdownTimeout = null,
    string? pipeName = null,
    Func<QuixoteHostStartupStage, CancellationToken, Task>? faultInjector = null)
  {
    var runId = Guid.NewGuid().ToString("N");
    var tempBase = string.IsNullOrWhiteSpace(tempBaseDirectory)
      ? Path.GetTempPath()
      : Path.GetFullPath(tempBaseDirectory);
    var tempRoot = Path.Combine(tempBase, $"quixote-host-{runId}");
    Directory.CreateDirectory(tempRoot);

    return new QuixoteHostOptions
    {
      QuixoteDataDirectory = Path.Combine(tempRoot, "quixote-data"),
      AgentEngineDataDirectory = Path.Combine(tempRoot, "agent-engine-data"),
      PipeName = string.IsNullOrWhiteSpace(pipeName) ? $"qx-test-{runId[..12]}" : pipeName,
      WwwRootPath = wwwRootPath,
      AgentEngineWwwRootPath = Path.Combine(tempRoot, "agent-engine-wwwroot"),
      McpBridgePath = Path.Combine(AppContext.BaseDirectory, "mcp-bridge", McpBridgeFileName),
      RequireWebUi = requireWebUi,
      InstallExternalIntegrations = false,
      DoorbellExtensionPath = Path.Combine(tempRoot, "extensions", "groupchait-doorbell"),
      StartupTimeout = startupTimeout ?? TimeSpan.FromSeconds(30),
      ShutdownTimeout = shutdownTimeout ?? TimeSpan.FromSeconds(10),
      OwnedTempRoot = tempRoot,
      DeleteOwnedTempRootOnDispose = true,
      FaultInjector = faultInjector,
    };
  }

  private static string GetDefaultStateBaseDirectory()
  {
    if (OperatingSystem.IsMacOS())
    {
      return Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        "Library",
        "Application Support");
    }

    return Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
  }

  private static string? NonEmptyEnv(string name)
  {
    var value = Environment.GetEnvironmentVariable(name);
    return string.IsNullOrWhiteSpace(value) ? null : value;
  }
}
