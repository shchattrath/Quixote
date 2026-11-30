using System.Text.Json;

namespace Quixote.Engines.GroupChAIt;

internal sealed record StateDto(
  bool HostReady,
  string? HostError,
  List<RosterDto>? Roster);

internal sealed record RosterDto(string ProfileId, string Name);

internal sealed record AcpSessionDto(
  string ProfileId,
  string Status,
  string? Cwd,
  string? SessionId,
  bool IsWorking,
  string? Error,
  List<AcpPendingPermissionDto>? Permissions);

internal sealed record AcpPendingPermissionDto(
  string RequestId,
  string? ToolCallId,
  string Title,
  string? Detail,
  List<AcpPermissionOptionDto>? Options,
  DateTimeOffset RequestedAt);

internal sealed record AcpPermissionOptionDto(string OptionId, string Name, string Kind);

internal sealed record AgentFramingDto(
  string SystemPrompt,
  string? Role,
  string? Instructions);

internal sealed record SendRoomRequest(
  string Body,
  string ClientMessageId,
  IReadOnlyList<string> TargetProfileIds,
  AgentFramingDto? Framing);

internal sealed record SendRoomResponse(
  string EventId,
  long Cursor,
  bool Duplicate);

internal sealed record DeliveryDto(
  string Id,
  bool Delivered,
  bool Acknowledged,
  string? Answer);

internal sealed record PermissionResponseRequest(string RequestId, string OptionId);

internal sealed record PermissionResponseDto(string ProfileId);

internal static class WireJson
{
  public static string SerializePermissions(AcpPendingPermissionDto permission) =>
    JsonSerializer.Serialize(new
    {
      requestId = permission.RequestId,
      toolCallId = permission.ToolCallId,
      title = permission.Title,
      detail = permission.Detail,
      options = permission.Options,
      requestedAt = permission.RequestedAt
    });
}
