using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Quixote.Engine;
using Quixote.Engines.OpenBot;

namespace Quixote.Tests;

public sealed class OpenBotEngineTests : IDisposable
{
  private readonly string _automationDirectory =
    Path.Combine(Path.GetTempPath(), "quixote-tests", Guid.NewGuid().ToString("N"));

  private readonly FakeHandler _handler = new();

  public OpenBotEngineTests()
  {
    Directory.CreateDirectory(_automationDirectory);
    WriteAutomationFiles("http://127.0.0.1:4100\n", "secret-token\n");
  }

  public void Dispose()
  {
    Directory.Delete(_automationDirectory, recursive: true);
  }

  [Fact]
  public async Task SendMessage_PostsTextRetryKeyAndFramingWithBearerToken()
  {
    _handler.Respond(HttpStatusCode.Accepted, """
      { "messageId": "m-1", "deliveries": [{ "id": "d-1", "recipientAgentId": "agent 1", "status": "queued", "position": 2 }] }
      """);

    var framing = new AgentFraming("You are a reviewer.", Role: "reviewer", Instructions: "Be brief.");
    var receipt = await CreateEngine().SendMessageAsync(
      "agent 1",
      new AgentMessage("Run the tests", "retry-key-1", framing));

    var request = Assert.Single(_handler.Requests);
    Assert.Equal(HttpMethod.Post, request.Method);
    Assert.Equal("http://127.0.0.1:4100/v1/agents/agent%201/messages", request.Uri.AbsoluteUri);
    Assert.Equal("Bearer secret-token", request.Authorization);
    Assert.False(request.HasOrigin);
    Assert.Equal("application/json", request.ContentType);
    using var body = JsonDocument.Parse(request.Body!);
    Assert.Equal("Run the tests", body.RootElement.GetProperty("text").GetString());
    Assert.Equal("retry-key-1", body.RootElement.GetProperty("clientMessageId").GetString());
    var sentFraming = body.RootElement.GetProperty("framing");
    Assert.Equal("You are a reviewer.", sentFraming.GetProperty("systemPrompt").GetString());
    Assert.Equal("reviewer", sentFraming.GetProperty("role").GetString());
    Assert.Equal("Be brief.", sentFraming.GetProperty("instructions").GetString());

    Assert.Equal("m-1", receipt.MessageId);
    var delivery = Assert.Single(receipt.Deliveries);
    Assert.Equal(new DeliveryReceipt("d-1", "agent 1", DeliveryStatus.Queued, 2), delivery);
  }

  [Fact]
  public async Task SetAgentFraming_PutsSystemPromptRoleAndInstructions()
  {
    _handler.Respond(HttpStatusCode.OK, """{ "ok": true }""");

    await CreateEngine().SetAgentFramingAsync(
      "agent 1",
      new AgentFraming("System prompt", Role: "lead", Instructions: "Keep it short."));

    var request = Assert.Single(_handler.Requests);
    Assert.Equal(HttpMethod.Put, request.Method);
    Assert.Equal("http://127.0.0.1:4100/v1/agents/agent%201/framing", request.Uri.AbsoluteUri);
    Assert.Equal("""{"systemPrompt":"System prompt","role":"lead","instructions":"Keep it short."}""", request.Body);
  }

  [Fact]
  public async Task Requests_RereadEndpointAfterOpenBotRestarts()
  {
    _handler.Respond(HttpStatusCode.OK, "[]");
    _handler.Respond(HttpStatusCode.OK, "[]");
    var engine = CreateEngine();

    await engine.ListAgentsAsync();
    WriteAutomationFiles("http://127.0.0.1:4200", "rotated-token");
    await engine.ListAgentsAsync();

    Assert.Equal("http://127.0.0.1:4200/v1/agents", _handler.Requests[1].Uri.AbsoluteUri);
    Assert.Equal("Bearer rotated-token", _handler.Requests[1].Authorization);
  }

  [Theory]
  [InlineData("http://localhost:4100")]
  [InlineData("http://192.168.1.5:4100")]
  [InlineData("https://127.0.0.1:4100")]
  [InlineData("http://127.0.0.1")]
  [InlineData("http://user@127.0.0.1:4100")]
  public async Task NonLoopbackOrMalformedUrl_IsRefusedWithoutSendingToken(string url)
  {
    WriteAutomationFiles(url, "secret-token");

    var exception = await Assert.ThrowsAsync<EngineException>(() => CreateEngine().ListAgentsAsync());

    Assert.Equal(EngineErrorKind.Unavailable, exception.Kind);
    Assert.Empty(_handler.Requests);
  }

  [Fact]
  public async Task TokenWithEmbeddedNewline_IsRefused()
  {
    WriteAutomationFiles("http://127.0.0.1:4100", "abc\r\nX-Injected: 1");

    var exception = await Assert.ThrowsAsync<EngineException>(() => CreateEngine().ListAgentsAsync());

    Assert.Equal(EngineErrorKind.Unavailable, exception.Kind);
    Assert.Empty(_handler.Requests);
  }

  [Fact]
  public async Task WrongProtocolFile_IsRefusedWithoutSendingToken()
  {
    WriteAutomationFiles("http://127.0.0.1:4100", "secret-token", "legacy-v0");

    var exception = await Assert.ThrowsAsync<EngineException>(() => CreateEngine().ListAgentsAsync());

    Assert.Equal(EngineErrorKind.Unavailable, exception.Kind);
    Assert.Empty(_handler.Requests);
  }

  [Fact]
  public async Task GetStatus_ChecksV1StatusAndProtocol()
  {
    _handler.Respond(HttpStatusCode.OK, """
      { "protocol": "openbot-fork-bridge-v1", "engineId": "openbot", "available": true, "detail": null }
      """);

    var status = await CreateEngine().GetStatusAsync();

    Assert.True(status.IsAvailable);
    Assert.Equal("/v1/status", Assert.Single(_handler.Requests).Uri.AbsolutePath);
  }

  [Fact]
  public async Task GetStatus_ReportsUnavailableOnProtocolMismatch()
  {
    _handler.Respond(HttpStatusCode.OK, """
      { "protocol": "wrong-protocol", "engineId": "openbot", "available": true }
      """);

    var status = await CreateEngine().GetStatusAsync();

    Assert.False(status.IsAvailable);
    Assert.Contains("wrong-protocol", status.Detail);
  }

  [Fact]
  public async Task GetStatus_ReportsUnavailableWhenOpenBotIsNotListening()
  {
    File.Delete(Path.Combine(_automationDirectory, "url"));

    var status = await CreateEngine().GetStatusAsync();

    Assert.False(status.IsAvailable);
    Assert.Contains("Local scripts", status.Detail);
    Assert.Empty(_handler.Requests);
  }

  [Fact]
  public async Task ConnectionFailure_MapsToUnavailable()
  {
    _handler.Throw(new HttpRequestException("connection refused"));

    var exception = await Assert.ThrowsAsync<EngineException>(() => CreateEngine().ListAgentsAsync());

    Assert.Equal(EngineErrorKind.Unavailable, exception.Kind);
  }

  [Fact]
  public async Task RateLimit_SurfacesRetryAfter()
  {
    _handler.Respond(HttpStatusCode.TooManyRequests, "", response => response.Headers.RetryAfter =
      new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(90)));

    var exception = await Assert.ThrowsAsync<EngineException>(
      () => CreateEngine().SendMessageAsync("a", AgentMessage.Create("hi")));

    Assert.Equal(EngineErrorKind.RateLimited, exception.Kind);
    Assert.Equal(429, exception.StatusCode);
    Assert.Equal(TimeSpan.FromSeconds(90), exception.RetryAfter);
  }

  [Fact]
  public async Task Conflict_ParsesBridgeErrorEnvelope()
  {
    _handler.Respond(HttpStatusCode.Conflict, """
      { "error": { "code": "conflict", "message": "The agent is working.", "retryable": true, "retryAfterSeconds": 15 } }
      """);

    var exception = await Assert.ThrowsAsync<EngineException>(() => CreateEngine().ClearContextAsync("a"));

    Assert.Equal(EngineErrorKind.Conflict, exception.Kind);
    Assert.Contains("The agent is working.", exception.Message);
    Assert.Equal(TimeSpan.FromSeconds(15), exception.RetryAfter);
  }

  [Fact]
  public async Task OversizedBody_IsRejectedBeforeSending()
  {
    var text = new string('x', OpenBotEngine.MaxRequestBodyBytes);

    var exception = await Assert.ThrowsAsync<EngineException>(
      () => CreateEngine().SendMessageAsync("a", AgentMessage.Create(text)));

    Assert.Equal(EngineErrorKind.PayloadTooLarge, exception.Kind);
    Assert.Empty(_handler.Requests);
  }

  [Fact]
  public async Task GetPending_MapsBridgeV1PromptsApprovalsAndHandoffs()
  {
    _handler.Respond(HttpStatusCode.OK, """
      {
        "prompts": [
          { "requestId": "p-1", "requiresEngineUi": false, "questions": [
            { "id": "build", "header": "Build", "question": "Which build?", "options": [{ "label": "Debug", "description": "Use debug" }] },
            { "id": "note", "header": null, "question": "Anything else?", "options": null } ] },
          { "requestId": "p-2", "requiresEngineUi": true, "questions": [] }
        ],
        "approvals": [{ "requestId": "ap-1", "agentId": "a", "threadId": "t", "turnId": "u", "kind": "command",
          "command": "npm test", "workingDirectory": "C:\\work", "reason": "run tests", "grantRoot": null,
          "permissionsJson": "{\"network\":true}" }],
        "handoffs": [{ "requestId": "b-1", "kind": "browser-takeover" }]
      }
      """);

    var pending = await CreateEngine().GetPendingAsync("a");

    Assert.Equal(2, pending.Prompts.Count);
    var build = pending.Prompts[0].Questions[0];
    Assert.Equal("Debug", Assert.Single(build.Options!).Label);
    Assert.Null(pending.Prompts[0].Questions[1].Options);
    Assert.True(pending.Prompts[1].RequiresEngineUi);

    var approval = Assert.Single(pending.Approvals);
    Assert.Equal("npm test", approval.Command);
    Assert.Equal("C:\\work", approval.WorkingDirectory);
    Assert.Equal("""{"network":true}""", approval.PermissionsJson);

    Assert.Equal(new PendingHandoff("b-1", "browser-takeover"), Assert.Single(pending.Handoffs));
  }

  [Fact]
  public async Task AnswerPromptAndApproval_SendDocumentedBodies()
  {
    _handler.Respond(HttpStatusCode.OK, """{ "ok": true }""");
    _handler.Respond(HttpStatusCode.OK, """{ "ok": true }""");
    var engine = CreateEngine();

    await engine.AnswerPromptAsync("a", "p/1", new Dictionary<string, IReadOnlyList<string>> { ["choice"] = ["Monday", "Friday"] });
    await engine.RespondToApprovalAsync("a", "ap-1", ApprovalDecision.Decline);

    Assert.Equal("/v1/agents/a/prompts/p%2F1/answer", _handler.Requests[0].Uri.AbsolutePath);
    Assert.Equal("""{"answers":{"choice":["Monday","Friday"]}}""", _handler.Requests[0].Body);
    Assert.Equal("/v1/agents/a/approvals/ap-1/respond", _handler.Requests[1].Uri.AbsolutePath);
    Assert.Equal("""{"decision":"decline"}""", _handler.Requests[1].Body);
  }

  [Fact]
  public async Task UpdateSettings_SendsOnlyProvidedFields()
  {
    _handler.Respond(HttpStatusCode.OK, """
      { "id": "a", "name": "Ada", "provider": "claude", "model": "claude-opus-5-5", "reasoningEffort": "high", "providerAccountId": "default" }
      """);

    var settings = await CreateEngine().UpdateSettingsAsync("a", new AgentSettingsUpdate(Model: "claude-opus-5-5", ReasoningEffort: "high"));

    Assert.Equal("""{"model":"claude-opus-5-5","reasoningEffort":"high"}""", _handler.Requests[0].Body);
    Assert.Equal("claude", settings.Provider);
  }

  [Fact]
  public async Task WaitForDelivery_PollsUntilTerminal()
  {
    _handler.Respond(HttpStatusCode.OK, """{ "id": "d", "status": "running", "turnId": "t", "error": null, "answer": null }""");
    _handler.Respond(HttpStatusCode.OK, """{ "id": "d", "status": "completed", "turnId": "t", "error": null, "answer": "The tests pass." }""");

    var state = await CreateEngine().WaitForDeliveryAsync("a", "d", TimeSpan.FromMilliseconds(1));

    Assert.Equal(DeliveryStatus.Completed, state.Status);
    Assert.Equal("The tests pass.", state.Answer);
    Assert.Equal(2, _handler.Requests.Count);
  }

  [Fact]
  public async Task WatchEvents_AuthenticatesSubscribesAndParsesEventAndReset()
  {
    var port = FreeTcpPort();
    WriteAutomationFiles($"http://127.0.0.1:{port}", "stream-token");
    using var listener = new HttpListener();
    listener.Prefixes.Add($"http://127.0.0.1:{port}/");
    listener.Start();
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    var server = Task.Run(
      async () =>
      {
        var context = await listener.GetContextAsync().WaitAsync(timeout.Token);
        Assert.Equal("Bearer stream-token", context.Request.Headers["Authorization"]);
        Assert.False(context.Request.Headers.AllKeys.Contains("Origin"));
        Assert.Equal("/v1/events", context.Request.RawUrl);
        var webSocket = await context.AcceptWebSocketAsync(null);
        var subscribe = await ReceiveTextAsync(webSocket.WebSocket, timeout.Token);
        using var subscribeJson = JsonDocument.Parse(subscribe);
        Assert.Equal("subscribe", subscribeJson.RootElement.GetProperty("type").GetString());
        Assert.Equal(OpenBotAutomationLocator.ExpectedProtocol, subscribeJson.RootElement.GetProperty("protocol").GetString());
        Assert.Equal(12, subscribeJson.RootElement.GetProperty("resumeAfter").GetInt64());
        Assert.Equal("a", Assert.Single(subscribeJson.RootElement.GetProperty("agentIds").EnumerateArray()).GetString());
        await SendTextAsync(webSocket.WebSocket, """{ "type": "subscribed", "revision": "1", "lastSequence": 12 }""", timeout.Token);
        await SendTextAsync(
          webSocket.WebSocket,
          """{ "type": "event", "eventId": "event-13", "sequence": 13, "occurredAt": "2026-11-29T20:00:00Z", "kind": "delivery.changed", "agentId": "a", "data": { "deliveryId": "e-13", "status": "running" } }""",
          timeout.Token);
        await SendTextAsync(
          webSocket.WebSocket,
          """{ "type": "event", "eventId": "event-14", "sequence": 14, "occurredAt": "2026-11-29T20:00:01Z", "kind": "attention.changed", "agentId": "a", "data": { "prompts": [] } }""",
          timeout.Token);
        await SendTextAsync(
          webSocket.WebSocket,
          """{ "type": "event", "eventId": "event-15", "sequence": 15, "occurredAt": "2026-11-29T20:00:02Z", "kind": "agent.changed", "agentId": "a", "data": { "agentId": "a" } }""",
          timeout.Token);
        await SendTextAsync(
          webSocket.WebSocket,
          """{ "type": "reset", "reason": "history-expired" }""",
          timeout.Token);
        await webSocket.WebSocket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "done", timeout.Token);
      },
      timeout.Token);

    var notifications = new List<EngineEvent>();
    await foreach (var notification in CreateEngine().WatchEventsAsync(12, ["a"], timeout.Token))
    {
      notifications.Add(notification);
    }

    await server;
    Assert.Collection(
      notifications,
      eventNotification =>
      {
        Assert.Equal(EngineEventKind.DeliveryUpdated, eventNotification.Kind);
        Assert.Equal(13, eventNotification.Sequence);
        Assert.Equal("a", eventNotification.AgentId);
        Assert.Equal("e-13", eventNotification.DeliveryId);
        Assert.Equal(DeliveryStatus.Running, eventNotification.DeliveryStatus);
      },
      pending =>
      {
        Assert.Equal(EngineEventKind.PendingUpdated, pending.Kind);
        Assert.Equal(14, pending.Sequence);
        Assert.Equal("a", pending.AgentId);
      },
      agents =>
      {
        Assert.Equal(EngineEventKind.AgentsUpdated, agents.Kind);
        Assert.Equal(15, agents.Sequence);
        Assert.Equal("a", agents.AgentId);
      },
      reset =>
      {
        Assert.Equal(EngineEventKind.ResetRequired, reset.Kind);
        Assert.Equal("history-expired", reset.Reason);
      });
  }

  [Fact]
  public void Capabilities_AdvertiseLiveEventsButNotUnsupportedTier1Controls()
  {
    var capabilities = CreateEngine().Capabilities;

    Assert.IsAssignableFrom<IEngineEventStream>(CreateEngine());
    Assert.True(capabilities.HasFlag(EngineCapabilities.LiveEvents));
    Assert.True(capabilities.HasFlag(EngineCapabilities.Marketplace));
    Assert.False(capabilities.HasFlag(EngineCapabilities.RoomControl));
    Assert.False(capabilities.HasFlag(EngineCapabilities.AgentLifecycle));
    Assert.False(capabilities.HasFlag(EngineCapabilities.McpManagement));
  }

  [Fact]
  public async Task GetMarketplace_MapsRedactedCatalogAndInstalledServers()
  {
    _handler.Respond(HttpStatusCode.OK, """
      {
        "plugins": [{
          "slug": "example", "name": "Example", "tagline": "A safe app", "description": "Example plugin",
          "category": "developer-tools", "creatorName": "Acme", "iconUrl": null, "version": "1.0.0",
          "featured": true, "updatedAt": "2026-11-29", "websiteUrl": "https://example.test",
          "privacyPolicyUrl": null, "termsUrl": null, "installed": true, "enabled": false,
          "prompts": [{ "id": "hello", "text": "Say hello" }],
          "apps": [{ "id": "example-http", "name": "Example HTTP", "description": "HTTP app",
            "iconUrl": null, "transport": "http", "setup": ["Sign in"] }]
        }],
        "servers": [{ "id": "server-1", "name": "Example HTTP", "transport": "http",
          "enabled": false, "catalogSlug": "example" }]
      }
      """);

    var marketplace = await CreateEngine().GetMarketplaceAsync();

    Assert.Equal("/v1/marketplace", Assert.Single(_handler.Requests).Uri.AbsolutePath);
    var plugin = Assert.Single(marketplace.Plugins);
    Assert.Equal("example", plugin.Slug);
    Assert.True(plugin.Installed);
    Assert.Equal("Say hello", Assert.Single(plugin.Prompts).Text);
    Assert.Equal("Example HTTP", Assert.Single(plugin.Apps).Name);
    Assert.Equal("example", Assert.Single(marketplace.Servers).CatalogSlug);
  }

  private OpenBotEngine CreateEngine() =>
    new(
      new HttpClient(_handler),
      new OpenBotAutomationLocator(new OpenBotEngineOptions { AutomationDirectory = _automationDirectory }));

  private void WriteAutomationFiles(
    string url,
    string token,
    string protocol = OpenBotAutomationLocator.ExpectedProtocol)
  {
    File.WriteAllText(Path.Combine(_automationDirectory, "url"), url);
    File.WriteAllText(Path.Combine(_automationDirectory, "token"), token);
    File.WriteAllText(Path.Combine(_automationDirectory, "protocol"), protocol);
  }

  private sealed record CapturedRequest(
    HttpMethod Method,
    Uri Uri,
    string? Authorization,
    bool HasOrigin,
    string? ContentType,
    string? Body);

  private sealed class FakeHandler : HttpMessageHandler
  {
    private readonly Queue<Func<HttpResponseMessage>> _responses = new();

    public List<CapturedRequest> Requests { get; } = [];

    public void Respond(HttpStatusCode status, string body, Action<HttpResponseMessage>? configure = null) =>
      _responses.Enqueue(() =>
      {
        var response = new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        configure?.Invoke(response);
        return response;
      });

    public void Throw(Exception exception) => _responses.Enqueue(() => throw exception);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
      Requests.Add(new CapturedRequest(
        request.Method,
        request.RequestUri!,
        request.Headers.Authorization?.ToString(),
        request.Headers.Contains("Origin"),
        request.Content?.Headers.ContentType?.MediaType,
        request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken)));
      return _responses.Dequeue()();
    }
  }

  private static int FreeTcpPort()
  {
    var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    var port = ((IPEndPoint)listener.LocalEndpoint).Port;
    listener.Stop();
    return port;
  }

  private static async Task SendTextAsync(WebSocket socket, string text, CancellationToken cancellationToken)
  {
    var bytes = Encoding.UTF8.GetBytes(text);
    await socket.SendAsync(bytes, WebSocketMessageType.Text, true, cancellationToken);
  }

  private static async Task<string> ReceiveTextAsync(WebSocket socket, CancellationToken cancellationToken)
  {
    using var message = new MemoryStream();
    var buffer = new byte[4096];
    WebSocketReceiveResult result;
    do
    {
      result = await socket.ReceiveAsync(buffer, cancellationToken);
      message.Write(buffer, 0, result.Count);
    } while (!result.EndOfMessage);
    return Encoding.UTF8.GetString(message.ToArray());
  }
}
