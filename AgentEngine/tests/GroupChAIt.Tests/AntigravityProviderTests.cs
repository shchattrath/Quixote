using GroupChAIt.Core.Acp;
using GroupChAIt.Core.Connections;
using GroupChAIt.Core.Profiles;
using GroupChAIt.Core.Protocol;
using GroupChAIt.McpBridge.Adapters;

namespace GroupChAIt.Tests;

public sealed class AntigravityProviderTests : IDisposable
{
  private readonly string _tempDir = Path.Combine(
    Path.GetTempPath(),
    "groupchait-antigravity-" + Guid.NewGuid().ToString("N"));

  public AntigravityProviderTests()
  {
    Directory.CreateDirectory(_tempDir);
  }

  public void Dispose()
  {
    try
    {
      if (Directory.Exists(_tempDir))
      {
        Directory.Delete(_tempDir, recursive: true);
      }
    }
    catch
    {
    }
  }

  [Fact]
  public void RunnerFactory_DispatchesCopilotAndAntigravity_AndRejectsUnknownProvider()
  {
    var configWriter = new CopilotConnectionConfigWriter(_tempDir);
    var factory = new CopilotAcpSessionRunnerFactory(configWriter);

    AcpSessionLaunch MakeLaunch(string provider) => new(
      ProfileId: "p1",
      Cwd: _tempDir,
      ConfigPath: Path.Combine(_tempDir, "p1.json"),
      PermissionMode: AgentPermissionMode.Manual,
      MessageChunk: _ => { },
      ToolCall: _ => { },
      SessionEvent: _ => { },
      PermissionRequested: (_, _) => Task.FromResult<string?>(null),
      Closed: _ => { },
      Provider: provider);

    Assert.IsType<CopilotAcpSessionRunner>(factory.Create(MakeLaunch(AgentProviders.Copilot)));
    Assert.IsType<AntigravityAcpSessionRunner>(factory.Create(MakeLaunch(AgentProviders.Antigravity)));
    Assert.Throws<AcpSessionException>(() => factory.Create(MakeLaunch("unknown-cli")));
  }

  [Fact]
  public void BridgeAdapterRegistry_ResolvesAntigravityAdapter()
  {
    var registry = CliBridgeAdapterRegistry.CreateDefault();
    var env = new Dictionary<string, string?>
    {
      [GroupChAItProtocol.ClientKindEnvironmentVariable] = AntigravityCliBridgeAdapter.ClientKind,
      [GroupChAItProtocol.ProfileTokenEnvironmentVariable] = "secret-token",
      [GroupChAItProtocol.PipeNameEnvironmentVariable] = "test-pipe",
      ["ANTIGRAVITY_CLI_VERSION"] = "1.5.22"
    };

    var adapter = registry.Resolve(key => env.GetValueOrDefault(key));
    var settings = adapter.ReadConnectionSettings(key => env.GetValueOrDefault(key), "1.0.0");

    Assert.Equal(AntigravityCliBridgeAdapter.ClientKind, adapter.Id);
    Assert.Equal(AntigravityCliBridgeAdapter.ClientKind, settings.ClientKind);
    Assert.Equal("1.5.22", settings.ClientVersion);
    Assert.Equal("secret-token", settings.ProfileToken);
  }

  [Fact]
  public async Task SqliteProfileRepository_PersistsProviderSetting()
  {
    var dbPath = Path.Combine(_tempDir, "profiles.db");
    var repo = new SqliteProfileRepository(dbPath);
    await repo.InitializeAsync();

    var created = await repo.CreateAsync(new ProfileInput("AgyWorker", "#4F46E5", "Helpful worker"));
    Assert.Equal(AgentProviders.Copilot, created.Profile.Provider);

    var updated = await repo.SetModelSettingsAsync(
      created.Profile.Id,
      model: "gemini-2.5-pro",
      reasoningEffort: "high",
      provider: AgentProviders.Antigravity);

    Assert.NotNull(updated);
    Assert.Equal(AgentProviders.Antigravity, updated!.Provider);
    Assert.Equal("gemini-2.5-pro", updated.Model);
    Assert.Equal("high", updated.ReasoningEffort);

    await Assert.ThrowsAsync<ProfileValidationException>(() =>
      repo.SetModelSettingsAsync(created.Profile.Id, null, null, provider: "invalid-provider"));
  }

  [Fact]
  public async Task BothRunners_BuildAcpMcpServersWithTheirOwnClientKind()
  {
    var profileId = Guid.NewGuid().ToString("N");
    var configWriter = new CopilotConnectionConfigWriter(_tempDir);
    var config = await configWriter.WriteAsync(profileId, Path.Combine(_tempDir, "bridge"), "tok-123");
    var factory = new CopilotAcpSessionRunnerFactory(configWriter);

    AcpSessionLaunch MakeLaunch(string provider) => new(
      ProfileId: profileId,
      Cwd: _tempDir,
      ConfigPath: config.ConfigPath,
      PermissionMode: AgentPermissionMode.Manual,
      MessageChunk: _ => { },
      ToolCall: _ => { },
      SessionEvent: _ => { },
      PermissionRequested: (_, _) => Task.FromResult<string?>(null),
      Closed: _ => { },
      Provider: provider);

    var copilot = (AcpSessionRunnerBase)factory.Create(MakeLaunch(AgentProviders.Copilot));
    var antigravity = (AcpSessionRunnerBase)factory.Create(MakeLaunch(AgentProviders.Antigravity));

    var copilotServers = copilot.BuildMcpServersForSession();
    var agyServers = antigravity.BuildMcpServersForSession();

    Assert.NotNull(copilotServers);
    Assert.NotNull(agyServers);
    Assert.Contains(CopilotConnectionConfigWriter.ClientKind, copilotServers!.ToJsonString());
    Assert.Contains(AntigravityAcpSessionRunner.AntigravityClientKind, agyServers!.ToJsonString());
  }
}
