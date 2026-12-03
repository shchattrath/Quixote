namespace GroupChAIt.Core.Protocol;

public sealed record BridgeConnectionSettings(
  string ClientKind,
  string BridgeVersion,
  string? ClientVersion,
  string ProfileToken,
  string? PipeNameOverride);
