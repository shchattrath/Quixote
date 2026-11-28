using System.Net;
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
  public async Task SendMessage_PostsTextAndRetryKeyWithBearerToken()
  {
    _handler.Respond(HttpStatusCode.Accepted, """
      { "messageId": "m-1", "deliveries": [{ "id": "d-1", "recipientAgentId": "agent 1", "status": "queued", "position": 2 }] }
      """);

    var receipt = await CreateEngine().SendMessageAsync("agent 1", new AgentMessage("Run the tests", "retry-key-1"));

    var request = Assert.Single(_handler.Requests);
    Assert.Equal(HttpMethod.Post, request.Method);
    Assert.Equal("http://127.0.0.1:4100/v1/agents/agent%201/messages", request.Uri.AbsoluteUri);
    Assert.Equal("Bearer secret-token", request.Authorization);
    Assert.False(request.HasOrigin);
    Assert.Equal("application/json", request.ContentType);
    using var body = JsonDocument.Parse(request.Body!);
    Assert.Equal("Run the tests", body.RootElement.GetProperty("text").GetString());
    Assert.Equal("retry-key-1", body.RootElement.GetProperty("clientMessageId").GetString());

    Assert.Equal("m-1", receipt.MessageId);
    var delivery = Assert.Single(receipt.Deliveries);
    Assert.Equal(new DeliveryReceipt("d-1", "agent 1", DeliveryStatus.Queued, 2), delivery);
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
  public async Task Conflict_IncludesOpenBotReason()
  {
    _handler.Respond(HttpStatusCode.Conflict, """{ "error": "The agent is working." }""");

    var exception = await Assert.ThrowsAsync<EngineException>(() => CreateEngine().ClearContextAsync("a"));

    Assert.Equal(EngineErrorKind.Conflict, exception.Kind);
    Assert.Contains("The agent is working.", exception.Message);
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
  public async Task GetPending_MapsPromptsApprovalsAndBrowserTakeovers()
  {
    _handler.Respond(HttpStatusCode.OK, """
      {
        "prompts": [
          { "requestId": "p-1", "requiresOpenBot": false, "questions": [
            { "id": "build", "header": "Build", "question": "Which build?", "options": [{ "label": "Debug", "description": "Use debug" }] },
            { "id": "note", "header": null, "question": "Anything else?", "options": null } ] },
          { "requestId": "p-2", "requiresOpenBot": true, "questions": [] }
        ],
        "approvals": [{ "requestId": "ap-1", "agentId": "a", "threadId": "t", "turnId": "u", "kind": "command",
          "command": "npm test", "cwd": "C:\\work", "reason": "run tests", "grantRoot": null,
          "permissions": { "network": true } }],
        "browserTakeovers": [{ "requestId": "b-1", "requiresOpenBot": true }]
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
    Assert.Equal("""{ "network": true }""", approval.PermissionsJson);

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

  private OpenBotEngine CreateEngine() =>
    new(
      new HttpClient(_handler),
      new OpenBotAutomationLocator(new OpenBotEngineOptions { AutomationDirectory = _automationDirectory }));

  private void WriteAutomationFiles(string url, string token)
  {
    File.WriteAllText(Path.Combine(_automationDirectory, "url"), url);
    File.WriteAllText(Path.Combine(_automationDirectory, "token"), token);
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
}
