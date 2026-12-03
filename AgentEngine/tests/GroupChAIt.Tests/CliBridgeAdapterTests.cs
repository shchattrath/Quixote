using GroupChAIt.Core.Protocol;
using GroupChAIt.McpBridge.Adapters;

namespace GroupChAIt.Tests;

public sealed class CliBridgeAdapterTests
{
  [Fact]
  public void Copilot_is_the_default_adapter()
  {
    var registry = CliBridgeAdapterRegistry.CreateDefault();

    var adapter = registry.Resolve(_ => null);

    Assert.Equal(CopilotCliBridgeAdapter.ClientKind, adapter.Id);
  }

  [Fact]
  public void Copilot_adapter_reads_secret_without_exposing_it_in_tool_contracts()
  {
    var adapter = new CopilotCliBridgeAdapter();
    var environment = new Dictionary<string, string?>
    {
      [GroupChAItProtocol.ProfileTokenEnvironmentVariable] = "profile-token",
      ["COPILOT_CLI_VERSION"] = "1.0.116",
      [GroupChAItProtocol.PipeNameEnvironmentVariable] = "test-pipe"
    };

    var settings = adapter.ReadConnectionSettings(
      name => environment.GetValueOrDefault(name),
      "1.0.0");

    Assert.Equal("copilot-cli", settings.ClientKind);
    Assert.Equal("1.0.116", settings.ClientVersion);
    Assert.Equal("1.0.0", settings.BridgeVersion);
    Assert.Equal("profile-token", settings.ProfileToken);
    Assert.Equal("test-pipe", settings.PipeNameOverride);
  }

  [Fact]
  public void Copilot_adapter_rejects_a_missing_profile_token()
  {
    var adapter = new CopilotCliBridgeAdapter();

    var error = Assert.Throws<InvalidOperationException>(() =>
      adapter.ReadConnectionSettings(_ => null, "1.0.0"));

    Assert.Contains(
      GroupChAItProtocol.ProfileTokenEnvironmentVariable,
      error.Message,
      StringComparison.Ordinal);
  }

  [Fact]
  public void Unknown_client_kinds_fail_before_connecting()
  {
    var registry = CliBridgeAdapterRegistry.CreateDefault();

    var error = Assert.Throws<InvalidOperationException>(() =>
      registry.Resolve(name =>
        name == GroupChAItProtocol.ClientKindEnvironmentVariable
          ? "claude-code"
          : null));

    Assert.Contains("claude-code", error.Message, StringComparison.Ordinal);
  }

  [Fact]
  public void A_new_client_kind_can_register_without_changing_the_room_contract()
  {
    var registry = new CliBridgeAdapterRegistry(
      [new CopilotCliBridgeAdapter(), new TestClaudeAdapter()]);

    var adapter = registry.Resolve(name =>
      name == GroupChAItProtocol.ClientKindEnvironmentVariable
        ? "claude-code"
        : null);

    Assert.Equal("claude-code", adapter.Id);
  }

  private sealed class TestClaudeAdapter : ICliBridgeAdapter
  {
    public string Id => "claude-code";

    public BridgeConnectionSettings ReadConnectionSettings(
      Func<string, string?> getEnvironmentVariable,
      string bridgeVersion)
    {
      return new BridgeConnectionSettings(
        Id,
        bridgeVersion,
        "test",
        "test-token",
        "test-pipe");
    }
  }
}
