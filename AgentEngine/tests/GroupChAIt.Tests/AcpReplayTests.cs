using System.Net.Http.Json;
using System.Text.Json;
using GroupChAIt.Core.Acp;
using GroupChAIt.Core.Connections;
using GroupChAIt.Core.Media;
using GroupChAIt.Core.Profiles;
using GroupChAIt.Core.Protocol;
using GroupChAIt.Core.Rooms;
using GroupChAIt.Core.Transport;
using GroupChAIt.Core.Web;

namespace GroupChAIt.Tests;

public sealed class AcpReplayTests
{
  [Fact]
  public void TestModeDoesNotInstallExternalIntegrations()
  {
    var installs = 0;
    var bootstrapper = new ExternalIntegrationBootstrapper(
      enabled: false,
      installCopilotDoorbell: () => installs++);

    bootstrapper.Install();

    Assert.Equal(0, installs);
  }

  [Fact]
  public async Task ReplayRejectsUnexpectedCalls()
  {
    var transcript = new AcpReplayTranscript(
      "profile-1",
      "session-1",
      [
        new AcpReplayTurn(
          "expected prompt",
          [new AcpReplayMessageChunk("expected reply")])
      ]);
    var factory = new AcpReplaySessionRunnerFactory([transcript]);
    var runner = factory.Create(Launch("profile-1"));

    await runner.StartAsync(CancellationToken.None);

    var error = await Assert.ThrowsAsync<AcpReplayException>(
      () => runner.PromptAsync("unexpected prompt", CancellationToken.None));
    Assert.Contains("expected prompt", error.Message);
    Assert.Throws<AcpReplayException>(factory.AssertComplete);
  }

  [Fact]
  public async Task ReplayFactoryCanBindTranscriptToGeneratedProfile()
  {
    var factory = new AcpReplaySessionRunnerFactory(
      launch => new AcpReplayTranscript(
        launch.ProfileId,
        "generated-session",
        [
          new AcpReplayTurn(
            "expected prompt",
            [new AcpReplayMessageChunk("expected reply")])
        ]));
    var runner = factory.Create(Launch("generated-profile"));

    Assert.Equal(
      "generated-session",
      await runner.StartAsync(CancellationToken.None));
    Assert.Equal(
      "end_turn",
      await runner.PromptAsync("expected prompt", CancellationToken.None));

    factory.AssertComplete();
    Assert.Equal("generated-profile", Assert.Single(factory.Runners).ProfileId);
  }

  [Fact]
  public async Task ReplayCompletesRealRoomDeliveryThroughPipeToolsAndSse()
  {
    var root = Path.Combine(
      Path.GetTempPath(),
      "groupchait-replay-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(Path.Combine(root, "wwwroot"));
    var databasePath = Path.Combine(root, "room.db");
    var profiles = new SqliteProfileRepository(databasePath);
    var rooms = new SqliteRoomRepository(databasePath);
    await profiles.InitializeAsync();
    await rooms.InitializeAsync();
    var created = await profiles.CreateAsync(
      new ProfileInput("Ada", "#123456", "Replay assistant."));
    var profileId = created.Profile.Id;
    var connections = new ProfileConnectionRegistry();
    var notifier = new RoomEventNotifier();
    var signals = new RoomSignalWriter(Path.Combine(root, "signals"));
    var handler = new ProfilePipeCommandHandler(
      connections,
      rooms,
      notifier,
      signals,
      profiles: profiles);
    var handshake = new ProfileBridgeHandshakeValidator(profiles, connections);
    var accepted = await handshake.ValidateAsync(
      new BridgeHandshake(
        GroupChAItProtocol.Version,
        "copilot-cli",
        "1.0.0",
        null,
        created.RawToken),
      CancellationToken.None);
    var connection = new PipeConnectionInfo(
      accepted.ConnectionId!,
      "copilot-cli",
      "1.0.0",
      null);
    var configWriter =
      new CopilotConnectionConfigWriter(Path.Combine(root, "configs"));
    Directory.CreateDirectory(Path.Combine(root, "configs"));
    await File.WriteAllTextAsync(configWriter.GetPath(profileId), "{}");

    async Task ExecuteTool(
      string replayProfileId,
      AcpReplayToolInvocation invocation,
      CancellationToken cancellationToken)
    {
      Assert.Equal(profileId, replayProfileId);
      switch (invocation.Operation)
      {
        case "join":
        {
          var result = await handler.HandleAsync(
            connection,
            Command("groupchait", new { input = "/join", cwd = root }),
            cancellationToken);
          Assert.True(result.Succeeded);
          break;
        }
        case "complete-delivery":
        {
          var read = await handler.HandleAsync(
            connection,
            Command("groupchait", new { input = "/read" }),
            cancellationToken);
          Assert.True(read.Succeeded);
          var eventId = read.Payload!.Value
            .GetProperty("events")
            .EnumerateArray()
            .Where(item =>
              item.GetProperty("kind").GetString() == RoomEventKinds.Message &&
              item.GetProperty("authorProfileId").ValueKind != JsonValueKind.String)
            .Select(item => item.GetProperty("eventId").GetString())
            .LastOrDefault()
            ?? throw new InvalidOperationException("Replay did not receive a room event.");

          var ack = await handler.HandleAsync(
            connection,
            Command("groupchait", new { input = $"/ack {eventId}" }),
            cancellationToken);
          Assert.True(ack.Succeeded);
          var reply = await handler.HandleAsync(
            connection,
            Command(
              "groupchait",
              new
              {
                input = "Replay completed.",
                replyToEventId = eventId,
                clientMessageId = "replay-answer"
              }),
            cancellationToken);
          Assert.True(reply.Succeeded);
          break;
        }
        default:
          throw new AcpReplayException(
            $"Unexpected replay tool operation '{invocation.Operation}'.");
      }
    }

    var joinPrompt =
      $"Call the groupchait MCP tool with input '/join' and cwd '{root}', " +
      "then follow the returned personality instructions. Do not spawn subagents.";
    var transcript = new AcpReplayTranscript(
      profileId,
      "replay-session",
      [
        new AcpReplayTurn(
          joinPrompt,
          [
            new AcpReplaySessionEvent("assistant.turn_start"),
            new AcpReplayToolUpdate("join-tool", "Join room", "pending"),
            new AcpReplayToolInvocation("join-tool", "join"),
            new AcpReplayToolUpdate("join-tool", "Join room", "completed"),
            new AcpReplayMessageChunk("Joined."),
            new AcpReplaySessionEvent("assistant.idle")
          ]),
        new AcpReplayTurn(
          RoomWakeCoordinator.WakePrompt,
          [
            new AcpReplaySessionEvent("assistant.turn_start"),
            new AcpReplayToolUpdate("reply-tool", "Read and reply", "pending"),
            new AcpReplayToolInvocation("reply-tool", "complete-delivery"),
            new AcpReplayToolUpdate("reply-tool", "Read and reply", "completed"),
            new AcpReplayMessageChunk("Replay completed."),
            new AcpReplaySessionEvent("assistant.idle")
          ])
      ]);
    var replay = new AcpReplaySessionRunnerFactory([transcript], ExecuteTool);
    var acp = new AcpSessionManager(
      profiles,
      configWriter,
      runnerFactory: replay);
    var wake = new RoomWakeCoordinator(
      signals,
      connections,
      acp,
      () => TimeSpan.Zero);
    await using var server = new LocalWebApiServer(new LocalWebApiOptions(
      Path.Combine(root, "wwwroot"),
      profiles,
      rooms,
      connections,
      notifier,
      signals,
      configWriter,
      Path.Combine(root, "bridge.exe"),
      "replay-pipe",
      databasePath,
      Path.Combine(root, "extension.mjs"),
      Acp: acp));

    HttpClient? http = null;
    try
    {
      await acp.StartAsync(profileId, root, true);
      await WaitAsync(() =>
        connections.GetJoinedConnections().Any(item => item.Profile.Id == profileId) &&
        !acp.IsSessionWorking(profileId));
      server.Start();
      http = new HttpClient { BaseAddress = new Uri(server.BaseUrl!) };

      using var sse = await http.GetStreamAsync("/api/stream?agentIds=" + profileId);
      using var reader = new StreamReader(sse);
      var connected = await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5));
      Assert.StartsWith(": connected", connected);

      var sent = await http.PostAsJsonAsync(
        "/api/room/send",
        new
        {
          body = "Run the release gate.",
          clientMessageId = "golden-send",
          targetProfileIds = new[] { profileId }
        });
      sent.EnsureSuccessStatusCode();
      var sentJson = await sent.Content.ReadFromJsonAsync<JsonElement>();
      var deliveryId = sentJson.GetProperty("eventId").GetString()!;

      string sseTrace = "";
      while (!sseTrace.Contains("\"type\":\"acp\"", StringComparison.Ordinal))
      {
        var line = await reader.ReadLineAsync()
          .WaitAsync(TimeSpan.FromSeconds(10));
        if (line is null)
        {
          throw new InvalidOperationException("SSE stream ended before ACP replay completed.");
        }
        sseTrace += line + "\n";
      }

      await WaitAsync(() =>
        !acp.IsSessionWorking(profileId) &&
        Assert.Single(replay.Runners).Trace.Count(item =>
          item.Kind == "complete") == 2);
      var delivery = await http.GetFromJsonAsync<JsonElement>(
        $"/api/deliveries/{deliveryId}?agentId={profileId}");
      Assert.True(delivery.GetProperty("delivered").GetBoolean());
      Assert.True(delivery.GetProperty("acknowledged").GetBoolean());
      Assert.Equal(
        "Replay completed.",
        delivery.GetProperty("answer").GetString());
      replay.AssertComplete();
      var trace = Assert.Single(replay.Runners).Trace;
      Assert.Contains(trace, item => item.Kind == "tool-invoke" && item.Detail == "complete-delivery");
      Assert.Contains(trace, item => item.Kind == "complete" && item.Detail == "end_turn");
      Assert.DoesNotContain(
        trace,
        item => item.Kind.StartsWith("unexpected", StringComparison.Ordinal));
    }
    finally
    {
      http?.Dispose();
      wake.Dispose();
      await acp.DisposeAsync();
      Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
      if (Directory.Exists(root))
      {
        Directory.Delete(root, true);
      }
    }
  }

  private static AcpSessionLaunch Launch(string profileId) => new(
    profileId,
    Path.GetTempPath(),
    Path.Combine(Path.GetTempPath(), profileId + ".json"),
    AgentPermissionMode.Manual,
    _ => { },
    _ => { },
    _ => { },
    (_, _) => Task.FromResult<string?>(null),
    _ => { });

  private static PipeCommand Command(string name, object payload) =>
    new(
      Guid.NewGuid().ToString("N"),
      name,
      JsonSerializer.SerializeToElement(payload));

  private static async Task WaitAsync(Func<bool> condition)
  {
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    while (!condition())
    {
      await Task.Delay(10, timeout.Token);
    }
  }
}
