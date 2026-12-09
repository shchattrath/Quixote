using GroupChAIt.Core.Protocol;

namespace GroupChAIt.McpBridge.Adapters;

public abstract class CliBridgeAdapterBase : ICliBridgeAdapter
{
  public abstract string Id { get; }
  protected virtual string? ClientVersionEnvironmentVariable => null;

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

    var clientVersion = ClientVersionEnvironmentVariable is null
      ? null
      : getEnvironmentVariable(ClientVersionEnvironmentVariable);

    return new BridgeConnectionSettings(
      Id,
      bridgeVersion,
      clientVersion,
      token,
      getEnvironmentVariable(GroupChAItProtocol.PipeNameEnvironmentVariable));
  }
}

public sealed class CopilotCliBridgeAdapter : CliBridgeAdapterBase
{
  public const string ClientKind = "copilot-cli";

  public override string Id => ClientKind;
  protected override string? ClientVersionEnvironmentVariable => "COPILOT_CLI_VERSION";
}

public sealed class AntigravityCliBridgeAdapter : CliBridgeAdapterBase
{
  public const string ClientKind = "antigravity-cli";

  public override string Id => ClientKind;
  protected override string? ClientVersionEnvironmentVariable => "ANTIGRAVITY_CLI_VERSION";
}
