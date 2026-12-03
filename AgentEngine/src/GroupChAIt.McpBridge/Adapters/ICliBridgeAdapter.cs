using GroupChAIt.Core.Protocol;

namespace GroupChAIt.McpBridge.Adapters;

public interface ICliBridgeAdapter
{
  string Id { get; }

  BridgeConnectionSettings ReadConnectionSettings(
    Func<string, string?> getEnvironmentVariable,
    string bridgeVersion);
}
