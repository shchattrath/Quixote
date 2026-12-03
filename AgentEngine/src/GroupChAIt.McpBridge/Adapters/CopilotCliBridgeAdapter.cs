using GroupChAIt.Core.Protocol;

namespace GroupChAIt.McpBridge.Adapters;

public sealed class CopilotCliBridgeAdapter : ICliBridgeAdapter
{
  public const string ClientKind = "copilot-cli";

  public string Id => ClientKind;

  public BridgeConnectionSettings ReadConnectionSettings(
    Func<string, string?> getEnvironmentVariable,
    string bridgeVersion)
  {
    var token = getEnvironmentVariable(
      GroupChAItProtocol.ProfileTokenEnvironmentVariable);

    if (string.IsNullOrWhiteSpace(token))
    {
      throw new InvalidOperationException(
        $"Missing {GroupChAItProtocol.ProfileTokenEnvironmentVariable}.");
    }

    return new BridgeConnectionSettings(
      ClientKind,
      bridgeVersion,
      getEnvironmentVariable("COPILOT_CLI_VERSION"),
      token,
      getEnvironmentVariable(GroupChAItProtocol.PipeNameEnvironmentVariable));
  }
}
