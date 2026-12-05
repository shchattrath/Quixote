namespace GroupChAIt.Core.Acp;

// Role: "user" | "assistant" | "tool" | "system".
public sealed record AcpChatMessage(
  string Id,
  string Role,
  string Text,
  DateTimeOffset CreatedAt);

public sealed record AcpPermissionOption(
  string OptionId,
  string Name,
  string Kind);

public sealed record AcpPendingPermission(
  string RequestId,
  string? ToolCallId,
  string Title,
  string? Detail,
  IReadOnlyList<AcpPermissionOption> Options,
  DateTimeOffset RequestedAt);

// Status: "stopped" | "starting" | "ready" | "error".
public sealed record AcpSessionSummary(
  string ProfileId,
  string Status,
  string? Cwd,
  bool IsWorking,
  int PendingPermissionCount,
  IReadOnlyList<AcpPendingPermission> Permissions,
  DateTimeOffset UpdatedAt);

public sealed record AcpSessionSnapshot(
  string ProfileId,
  string Status,
  string? Cwd,
  string? SessionId,
  bool IsWorking,
  string? Error,
  IReadOnlyList<AcpChatMessage> Messages,
  IReadOnlyList<AcpPendingPermission> Permissions,
  DateTimeOffset? StartedAt,
  DateTimeOffset UpdatedAt);
