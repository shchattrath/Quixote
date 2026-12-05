using System.Net;
using System.Text;
using System.Text.Json;
using Quixote.Engine;
using Quixote.Engines.GroupChAIt;

namespace Quixote.Tests;

public sealed class GroupChAItTierOneEngineTests
{
  private readonly FakeHandler _handler = new();

  [Fact]
  public void AdvertisesBackedTierOneCapabilities()
  {
    var capabilities = CreateEngine().Capabilities;

    Assert.True(capabilities.HasFlag(EngineCapabilities.LiveEvents));
    Assert.True(capabilities.HasFlag(EngineCapabilities.RoomControl));
    Assert.True(capabilities.HasFlag(EngineCapabilities.AgentLifecycle));
    Assert.True(capabilities.HasFlag(EngineCapabilities.McpManagement));
    Assert.False(capabilities.HasFlag(EngineCapabilities.Marketplace));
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
  public async Task LifecycleRejectsUnsupportedModelFields()
  {
    var error = await Assert.ThrowsAsync<ArgumentException>(() =>
      CreateEngine().CreateAgentAsync(new AgentCreateRequest("Ada", model: "x")));

    Assert.Contains("provider/model", error.Message);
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

    var engine = Assert.IsAssignableFrom<IMcpManagementEngine>(CreateEngine());
    var server = Assert.Single(await engine.ListMcpServersAsync());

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
    var engine = Assert.IsAssignableFrom<IMcpManagementEngine>(CreateEngine());

    var saved = await engine.UpsertMcpServerAsync(new McpServerConfigurationUpdate(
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
    var engine = Assert.IsAssignableFrom<IMcpManagementEngine>(CreateEngine());

    var created = await engine.UpsertMcpServerAsync(new McpServerConfigurationUpdate(
      "fs",
      "Filesystem",
      "Local files",
      null,
      "local",
      true,
      ["host"],
      Command: "npx",
      Args: ["-y", "@modelcontextprotocol/server-filesystem"]));
    var toggled = await engine.UpsertMcpServerAsync(new McpServerConfigurationUpdate(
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

  private sealed record CapturedRequest(
    HttpMethod Method,
    Uri Uri,
    string? Accept,
    string? Body);

  private sealed class FakeHandler : HttpMessageHandler
  {
    private readonly Queue<Func<HttpResponseMessage>> _responses = new();
    public List<CapturedRequest> Requests { get; } = [];

    public void Respond(HttpStatusCode status, string body) =>
      _responses.Enqueue(() => new HttpResponseMessage(status)
      {
        Content = new StringContent(body, Encoding.UTF8, "application/json")
      });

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
