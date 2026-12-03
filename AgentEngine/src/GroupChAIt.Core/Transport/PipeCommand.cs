using System.Text.Json;

namespace GroupChAIt.Core.Transport;

public sealed record PipeCommand(
  string RequestId,
  string Name,
  JsonElement Payload);

public sealed record PipeCommandResult(
  string RequestId,
  bool Succeeded,
  JsonElement? Payload,
  string? ErrorCode,
  string? Message);
