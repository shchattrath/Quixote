namespace GroupChAIt.Core.Rooms;

public interface IRoomRepository
{
  Task InitializeAsync(CancellationToken cancellationToken = default);

  Task<long> GetHeadCursorAsync(
    CancellationToken cancellationToken = default);

  Task<RoomSendResult> SendAsync(
    RoomSendInput input,
    CancellationToken cancellationToken = default);

  Task<RoomReadResult> ReadAsync(
    string? profileId,
    long afterCursor,
    int limit,
    CancellationToken cancellationToken = default);

  Task<RoomAckResult> AcknowledgeAsync(
    string eventId,
    string profileId,
    string? note,
    CancellationToken cancellationToken = default);

  Task<RoomReactResult> ReactAsync(
    string eventId,
    string actorId,
    string actorName,
    string emoji,
    bool toggle,
    CancellationToken cancellationToken = default);

  Task<IReadOnlyList<RoomEvent>> ListRecentAsync(
    int limit,
    CancellationToken cancellationToken = default);

  Task<RoomDeliveryState?> GetDeliveryAsync(
    string deliveryId,
    string profileId,
    CancellationToken cancellationToken = default);

  Task<RoomNote> SetNoteAsync(
    string key,
    string content,
    string authorName,
    CancellationToken cancellationToken = default);

  Task<bool> DeleteNoteAsync(
    string key,
    CancellationToken cancellationToken = default);

  Task<IReadOnlyList<RoomNote>> ListNotesAsync(
    CancellationToken cancellationToken = default);
}
