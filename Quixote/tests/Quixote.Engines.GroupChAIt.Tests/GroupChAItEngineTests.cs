using System.Net;
using System.Text;
using System.Text.Json;
using Quixote.Engine;
using Quixote.Engines.GroupChAIt;

namespace Quixote.Engines.GroupChAIt.Tests;

public sealed class GroupChAItEngineTests
{
  private readonly FakeHandler _handler = new();

  [Fact]
  public void AdvertisesOnlyImplementedCapabilities()
  {
    Assert.Equal(
      EngineCapabilities.Messaging |
      EngineCapabilities.DeliveryTracking |
      EngineCapabilities.Approvals |
      EngineCapabilities.ClearContext |
      EngineCapabilities.PromptOverrides |
      EngineCapabilities.LiveEvents |
      EngineCapabilities.RoomControl |
      EngineCapabilities.AgentLifecycle |
      EngineCapabilities.McpManagement |
      EngineCapabilities.ModelSettings |
      EngineCapabilities.StateSnapshot,
      CreateEngine().Capabilities);
    Assert.Equal("groupchait", CreateEngine().EngineId);
  }

  [Fact]
  public async Task ListAgents_UsesConnectedRoster()
  {
    _handler.Respond(HttpStatusCode.OK, """
      {
        "hostReady": true,
        "hostError": null,
        "roster": [
          { "profileId": "worker 1", "name": "Ada" }
        ]
      }
      """);

    var agents = await CreateEngine().ListAgentsAsync();

    Assert.Equal([new EngineAgent("worker 1", "Ada")], agents);
    Assert.Equal("/api/state", Assert.Single(_handler.Requests).Uri.AbsolutePath);
  }

  [Fact]
  public async Task StateSnapshot_FetchesRosterLifecycleAndStatusInOneRequest()
  {
    _handler.Respond(HttpStatusCode.OK, """
      {
        "hostReady": true,
        "hostError": null,
        "roster": [
          { "profileId": "agent-1", "name": "Ada" }
        ],
        "profiles": [{
          "id": "agent-1", "displayName": "Ada", "accent": "#6366F1",
          "personalityPrompt": "base", "role": "worker", "allowAllActions": false,
          "quixoteFraming": null, "workingDirectory": "C:\\work",
          "model": "gpt-5.6-sol", "reasoningEffort": "high"
        }],
        "acpSessions": [
          {
            "profileId": "agent-1", "status": "ready", "cwd": "C:\\work", "isWorking": false,
            "pendingPermissionCount": 1,
            "permissions": [{
              "requestId": "permission-1", "toolCallId": "tool-1", "title": "Run command",
              "detail": "Review first", "requestedAt": "2026-01-01T00:00:00Z",
              "options": [{ "optionId": "allow", "name": "Allow", "kind": "allow_once" }]
            }]
          }
        ]
      }
      """);

    var snapshot = await ((IEngineStateSnapshot)CreateEngine()).GetStateSnapshotAsync();

    Assert.True(snapshot.Status.IsAvailable);
    Assert.Equal(new EngineAgent("agent-1", "Ada"), Assert.Single(snapshot.Agents));
    var detail = Assert.Single(snapshot.AgentDetails);
    Assert.Equal(AgentRuntimeState.Running, detail.RuntimeState);
    Assert.Equal("copilot", detail.Provider);
    Assert.Equal("gpt-5.6-sol", detail.Model);
    var approval = Assert.Single(snapshot.PendingByAgent["agent-1"].Approvals);
    Assert.Equal("permission-1", approval.RequestId);
    Assert.Equal("/api/state", Assert.Single(_handler.Requests).Uri.AbsolutePath);
  }

  [Fact]
  public async Task StateSnapshot_DistinguishesStartingHostFromUnavailableHost()
  {
    _handler.Respond(HttpStatusCode.OK, """
      {
        "hostReady": false,
        "hostError": null,
        "roster": [],
        "profiles": [],
        "acpSessions": []
      }
      """);
    _handler.Respond(HttpStatusCode.OK, """
      {
        "hostReady": false,
        "hostError": "The embedded host failed.",
        "roster": [],
        "profiles": [],
        "acpSessions": []
      }
      """);
    var engine = CreateEngine();

    var starting = await ((IEngineStateSnapshot)engine).GetStateSnapshotAsync();
    var unavailable = await ((IEngineStateSnapshot)engine).GetStateSnapshotAsync();

    Assert.False(starting.Status.IsAvailable);
    Assert.Null(starting.Status.Detail);
    Assert.False(unavailable.Status.IsAvailable);
    Assert.Equal("The embedded host failed.", unavailable.Status.Detail);
  }

  [Fact]
  public async Task StateSnapshot_ReportsHostLeadOnlineWithoutAcpSession()
  {
    _handler.Respond(HttpStatusCode.OK, """
      {
        "hostReady": true,
        "hostError": null,
        "roster": [
          { "profileId": "lead-1", "name": "Host" }
        ],
        "profiles": [{
          "id": "lead-1", "displayName": "Host", "accent": "#6366F1",
          "personalityPrompt": "lead", "role": "lead", "allowAllActions": false,
          "quixoteFraming": null, "workingDirectory": null
        }],
        "acpSessions": []
      }
      """);

    var snapshot = await ((IEngineStateSnapshot)CreateEngine()).GetStateSnapshotAsync();

    Assert.True(snapshot.Status.IsAvailable);
    Assert.Equal(
      AgentRuntimeState.Running,
      Assert.Single(snapshot.AgentDetails).RuntimeState);
  }

  [Fact]
  public async Task SendMessage_PostsRawTextRetryKeyTargetAndPerMessageFraming()
  {
    _handler.Respond(HttpStatusCode.OK, """{ "eventId": "event-1", "cursor": 9, "duplicate": false }""");
    var engine = CreateEngine();

    var first = await engine.SendMessageAsync(
      "worker-1",
      new AgentMessage(
        "Review the patch",
        "retry-1",
        new AgentFraming("Use the Quixote policy.", "Reviewer", "Run tests first.")));

    var request = Assert.Single(_handler.Requests);
    Assert.Equal("/api/room/send", request.Uri.AbsolutePath);
    using var body = JsonDocument.Parse(request.Body!);
    Assert.Equal("worker-1", body.RootElement.GetProperty("targetProfileIds")[0].GetString());
    Assert.Equal("retry-1", body.RootElement.GetProperty("clientMessageId").GetString());
    Assert.Equal("Review the patch", body.RootElement.GetProperty("body").GetString());
    Assert.Equal("Use the Quixote policy.",
      body.RootElement.GetProperty("framing").GetProperty("systemPrompt").GetString());
    Assert.Equal("event-1", first.MessageId);
  }

  [Fact]
  public async Task SendRoomMessage_PostsOneEventForAllRecipients()
  {
    _handler.Respond(HttpStatusCode.OK, """{ "eventId": "room-event", "cursor": 9, "duplicate": false }""");
    var engine = CreateEngine();

    var receipt = await ((IRoomControlEngine)engine).SendRoomMessageAsync(
      ["worker-1", "worker-2"],
      new AgentMessage(
        "Review the plan",
        "room-retry",
        new AgentFraming("Coordinate from Quixote.", "Lead", "Keep the room concise.")));

    var request = Assert.Single(_handler.Requests);
    Assert.Equal("/api/room/send", request.Uri.AbsolutePath);
    using var body = JsonDocument.Parse(request.Body!);
    Assert.Equal(["worker-1", "worker-2"],
      body.RootElement.GetProperty("targetProfileIds").EnumerateArray().Select(item => item.GetString()));
    Assert.Equal(2, receipt.Deliveries.Count);
    Assert.All(receipt.Deliveries, delivery => Assert.Equal("room-event", delivery.Id.Split("::", 2)[0]));
  }

  [Fact]
  public async Task SetAgentFraming_UsesPersistentEndpoint()
  {
    _handler.Respond(HttpStatusCode.OK, """{ "framing": { "systemPrompt": "policy" } }""");

    await CreateEngine().SetAgentFramingAsync(
      "worker 1",
      new AgentFraming("policy", "Reviewer", "Run tests."));

    var request = Assert.Single(_handler.Requests);
    Assert.Equal(HttpMethod.Put, request.Method);
    Assert.Equal("/api/profiles/worker%201/framing", request.Uri.AbsolutePath);
    Assert.Equal(
      """{"systemPrompt":"policy","role":"Reviewer","instructions":"Run tests."}""",
      request.Body);
  }

  [Fact]
  public async Task GetDelivery_UsesStableEndpointAndMapsCompletion()
  {
    _handler.Respond(HttpStatusCode.OK, """
      {
        "id": "event-1",
        "recipientAgentId": "worker 1",
        "delivered": true,
        "acknowledged": true,
        "answer": "Tests pass.",
        "sessionStatus": "error",
        "sessionIsWorking": true,
        "sessionError": "ignored stale state",
        "turnId": "wrong-turn"
      }
      """);

    var delivery = await CreateEngine().GetDeliveryAsync("worker 1", "event-1");

    Assert.Equal(DeliveryStatus.Completed, delivery.Status);
    Assert.Equal("Tests pass.", delivery.Answer);
    Assert.Null(delivery.TurnId);
    Assert.Null(delivery.Error);
    Assert.Equal(
      "/api/deliveries/event-1?agentId=worker%201",
      _handler.Requests[0].Uri.PathAndQuery);
  }

  [Fact]
  public async Task GetPending_MapsAcpPermissionsAsApprovals()
  {
    _handler.Respond(HttpStatusCode.OK, """
      {
        "profileId": "worker-1",
        "status": "ready",
        "cwd": "C:\\work",
        "isWorking": true,
        "error": null,
        "permissions": [{
          "requestId": "permission-1",
          "toolCallId": "tool-1",
          "title": "Run npm test",
          "detail": "cwd=C:\\work",
          "options": [{ "optionId": "yes", "name": "Allow once", "kind": "allow_once" }],
          "requestedAt": "2026-01-01T00:00:00Z"
        }]
      }
      """);

    var pending = await CreateEngine().GetPendingAsync("worker-1");

    Assert.Empty(pending.Prompts);
    var approval = Assert.Single(pending.Approvals);
    Assert.Equal("permission-1", approval.RequestId);
    Assert.Equal("Run npm test", approval.Command);
    Assert.Equal("C:\\work", approval.WorkingDirectory);
    Assert.Contains("\"requestId\":\"permission-1\"", approval.PermissionsJson);
  }

  [Fact]
  public async Task RespondToApproval_ChoosesAcpOptionAndPostsDecision()
  {
    _handler.Respond(HttpStatusCode.OK, """
      {
        "profileId": "worker-1",
        "status": "ready",
        "cwd": null,
        "isWorking": true,
        "error": null,
        "permissions": [{
          "requestId": "permission-1",
          "toolCallId": "tool-1",
          "title": "Run command",
          "detail": null,
          "options": [
            { "optionId": "no", "name": "Reject once", "kind": "reject_once" },
            { "optionId": "yes", "name": "Allow once", "kind": "allow_once" }
          ],
          "requestedAt": "2026-01-01T00:00:00Z"
        }]
      }
      """);
    _handler.Respond(HttpStatusCode.OK, """{ "profileId": "worker-1" }""");

    await CreateEngine().RespondToApprovalAsync("worker-1", "permission-1", ApprovalDecision.Accept);

    Assert.Equal(2, _handler.Requests.Count);
    Assert.Equal("/api/acp/worker-1/permission", _handler.Requests[1].Uri.AbsolutePath);
    using var body = JsonDocument.Parse(_handler.Requests[1].Body!);
    Assert.Equal("yes", body.RootElement.GetProperty("optionId").GetString());
  }

  [Fact]
  public async Task UnsupportedOperations_AreExplicit()
  {
    var engine = CreateEngine();

    var prompt = await Assert.ThrowsAsync<EngineException>(
      () => engine.AnswerPromptAsync("worker-1", "prompt-1", new Dictionary<string, IReadOnlyList<string>>()));

    Assert.Equal(EngineErrorKind.Protocol, prompt.Kind);
    Assert.Empty(_handler.Requests);
  }

  [Fact]
  public async Task UpdateSettings_PersistsCopilotModelAndReasoningEffort()
  {
    _handler.Respond(HttpStatusCode.OK, """
      {
        "id": "worker-1",
        "name": "Ada",
        "provider": "copilot",
        "model": "gpt-5.6-sol",
        "reasoningEffort": "high",
        "providerAccountId": null
      }
      """);

    var settings = await CreateEngine().UpdateSettingsAsync(
      "worker-1",
      new AgentSettingsUpdate(
        Provider: "copilot",
        Model: "gpt-5.6-sol",
        ReasoningEffort: "high"));

    Assert.Equal("copilot", settings.Provider);
    Assert.Equal("gpt-5.6-sol", settings.Model);
    Assert.Equal("high", settings.ReasoningEffort);
    var request = Assert.Single(_handler.Requests);
    Assert.Equal(HttpMethod.Put, request.Method);
    Assert.Equal("/api/profiles/worker-1/settings", request.Uri.AbsolutePath);
    using var body = JsonDocument.Parse(request.Body!);
    Assert.Equal("gpt-5.6-sol", body.RootElement.GetProperty("model").GetString());
    Assert.Equal("high", body.RootElement.GetProperty("reasoningEffort").GetString());
  }

  [Fact]
  public async Task UpdateSettings_RejectsNonCopilotProviderAndProviderAccount()
  {
    var engine = CreateEngine();

    await Assert.ThrowsAsync<ArgumentException>(
      () => engine.UpdateSettingsAsync(
        "worker-1",
        new AgentSettingsUpdate(Provider: "other")));
    await Assert.ThrowsAsync<ArgumentException>(
      () => engine.UpdateSettingsAsync(
        "worker-1",
        new AgentSettingsUpdate(ProviderAccountId: "account-1")));
    Assert.Empty(_handler.Requests);
  }

  [Fact]
  public async Task ClearContext_UsesNewSessionEndpoint()
  {
    _handler.Respond(HttpStatusCode.OK, """{ "profileId": "worker-1", "status": "ready" }""");

    await CreateEngine().ClearContextAsync("worker-1");

    var request = Assert.Single(_handler.Requests);
    Assert.Equal(HttpMethod.Post, request.Method);
    Assert.Equal("/api/acp/worker-1/clear-context", request.Uri.AbsolutePath);
  }

  [Fact]
  public async Task Errors_MapStatusProtocolAndConnectionFailures()
  {
    _handler.Respond(HttpStatusCode.Conflict, """{ "error": "Session is already running." }""");
    var conflict = await Assert.ThrowsAsync<EngineException>(() => CreateEngine().ListAgentsAsync());
    Assert.Equal(EngineErrorKind.Conflict, conflict.Kind);
    Assert.Contains("Session is already running.", conflict.Message);

    _handler.Respond(HttpStatusCode.OK, "not json");
    var protocol = await Assert.ThrowsAsync<EngineException>(() => CreateEngine().ListAgentsAsync());
    Assert.Equal(EngineErrorKind.Protocol, protocol.Kind);

    _handler.Throw(new HttpRequestException("refused"));
    var unavailable = await Assert.ThrowsAsync<EngineException>(() => CreateEngine().ListAgentsAsync());
    Assert.Equal(EngineErrorKind.Unavailable, unavailable.Kind);
  }

  [Fact]
  public void Options_RejectNonLoopbackEndpoints()
  {
    Assert.Throws<ArgumentException>(() =>
      new GroupChAItEngine(
        new HttpClient(_handler),
        new GroupChAItEngineOptions { BaseUrl = "http://192.168.1.10:5000" }));
  }

  [Fact]
  public void AdvertisesBackedTierOneCapabilities()
  {
    var capabilities = CreateEngine().Capabilities;

    Assert.True(capabilities.HasFlag(EngineCapabilities.LiveEvents));
    Assert.True(capabilities.HasFlag(EngineCapabilities.RoomControl));
    Assert.True(capabilities.HasFlag(EngineCapabilities.AgentLifecycle));
    Assert.True(capabilities.HasFlag(EngineCapabilities.McpManagement));
    Assert.True(capabilities.HasFlag(EngineCapabilities.StateSnapshot));
  }

  [Fact]
  public async Task WatchEvents_MapsSequencedSseAndReplayReset()
  {
    _handler.Respond(
      HttpStatusCode.OK,
      "event: reset\ndata: {\"type\":\"reset-required\",\"reason\":\"No replay\"}\n\n" +
      "id: 12\ndata: {\"type\":\"acp\",\"profileId\":\"agent-1\",\"sequence\":12}\n\n" +
      "id: 13\ndata: {\"type\":\"room\",\"sequence\":13}\n\n");
    var events = new List<EngineEvent>();

    await foreach (var item in CreateEngine().WatchEventsAsync(7, ["agent-1"]))
    {
      events.Add(item);
    }

    Assert.Collection(
      events,
      item => Assert.Equal(EngineEventKind.ResetRequired, item.Kind),
      item =>
      {
        Assert.Equal(EngineEventKind.PendingUpdated, item.Kind);
        Assert.Equal("agent-1", item.AgentId);
        Assert.Equal(12, item.Sequence);
      },
      item =>
      {
        Assert.Equal(EngineEventKind.RoomStateUpdated, item.Kind);
        Assert.Equal(13, item.Sequence);
      });
    var request = Assert.Single(_handler.Requests);
    Assert.Contains("resumeAfter=7", request.Uri.Query);
    Assert.Contains("agentIds=agent-1", request.Uri.Query);
    Assert.Equal("text/event-stream", request.Accept);
  }

  [Fact]
  public async Task RoomControl_UsesPauseAndCancelRoutes()
  {
    _handler.Respond(HttpStatusCode.OK, """{ "roomPaused": true }""");
    _handler.Respond(HttpStatusCode.OK, """{ "roomPaused": false }""");
    _handler.Respond(HttpStatusCode.OK, """{ "profileId": "agent-1", "status": "ready" }""");
    var engine = CreateEngine();

    var paused = await engine.GetRoomControlStateAsync();
    var resumed = await engine.SetRoomPausedAsync(false);
    await engine.CancelTurnAsync("agent-1", "delivery-1");

    Assert.True(paused.IsPaused);
    Assert.False(resumed.IsPaused);
    Assert.Collection(
      _handler.Requests,
      request => Assert.Equal("/api/room/pause", request.Uri.AbsolutePath),
      request =>
      {
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("""{"roomPaused":false}""", request.Body);
      },
      request => Assert.Equal("/api/acp/agent-1/cancel", request.Uri.AbsolutePath));
  }

  [Fact]
  public async Task Lifecycle_UsesProfilesAndAcpSessionState()
  {
    _handler.Respond(HttpStatusCode.OK, """
      {
        "hostReady": true,
        "roster": [],
        "profiles": [{
          "id": "agent-1", "displayName": "Ada", "accent": "#6366F1",
          "personalityPrompt": "base", "role": "worker", "allowAllActions": false,
          "quixoteFraming": { "systemPrompt": "lead", "role": "Worker", "instructions": null },
          "workingDirectory": "C:\\work"
        }],
        "acpSessions": [{ "profileId": "agent-1", "status": "ready", "cwd": "C:\\work", "isWorking": false }]
      }
      """);

    var agents = await CreateEngine().ListAgentDetailsAsync();

    var agent = Assert.Single(agents);
    Assert.Equal("agent-1", agent.Id);
    Assert.Equal(AgentRuntimeState.Running, agent.RuntimeState);
    Assert.Equal("C:\\work", agent.WorkingDirectory);
    Assert.Equal("worker", agent.Role);
  }

  [Fact]
  public async Task LifecycleCreateUpdateStartStopDelete_MapToExistingApi()
  {
    var profile = """
      {
        "id": "agent-1", "displayName": "Ada", "accent": "#6366F1",
        "personalityPrompt": "base", "role": "worker", "allowAllActions": false,
        "quixoteFraming": null, "workingDirectory": "C:\\work"
      }
      """;
    _handler.Respond(HttpStatusCode.Created, $"{{ \"profile\": {profile} }}");
    _handler.Respond(HttpStatusCode.OK, """{ "framing": { "systemPrompt": "lead" } }""");
    _handler.Respond(HttpStatusCode.OK, $$"""
      {
        "hostReady": true,
        "roster": [],
        "profiles": [{{profile}}],
        "acpSessions": []
      }
      """);
    _handler.Respond(HttpStatusCode.OK, $"{{ \"profile\": {profile} }}");
    _handler.Respond(HttpStatusCode.OK, $$"""
      {
        "hostReady": true,
        "roster": [],
        "profiles": [{{profile}}],
        "acpSessions": []
      }
      """);
    _handler.Respond(
      HttpStatusCode.OK,
      """{ "profileId": "agent-1", "status": "ready", "cwd": "C:\\work", "isWorking": false, "permissions": [] }""");
    _handler.Respond(HttpStatusCode.OK, $$"""
      {
        "hostReady": true,
        "roster": [],
        "profiles": [{{profile}}],
        "acpSessions": []
      }
      """);
    _handler.Respond(
      HttpStatusCode.OK,
      """{ "profileId": "agent-1", "status": "stopped", "cwd": "C:\\work", "isWorking": false, "permissions": [] }""");
    _handler.Respond(HttpStatusCode.OK, """{ "deleted": true }""");
    var engine = CreateEngine();

    await engine.CreateAgentAsync(
      new AgentCreateRequest("Ada", @"C:\work", framing: new AgentFraming("lead")));
    await engine.UpdateAgentAsync("agent-1", new AgentUpdateRequest(Name: "Ada"));
    await engine.StartAgentAsync("agent-1");
    await engine.StopAgentAsync("agent-1");
    await engine.DeleteAgentAsync("agent-1");

    Assert.Equal(
      ["/api/profiles", "/api/profiles/agent-1/framing", "/api/state",
        "/api/profiles/agent-1", "/api/state", "/api/acp/agent-1/start",
        "/api/state", "/api/acp/agent-1/stop",
        "/api/profiles/agent-1"],
      _handler.Requests.Select(request => request.Uri.AbsolutePath));
  }

  [Fact]
  public async Task LifecycleRejectsUnsupportedProvider()
  {
    var error = await Assert.ThrowsAsync<ArgumentException>(() =>
      CreateEngine().CreateAgentAsync(new AgentCreateRequest("Ada", provider: "unknown")));

    Assert.Contains("antigravity", error.Message);
    Assert.Empty(_handler.Requests);
  }

  [Fact]
  public async Task McpManagerMapsDescriptionsLogosAssignmentsAndSecretNamesOnly()
  {
    _handler.Respond(HttpStatusCode.OK, """
      [{
        "id":"github","name":"GitHub","description":"Repository tools",
        "logoUrl":"https://example.test/github.svg","type":"http","enabled":true,
        "agentIds":["agent-1"],"command":null,"url":"https://mcp.example.test",
        "argumentCount":0,"environmentVariableNames":["GITHUB_TOKEN"],
        "headerNames":["Authorization"]
      }]
      """);

    IMcpManagementEngine mcp = CreateEngine();
    var server = Assert.Single(await mcp.ListMcpServersAsync());

    Assert.Equal("GitHub", server.Name);
    Assert.Equal("Repository tools", server.Description);
    Assert.Equal("https://example.test/github.svg", server.LogoUrl);
    Assert.Equal(["agent-1"], server.AgentIds);
    Assert.Equal(["GITHUB_TOKEN"], server.EnvironmentVariableNames);
    Assert.DoesNotContain("secret", JsonSerializer.Serialize(server));
    Assert.Equal("/api/mcp/servers", _handler.Requests[0].Uri.AbsolutePath);
  }

  [Fact]
  public async Task McpManagerCanSaveAndDeleteAConfiguration()
  {
    _handler.Respond(HttpStatusCode.OK, """
      {
        "id":"github","name":"GitHub","description":"Repository tools",
        "logoUrl":"https://example.test/github.svg","type":"http","enabled":true,
        "agentIds":["agent-1"],"command":null,"url":"https://mcp.example.test",
        "argumentCount":0,"environmentVariableNames":["TOKEN"],"headerNames":[]
      }
      """);
    _handler.Respond(HttpStatusCode.OK, """{ "deleted": true }""");
    var engine = CreateEngine();

    var saved = await engine.UpsertMcpServerAsync(new McpServerUpdate(
      "github",
      "GitHub",
      "Repository tools",
      "https://example.test/github.svg",
      "http",
      true,
      ["agent-1"],
      Url: "https://mcp.example.test",
      Environment: new Dictionary<string, string> { ["TOKEN"] = "secret" }));
    await engine.DeleteMcpServerAsync("github");

    Assert.Equal("github", saved.Id);
    Assert.Equal("/api/mcp/servers/github", _handler.Requests[0].Uri.AbsolutePath);
    Assert.Contains("\"TOKEN\":\"secret\"", _handler.Requests[0].Body);
    Assert.Equal(HttpMethod.Delete, _handler.Requests[1].Method);
  }

  [Fact]
  public async Task McpManagerForwardsLocalArgsAndPreservesNullWhenOmitted()
  {
    _handler.Respond(HttpStatusCode.OK, """
      {
        "id":"fs","name":"Filesystem","description":"Local files",
        "logoUrl":null,"type":"local","enabled":true,
        "agentIds":["host"],"command":"npx","url":null,
        "argumentCount":2,"environmentVariableNames":[],"headerNames":[]
      }
      """);
    _handler.Respond(HttpStatusCode.OK, """
      {
        "id":"fs","name":"Filesystem","description":"Local files",
        "logoUrl":null,"type":"local","enabled":false,
        "agentIds":["host"],"command":"npx","url":null,
        "argumentCount":2,"environmentVariableNames":[],"headerNames":[]
      }
      """);
    var engine = CreateEngine();

    var created = await engine.UpsertMcpServerAsync(new McpServerUpdate(
      "fs",
      "Filesystem",
      "Local files",
      null,
      "local",
      true,
      ["host"],
      Command: "npx",
      Args: ["-y", "@modelcontextprotocol/server-filesystem"]));
    var toggled = await engine.UpsertMcpServerAsync(new McpServerUpdate(
      "fs",
      "Filesystem",
      "Local files",
      null,
      "local",
      false,
      ["host"],
      Command: "npx",
      Args: null));

    Assert.Equal(2, created.ArgumentCount);
    Assert.Equal(2, toggled.ArgumentCount);
    Assert.Contains("\"args\":[\"-y\",\"@modelcontextprotocol/server-filesystem\"]", _handler.Requests[0].Body);
    Assert.Contains("\"args\":null", _handler.Requests[1].Body);
  }

  private GroupChAItEngine CreateEngine() =>
    new(
      new HttpClient(_handler),
      new GroupChAItEngineOptions { BaseUrl = "http://127.0.0.1:5151/" });

  private sealed record CapturedRequest(HttpMethod Method, Uri Uri, string? Accept, string? Body);

  private sealed class FakeHandler : HttpMessageHandler
  {
    private readonly Queue<Func<HttpResponseMessage>> _responses = new();

    public List<CapturedRequest> Requests { get; } = [];

    public void Respond(HttpStatusCode status, string body) =>
      _responses.Enqueue(() => new HttpResponseMessage(status)
      {
        Content = new StringContent(body, Encoding.UTF8, "application/json")
      });

    public void Throw(Exception exception) => _responses.Enqueue(() => throw exception);

    protected override async Task<HttpResponseMessage> SendAsync(
      HttpRequestMessage request,
      CancellationToken cancellationToken)
    {
      Requests.Add(new CapturedRequest(
        request.Method,
        request.RequestUri!,
        request.Headers.Accept.SingleOrDefault()?.MediaType,
        request.Content is null
          ? null
          : await request.Content.ReadAsStringAsync(cancellationToken)));
      return _responses.Dequeue()();
    }
  }
}
