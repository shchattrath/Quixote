namespace GroupChAIt.Core.Rooms;

public sealed class RoomIdempotencyConflictException(string message)
  : Exception(message);

public sealed class RoomUnknownEventException(string eventId)
  : Exception($"Room event '{eventId}' was not found.")
{
  public string EventId { get; } = eventId;
}

public sealed class RoomNotTargetException(
  string eventId,
  string profileId)
  : Exception($"Profile '{profileId}' is not a target of event '{eventId}'.")
{
  public string EventId { get; } = eventId;
  public string ProfileId { get; } = profileId;
}
