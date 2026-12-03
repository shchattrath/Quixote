namespace GroupChAIt.Core.Protocol;

public sealed record BridgeHandshake(
  int ProtocolVersion,
  string ClientKind,
  string BridgeVersion,
  string? ClientVersion,
  string ProfileToken);

public sealed record BridgeHandshakeResult(
  bool Accepted,
  string? ConnectionId,
  string? ErrorCode,
  string? Message);
