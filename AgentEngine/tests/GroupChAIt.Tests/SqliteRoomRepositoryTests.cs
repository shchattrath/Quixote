using GroupChAIt.Core.Rooms;

namespace GroupChAIt.Tests;

public sealed class SqliteRoomRepositoryTests
{
  [Fact]
  public async Task Send_persists_event_and_targets_atomically()
  {
    await using var scope = await RoomTestScope.CreateAsync();

    var sent = await scope.Repository.SendAsync(
      Message(
        clientMessageId: "message-1",
        targets: [Target("profile-a"), Target("profile-b")]));

    var read = await scope.Repository.ReadAsync(
      null,
      0,
      50);

    var roomEvent = Assert.Single(read.Events);
    Assert.Equal(sent.EventId, roomEvent.EventId);
    Assert.Equal(sent.Cursor, roomEvent.Cursor);
    Assert.Equal(2, roomEvent.Targets.Count);
    Assert.All(
      roomEvent.Targets,
      target => Assert.Null(target.AcknowledgedAt));
  }

  [Fact]
  public async Task React_adds_toggles_and_batch_loads_reactions()
  {
    await using var scope = await RoomTestScope.CreateAsync();
    var first = await scope.Repository.SendAsync(
      Message("message-1", [Target("profile-a")]));
    var second = await scope.Repository.SendAsync(
      Message("message-2", [Target("profile-a")]));

    Assert.True((await scope.Repository.ReactAsync(
      first.EventId, "human", "You", "👍", toggle: true)).Added);
    await scope.Repository.ReactAsync(
      first.EventId, "profile-a", "A", "🎉", toggle: false);
    var again = await scope.Repository.ReactAsync(
      first.EventId, "profile-a", "A", "🎉", toggle: false);
    Assert.True(again.Added);

    var read = await scope.Repository.ReadAsync(null, 0, 50);
    Assert.Equal(["👍", "🎉"], read.Events[0].Reactions!.Select(r => r.Emoji));
    Assert.Empty(read.Events[1].Reactions!);

    var removed = await scope.Repository.ReactAsync(
      first.EventId, "human", "You", "👍", toggle: true);
    Assert.False(removed.Added);
    Assert.Single((await scope.Repository.ReadAsync(null, 0, 50)).Events[0].Reactions!);

    await Assert.ThrowsAsync<RoomUnknownEventException>(() =>
      scope.Repository.ReactAsync("nope", "human", "You", "👍", toggle: true));
    await Assert.ThrowsAsync<ArgumentException>(() =>
      scope.Repository.ReactAsync(second.EventId, "human", "You", "a b", toggle: true));
  }

  [Fact]
  public async Task Agent_reaction_acknowledges_its_pending_target()
  {
    await using var scope = await RoomTestScope.CreateAsync();
    var sent = await scope.Repository.SendAsync(
      Message("message-1", [Target("profile-a"), Target("profile-b")]));

    await scope.Repository.ReactAsync(
      sent.EventId, "profile-a", "A", "👍", toggle: false);

    var targets = (await scope.Repository.ReadAsync(null, 0, 50)).Events[0].Targets;
    var a = targets.Single(t => t.ProfileId == "profile-a");
    Assert.NotNull(a.AcknowledgedAt);
    Assert.NotNull(a.DeliveredAt);
    Assert.Null(targets.Single(t => t.ProfileId == "profile-b").AcknowledgedAt);
  }

  [Fact]
  public async Task Retrying_same_send_returns_original_event()
  {
    await using var scope = await RoomTestScope.CreateAsync();
    var input = Message(
      clientMessageId: "message-1",
      targets: [Target("profile-a")]);

    var first = await scope.Repository.SendAsync(input);
    var second = await scope.Repository.SendAsync(input);

    Assert.True(second.Duplicate);
    Assert.Equal(first.EventId, second.EventId);
    Assert.Equal(first.Cursor, second.Cursor);
    Assert.Single(
      (await scope.Repository.ReadAsync(null, 0, 50)).Events);
  }

  [Fact]
  public async Task Retrying_same_key_with_different_content_fails()
  {
    await using var scope = await RoomTestScope.CreateAsync();
    var input = Message(
      clientMessageId: "message-1",
      targets: [Target("profile-a")]);
    await scope.Repository.SendAsync(input);

    await Assert.ThrowsAsync<RoomIdempotencyConflictException>(() =>
      scope.Repository.SendAsync(input with { Body = "different" }));
  }

  [Fact]
  public async Task Read_separates_new_events_and_pending_targets()
  {
    await using var scope = await RoomTestScope.CreateAsync();
    var first = await scope.Repository.SendAsync(
      Message(
        clientMessageId: "message-1",
        targets: [Target("profile-a")]));
    var second = await scope.Repository.SendAsync(
      Message(
        clientMessageId: "message-2",
        targets: [Target("profile-b")]));

    var read = await scope.Repository.ReadAsync(
      "profile-a",
      first.Cursor,
      50);

    Assert.Equal(second.EventId, Assert.Single(read.Events).EventId);
    var pending = Assert.Single(read.Pending);
    Assert.Equal(first.EventId, pending.EventId);
    Assert.NotNull(
      pending.Targets.Single(target => target.ProfileId == "profile-a")
        .DeliveredAt);
  }

  [Fact]
  public async Task Read_returns_targets_in_one_pass_and_does_not_repeat_events_as_pending()
  {
    await using var scope = await RoomTestScope.CreateAsync();
    var first = await scope.Repository.SendAsync(
      Message("message-1", [Target("profile-b"), Target("profile-a")]));
    var second = await scope.Repository.SendAsync(
      Message("message-2", [Target("profile-a")]));

    var read = await scope.Repository.ReadAsync("profile-a", 0, 50);

    Assert.Equal([first.EventId, second.EventId], read.Events.Select(e => e.EventId));
    Assert.Empty(read.Pending);
    Assert.Equal(
      ["profile-a", "profile-b"],
      read.Events[0].Targets.Select(target => target.ProfileId));
    Assert.All(
      read.Events,
      e => Assert.NotNull(e.Targets.Single(t => t.ProfileId == "profile-a").DeliveredAt));
    Assert.Null(
      read.Events[0].Targets.Single(t => t.ProfileId == "profile-b").DeliveredAt);

    var reread = await scope.Repository.ReadAsync("profile-a", second.Cursor, 50);
    Assert.Empty(reread.Events);
    Assert.Equal(
      [first.EventId, second.EventId],
      reread.Pending.Select(e => e.EventId));
  }

  [Fact]
  public async Task Cursor_is_stable_and_never_resets_on_empty_read()
  {
    await using var scope = await RoomTestScope.CreateAsync();
    var sent = await scope.Repository.SendAsync(
      Message(
        clientMessageId: "message-1",
        targets: []));

    var read = await scope.Repository.ReadAsync(
      null,
      sent.Cursor,
      50);

    Assert.Empty(read.Events);
    Assert.Equal(sent.Cursor, read.NextCursor);
  }

  [Fact]
  public async Task Only_a_target_can_acknowledge_and_duplicate_ack_is_stable()
  {
    await using var scope = await RoomTestScope.CreateAsync();
    var sent = await scope.Repository.SendAsync(
      Message(
        clientMessageId: "message-1",
        targets: [Target("profile-a")]));

    await Assert.ThrowsAsync<RoomNotTargetException>(() =>
      scope.Repository.AcknowledgeAsync(
        sent.EventId,
        "profile-b",
        null));

    var first = await scope.Repository.AcknowledgeAsync(
      sent.EventId,
      "profile-a",
      "handled");
    var second = await scope.Repository.AcknowledgeAsync(
      sent.EventId,
      "profile-a",
      "ignored");

    Assert.False(first.Duplicate);
    Assert.True(second.Duplicate);
    Assert.Equal(first.AcknowledgedAt, second.AcknowledgedAt);
    Assert.Empty(
      (await scope.Repository.ReadAsync("profile-a", 0, 50)).Pending);
  }

  [Fact]
  public async Task Unknown_event_ack_has_an_explicit_error()
  {
    await using var scope = await RoomTestScope.CreateAsync();

    await Assert.ThrowsAsync<RoomUnknownEventException>(() =>
      scope.Repository.AcknowledgeAsync(
        "missing-event",
        "profile-a",
        null));
  }

  [Fact]
  public async Task Ping_requires_at_least_one_target()
  {
    await using var scope = await RoomTestScope.CreateAsync();

    await Assert.ThrowsAsync<ArgumentException>(() =>
      scope.Repository.SendAsync(
        Message(
          clientMessageId: "ping-1",
          targets: [],
          kind: RoomEventKinds.Ping)));
  }

  [Fact]
  public async Task Notifier_releases_waiters_immediately_after_send()
  {
    await using var scope = await RoomTestScope.CreateAsync();
    var observed = scope.Notifier.Version;
    var waiting = scope.Notifier.WaitForChangeAsync(
      observed,
      TimeSpan.FromSeconds(2),
      CancellationToken.None);

    var startedAt = DateTimeOffset.UtcNow;
    await scope.Repository.SendAsync(
      Message(
        clientMessageId: "message-1",
        targets: [Target("profile-a")]));
    scope.Notifier.Pulse();

    Assert.True(await waiting);
    Assert.True(
      DateTimeOffset.UtcNow - startedAt < TimeSpan.FromSeconds(1));
  }

  [Fact]
  public async Task Notes_upsert_case_insensitively_delete_and_survive_restart()
  {
    await using var scope = await RoomTestScope.CreateAsync();
    await scope.Repository.SetNoteAsync("Plan", "v1", "Ada");
    var updated = await scope.Repository.SetNoteAsync("plan", "v2", "Bo");
    await scope.Repository.SetNoteAsync("api", "REST", "Ada");

    var reopened = new SqliteRoomRepository(Path.Combine(scope.Directory, "room.db"));
    await reopened.InitializeAsync();
    var notes = await reopened.ListNotesAsync();

    Assert.Equal(["api", "plan"], notes.Select(n => n.Key));
    var plan = notes.Single(n => n.Key == "plan");
    Assert.Equal("v2", plan.Content);
    Assert.Equal("Bo", plan.AuthorName);
    Assert.Equal(updated.UpdatedAt.ToUnixTimeMilliseconds(), plan.UpdatedAt.ToUnixTimeMilliseconds());

    Assert.True(await reopened.DeleteNoteAsync("PLAN"));
    Assert.False(await reopened.DeleteNoteAsync("plan"));
    Assert.Equal("api", Assert.Single(await reopened.ListNotesAsync()).Key);
  }

  [Theory]
  [InlineData("", "text")]
  [InlineData("has space", "text")]
  [InlineData("bad.key", "text")]
  [InlineData("k", "")]
  [InlineData("k", "   ")]
  public async Task Notes_reject_invalid_key_or_content(string key, string content)
  {
    await using var scope = await RoomTestScope.CreateAsync();

    await Assert.ThrowsAsync<ArgumentException>(() =>
      scope.Repository.SetNoteAsync(key, content, "Ada"));
  }

  [Fact]
  public async Task Notes_enforce_length_limits()
  {
    await using var scope = await RoomTestScope.CreateAsync();

    await scope.Repository.SetNoteAsync(new string('k', 64), new string('c', 2048), "Ada");
    await Assert.ThrowsAsync<ArgumentException>(() =>
      scope.Repository.SetNoteAsync(new string('k', 65), "x", "Ada"));
    await Assert.ThrowsAsync<ArgumentException>(() =>
      scope.Repository.SetNoteAsync("k", new string('c', 2049), "Ada"));
  }

  private static RoomSendInput Message(
    string clientMessageId,
    IReadOnlyList<RoomTargetInput> targets,
    string kind = RoomEventKinds.Message)
  {
    return new RoomSendInput(
      clientMessageId,
      "agent",
      "author-profile",
      "Architect",
      "#29C7D8",
      @"C:\src\example",
      kind,
      "Room message",
      null,
      targets);
  }

  private static RoomTargetInput Target(string profileId)
  {
    return new RoomTargetInput(profileId, profileId, "#8A72FF");
  }

  private sealed class RoomTestScope : IAsyncDisposable
  {
    private RoomTestScope(
      string directory,
      SqliteRoomRepository repository)
    {
      Directory = directory;
      Repository = repository;
    }

    public string Directory { get; }
    public SqliteRoomRepository Repository { get; }
    public RoomEventNotifier Notifier { get; } = new();

    public static async Task<RoomTestScope> CreateAsync()
    {
      var directory = Path.Combine(
        Path.GetTempPath(),
        "GroupChAIt.RoomTests",
        Guid.NewGuid().ToString("N"));
      var repository = new SqliteRoomRepository(
        Path.Combine(directory, "room.db"));
      await repository.InitializeAsync();
      return new RoomTestScope(directory, repository);
    }

    public ValueTask DisposeAsync()
    {
      Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
      System.IO.Directory.Delete(Directory, true);
      return ValueTask.CompletedTask;
    }
  }
}
