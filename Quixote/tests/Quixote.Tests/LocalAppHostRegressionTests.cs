using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using GroupChAIt.Core.Acp;
using GroupChAIt.Core.Profiles;
using Quixote.Host;
using Quixote.ProductTesting;

namespace Quixote.Tests;

public sealed class LocalAppHostRegressionTests
{
  [Fact]
  public async Task Chat_UsesStableIdentity_EvenWhenWorkerIsNamedQuixote()
  {
    var options = QuixoteHostOptions.CreateIsolated(requireWebUi: false);
    Directory.CreateDirectory(options.AgentEngineDataDirectory);
    var profiles = new SqliteProfileRepository(Path.Combine(options.AgentEngineDataDirectory, "room.db"));
    await profiles.InitializeAsync();
    var worker = await profiles.CreateAsync(new ProfileInput("Quixote", "#535D4F", "Keep my settings"));
    string? assistantId = null;
    for (var attempt = 0; attempt < 2; attempt++)
    {
      await using var session = await QuixoteHostSession.StartAsync(
        options with { DeleteOwnedTempRootOnDispose = attempt == 1 });
      using var http = new HttpClient { BaseAddress = new Uri(session.WebUiUrl) };
      using var state = JsonDocument.Parse(await http.GetStringAsync("/api/state"));
      var assistant = Assert.Single(state.RootElement.GetProperty("agents").EnumerateArray());
      Assert.Equal("Quixote", assistant.GetProperty("name").GetString());
      var id = assistant.GetProperty("id").GetString();
      Assert.NotEqual(worker.Profile.Id, id);
      assistantId ??= id;
      Assert.Equal(assistantId, id);
      using var rejected = await http.PostAsJsonAsync(
        "/api/messages", new { agentId = worker.Profile.Id, text = "wrong recipient" });
      Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
      Assert.Contains(await profiles.ListAsync(), profile =>
        profile.Id == worker.Profile.Id && profile.PersonalityPrompt == "Keep my settings");
    }
  }

  [Fact]
  public async Task RoomBroadcastEndpoint_IsUnavailable()
  {
    await using var session = await QuixoteHostSession.StartAsync(
      QuixoteHostOptions.CreateIsolated(requireWebUi: false));
    using var http = new HttpClient { BaseAddress = new Uri(session.WebUiUrl) };
    using var response = await http.PostAsJsonAsync(
      "/api/room/messages",
      new { agentIds = new[] { "coder", "writer" }, text = "broadcast" });

    Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    using var direct = await http.PostAsJsonAsync(
      "/api/messages", new { agentId = "coder", text = "wrong recipient" });
    Assert.Equal(HttpStatusCode.BadRequest, direct.StatusCode);
  }

  [Fact]
  public async Task EventStream_ForwardsLastEventId_AndCancelsCleanly()
  {
    await using var session = await QuixoteHostSession.StartAsync(
      QuixoteHostOptions.CreateIsolated(requireWebUi: false));
    using var http = new HttpClient { BaseAddress = new Uri(session.WebUiUrl) };
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    using var request = new HttpRequestMessage(HttpMethod.Get, "/api/events");
    request.Headers.TryAddWithoutValidation("Last-Event-ID", "17");

    using var response = await http.SendAsync(
      request,
      HttpCompletionOption.ResponseHeadersRead,
      timeout.Token);

    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
    await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
    using var reader = new StreamReader(stream);
    var block = await ReadSseBlockAsync(
      reader,
      data => data.Contains("\"kind\":\"ResetRequired\"", StringComparison.Ordinal),
      timeout.Token);

    Assert.Contains("\"kind\":\"ResetRequired\"", block, StringComparison.Ordinal);
    timeout.Cancel();
    response.Dispose();

    var teardown = await session.StopAsync();
    Assert.True(teardown.Succeeded);
    Assert.Empty(teardown.Errors);
    Assert.Empty(session.LifecycleErrors);
  }

  [Fact]
  public async Task State_TrimsDeliveryStates_WithRetainedMessages()
  {
    var options = QuixoteHostOptions.CreateIsolated(requireWebUi: false);
    await using var replay = new GoldenMessageReplay(
      ProductTestFixtures.GoldenMessage,
      options.AgentEngineDataDirectory,
      options.PipeName);
    options = options with { AcpSessionRunnerFactory = replay };
    await using var session = await QuixoteHostSession.StartAsync(options);
    using var http = new HttpClient { BaseAddress = new Uri(session.WebUiUrl) };

    using var initialState = JsonDocument.Parse(await http.GetStringAsync("/api/state"));
    var agent = initialState.RootElement
      .GetProperty("agents")
      .EnumerateArray()
      .Single(item => item.GetProperty("role").GetString() == "assistant");
    var agentId = agent
      .GetProperty("id")
      .GetString()!;
    var chatFraming = agent
      .GetProperty("framing");
    replay.SetWakePrompt(string.Join(
      "\n",
      chatFraming.GetProperty("systemPrompt").GetString(),
      $"Role: {chatFraming.GetProperty("role").GetString()}",
      $"Instructions: {chatFraming.GetProperty("instructions").GetString()}",
      "\n" + RoomWakeCoordinator.WakePrompt));

    for (var index = 0; index < 201; index++)
    {
      using var send = await http.PostAsJsonAsync(
        "/api/messages",
        new { agentId, text = $"message-{index}" });
      Assert.True(
        send.IsSuccessStatusCode,
        await send.Content.ReadAsStringAsync());

      if (index == 0)
      {
        await replay.WaitForJoinAsync(TimeSpan.FromSeconds(10));
        using var firstState = await http.GetAsync("/api/state");
        Assert.True(
          firstState.IsSuccessStatusCode,
          await firstState.Content.ReadAsStringAsync());
      }
    }

    using var state = JsonDocument.Parse(await http.GetStringAsync("/api/state"));
    var messages = state.RootElement.GetProperty("messages");
    var deliveries = state.RootElement.GetProperty("deliveryStates");
    Assert.Equal(200, messages.GetArrayLength());
    Assert.Equal(200, deliveries.GetArrayLength());

    var retainedDeliveryIds = messages.EnumerateArray()
      .SelectMany(message => message.GetProperty("deliveries").EnumerateArray())
      .Select(delivery => delivery.GetProperty("id").GetString()!)
      .Order()
      .ToArray();
    var deliveryStateIds = deliveries.EnumerateArray()
      .Select(delivery => delivery.GetProperty("id").GetString()!)
      .Order()
      .ToArray();
    Assert.Equal(retainedDeliveryIds, deliveryStateIds);
    Assert.Contains(
      messages.EnumerateArray(),
      message => message.GetProperty("text").GetString() == "message-200");
    Assert.DoesNotContain(
      messages.EnumerateArray(),
      message => message.GetProperty("text").GetString() == "message-0");
  }

  private static async Task<string> ReadSseBlockAsync(
    StreamReader reader,
    Func<string, bool> matches,
    CancellationToken token)
  {
    var block = new List<string>();
    while (true)
    {
      var line = await reader.ReadLineAsync(token);
      if (line is null)
      {
        throw new InvalidOperationException("SSE stream closed before the expected event.");
      }
      block.Add(line);
      if (matches(string.Join('\n', block)))
      {
        return string.Join('\n', block);
      }
    }
  }
}
