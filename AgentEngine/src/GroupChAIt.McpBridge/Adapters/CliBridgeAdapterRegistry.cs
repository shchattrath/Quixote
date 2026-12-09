using GroupChAIt.Core.Protocol;

namespace GroupChAIt.McpBridge.Adapters;

public sealed class CliBridgeAdapterRegistry
{
  private readonly IReadOnlyDictionary<string, ICliBridgeAdapter> _adapters;

  public CliBridgeAdapterRegistry(IEnumerable<ICliBridgeAdapter> adapters)
  {
    _adapters = adapters.ToDictionary(adapter => adapter.Id, StringComparer.OrdinalIgnoreCase);
  }

  public static CliBridgeAdapterRegistry CreateDefault()
  {
    return new CliBridgeAdapterRegistry([
      new CopilotCliBridgeAdapter(),
      new AntigravityCliBridgeAdapter()
    ]);
  }

  public ICliBridgeAdapter Resolve(Func<string, string?> getEnvironmentVariable)
  {
    var clientKind =
      getEnvironmentVariable(GroupChAItProtocol.ClientKindEnvironmentVariable)
      ?? CopilotCliBridgeAdapter.ClientKind;

    return _adapters.TryGetValue(clientKind, out var adapter)
      ? adapter
      : throw new InvalidOperationException(
        $"Unsupported {GroupChAItProtocol.ClientKindEnvironmentVariable} '{clientKind}'.");
  }
}
