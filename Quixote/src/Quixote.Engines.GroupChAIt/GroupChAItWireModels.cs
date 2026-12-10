using System.Text.Json;

namespace Quixote.Engines.GroupChAIt;

internal sealed record StateDto(
  bool HostReady,
  string? HostError,
  List<RosterDto>? Roster,
  List<ProfileDto>? Profiles,
  List<AcpSessionSummaryDto>? AcpSessions);

internal sealed record RosterDto(string ProfileId, string Name);

internal sealed record ProfileDto(
  string Id,
  string DisplayName,
  string Accent,
  string PersonalityPrompt,
  string Role,
  bool AllowAllActions,
  AgentFramingDto? QuixoteFraming,
  string? WorkingDirectory,
  string? Model = null,
  string? ReasoningEffort = null,
  string? Provider = null);

internal sealed record AcpSessionSummaryDto(
  string ProfileId,
  string Status,
  string? Cwd,
  bool IsWorking,
  int PendingPermissionCount,
  List<AcpPendingPermissionDto>? Permissions);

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

internal sealed record ProfileWriteDto(
  string DisplayName,
  string Accent,
  string PersonalityPrompt,
  bool AllowAllActions,
  string? WorkingDirectory);

internal sealed record ProfileResponseDto(ProfileDto Profile);

internal sealed record StartAgentRequestDto(string? Cwd);

internal sealed record ProfileSettingsWriteDto(
  string? Model,
  string? ReasoningEffort,
  string? Provider = null);

internal sealed record PauseResponseDto(bool RoomPaused);

internal sealed record McpServerDto(
  string Id,
  string Name,
  string Description,
  string? LogoUrl,
  string Type,
  bool Enabled,
  List<string>? AgentIds,
  string? Command,
  string? Url,
  int ArgumentCount,
  List<string>? EnvironmentVariableNames,
  List<string>? HeaderNames);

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
