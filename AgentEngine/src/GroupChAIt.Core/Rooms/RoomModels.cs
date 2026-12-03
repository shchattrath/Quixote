using GroupChAIt.Core.Profiles;

namespace GroupChAIt.Core.Rooms;

public static class RoomEventKinds
{
  public const string Message = "message";
  public const string Ping = "ping";
}

public static class RoomAttachmentTypes
{
  public const string Gif = "gif";
}

public sealed record RoomAttachment(
  string Id,
  string EventId,
  string Type,
  string Url,
  string? MimeType = null,
  string? Title = null,
  string? Provider = null,
  string? PreviewUrl = null,
  int? Width = null,
  int? Height = null,
  string? MetadataJson = null);

public sealed record RoomAttachmentInput(
  string Type,
  string Url,
  string? MimeType = null,
  string? Title = null,
  string? Provider = null,
  string? PreviewUrl = null,
  int? Width = null,
  int? Height = null,
  string? MetadataJson = null);

public sealed record RoomTarget(
  string ProfileId,
  string Name,
  string Accent,
  DateTimeOffset? DeliveredAt,
  DateTimeOffset? AcknowledgedAt,
  string? AcknowledgmentNote);

public sealed record RoomEvent(
  long Cursor,
  string EventId,
  string AuthorKind,
  string? AuthorProfileId,
  string AuthorName,
  string AuthorAccent,
  string? AuthorCwd,
  string Kind,
  string Body,
  string? ReplyToEventId,
  DateTimeOffset CreatedAt,
  IReadOnlyList<RoomTarget> Targets,
  IReadOnlyList<RoomReaction>? Reactions = null,
  IReadOnlyList<RoomAttachment>? Attachments = null,
  AgentFraming? Framing = null);

public sealed record RoomReaction(
  string EventId,
  string ActorId,
  string ActorName,
  string Emoji,
  DateTimeOffset CreatedAt);

public sealed record RoomReactResult(
  string EventId,
  string ActorId,
  string Emoji,
  bool Added);

public sealed record RoomReadResult(
  IReadOnlyList<RoomEvent> Events,
  IReadOnlyList<RoomEvent> Pending,
  long NextCursor);

public sealed record RoomSendResult(
  string EventId,
  long Cursor,
  bool Duplicate);

public sealed record RoomAckResult(
  string EventId,
  string ProfileId,
  DateTimeOffset AcknowledgedAt,
  bool Duplicate);

public sealed record RoomNote(
  string Key,
  string Content,
  string AuthorName,
  DateTimeOffset UpdatedAt);

public sealed record RoomTargetInput(
  string ProfileId,
  string Name,
  string Accent);

public sealed record RoomSendInput(
  string ClientMessageId,
  string AuthorKind,
  string? AuthorProfileId,
  string AuthorName,
  string AuthorAccent,
  string? AuthorCwd,
  string Kind,
  string Body,
  string? ReplyToEventId,
  IReadOnlyList<RoomTargetInput> Targets,
  IReadOnlyList<RoomAttachmentInput>? Attachments = null,
  AgentFraming? Framing = null);

public sealed record RoomDeliveryState(
  string Id,
  string RecipientAgentId,
  bool Delivered,
  bool Acknowledged,
  string? Answer);
