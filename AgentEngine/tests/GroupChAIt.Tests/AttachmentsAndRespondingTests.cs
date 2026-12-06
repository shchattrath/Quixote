using System.Net;
using System.Text;
using System.Text.Json;
using GroupChAIt.Core.Acp;
using GroupChAIt.Core.Media;
using GroupChAIt.Core.Profiles;
using GroupChAIt.Core.Protocol;
using GroupChAIt.Core.Rooms;
using GroupChAIt.Core.Transport;
using Microsoft.Data.Sqlite;

namespace GroupChAIt.Tests;

public sealed class AttachmentsAndRespondingTests : IDisposable
{
  private readonly string _tempDir = Path.Combine(
    Path.GetTempPath(),
    $"groupchait-attach-{Guid.NewGuid():N}");

  public void Dispose()
  {
    SqliteConnection.ClearAllPools();
    if (Directory.Exists(_tempDir))
    {
      Directory.Delete(_tempDir, recursive: true);
    }
  }

  [Fact]
  public async Task SqliteRoomRepository_PersistsAttachmentsAndEnforcesIdempotency()
  {
    var dbPath = Path.Combine(_tempDir, "room.db");
    var repo = new SqliteRoomRepository(dbPath);
    await repo.InitializeAsync();

    var gif = new RoomAttachmentInput(
      RoomAttachmentTypes.Gif,
      "https://media.giphy.com/media/abc/giphy.gif",
      "image/gif",
      "Ship it",
      "giphy",
      "https://media.giphy.com/media/abc/giphy_s.gif",
      320,
      240);

    // Attachment-only message (empty body) is allowed.
    var first = await repo.SendAsync(new RoomSendInput(
      "msg-1",
      "agent",
      "p1",
      "Architect",
      "#6366F1",
      null,
      RoomEventKinds.Message,
      "",
      null,
      [],
      [gif]));
    Assert.False(first.Duplicate);

    // Exact replay returns duplicate.
    var replay = await repo.SendAsync(new RoomSendInput(
      "msg-1",
      "agent",
      "p1",
      "Architect",
      "#6366F1",
      null,
      RoomEventKinds.Message,
      "",
      null,
      [],
      [gif]));
    Assert.True(replay.Duplicate);
    Assert.Equal(first.EventId, replay.EventId);

    // Different attachment under the same clientMessageId triggers conflict.
    var otherGif = gif with { Url = "https://media.giphy.com/media/xyz/giphy.gif" };
    await Assert.ThrowsAsync<RoomIdempotencyConflictException>(() =>
      repo.SendAsync(new RoomSendInput(
        "msg-1",
        "agent",
        "p1",
        "Architect",
        "#6366F1",
        null,
        RoomEventKinds.Message,
        "",
        null,
        [],
        [otherGif])));

    var recent = await repo.ListRecentAsync(10);
    Assert.Single(recent);
    Assert.NotNull(recent[0].Attachments);
    Assert.Single(recent[0].Attachments!);
    Assert.Equal("gif", recent[0].Attachments![0].Type);
    Assert.Equal("https://media.giphy.com/media/abc/giphy.gif", recent[0].Attachments![0].Url);
    Assert.Equal("giphy", recent[0].Attachments![0].Provider);
    Assert.Equal(320, recent[0].Attachments![0].Width);
  }

  [Fact]
  public void AttachmentValidatorRegistry_BlocksUntrustedHostsAndSupportsPluggableTypes()
  {
    var registry = AttachmentValidatorRegistry.Default;

    // Allowlisted HTTPS GIF passes.
    var valid = registry.ValidateAll([
      new RoomAttachmentInput("gif", "https://static.klipy.com/ii/123.gif")
    ]);
    Assert.Single(valid);
    Assert.Equal("image/gif", valid[0].MimeType);

    // Untrusted host, non-HTTPS, and javascript: are rejected.
    Assert.Throws<ArgumentException>(() => registry.ValidateAll([
      new RoomAttachmentInput("gif", "http://media.giphy.com/a.gif")
    ]));
    Assert.Throws<ArgumentException>(() => registry.ValidateAll([
      new RoomAttachmentInput("gif", "https://evil.example.com/a.gif")
    ]));
    Assert.Throws<ArgumentException>(() => registry.ValidateAll([
      new RoomAttachmentInput("gif", "javascript:alert(1)")
    ]));
    Assert.Throws<ArgumentException>(() => registry.ValidateAll([
      new RoomAttachmentInput("unknown", "https://media.giphy.com/a.gif")
    ]));

    // Pluggable future type registers cleanly without modifying core storage.
    var custom = new AttachmentValidatorRegistry([new GifAttachmentValidator(), new FakeCodeValidator()]);
    var code = custom.ValidateAll([
      new RoomAttachmentInput("code", "local://snippet/1", Title: "hello.cs")
    ]);
    Assert.Single(code);
    Assert.Equal("code", code[0].Type);
  }

  [Fact]
  public async Task KlipyAndGiphyProviders_ParseResponsesCleanly()
  {
    const string klipyJson = """
      {
        "data": {
          "data": [
            {
              "title": "celebrate",
              "file": {
                "md": { "gif": { "url": "https://static.klipy.com/md.gif", "width": 400, "height": 300 } },
                "sm": { "jpg": { "url": "https://static.klipy.com/sm.jpg", "width": 200, "height": 150 } }
              }
            }
          ]
        }
      }
      """;
    using var klipyHttp = new HttpClient(new StubHandler(klipyJson));
    var klipy = new KlipyGifProvider(klipyHttp, () => "test-key");
    var klipyItems = await klipy.SearchAsync("party", 3, CancellationToken.None);
    Assert.Single(klipyItems);
    Assert.Equal("https://static.klipy.com/md.gif", klipyItems[0].Url);
    Assert.Equal("https://static.klipy.com/sm.jpg", klipyItems[0].PreviewUrl);
    Assert.Equal(400, klipyItems[0].Width);

    const string giphyJson = """
      {
        "data": [
          {
            "title": "ship it",
            "images": {
              "fixed_height": { "url": "https://media.giphy.com/media/1/200.gif", "width": "356", "height": "200" },
              "fixed_height_still": { "url": "https://media.giphy.com/media/1/200_s.gif" }
            }
          }
        ]
      }
      """;
    using var giphyHttp = new HttpClient(new StubHandler(giphyJson));
    var giphy = new GiphyGifProvider(giphyHttp, () => "test-key");
    var giphyItems = await giphy.SearchAsync("ship", 3, CancellationToken.None);
    Assert.Single(giphyItems);
    Assert.Equal("https://media.giphy.com/media/1/200.gif", giphyItems[0].Url);
    Assert.Equal("https://media.giphy.com/media/1/200_s.gif", giphyItems[0].PreviewUrl);
    Assert.Equal(356, giphyItems[0].Width);
  }

  [Fact]
  public void RoomInputParser_ParsesGifCommands()
  {
    var send = Assert.IsType<ParsedGifCommand>(
      RoomInputParser.Parse("/gif ship it -- @Reviewer LGTM"));
    Assert.False(send.SearchOnly);
    Assert.Equal("ship it", send.Query);
    Assert.Equal("@Reviewer LGTM", send.Caption);
    Assert.Equal(["Reviewer"], send.MentionedHandles);

    var search = Assert.IsType<ParsedGifCommand>(
      RoomInputParser.Parse("/gif search mind blown"));
    Assert.True(search.SearchOnly);
    Assert.Equal("mind blown", search.Query);

    Assert.IsType<ParsedInvalidCommand>(RoomInputParser.Parse("/gif"));
    Assert.IsType<ParsedInvalidCommand>(RoomInputParser.Parse("/gif search"));
  }

  [Fact]
  public async Task PipeCommandHandler_HandlesGifAndSurfacesPreparingResponseState()
  {
    var dbPath = Path.Combine(_tempDir, "room-cmd.db");
    var rooms = new SqliteRoomRepository(dbPath);
    await rooms.InitializeAsync();
    var connections = new ProfileConnectionRegistry();
    var notifier = new RoomEventNotifier();
    var media = new MediaSearchRegistry([new FakeGifProvider()]);
    var handler = new ProfilePipeCommandHandler(connections, rooms, notifier, mediaSearch: media);

    var p1 = new AgentProfile("p1", "Architect", "#6366F1", "Prompt", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
    var p2 = new AgentProfile("p2", "Reviewer", "#10B981", "Prompt", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
    var c1 = new PipeConnectionInfo("c1", "copilot", "1.0.0", null);
    var c2 = new PipeConnectionInfo("c2", "copilot", "1.0.0", null);
    Assert.True(connections.TryReserve(p1, c1));
    Assert.True(connections.TryReserve(p2, c2));

    await handler.HandleAsync(c1, Cmd(new { input = "/join", cwd = _tempDir }), CancellationToken.None);
    await handler.HandleAsync(c2, Cmd(new { input = "/join", cwd = _tempDir }), CancellationToken.None);

    // /gif search returns candidates without posting.
    var searchRes = await handler.HandleAsync(c1, Cmd(new { input = "/gif search celebrate" }), CancellationToken.None);
    Assert.True(searchRes.Succeeded);
    Assert.Empty(await rooms.ListRecentAsync(10));

    // /gif <query> -- @Reviewer posts a GIF attachment targeted at Reviewer.
    var gifRes = await handler.HandleAsync(c1, Cmd(new { input = "/gif celebrate -- @Reviewer shipped!" }), CancellationToken.None);
    Assert.True(gifRes.Succeeded);
    var events = await rooms.ListRecentAsync(10);
    Assert.Single(events);
    Assert.Equal("@Reviewer shipped!", events[0].Body);
    Assert.Single(events[0].Attachments!);
    Assert.Single(events[0].Targets);
    Assert.Equal("p2", events[0].Targets[0].ProfileId);

    // Reviewer reads the new event -> marked as preparing a response.
    var read2 = await handler.HandleAsync(c2, Cmd(new { input = "/read 0" }), CancellationToken.None);
    Assert.True(read2.Succeeded);
    Assert.True(connections.IsResponding("p2"));

    // Architect reads and sees Reviewer in preppingResponse (no prompt rules needed).
    var read1 = await handler.HandleAsync(c1, Cmd(new { input = "/read 0" }), CancellationToken.None);
    Assert.True(read1.Succeeded);
    var prepping = read1.Payload!.Value.GetProperty("preppingResponse")
      .EnumerateArray()
      .Select(e => e.GetString()!)
      .ToArray();
    Assert.Equal(["Reviewer"], prepping);

    // When Reviewer reacts, its responding state clears immediately.
    var reactRes = await handler.HandleAsync(
      c2,
      Cmd(new { input = $"/react {events[0].EventId} 🎉" }),
      CancellationToken.None);
    Assert.True(reactRes.Succeeded);
    Assert.False(connections.IsResponding("p2"));
  }

  [Fact]
  public void RoomWakeCoordinator_IncludesPreparingResponseStateInWakePrompt()
  {
    var signals = new RoomSignalWriter(Path.Combine(_tempDir, "signals"));
    var connections = new ProfileConnectionRegistry();
    var p1 = new AgentProfile("p1", "Architect", "#6366F1", "Prompt", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
    var p2 = new AgentProfile("p2", "Reviewer", "#10B981", "Prompt", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
    var c1 = new PipeConnectionInfo("c1", "copilot", "1.0.0", null);
    var c2 = new PipeConnectionInfo("c2", "copilot", "1.0.0", null);
    connections.TryReserve(p1, c1);
    connections.TryReserve(p2, c2);
    connections.TryJoin(c1, _tempDir, "ready", 0);
    connections.TryJoin(c2, _tempDir, "ready", 0);
    connections.MarkResponding("p1");

    var acp = new FakeAcpWakeTarget(["p2"]);
    using var coordinator = new RoomWakeCoordinator(signals, connections, acp, () => TimeSpan.Zero);

    signals.Write(new RoomSignal(1, null, RoomEventKinds.Message, ["p2"], DateTimeOffset.UtcNow));

    Assert.Single(acp.Wakes);
    Assert.Contains("Currently preparing a response: Architect.", acp.Wakes[0].Prompt);
    Assert.True(connections.IsResponding("p2"));

    acp.RaiseIdle("p2");
    Assert.False(connections.IsResponding("p2"));
  }

  private static PipeCommand Cmd(object payload)
  {
    return new PipeCommand(
      Guid.NewGuid().ToString("N"),
      RoomToolNames.Command,
      JsonSerializer.SerializeToElement(payload, JsonSerializerOptions.Web));
  }

  private sealed class FakeCodeValidator : IAttachmentValidator
  {
    public string AttachmentType => "code";
    public RoomAttachmentInput ValidateAndNormalize(RoomAttachmentInput attachment) => attachment;
  }

  private sealed class FakeGifProvider : IMediaSearchProvider
  {
    public string ProviderId => "fake";
    public string AttachmentType => RoomAttachmentTypes.Gif;
    public string EnvVar => "FAKE_KEY";
    public bool IsConfigured => true;

    public Task<IReadOnlyList<MediaSearchItem>> SearchAsync(
      string query,
      int limit,
      CancellationToken cancellationToken)
    {
      IReadOnlyList<MediaSearchItem> items =
      [
        new MediaSearchItem(
          RoomAttachmentTypes.Gif,
          "https://media.giphy.com/media/fake1/giphy.gif",
          "image/gif",
          $"GIF for {query}",
          ProviderId,
          "https://media.giphy.com/media/fake1/giphy_s.gif",
          320,
          240)
      ];
      return Task.FromResult(items);
    }
  }

  private sealed class StubHandler(string json) : HttpMessageHandler
  {
    protected override Task<HttpResponseMessage> SendAsync(
      HttpRequestMessage request,
      CancellationToken cancellationToken)
    {
      return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
      {
        Content = new StringContent(json, Encoding.UTF8, "application/json")
      });
    }
  }

  private sealed class FakeAcpWakeTarget(IReadOnlyList<string> ready) : IAcpWakeTarget
  {
    public event Action<string>? SessionBecameIdle;
    public List<(string ProfileId, string Prompt)> Wakes { get; } = [];
    public IReadOnlyList<string> ListReadyProfileIds() => ready;
    public bool IsSessionWorking(string profileId) => false;

    public Task<bool> TryWakeAsync(
      string profileId,
      string prompt,
      CancellationToken cancellationToken = default)
    {
      cancellationToken.ThrowIfCancellationRequested();
      Wakes.Add((profileId, prompt));
      return Task.FromResult(true);
    }

    public void RaiseIdle(string profileId) => SessionBecameIdle?.Invoke(profileId);
  }
}
