using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using GroupChAIt.Core.Profiles;
using Microsoft.Data.Sqlite;

namespace GroupChAIt.Core.Rooms;

/// <summary>
/// SQLite-backed room store in WAL mode. Every write runs in an immediate
/// (<c>deferred: false</c>) transaction so writers take the lock up front and never upgrade mid-transaction.
/// </summary>
public sealed class SqliteRoomRepository(
  string databasePath,
  AttachmentValidatorRegistry? attachmentValidators = null) : IRoomRepository
{
  private const int SchemaVersion = 4;
  private const int MaxNoteContentLength = 2048;
  private readonly AttachmentValidatorRegistry _attachmentValidators =
    attachmentValidators ?? AttachmentValidatorRegistry.Default;
  private readonly string _connectionString =
    new SqliteConnectionStringBuilder
    {
      DataSource = databasePath,
      Mode = SqliteOpenMode.ReadWriteCreate,
      DefaultTimeout = 5,
      ForeignKeys = true
    }.ToString();

  public async Task InitializeAsync(
    CancellationToken cancellationToken = default)
  {
    var directory = Path.GetDirectoryName(databasePath);
    if (!string.IsNullOrWhiteSpace(directory))
    {
      Directory.CreateDirectory(directory);
    }

    await using var connection = await OpenAsync(cancellationToken);
    await ExecuteAsync(
      connection,
      null,
      "CREATE TABLE IF NOT EXISTS schema_version (" +
      "version INTEGER NOT NULL, applied_at TEXT NOT NULL);",
      cancellationToken);

    await ExecuteAsync(
      connection,
      null,
      "PRAGMA journal_mode = WAL;",
      cancellationToken);
    await using var transaction = connection.BeginTransaction(deferred: false);
    await ExecuteAsync(
      connection,
      transaction,
      """
      CREATE TABLE IF NOT EXISTS room_events (
        seq INTEGER PRIMARY KEY AUTOINCREMENT,
        event_id TEXT NOT NULL UNIQUE,
        idempotency_scope TEXT NOT NULL,
        client_message_id TEXT NOT NULL,
        payload_hash TEXT NOT NULL,
        author_kind TEXT NOT NULL,
        author_profile_id TEXT NULL,
        author_name_snapshot TEXT NOT NULL,
        author_accent_snapshot TEXT NOT NULL,
        author_cwd_snapshot TEXT NULL,
        kind TEXT NOT NULL,
        body TEXT NOT NULL,
        reply_to_event_id TEXT NULL,
        created_at TEXT NOT NULL,
        UNIQUE(idempotency_scope, client_message_id)
      );
      """,
      cancellationToken);

    var eventColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    await using (var info = connection.CreateCommand())
    {
      info.Transaction = transaction;
      info.CommandText = "PRAGMA table_info(room_events);";
      await using var reader = await info.ExecuteReaderAsync(cancellationToken);
      while (await reader.ReadAsync(cancellationToken))
      {
        eventColumns.Add(reader.GetString(1));
      }
    }

    if (!eventColumns.Contains("framing_system_prompt"))
    {
      await ExecuteAsync(
        connection,
        transaction,
        "ALTER TABLE room_events ADD COLUMN framing_system_prompt TEXT NULL;",
        cancellationToken);
      await ExecuteAsync(
        connection,
        transaction,
        "ALTER TABLE room_events ADD COLUMN framing_role TEXT NULL;",
        cancellationToken);
      await ExecuteAsync(
        connection,
        transaction,
        "ALTER TABLE room_events ADD COLUMN framing_instructions TEXT NULL;",
        cancellationToken);
    }
    await ExecuteAsync(
      connection,
      transaction,
      """
      CREATE TABLE IF NOT EXISTS room_event_targets (
        event_id TEXT NOT NULL REFERENCES room_events(event_id),
        profile_id TEXT NOT NULL,
        profile_name_snapshot TEXT NOT NULL,
        profile_accent_snapshot TEXT NOT NULL,
        delivered_at TEXT NULL,
        acknowledged_at TEXT NULL,
        acknowledgment_note TEXT NULL,
        PRIMARY KEY(event_id, profile_id)
      );
      """,
      cancellationToken);
    await ExecuteAsync(
      connection,
      transaction,
      """
      CREATE INDEX IF NOT EXISTS ix_room_targets_pending
      ON room_event_targets(profile_id, acknowledged_at, event_id);
      """,
      cancellationToken);
    await ExecuteAsync(
      connection,
      transaction,
      """
      CREATE TABLE IF NOT EXISTS room_event_reactions (
        event_id TEXT NOT NULL REFERENCES room_events(event_id),
        actor_id TEXT NOT NULL,
        actor_name TEXT NOT NULL,
        emoji TEXT NOT NULL,
        created_at TEXT NOT NULL,
        PRIMARY KEY(event_id, actor_id, emoji)
      );
      """,
      cancellationToken);
    await ExecuteAsync(
      connection,
      transaction,
      """
      CREATE INDEX IF NOT EXISTS ix_room_reactions_event
      ON room_event_reactions(event_id);
      """,
      cancellationToken);
    await ExecuteAsync(
      connection,
      transaction,
      """
      CREATE TABLE IF NOT EXISTS room_notes (
        key TEXT PRIMARY KEY COLLATE NOCASE,
        content TEXT NOT NULL,
        author_name TEXT NOT NULL,
        updated_at TEXT NOT NULL
      );
      """,
      cancellationToken);
    await ExecuteAsync(
      connection,
      transaction,
      """
      CREATE TABLE IF NOT EXISTS room_event_attachments (
        id TEXT PRIMARY KEY,
        event_id TEXT NOT NULL REFERENCES room_events(event_id),
        position INTEGER NOT NULL,
        type TEXT NOT NULL,
        url TEXT NOT NULL,
        mime_type TEXT NULL,
        title TEXT NULL,
        provider TEXT NULL,
        preview_url TEXT NULL,
        width INTEGER NULL,
        height INTEGER NULL,
        metadata_json TEXT NULL
      );
      """,
      cancellationToken);
    await ExecuteAsync(
      connection,
      transaction,
      """
      CREATE INDEX IF NOT EXISTS ix_room_attachments_event
      ON room_event_attachments(event_id, position);
      """,
      cancellationToken);
    await ExecuteAsync(
      connection,
      transaction,
      """
      INSERT INTO schema_version(version, applied_at)
      SELECT $version, $appliedAt
      WHERE NOT EXISTS (
        SELECT 1 FROM schema_version WHERE version = $version
      );
      """,
      cancellationToken,
      ("$version", SchemaVersion),
      ("$appliedAt", Format(DateTimeOffset.UtcNow)));
    await transaction.CommitAsync(cancellationToken);
  }

  public async Task<long> GetHeadCursorAsync(
    CancellationToken cancellationToken = default)
  {
    await using var connection = await OpenAsync(cancellationToken);
    await using var command = connection.CreateCommand();
    command.CommandText =
      "SELECT COALESCE(MAX(seq), 0) FROM room_events;";
    var value = await command.ExecuteScalarAsync(cancellationToken);
    return Convert.ToInt64(value, CultureInfo.InvariantCulture);
  }

  // Idempotent per (idempotency scope, clientMessageId): a replay with the same payload
  // returns the original event; the same id with a different payload throws.
  public async Task<RoomSendResult> SendAsync(
    RoomSendInput input,
    CancellationToken cancellationToken = default)
  {
    var normalizedAttachments = Validate(input);
    var normalizedBody = input.Body ?? string.Empty;
    var idempotencyScope = input.AuthorProfileId ?? input.AuthorKind;
    var payloadHash = HashPayload(input, normalizedBody, normalizedAttachments);
    await using var connection = await OpenAsync(cancellationToken);
    await using var transaction = connection.BeginTransaction(deferred: false);

    var existing = await FindIdempotentAsync(
      connection,
      transaction,
      idempotencyScope,
      input.ClientMessageId,
      cancellationToken);
    if (existing is not null)
    {
      if (!string.Equals(
        existing.PayloadHash,
        payloadHash,
        StringComparison.Ordinal))
      {
        throw new RoomIdempotencyConflictException(
          "The client message ID was reused with different content.");
      }

      await transaction.CommitAsync(cancellationToken);
      return new RoomSendResult(existing.EventId, existing.Cursor, true);
    }

    var eventId = Guid.NewGuid().ToString("N");
    var createdAt = DateTimeOffset.UtcNow;
    long cursor;
    await using (var command = connection.CreateCommand())
    {
      command.Transaction = transaction;
      command.CommandText =
        """
        INSERT INTO room_events (
          event_id, idempotency_scope, client_message_id, payload_hash,
          author_kind, author_profile_id, author_name_snapshot,
          author_accent_snapshot, author_cwd_snapshot, kind, body,
          reply_to_event_id, created_at,
          framing_system_prompt, framing_role, framing_instructions
        )
        VALUES (
          $eventId, $scope, $clientMessageId, $payloadHash,
          $authorKind, $authorProfileId, $authorName,
          $authorAccent, $authorCwd, $kind, $body,
          $replyToEventId, $createdAt,
          $framingSystemPrompt, $framingRole, $framingInstructions
        )
        RETURNING seq;
        """;
      Add(command, "$eventId", eventId);
      Add(command, "$scope", idempotencyScope);
      Add(command, "$clientMessageId", input.ClientMessageId);
      Add(command, "$payloadHash", payloadHash);
      Add(command, "$authorKind", input.AuthorKind);
      Add(command, "$authorProfileId", input.AuthorProfileId);
      Add(command, "$authorName", input.AuthorName);
      Add(command, "$authorAccent", input.AuthorAccent);
      Add(command, "$authorCwd", input.AuthorCwd);
      Add(command, "$kind", input.Kind);
      Add(command, "$body", normalizedBody);
      Add(command, "$replyToEventId", input.ReplyToEventId);
      Add(command, "$createdAt", Format(createdAt));
      Add(command, "$framingSystemPrompt", input.Framing?.SystemPrompt);
      Add(command, "$framingRole", input.Framing?.Role);
      Add(command, "$framingInstructions", input.Framing?.Instructions);
      cursor = Convert.ToInt64(
        await command.ExecuteScalarAsync(cancellationToken),
        CultureInfo.InvariantCulture);
    }

    foreach (var target in input.Targets)
    {
      await using var command = connection.CreateCommand();
      command.Transaction = transaction;
      command.CommandText =
        """
        INSERT INTO room_event_targets (
          event_id, profile_id, profile_name_snapshot,
          profile_accent_snapshot
        )
        VALUES (
          $eventId, $profileId, $name, $accent
        );
        """;
      Add(command, "$eventId", eventId);
      Add(command, "$profileId", target.ProfileId);
      Add(command, "$name", target.Name);
      Add(command, "$accent", target.Accent);
      await command.ExecuteNonQueryAsync(cancellationToken);
    }

    for (var position = 0; position < normalizedAttachments.Count; position++)
    {
      var attachment = normalizedAttachments[position];
      await using var command = connection.CreateCommand();
      command.Transaction = transaction;
      command.CommandText =
        """
        INSERT INTO room_event_attachments (
          id, event_id, position, type, url, mime_type,
          title, provider, preview_url, width, height, metadata_json
        )
        VALUES (
          $id, $eventId, $position, $type, $url, $mimeType,
          $title, $provider, $previewUrl, $width, $height, $metadataJson
        );
        """;
      Add(command, "$id", Guid.NewGuid().ToString("N"));
      Add(command, "$eventId", eventId);
      Add(command, "$position", position);
      Add(command, "$type", attachment.Type);
      Add(command, "$url", attachment.Url);
      Add(command, "$mimeType", attachment.MimeType);
      Add(command, "$title", attachment.Title);
      Add(command, "$provider", attachment.Provider);
      Add(command, "$previewUrl", attachment.PreviewUrl);
      Add(command, "$width", attachment.Width);
      Add(command, "$height", attachment.Height);
      Add(command, "$metadataJson", attachment.MetadataJson);
      await command.ExecuteNonQueryAsync(cancellationToken);
    }

    await transaction.CommitAsync(cancellationToken);
    return new RoomSendResult(eventId, cursor, false);
  }

  public async Task<RoomReadResult> ReadAsync(
    string? profileId,
    long afterCursor,
    int limit,
    CancellationToken cancellationToken = default)
  {
    if (afterCursor < 0)
    {
      throw new ArgumentOutOfRangeException(
        nameof(afterCursor),
        "Cursor cannot be negative.");
    }

    if (limit is < 1 or > 50)
    {
      throw new ArgumentOutOfRangeException(
        nameof(limit),
        "Read limit must be between 1 and 50.");
    }

    await using var connection = await OpenAsync(cancellationToken);
    // Delivery marking writes, so take the write lock up front when it applies.
    // Only reads that stamp delivered_at need the write lock; anonymous reads stay deferred.
    var marksDelivery = !string.IsNullOrWhiteSpace(profileId);
    await using var transaction =
      connection.BeginTransaction(deferred: !marksDelivery);
    var events = await ReadEventsAsync(
      connection,
      transaction,
      afterCursor,
      limit,
      cancellationToken);
    var nextCursor = events.Count == 0
      ? afterCursor
      : events[^1].Cursor;
    var pending = marksDelivery
      ? await ReadPendingAsync(
        connection,
        transaction,
        profileId!,
        afterCursor,
        nextCursor,
        cancellationToken)
      : [];

    DateTimeOffset? deliveredAt = null;
    if (marksDelivery)
    {
      var deliveredEventIds = events
        .Concat(pending)
        .Where(roomEvent => roomEvent.Targets.Any(
          target => target.ProfileId == profileId))
        .Select(roomEvent => roomEvent.EventId)
        .ToArray();
      deliveredAt = DateTimeOffset.UtcNow;
      await MarkDeliveredAsync(
        connection,
        transaction,
        profileId!,
        deliveredEventIds,
        deliveredAt.Value,
        cancellationToken);
    }

    await transaction.CommitAsync(cancellationToken);

    if (deliveredAt is DateTimeOffset delivered)
    {
      events = events
        .Select(roomEvent => MarkDelivered(roomEvent, profileId!, delivered))
        .ToList();
      pending = pending
        .Select(roomEvent => MarkDelivered(roomEvent, profileId!, delivered))
        .ToList();
    }

    return new RoomReadResult(events, pending, nextCursor);
  }

  public async Task<RoomAckResult> AcknowledgeAsync(
    string eventId,
    string profileId,
    string? note,
    CancellationToken cancellationToken = default)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(eventId);
    ArgumentException.ThrowIfNullOrWhiteSpace(profileId);
    if (note?.Length > 512)
    {
      throw new ArgumentException(
        "Acknowledgment note cannot exceed 512 characters.",
        nameof(note));
    }

    await using var connection = await OpenAsync(cancellationToken);
    await using var transaction = connection.BeginTransaction(deferred: false);

    await using (var eventCommand = connection.CreateCommand())
    {
      eventCommand.Transaction = transaction;
      eventCommand.CommandText =
        "SELECT EXISTS(SELECT 1 FROM room_events WHERE event_id = $eventId);";
      Add(eventCommand, "$eventId", eventId);
      var exists = Convert.ToInt64(
        await eventCommand.ExecuteScalarAsync(cancellationToken),
        CultureInfo.InvariantCulture) == 1;
      if (!exists)
      {
        throw new RoomUnknownEventException(eventId);
      }
    }

    await using (var targetCommand = connection.CreateCommand())
    {
      targetCommand.Transaction = transaction;
      targetCommand.CommandText =
        """
        SELECT acknowledged_at
        FROM room_event_targets
        WHERE event_id = $eventId AND profile_id = $profileId;
        """;
      Add(targetCommand, "$eventId", eventId);
      Add(targetCommand, "$profileId", profileId);
      await using var reader =
        await targetCommand.ExecuteReaderAsync(cancellationToken);
      if (!await reader.ReadAsync(cancellationToken))
      {
        throw new RoomNotTargetException(eventId, profileId);
      }

      if (!reader.IsDBNull(0))
      {
        var acknowledgedAt = Parse(reader.GetString(0));
        await transaction.CommitAsync(cancellationToken);
        return new RoomAckResult(
          eventId,
          profileId,
          acknowledgedAt,
          true);
      }
    }

    var now = DateTimeOffset.UtcNow;
    await using (var update = connection.CreateCommand())
    {
      update.Transaction = transaction;
      update.CommandText =
        """
        UPDATE room_event_targets
        SET acknowledged_at = $acknowledgedAt,
            acknowledgment_note = $note,
            delivered_at = COALESCE(delivered_at, $acknowledgedAt)
        WHERE event_id = $eventId AND profile_id = $profileId;
        """;
      Add(update, "$eventId", eventId);
      Add(update, "$profileId", profileId);
      Add(update, "$acknowledgedAt", Format(now));
      Add(update, "$note", note);
      await update.ExecuteNonQueryAsync(cancellationToken);
    }

    await transaction.CommitAsync(cancellationToken);
    return new RoomAckResult(eventId, profileId, now, false);
  }

  public async Task<IReadOnlyList<RoomEvent>> ListRecentAsync(
    int limit,
    CancellationToken cancellationToken = default)
  {
    if (limit is < 1 or > 250)
    {
      throw new ArgumentOutOfRangeException(
        nameof(limit),
        "Recent-event limit must be between 1 and 250.");
    }

    await using var connection = await OpenAsync(cancellationToken);
    var events = await ReadRecentEventsAsync(
      connection,
      limit,
      cancellationToken);
    events.Reverse();
    return events;
  }

  public async Task<RoomNote> SetNoteAsync(
    string key,
    string content,
    string authorName,
    CancellationToken cancellationToken = default)
  {
    ValidateNoteKey(key);
    ArgumentException.ThrowIfNullOrWhiteSpace(authorName);
    var trimmed = content?.Trim();
    if (string.IsNullOrEmpty(trimmed) || trimmed.Length > MaxNoteContentLength)
    {
      throw new ArgumentException(
        $"Note content must be 1-{MaxNoteContentLength} characters.",
        nameof(content));
    }

    var note = new RoomNote(key, trimmed, authorName, DateTimeOffset.UtcNow);
    await using var connection = await OpenAsync(cancellationToken);
    await using var transaction = connection.BeginTransaction(deferred: false);
    await ExecuteAsync(
      connection,
      transaction,
      """
      INSERT INTO room_notes (key, content, author_name, updated_at)
      VALUES ($key, $content, $authorName, $updatedAt)
      ON CONFLICT(key) DO UPDATE SET
        key = excluded.key,
        content = excluded.content,
        author_name = excluded.author_name,
        updated_at = excluded.updated_at;
      """,
      cancellationToken,
      ("$key", note.Key),
      ("$content", note.Content),
      ("$authorName", note.AuthorName),
      ("$updatedAt", Format(note.UpdatedAt)));
    await transaction.CommitAsync(cancellationToken);
    return note;
  }

  public async Task<bool> DeleteNoteAsync(
    string key,
    CancellationToken cancellationToken = default)
  {
    ValidateNoteKey(key);
    await using var connection = await OpenAsync(cancellationToken);
    await using var transaction = connection.BeginTransaction(deferred: false);
    await using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = "DELETE FROM room_notes WHERE key = $key;";
    Add(command, "$key", key);
    var deleted = await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    await transaction.CommitAsync(cancellationToken);
    return deleted;
  }

  public async Task<IReadOnlyList<RoomNote>> ListNotesAsync(
    CancellationToken cancellationToken = default)
  {
    await using var connection = await OpenAsync(cancellationToken);
    await using var command = connection.CreateCommand();
    command.CommandText =
      """
      SELECT key, content, author_name, updated_at
      FROM room_notes
      ORDER BY key COLLATE NOCASE;
      """;
    var notes = new List<RoomNote>();
    await using var reader = await command.ExecuteReaderAsync(cancellationToken);
    while (await reader.ReadAsync(cancellationToken))
    {
      notes.Add(new RoomNote(
        reader.GetString(0),
        reader.GetString(1),
        reader.GetString(2),
        Parse(reader.GetString(3))));
    }

    return notes;
  }

  public async Task<RoomDeliveryState?> GetDeliveryAsync(
    string deliveryId,
    string profileId,
    CancellationToken cancellationToken = default)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(deliveryId);
    ArgumentException.ThrowIfNullOrWhiteSpace(profileId);
    await using var connection = await OpenAsync(cancellationToken);
    await using var command = connection.CreateCommand();
    command.CommandText =
      """
      SELECT t.delivered_at, t.acknowledged_at, (
        SELECT a.body
        FROM room_events a
        WHERE a.author_profile_id = $profileId
          AND a.reply_to_event_id = $eventId
        ORDER BY a.seq DESC
        LIMIT 1
      )
      FROM room_event_targets t
      WHERE t.event_id = $eventId AND t.profile_id = $profileId;
      """;
    Add(command, "$eventId", deliveryId);
    Add(command, "$profileId", profileId);
    await using var reader = await command.ExecuteReaderAsync(cancellationToken);
    if (!await reader.ReadAsync(cancellationToken))
    {
      return null;
    }

    return new RoomDeliveryState(
      deliveryId,
      profileId,
      !reader.IsDBNull(0),
      !reader.IsDBNull(1),
      reader.IsDBNull(2) ? null : reader.GetString(2));
  }

  private static void ValidateNoteKey(string key)
  {
    if (!RoomInputParser.IsValidNoteKey(key))
    {
      throw new ArgumentException(
        "Note key must be 1-64 characters of letters, digits, '_' or '-'.",
        nameof(key));
    }
  }

  private async Task<List<RoomEvent>> ReadEventsAsync(
    SqliteConnection connection,
    SqliteTransaction transaction,
    long afterCursor,
    int limit,
    CancellationToken cancellationToken)
  {
    await using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText =
      """
      SELECT seq, event_id, author_kind, author_profile_id,
             author_name_snapshot, author_accent_snapshot,
             author_cwd_snapshot, kind, body, reply_to_event_id,
             created_at, framing_system_prompt, framing_role, framing_instructions
      FROM room_events
      WHERE seq > $afterCursor
      ORDER BY seq
      LIMIT $limit;
      """;
    Add(command, "$afterCursor", afterCursor);
    Add(command, "$limit", limit);
    return await ReadEventsAsync(
      connection,
      transaction,
      command,
      cancellationToken);
  }

  private async Task<List<RoomEvent>> ReadRecentEventsAsync(
    SqliteConnection connection,
    int limit,
    CancellationToken cancellationToken)
  {
    await using var command = connection.CreateCommand();
    command.CommandText =
      """
      SELECT seq, event_id, author_kind, author_profile_id,
             author_name_snapshot, author_accent_snapshot,
             author_cwd_snapshot, kind, body, reply_to_event_id,
             created_at, framing_system_prompt, framing_role, framing_instructions
      FROM room_events
      ORDER BY seq DESC
      LIMIT $limit;
      """;
    Add(command, "$limit", limit);
    return await ReadEventsAsync(
      connection,
      null,
      command,
      cancellationToken);
  }

  private async Task<List<RoomEvent>> ReadPendingAsync(
    SqliteConnection connection,
    SqliteTransaction transaction,
    string profileId,
    long afterCursor,
    long nextCursor,
    CancellationToken cancellationToken)
  {
    await using var command = connection.CreateCommand();
    command.Transaction = transaction;
    // Events already returned in the page (afterCursor, nextCursor] are not repeated.
    command.CommandText =
      """
      SELECT e.seq, e.event_id, e.author_kind, e.author_profile_id,
             e.author_name_snapshot, e.author_accent_snapshot,
             e.author_cwd_snapshot, e.kind, e.body, e.reply_to_event_id,
             e.created_at, e.framing_system_prompt, e.framing_role,
             e.framing_instructions
      FROM room_events e
      JOIN room_event_targets t ON t.event_id = e.event_id
      WHERE t.profile_id = $profileId
        AND t.acknowledged_at IS NULL
        AND NOT (e.seq > $afterCursor AND e.seq <= $nextCursor)
      ORDER BY e.seq
      LIMIT 50;
      """;
    Add(command, "$profileId", profileId);
    Add(command, "$afterCursor", afterCursor);
    Add(command, "$nextCursor", nextCursor);
    return await ReadEventsAsync(
      connection,
      transaction,
      command,
      cancellationToken);
  }

  private static async Task<List<RoomEvent>> ReadEventsAsync(
    SqliteConnection connection,
    SqliteTransaction? transaction,
    SqliteCommand command,
    CancellationToken cancellationToken)
  {
    var events = new List<RoomEvent>();
    await using var reader = await command.ExecuteReaderAsync(cancellationToken);
    while (await reader.ReadAsync(cancellationToken))
    {
      events.Add(new RoomEvent(
        reader.GetInt64(0),
        reader.GetString(1),
        reader.GetString(2),
        reader.IsDBNull(3) ? null : reader.GetString(3),
        reader.GetString(4),
        reader.GetString(5),
        reader.IsDBNull(6) ? null : reader.GetString(6),
        reader.GetString(7),
        reader.GetString(8),
        reader.IsDBNull(9) ? null : reader.GetString(9),
        Parse(reader.GetString(10)),
        [],
        Framing: reader.IsDBNull(11)
          ? null
          : new AgentFraming(
            reader.GetString(11),
            reader.IsDBNull(12) ? null : reader.GetString(12),
            reader.IsDBNull(13) ? null : reader.GetString(13))));
    }

    await reader.DisposeAsync();
    if (events.Count == 0)
    {
      return events;
    }

    var targetsByEvent = await ReadTargetsAsync(
      connection,
      transaction,
      events,
      cancellationToken);
    var reactionsByEvent = await ReadReactionsAsync(
      connection,
      transaction,
      events,
      cancellationToken);
    var attachmentsByEvent = await ReadAttachmentsAsync(
      connection,
      transaction,
      events,
      cancellationToken);
    for (var index = 0; index < events.Count; index++)
    {
      var id = events[index].EventId;
      events[index] = events[index] with
      {
        Targets = targetsByEvent.TryGetValue(id, out var targets)
          ? targets
          : events[index].Targets,
        Reactions = reactionsByEvent.TryGetValue(id, out var reactions)
          ? reactions
          : [],
        Attachments = attachmentsByEvent.TryGetValue(id, out var attachments)
          ? attachments
          : []
      };
    }

    return events;
  }

  public async Task<RoomReactResult> ReactAsync(
    string eventId,
    string actorId,
    string actorName,
    string emoji,
    bool toggle,
    CancellationToken cancellationToken = default)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(eventId);
    ArgumentException.ThrowIfNullOrWhiteSpace(actorId);
    ArgumentException.ThrowIfNullOrWhiteSpace(actorName);
    emoji = emoji?.Trim() ?? string.Empty;
    if (emoji.Length is < 1 or > 16 ||
        emoji.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
    {
      throw new ArgumentException(
        "Emoji must be 1-16 characters with no whitespace or control characters.",
        nameof(emoji));
    }

    await using var connection = await OpenAsync(cancellationToken);
    await using var transaction = connection.BeginTransaction(deferred: false);

    await using (var eventCommand = connection.CreateCommand())
    {
      eventCommand.Transaction = transaction;
      eventCommand.CommandText =
        "SELECT EXISTS(SELECT 1 FROM room_events WHERE event_id = $eventId);";
      Add(eventCommand, "$eventId", eventId);
      var exists = Convert.ToInt64(
        await eventCommand.ExecuteScalarAsync(cancellationToken),
        CultureInfo.InvariantCulture) == 1;
      if (!exists)
      {
        throw new RoomUnknownEventException(eventId);
      }
    }

    bool existing;
    await using (var findCommand = connection.CreateCommand())
    {
      findCommand.Transaction = transaction;
      findCommand.CommandText =
        """
        SELECT EXISTS(
          SELECT 1 FROM room_event_reactions
          WHERE event_id = $eventId AND actor_id = $actorId AND emoji = $emoji);
        """;
      Add(findCommand, "$eventId", eventId);
      Add(findCommand, "$actorId", actorId);
      Add(findCommand, "$emoji", emoji);
      existing = Convert.ToInt64(
        await findCommand.ExecuteScalarAsync(cancellationToken),
        CultureInfo.InvariantCulture) == 1;
    }

    var added = true;
    if (existing)
    {
      if (toggle)
      {
        await ExecuteAsync(
          connection,
          transaction,
          """
          DELETE FROM room_event_reactions
          WHERE event_id = $eventId AND actor_id = $actorId AND emoji = $emoji;
          """,
          cancellationToken,
          ("$eventId", eventId),
          ("$actorId", actorId),
          ("$emoji", emoji));
        added = false;
      }
    }
    else
    {
      var now = Format(DateTimeOffset.UtcNow);
      await ExecuteAsync(
        connection,
        transaction,
        """
        INSERT INTO room_event_reactions(
          event_id, actor_id, actor_name, emoji, created_at)
        VALUES ($eventId, $actorId, $actorName, $emoji, $now);
        """,
        cancellationToken,
        ("$eventId", eventId),
        ("$actorId", actorId),
        ("$actorName", actorName),
        ("$emoji", emoji),
        ("$now", now));
      // An agent reacting to an event it was targeted by counts as delivered and acknowledged.
      if (actorId != "human")
      {
        await ExecuteAsync(
          connection,
          transaction,
          """
          UPDATE room_event_targets
          SET acknowledged_at = COALESCE(acknowledged_at, $now),
              delivered_at = COALESCE(delivered_at, $now)
          WHERE event_id = $eventId AND profile_id = $actorId;
          """,
          cancellationToken,
          ("$eventId", eventId),
          ("$actorId", actorId),
          ("$now", now));
      }
    }

    await transaction.CommitAsync(cancellationToken);
    return new RoomReactResult(eventId, actorId, emoji, added);
  }

  // Reactions and targets are loaded in one batched query per page of events, not per event.
  private static async Task<Dictionary<string, List<RoomReaction>>> ReadReactionsAsync(
    SqliteConnection connection,
    SqliteTransaction? transaction,
    IReadOnlyList<RoomEvent> events,
    CancellationToken cancellationToken)
  {
    await using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText =
      $"""
      SELECT event_id, actor_id, actor_name, emoji, created_at
      FROM room_event_reactions
      WHERE event_id IN ({AddEventIds(command, events.Select(e => e.EventId))})
      ORDER BY created_at;
      """;

    var byEvent = new Dictionary<string, List<RoomReaction>>(
      StringComparer.Ordinal);
    await using var reader = await command.ExecuteReaderAsync(cancellationToken);
    while (await reader.ReadAsync(cancellationToken))
    {
      var eventId = reader.GetString(0);
      if (!byEvent.TryGetValue(eventId, out var list))
      {
        list = [];
        byEvent[eventId] = list;
      }

      list.Add(new RoomReaction(
        eventId,
        reader.GetString(1),
        reader.GetString(2),
        reader.GetString(3),
        Parse(reader.GetString(4))));
    }

    return byEvent;
  }

  private static async Task<Dictionary<string, List<RoomTarget>>> ReadTargetsAsync(
    SqliteConnection connection,
    SqliteTransaction? transaction,
    IReadOnlyList<RoomEvent> events,
    CancellationToken cancellationToken)
  {
    await using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText =
      $"""
      SELECT event_id, profile_id, profile_name_snapshot,
             profile_accent_snapshot, delivered_at, acknowledged_at,
             acknowledgment_note
      FROM room_event_targets
      WHERE event_id IN ({AddEventIds(command, events.Select(e => e.EventId))})
      ORDER BY profile_name_snapshot COLLATE NOCASE;
      """;

    var targetsByEvent = new Dictionary<string, List<RoomTarget>>(
      StringComparer.Ordinal);
    await using var reader = await command.ExecuteReaderAsync(cancellationToken);
    while (await reader.ReadAsync(cancellationToken))
    {
      var eventId = reader.GetString(0);
      if (!targetsByEvent.TryGetValue(eventId, out var targets))
      {
        targets = [];
        targetsByEvent[eventId] = targets;
      }

      targets.Add(new RoomTarget(
        reader.GetString(1),
        reader.GetString(2),
        reader.GetString(3),
        reader.IsDBNull(4) ? null : Parse(reader.GetString(4)),
        reader.IsDBNull(5) ? null : Parse(reader.GetString(5)),
        reader.IsDBNull(6) ? null : reader.GetString(6)));
    }

    return targetsByEvent;
  }

  private static async Task<Dictionary<string, List<RoomAttachment>>> ReadAttachmentsAsync(
    SqliteConnection connection,
    SqliteTransaction? transaction,
    IReadOnlyList<RoomEvent> events,
    CancellationToken cancellationToken)
  {
    await using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText =
      $"""
      SELECT id, event_id, type, url, mime_type, title,
             provider, preview_url, width, height, metadata_json
      FROM room_event_attachments
      WHERE event_id IN ({AddEventIds(command, events.Select(e => e.EventId))})
      ORDER BY position;
      """;

    var byEvent = new Dictionary<string, List<RoomAttachment>>(
      StringComparer.Ordinal);
    await using var reader = await command.ExecuteReaderAsync(cancellationToken);
    while (await reader.ReadAsync(cancellationToken))
    {
      var eventId = reader.GetString(1);
      if (!byEvent.TryGetValue(eventId, out var list))
      {
        list = [];
        byEvent[eventId] = list;
      }

      list.Add(new RoomAttachment(
        reader.GetString(0),
        eventId,
        reader.GetString(2),
        reader.GetString(3),
        reader.IsDBNull(4) ? null : reader.GetString(4),
        reader.IsDBNull(5) ? null : reader.GetString(5),
        reader.IsDBNull(6) ? null : reader.GetString(6),
        reader.IsDBNull(7) ? null : reader.GetString(7),
        reader.IsDBNull(8) ? null : reader.GetInt32(8),
        reader.IsDBNull(9) ? null : reader.GetInt32(9),
        reader.IsDBNull(10) ? null : reader.GetString(10)));
    }

    return byEvent;
  }

  // Adds one parameter per id and returns the "$e0, $e1, ..." placeholder list.
  private static string AddEventIds(
    SqliteCommand command,
    IEnumerable<string> eventIds)
  {
    var names = new List<string>();
    foreach (var eventId in eventIds)
    {
      var name = $"$e{names.Count}";
      Add(command, name, eventId);
      names.Add(name);
    }

    return string.Join(", ", names);
  }

  private async Task MarkDeliveredAsync(
    SqliteConnection connection,
    SqliteTransaction transaction,
    string profileId,
    IReadOnlyList<string> eventIds,
    DateTimeOffset deliveredAt,
    CancellationToken cancellationToken)
  {
    if (eventIds.Count == 0)
    {
      return;
    }

    await using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText =
      $"""
      UPDATE room_event_targets
      SET delivered_at = COALESCE(delivered_at, $deliveredAt)
      WHERE profile_id = $profileId
        AND event_id IN ({AddEventIds(command, eventIds)});
      """;
    Add(command, "$profileId", profileId);
    Add(command, "$deliveredAt", Format(deliveredAt));
    await command.ExecuteNonQueryAsync(cancellationToken);
  }

  private static RoomEvent MarkDelivered(
    RoomEvent roomEvent,
    string profileId,
    DateTimeOffset deliveredAt)
  {
    return roomEvent with
    {
      Targets = roomEvent.Targets
        .Select(target =>
          target.ProfileId == profileId && target.DeliveredAt is null
            ? target with { DeliveredAt = deliveredAt }
            : target)
        .ToArray()
    };
  }

  private static async Task<IdempotentEvent?> FindIdempotentAsync(
    SqliteConnection connection,
    SqliteTransaction transaction,
    string scope,
    string clientMessageId,
    CancellationToken cancellationToken)
  {
    await using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText =
      """
      SELECT event_id, seq, payload_hash
      FROM room_events
      WHERE idempotency_scope = $scope
        AND client_message_id = $clientMessageId;
      """;
    Add(command, "$scope", scope);
    Add(command, "$clientMessageId", clientMessageId);
    await using var reader = await command.ExecuteReaderAsync(cancellationToken);
    return await reader.ReadAsync(cancellationToken)
      ? new IdempotentEvent(
        reader.GetString(0),
        reader.GetInt64(1),
        reader.GetString(2))
      : null;
  }

  private IReadOnlyList<RoomAttachmentInput> Validate(RoomSendInput input)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(input.ClientMessageId);
    ArgumentException.ThrowIfNullOrWhiteSpace(input.AuthorKind);
    ArgumentException.ThrowIfNullOrWhiteSpace(input.AuthorName);
    ArgumentException.ThrowIfNullOrWhiteSpace(input.AuthorAccent);
    ArgumentException.ThrowIfNullOrWhiteSpace(input.Kind);

    var attachments = _attachmentValidators.ValidateAll(input.Attachments);
    if (string.IsNullOrWhiteSpace(input.Body) &&
        !(input.Kind == RoomEventKinds.Message && attachments.Count > 0))
    {
      throw new ArgumentException(
        "Room message body cannot be empty unless attachments are provided.",
        nameof(input));
    }

    if (input.ClientMessageId.Length > 128)
    {
      throw new ArgumentException(
        "Client message ID cannot exceed 128 characters.",
        nameof(input));
    }

    if (input.Kind is not RoomEventKinds.Message and not RoomEventKinds.Ping)
    {
      throw new ArgumentException(
        "Room event kind must be message or ping.",
        nameof(input));
    }

    if (input.Body?.Length > 4 * 1024)
    {
      throw new ArgumentException(
        "Room message cannot exceed 4096 characters.",
        nameof(input));
    }

    if (input.Targets.Count > 8 ||
        input.Targets.Select(target => target.ProfileId).Distinct().Count() !=
        input.Targets.Count)
    {
      throw new ArgumentException(
        "Room message must contain at most 8 unique targets.",
        nameof(input));
    }

    if (input.Kind == RoomEventKinds.Ping && input.Targets.Count == 0)
    {
      throw new ArgumentException(
        "Ping events require at least one target.",
        nameof(input));
    }

    return attachments;
  }

  private static string HashPayload(
    RoomSendInput input,
    string normalizedBody,
    IReadOnlyList<RoomAttachmentInput> attachments)
  {
    var bytes = JsonSerializer.SerializeToUtf8Bytes(
      new
      {
        input.Kind,
        Body = normalizedBody,
        input.ReplyToEventId,
        Targets = input.Targets
          .OrderBy(target => target.ProfileId, StringComparer.Ordinal)
          .Select(target => target.ProfileId)
          .ToArray(),
        Attachments = attachments
          .Select(a => new
          {
            a.Type,
            a.Url,
            a.MimeType,
            a.Title,
            a.Provider,
            a.PreviewUrl,
            a.Width,
            a.Height,
            a.MetadataJson
          })
          .ToArray(),
        Framing = input.Framing is null
          ? null
          : new
          {
            input.Framing.SystemPrompt,
            input.Framing.Role,
            input.Framing.Instructions
          }
      });
    return Convert.ToHexString(SHA256.HashData(bytes));
  }

  private async Task<SqliteConnection> OpenAsync(
    CancellationToken cancellationToken)
  {
    var connection = new SqliteConnection(_connectionString);
    await connection.OpenAsync(cancellationToken);
    await ExecuteAsync(
      connection,
      null,
      "PRAGMA synchronous = NORMAL;",
      cancellationToken);
    return connection;
  }

  private static async Task ExecuteAsync(
    SqliteConnection connection,
    SqliteTransaction? transaction,
    string sql,
    CancellationToken cancellationToken,
    params (string Name, object? Value)[] parameters)
  {
    await using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = sql;
    foreach (var (name, value) in parameters)
    {
      Add(command, name, value);
    }
    await command.ExecuteNonQueryAsync(cancellationToken);
  }

  private static void Add(SqliteCommand command, string name, object? value)
  {
    command.Parameters.AddWithValue(name, value ?? DBNull.Value);
  }

  private static string Format(DateTimeOffset value)
  {
    return value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
  }

  private static DateTimeOffset Parse(string value)
  {
    return DateTimeOffset.Parse(value, CultureInfo.InvariantCulture);
  }

  private sealed record IdempotentEvent(
    string EventId,
    long Cursor,
    string PayloadHash);
}
