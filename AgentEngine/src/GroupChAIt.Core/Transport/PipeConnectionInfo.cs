namespace GroupChAIt.Core.Transport;

public sealed record PipeConnectionInfo(
  string ConnectionId,
  string ClientKind,
  string BridgeVersion,
  string? ClientVersion);
