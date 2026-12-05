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
    var engine = CreateEngine();
    Assert.Equal(
      EngineCapabilities.Messaging |
      EngineCapabilities.DeliveryTracking |
      EngineCapabilities.Approvals |
      EngineCapabilities.ClearContext |
      EngineCapabilities.PromptOverrides |
      EngineCapabilities.LiveEvents |
      EngineCapabilities.RoomControl |
      EngineCapabilities.AgentLifecycle |
      EngineCapabilities.McpManagement,
      engine.Capabilities);
    Assert.Equal("groupchait", engine.EngineId);
    Assert.IsAssignableFrom<IEngineStateSnapshotProvider>(engine);
    Assert.IsAssignableFrom<IMcpManagementEngine>(engine);
  }

  [Fact]
  public async Task StateSnapshot_MapsStatusRosterAndLifecycleFromOneRequest()
  {
    _handler.Respond(HttpStatusCode.OK, """
      {
        "hostReady": true,
        "hostError": null,
        "roster": [{ "profileId": "agent-1", "name": "Ada" }],
        "profiles": [{
          "id": "agent-1", "displayName": "Ada", "accent": "#6366F1",
          "personalityPrompt": "base", "role": "worker", "allowAllActions": false,
          "quixoteFraming": null, "workingDirectory": "C:\\work"
        }],
        "acpSessions": [{
          "profileId": "agent-1", "status": "ready", "cwd": "C:\\work", "isWorking": false
        }]
      }
      """);
    IAgentEngine engine = CreateEngine();

    var snapshot = await engine.GetStateSnapshotAsync();

    Assert.True(snapshot.Status.IsAvailable);
    Assert.Equal([new EngineAgent("agent-1", "Ada")], snapshot.Agents);
    var detail = Assert.Single(snapshot.AgentDetails);
    Assert.Equal(AgentRuntimeState.Running, detail.RuntimeState);
    Assert.Equal("C:\\work", detail.WorkingDirectory);
    Assert.Equal("/api/state", Assert.Single(_handler.Requests).Uri.AbsolutePath);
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

    var settings = await Assert.ThrowsAsync<EngineException>(
      () => engine.UpdateSettingsAsync("worker-1", new AgentSettingsUpdate(Model: "x")));
    var prompt = await Assert.ThrowsAsync<EngineException>(
      () => engine.AnswerPromptAsync("worker-1", "prompt-1", new Dictionary<string, IReadOnlyList<string>>()));

    Assert.Equal(EngineErrorKind.Protocol, settings.Kind);
    Assert.Equal(EngineErrorKind.Protocol, prompt.Kind);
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

  private GroupChAItEngine CreateEngine() =>
    new(
      new HttpClient(_handler),
      new GroupChAItEngineOptions { BaseUrl = "http://127.0.0.1:5151/" });

  private sealed record CapturedRequest(HttpMethod Method, Uri Uri, string? Body);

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
        request.Content is null
          ? null
          : await request.Content.ReadAsStringAsync(cancellationToken)));
      return _responses.Dequeue()();
    }
  }
}
