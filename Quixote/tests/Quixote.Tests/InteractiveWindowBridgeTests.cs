using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Quixote.Engine;
using Quixote.Host;
using Xunit;

namespace Quixote.Tests;

public sealed class InteractiveWindowBridgeTests
{
  [Fact]
  public void DurableState_PersistsAcrossTemplateUpsertAndRestore_WithoutBumpingTemplateVersion()
  {
    var store = new ChatWindowStore();
    var created = store.UpsertHtml("<div id='v1'>v1</div>", id: "win_daw", title: "Track Editor");
    Assert.Equal(1, created.Window.Version);
    Assert.Equal(0, created.Window.Revision);

    using var stateDoc = JsonDocument.Parse("""{"bpm":94,"tracks":["drums","lead"]}""");
    var commit = store.CommitState("win_daw", stateDoc.RootElement.Clone(), expectedRevision: 0);
    Assert.True(commit.Ok);
    Assert.Equal(1, commit.Revision);
    Assert.Equal(1, store.Get("win_daw")!.Version); // Template version unchanged!

    // Stale revision rejected
    var stale = store.CommitState("win_daw", stateDoc.RootElement.Clone(), expectedRevision: 0);
    Assert.False(stale.Ok);
    Assert.Equal("STALE_REVISION", stale.ErrorCode);
    Assert.Equal(1, stale.CurrentRevision);

    // Template HTML update preserves durable state and revision
    var updatedHtml = store.UpsertHtml("<div id='v2'>v2</div>", id: "win_daw", title: "Track Editor");
    Assert.Equal(2, updatedHtml.Window.Version);
    Assert.Equal(1, updatedHtml.Window.Revision);
    Assert.Equal(94, updatedHtml.Window.State!.Value.GetProperty("bpm").GetInt32());
  }

  [Fact]
  public async Task BridgeEndpoints_EnforceAuth_ValidateSchema_RouteToolCalls_AndIsolateWindows()
  {
    await using var host = await QuixoteHostSession.StartAsync(new QuixoteHostOptions
    {
      RequireWebUi = false
    });

    using var client = new HttpClient { BaseAddress = new Uri(host.WebUiUrl) };
    using var cliClient = new HttpClient { BaseAddress = new Uri(host.WebUiUrl) };
    cliClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", host.SessionToken);

    async Task<string> CreateHtmlWindowAsync(string id, string title)
    {
      using var req = new HttpRequestMessage(HttpMethod.Post, "/api/windows")
      {
        Content = new StringContent($"<p>{title}</p>", Encoding.UTF8, "text/html")
      };
      req.Headers.Add("X-Quixote-Id", id);
      req.Headers.Add("X-Quixote-Title", title);
      var res = await cliClient.SendAsync(req);
      res.EnsureSuccessStatusCode();
      using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
      return doc.RootElement.GetProperty("frameToken").GetString()!;
    }

    var tokenA = await CreateHtmlWindowAsync("win_a", "Window A");
    var tokenB = await CreateHtmlWindowAsync("win_b", "Window B");

    // Unauthorized bridge call without FrameToken -> 401
    var unauth = await client.GetAsync("/api/windows/win_a/state");
    Assert.Equal(HttpStatusCode.Unauthorized, unauth.StatusCode);

    // Cross-window token (winB's token used on winA) -> 401
    using var wrongTokReq = new HttpRequestMessage(HttpMethod.Get, "/api/windows/win_a/state");
    wrongTokReq.Headers.Add("X-Quixote-Frame-Token", tokenB);
    var wrongTokRes = await client.SendAsync(wrongTokReq);
    Assert.Equal(HttpStatusCode.Unauthorized, wrongTokRes.StatusCode);

    // Register identical tool name on win_a
    const string toolsBody = """
      {
        "tools": [{
          "name": "swap_instrument",
          "description": "Swap track instrument",
          "mutatesState": true,
          "inputSchema": {
            "type": "object",
            "required": ["trackId", "instrument"],
            "properties": {
              "trackId": { "type": "string" },
              "instrument": { "type": "string" }
            }
          }
        }]
      }
      """;
    using var regA = new HttpRequestMessage(HttpMethod.Post, "/api/windows/win_a/tools")
    {
      Content = new StringContent(toolsBody, Encoding.UTF8, "application/json")
    };
    regA.Headers.Add("X-Quixote-Frame-Token", tokenA);
    var regARes = await client.SendAsync(regA);
    Assert.Equal(HttpStatusCode.OK, regARes.StatusCode);

    // Invalid args -> 400 INVALID_ARGS
    var badCall = await cliClient.PostAsync(
      "/api/windows/win_a/call",
      new StringContent("""{"tool":"swap_instrument","args":{"trackId":"lead"}}""", Encoding.UTF8, "application/json"));
    Assert.Equal(HttpStatusCode.BadRequest, badCall.StatusCode);
    Assert.Contains("INVALID_ARGS", await badCall.Content.ReadAsStringAsync());

    // Calling win_b before it registers tools -> 409 WINDOW_NOT_READY
    var notReady = await cliClient.PostAsync(
      "/api/windows/win_b/call",
      new StringContent("""{"tool":"swap_instrument","args":{"trackId":"lead","instrument":"Guitar"}}""", Encoding.UTF8, "application/json"));
    Assert.Equal(HttpStatusCode.Conflict, notReady.StatusCode);
    Assert.Contains("WINDOW_NOT_READY", await notReady.Content.ReadAsStringAsync());

    // Subscribe to real SSE /api/events to intercept window_tool_call and reply via /call/{callId}/result
    using var sseCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    using var sseResp = await client.GetAsync("/api/events", HttpCompletionOption.ResponseHeadersRead, sseCts.Token);
    sseResp.EnsureSuccessStatusCode();
    using var sseStream = await sseResp.Content.ReadAsStreamAsync(sseCts.Token);
    using var sseReader = new StreamReader(sseStream, Encoding.UTF8);

    var callTask = cliClient.PostAsync(
      "/api/windows/win_a/call",
      new StringContent(
        """{"requestId":"req-1","tool":"swap_instrument","expectedRevision":0,"args":{"trackId":"lead","instrument":"Light Guitar"}}""",
        Encoding.UTF8,
        "application/json"));

    string? dispatchedCallId = null;
    string? currentEvent = null;
    while (!sseCts.IsCancellationRequested)
    {
      var line = await sseReader.ReadLineAsync(sseCts.Token);
      if (line is null) break;
      if (line.StartsWith("event:", StringComparison.Ordinal))
      {
        currentEvent = line["event:".Length..].Trim();
      }
      else if (line.StartsWith("data:", StringComparison.Ordinal) && currentEvent == "window_tool_call")
      {
        using var doc = JsonDocument.Parse(line["data:".Length..].Trim());
        Assert.Equal("win_a", doc.RootElement.GetProperty("windowId").GetString());
        dispatchedCallId = doc.RootElement.GetProperty("requestId").GetString();
        break;
      }
    }
    Assert.Equal("req-1", dispatchedCallId);

    // Post result + atomic nextState commit from bridge
    using var resReq = new HttpRequestMessage(HttpMethod.Post, $"/api/windows/win_a/call/{dispatchedCallId}/result")
    {
      Content = new StringContent(
        """{"ok":true,"generation":1,"expectedRevision":0,"result":{"applied":true},"nextState":{"lead":"Light Guitar"}}""",
        Encoding.UTF8,
        "application/json")
    };
    resReq.Headers.Add("X-Quixote-Frame-Token", tokenA);
    var resAck = await client.SendAsync(resReq);
    Assert.Equal(HttpStatusCode.OK, resAck.StatusCode);

    var callRes = await callTask;
    Assert.Equal(HttpStatusCode.OK, callRes.StatusCode);
    using var callDoc = JsonDocument.Parse(await callRes.Content.ReadAsStringAsync());
    Assert.True(callDoc.RootElement.GetProperty("ok").GetBoolean());
    Assert.Equal(1, callDoc.RootElement.GetProperty("revision").GetInt32());
    Assert.True(callDoc.RootElement.GetProperty("result").GetProperty("applied").GetBoolean());

    // Duplicate requestId returns cached result immediately without blocking
    var dupRes = await cliClient.PostAsync(
      "/api/windows/win_a/call",
      new StringContent(
        """{"requestId":"req-1","tool":"swap_instrument","expectedRevision":0,"args":{"trackId":"lead","instrument":"Light Guitar"}}""",
        Encoding.UTF8,
        "application/json"));
    Assert.Equal(HttpStatusCode.OK, dupRes.StatusCode);

    // A tool change refused as stale reports no revision, so the window cannot save over what it never read
    var staleCall = cliClient.PostAsync(
      "/api/windows/win_a/call",
      new StringContent("""{"requestId":"req-stale","tool":"swap_instrument","args":{"trackId":"lead","instrument":"Bass"}}""", Encoding.UTF8, "application/json"));
    while (await sseReader.ReadLineAsync(sseCts.Token) is { } line)
    {
      if (line.StartsWith("data:", StringComparison.Ordinal) && line.Contains("req-stale", StringComparison.Ordinal)) break;
    }
    using var staleReq = new HttpRequestMessage(HttpMethod.Post, "/api/windows/win_a/call/req-stale/result")
    {
      Content = new StringContent("""{"ok":true,"generation":1,"expectedRevision":0,"nextState":{"lead":"Bass"}}""", Encoding.UTF8, "application/json")
    };
    staleReq.Headers.Add("X-Quixote-Frame-Token", tokenA);
    using var staleAck = JsonDocument.Parse(await (await client.SendAsync(staleReq)).Content.ReadAsStringAsync());
    Assert.Equal(JsonValueKind.Null, staleAck.RootElement.GetProperty("revision").ValueKind);
    await staleCall;

    // Closing window cancels any future calls with WINDOW_CLOSED
    var delRes = await cliClient.DeleteAsync("/api/windows/win_a");
    Assert.Equal(HttpStatusCode.OK, delRes.StatusCode);
    var closedCall = await cliClient.PostAsync(
      "/api/windows/win_a/call",
      new StringContent(
        """{"requestId":"req-2","tool":"swap_instrument","args":{"trackId":"lead","instrument":"Bass"}}""",
        Encoding.UTF8,
        "application/json"));
    Assert.Equal(HttpStatusCode.Conflict, closedCall.StatusCode);
    Assert.Contains("WINDOW_CLOSED", await closedCall.Content.ReadAsStringAsync());
  }

  [Fact]
  public async Task SendEndpoint_ValidatesPayload_AndRateLimits()
  {
    await using var host = await QuixoteHostSession.StartAsync(new QuixoteHostOptions
    {
      RequireWebUi = false
    });

    using var client = new HttpClient { BaseAddress = new Uri(host.WebUiUrl) };
    using var cliClient = new HttpClient { BaseAddress = new Uri(host.WebUiUrl) };
    cliClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", host.SessionToken);

    using var createReq = new HttpRequestMessage(HttpMethod.Post, "/api/windows")
    {
      Content = new StringContent("<p>DAW</p>", Encoding.UTF8, "text/html")
    };
    createReq.Headers.Add("X-Quixote-Id", "win_send");
    createReq.Headers.Add("X-Quixote-Title", "DAW");
    var createRes = await cliClient.SendAsync(createReq);
    createRes.EnsureSuccessStatusCode();
    using var doc = JsonDocument.Parse(await createRes.Content.ReadAsStringAsync());
    var token = doc.RootElement.GetProperty("frameToken").GetString()!;

    // Unauthorized -> 401
    var unauth = await client.PostAsync(
      "/api/windows/win_send/send",
      new StringContent("""{"prompt":"swap"}""", Encoding.UTF8, "application/json"));
    Assert.Equal(HttpStatusCode.Unauthorized, unauth.StatusCode);

    // Empty body -> 400 INVALID_ARGS (must not burn cooldown)
    using var emptyReq = new HttpRequestMessage(HttpMethod.Post, "/api/windows/win_send/send")
    {
      Content = new StringContent("""{}""", Encoding.UTF8, "application/json")
    };
    emptyReq.Headers.Add("X-Quixote-Frame-Token", token);
    var emptyRes = await client.SendAsync(emptyReq);
    Assert.Equal(HttpStatusCode.BadRequest, emptyRes.StatusCode);
    Assert.Contains("INVALID_ARGS", await emptyRes.Content.ReadAsStringAsync());

    // Non-string action -> 400 INVALID_ARGS (not 500)
    using var badTypeReq = new HttpRequestMessage(HttpMethod.Post, "/api/windows/win_send/send")
    {
      Content = new StringContent("""{"action":123}""", Encoding.UTF8, "application/json")
    };
    badTypeReq.Headers.Add("X-Quixote-Frame-Token", token);
    var badTypeRes = await client.SendAsync(badTypeReq);
    Assert.Equal(HttpStatusCode.BadRequest, badTypeRes.StatusCode);
    Assert.Contains("INVALID_ARGS", await badTypeRes.Content.ReadAsStringAsync());

    // Router queues when a turn is in flight and enforces cooldown (429)
    using var router = new WindowBridgeRouter();
    Assert.True(router.CheckSendAllowed("win_send", turnInFlight: true));
    var rateLimited = Assert.Throws<WindowBridgeException>(() => router.CheckSendAllowed("win_send", turnInFlight: false));
    Assert.Equal(429, rateLimited.HttpStatus);
  }

  [Fact]
  public void DefaultAgentFraming_DocumentsWindowQuixoteStateBridgeAndForbidsFetch()
  {
    var framing = QuixoteHostSession.DefaultAgentFraming;
    Assert.Contains("window.quixote.getState()", framing);
    Assert.Contains("window.quixote.commitState(", framing);
    Assert.Contains("expectedRevision", framing);
    Assert.Contains("STALE_REVISION", framing);
    Assert.Contains("window.quixote.send(", framing);
    Assert.Contains("fetch()", framing);
    Assert.Contains("localStorage", framing);
  }
}
