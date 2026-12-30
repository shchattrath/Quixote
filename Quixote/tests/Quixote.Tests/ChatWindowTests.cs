using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Quixote.Engine;
using Quixote.Host;

namespace Quixote.Tests;

public sealed class ChatWindowTests
{
  [Fact]
  public async Task WindowsApi_AuthCorsCapCrudPatchAndSse_WorkEndToEnd()
  {
    await using var host = await QuixoteHostSession.StartAsync(new QuixoteHostOptions
    {
      RequireWebUi = false
    });

    using var http = new HttpClient { BaseAddress = new Uri(host.WebUiUrl) };

    // 1. Missing or invalid Bearer token -> 401
    var unauth = await http.GetAsync("/api/windows");
    Assert.Equal(HttpStatusCode.Unauthorized, unauth.StatusCode);

    // Verify CORS is locked to WebUiUrl (not *)
    Assert.True(unauth.Headers.TryGetValues("Access-Control-Allow-Origin", out var origins));
    Assert.Equal(host.WebUiUrl, origins.Single());

    http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "wrong-token");
    var wrongToken = await http.GetAsync("/api/windows");
    Assert.Equal(HttpStatusCode.Unauthorized, wrongToken.StatusCode);

    // 2. Valid Bearer token -> 200
    http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", host.SessionToken);

    // 3. 512 KB payload cap -> 413
    var oversized = "{\"type\":\"mermaid\",\"title\":\"Big\",\"payload\":{\"source\":\"" +
      new string('a', QuixoteHostSession.MaxWindowBodyBytes + 1024) + "\"}}";
    var tooLarge = await http.PostAsync("/api/windows", new StringContent(oversized, Encoding.UTF8, "application/json"));
    Assert.Equal(HttpStatusCode.RequestEntityTooLarge, tooLarge.StatusCode);

    // 4. Subscribe to SSE /api/events before creating/patching/closing
    using var sseCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    using var sseRes = await http.SendAsync(
      new HttpRequestMessage(HttpMethod.Get, "/api/events"),
      HttpCompletionOption.ResponseHeadersRead,
      sseCts.Token);
    sseRes.EnsureSuccessStatusCode();
    await using var sseStream = await sseRes.Content.ReadAsStreamAsync(sseCts.Token);
    using var sseReader = new StreamReader(sseStream, Encoding.UTF8);
    // Drain initial state event
    Assert.Equal("event: state", await sseReader.ReadLineAsync(sseCts.Token));
    await sseReader.ReadLineAsync(sseCts.Token);
    await sseReader.ReadLineAsync(sseCts.Token);

    // 5. POST /api/windows -> creates window + anchor message + SSE window_created
    var createRes = await http.PostAsJsonAsync("/api/windows", new
    {
      id = "arch-1",
      type = "mermaid",
      title = "Auth Flow",
      status = "streaming",
      payload = new { source = "graph LR; A-->B;", theme = "light" }
    });
    createRes.EnsureSuccessStatusCode();
    var created = await createRes.Content.ReadFromJsonAsync<ChatWindow>();
    Assert.NotNull(created);
    Assert.Equal("arch-1", created!.Id);
    Assert.Equal(1, created.Version);
    Assert.Equal("inline", created.Placement);

    Assert.Equal("event: window_created", await sseReader.ReadLineAsync(sseCts.Token));
    var createdData = await sseReader.ReadLineAsync(sseCts.Token);
    Assert.Contains("\"arch-1\"", createdData);
    await sseReader.ReadLineAsync(sseCts.Token);

    // 6. PATCH /api/windows/{id} -> RFC 7396 merge patch (removes theme via null, updates source, version++)
    var patchJson = """{"status":"ready","payload":{"source":"graph LR; A-->B-->C;","theme":null}}""";
    var patchReq = new HttpRequestMessage(HttpMethod.Patch, "/api/windows/arch-1")
    {
      Content = new StringContent(patchJson, Encoding.UTF8, "application/json")
    };
    var patchRes = await http.SendAsync(patchReq);
    patchRes.EnsureSuccessStatusCode();
    var patched = await patchRes.Content.ReadFromJsonAsync<ChatWindow>();
    Assert.NotNull(patched);
    Assert.Equal(2, patched!.Version);
    Assert.Equal("ready", patched.Status);
    Assert.Equal("graph LR; A-->B-->C;", patched.Payload.GetProperty("source").GetString());
    Assert.False(patched.Payload.TryGetProperty("theme", out _));

    Assert.Equal("event: window_patched", await sseReader.ReadLineAsync(sseCts.Token));
    var patchedData = await sseReader.ReadLineAsync(sseCts.Token);
    Assert.Contains("\"version\":2", patchedData);
    await sseReader.ReadLineAsync(sseCts.Token);

    // 7. GET /api/session includes windows[id] and role:"window" anchor
    var snapshot = await http.GetFromJsonAsync<SessionSnapshot>("/api/session");
    Assert.NotNull(snapshot);
    Assert.True(snapshot!.Windows.ContainsKey("arch-1"));
    Assert.Contains(snapshot.Messages, m => m.Role == "window" && m.WindowId == "arch-1");

    // 8. DELETE /api/windows/{id} -> soft-close + SSE window_closed + subsequent PATCH -> 409
    var delRes = await http.DeleteAsync("/api/windows/arch-1");
    delRes.EnsureSuccessStatusCode();
    var closed = await delRes.Content.ReadFromJsonAsync<ChatWindow>();
    Assert.Equal("closed", closed?.Status);

    Assert.Equal("event: window_closed", await sseReader.ReadLineAsync(sseCts.Token));
    var closedData = await sseReader.ReadLineAsync(sseCts.Token);
    Assert.Contains("\"arch-1\"", closedData);

    var patchClosed = await http.SendAsync(new HttpRequestMessage(HttpMethod.Patch, "/api/windows/arch-1")
    {
      Content = new StringContent("""{"title":"Nope"}""", Encoding.UTF8, "application/json")
    });
    Assert.Equal(HttpStatusCode.Conflict, patchClosed.StatusCode);
  }

  [Fact]
  public void QxWinPermissionPolicy_AllowsStrictAllowOnce_AndBlocksInjectionOrAllowAlways()
  {
    var allowOnceOption = new PermissionOption("opt-once", "Allow Once", "allow_once");
    var allowAlwaysOption = new PermissionOption("opt-always", "Allow Always", "allow_always");

    // Strict qx win command with allow_once -> approved
    var okReq = new PermissionRequest("r1", "t1", "Run shell", """{"command":"qx win list"}""", [allowAlwaysOption, allowOnceOption]);
    Assert.Equal("opt-once", QxWinPermissionPolicy.TryAutoApprove(okReq));

    // Only allow_always available -> never auto-approved
    var alwaysOnly = new PermissionRequest("r2", "t2", "Run shell", """{"command":"qx win list"}""", [allowAlwaysOption]);
    Assert.Null(QxWinPermissionPolicy.TryAutoApprove(alwaysOnly));

    // Shell chaining / injection -> rejected
    foreach (var evil in new[]
    {
      """{"command":"qx win list && rm -rf /"}""",
      """{"command":"qx win list & whoami"}""",
      """{"command":"qx win list; echo pwned"}""",
      """{"command":"qx win list | cat"}""",
      """{"command":"qx win get $(whoami)"}""",
      """{"command":"bash -c 'qx win list'"}"""
    })
    {
      var evilReq = new PermissionRequest("r3", "t3", "Run shell", evil, [allowOnceOption]);
      Assert.Null(QxWinPermissionPolicy.TryAutoApprove(evilReq));
    }

    // Long quoted data is what building a window looks like
    if (OperatingSystem.IsWindows()) return;
    var longCommand = """{"command":"qx win data w --json '""" + new string('a', 1200) + """'"}""";
    Assert.Equal("opt-once", QxWinPermissionPolicy.TryAutoApprove(new PermissionRequest("r4", "t4", "Run shell", longCommand, [allowOnceOption])));
  }

  [Fact]
  public async Task QxWinCli_RoundTrip_CreatesPatchesGetsListsAndClosesWindow()
  {
    if (OperatingSystem.IsWindows())
    {
      return;
    }

    var qxPath = Path.Combine(AppContext.BaseDirectory, "scripts", "qx");
    Assert.True(File.Exists(qxPath), $"Expected qx script at {qxPath}");

    await using var host = await QuixoteHostSession.StartAsync(new QuixoteHostOptions
    {
      RequireWebUi = false
    });

    async Task<string> RunQxAsync(string args, string? stdin = null)
    {
      var info = new ProcessStartInfo("/bin/sh", $"\"{qxPath}\" {args}")
      {
        RedirectStandardInput = stdin is not null,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        UseShellExecute = false
      };
      info.Environment["QUIXOTE_HOST_URL"] = host.WebUiUrl;
      info.Environment["QUIXOTE_SESSION_TOKEN"] = host.SessionToken;

      using var proc = Process.Start(info)!;
      if (stdin is not null)
      {
        await proc.StandardInput.WriteAsync(stdin);
        proc.StandardInput.Close();
      }
      var stdout = await proc.StandardOutput.ReadToEndAsync();
      var stderr = await proc.StandardError.ReadToEndAsync();
      await proc.WaitForExitAsync();
      Assert.True(proc.ExitCode == 0, $"qx {args} failed ({proc.ExitCode}): {stderr}");
      return stdout;
    }

    var createOut = await RunQxAsync(
      "win create --stdin",
      """{"id":"cli-win-1","type":"code_preview","title":"Hello.cs","payload":{"code":"Console.WriteLine(1);","language":"csharp"}}""");
    Assert.Contains("\"cli-win-1\"", createOut);

    var patchOut = await RunQxAsync(
      "win patch cli-win-1 --stdin",
      """{"payload":{"code":"Console.WriteLine(2);"}}""");
    Assert.Contains("\"version\":2", patchOut);

    var getOut = await RunQxAsync("win get cli-win-1");
    Assert.Contains("Console.WriteLine(2);", getOut);

    var listOut = await RunQxAsync("win list");
    Assert.Contains("cli-win-1", listOut);

    var closeOut = await RunQxAsync("win close cli-win-1");
    Assert.Contains("\"status\":\"closed\"", closeOut);
  }

  [Fact]
  public async Task EmptyHtmlCannotCreateAChatCardOrOverwriteAWindow()
  {
    await using var host = await QuixoteHostSession.StartAsync(new QuixoteHostOptions { RequireWebUi = false });
    using var client = new HttpClient { BaseAddress = new Uri(host.WebUiUrl) };
    client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", host.SessionToken);

    using var empty = await client.PostAsync("/api/windows", new StringContent("", Encoding.UTF8, "text/html"));
    Assert.Equal(HttpStatusCode.BadRequest, empty.StatusCode);
    Assert.Contains("HTML", await empty.Content.ReadAsStringAsync());
    var initial = await client.GetFromJsonAsync<SessionSnapshot>("/api/session");
    Assert.Empty(initial!.Windows);
    Assert.DoesNotContain(initial.Messages, message => message.Role == "window");

    const string html = "<p>Saved note</p>";
    const string url = "/api/windows?id=note";
    using var valid = await client.PostAsync(url, new StringContent(html, Encoding.UTF8, "text/html"));
    valid.EnsureSuccessStatusCode();
    using var blank = await client.PostAsync(url, new StringContent(" \n\t", Encoding.UTF8, "text/html"));
    Assert.Equal(HttpStatusCode.BadRequest, blank.StatusCode);
    var after = await client.GetFromJsonAsync<SessionSnapshot>("/api/session");
    var window = Assert.Single(after!.Windows).Value;
    Assert.Equal(1, window.Version);
    Assert.Equal(html, window.Payload.GetProperty("html").GetString());
    Assert.Single(after.Messages, message => message.WindowId == "note");
  }

  [Theory]
  [InlineData("<p>No expenses yet</p>", true)]
  [InlineData("<script>window.quixote.onData(d => d)</script>", false)]
  public async Task DataPatch_WarnsWhenThePageCannotReceiveIt(string html, bool warns)
  {
    await using var host = await QuixoteHostSession.StartAsync(new QuixoteHostOptions { RequireWebUi = false });
    using var http = new HttpClient { BaseAddress = new Uri(host.WebUiUrl) };
    http.DefaultRequestHeaders.Authorization = new("Bearer", host.SessionToken);
    (await http.PostAsJsonAsync("/api/windows", new { id = "w", type = "html", title = "W", payload = new { html } })).EnsureSuccessStatusCode();

    var res = await http.PatchAsync("/api/windows/w", JsonContent.Create(new { payload = new { data = new { total = 1 } } }));
    res.EnsureSuccessStatusCode();
    var body = await res.Content.ReadFromJsonAsync<JsonElement>();

    Assert.Equal(warns, body.TryGetProperty("warning", out _));
    Assert.Equal(1, body.GetProperty("payload").GetProperty("data").GetProperty("total").GetInt32());
  }

  [Fact]
  public async Task HtmlWindow_TextHtmlUpsert_FrameEndpoint_And_PreservesData()
  {
    await using var host = await QuixoteHostSession.StartAsync(
      new QuixoteHostOptions { RequireWebUi = false });
    using var client = new HttpClient { BaseAddress = new Uri(host.WebUiUrl) };

    // 1. Upsert via POST /api/windows with Content-Type: text/html and query params
    using var createReq = new HttpRequestMessage(
      HttpMethod.Post,
      "/api/windows?id=chart-1&title=Sales%20Chart&height=420&placement=dock");
    createReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", host.SessionToken);
    createReq.Content = new StringContent("<div>Hello Chart</div>", Encoding.UTF8, "text/html");
    var createRes = await client.SendAsync(createReq);
    Assert.Equal(HttpStatusCode.OK, createRes.StatusCode);
    var created = await createRes.Content.ReadFromJsonAsync<JsonElement>();
    Assert.Equal("chart-1", created.GetProperty("id").GetString());
    Assert.Equal("html", created.GetProperty("type").GetString());
    Assert.Equal("Sales Chart", created.GetProperty("title").GetString());
    Assert.Equal(420, created.GetProperty("payload").GetProperty("height").GetInt32());
    Assert.Equal("<div>Hello Chart</div>", created.GetProperty("payload").GetProperty("html").GetString());

    // 2. Patch live data (including </script> to verify safe escaping in frame)
    using var patchReq = new HttpRequestMessage(HttpMethod.Patch, "/api/windows/chart-1");
    patchReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", host.SessionToken);
    patchReq.Content = new StringContent(
      """{"payload":{"data":{"mrr":42000,"note":"</script><img src=x>"}}}""",
      Encoding.UTF8,
      "application/json");
    var patchRes = await client.SendAsync(patchReq);
    Assert.Equal(HttpStatusCode.OK, patchRes.StatusCode);

    // 3. Upsert updated HTML without height/data -> preserves existing data & height
    using var upsertReq = new HttpRequestMessage(HttpMethod.Post, "/api/windows?id=chart-1");
    upsertReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", host.SessionToken);
    upsertReq.Content = new StringContent(
      "<!doctype html><html><head><title>Updated</title></head><body><canvas id='c'></canvas></body></html>",
      Encoding.UTF8,
      "text/html");
    var upsertRes = await client.SendAsync(upsertReq);
    Assert.Equal(HttpStatusCode.OK, upsertRes.StatusCode);
    var upserted = await upsertRes.Content.ReadFromJsonAsync<JsonElement>();
    Assert.Equal(420, upserted.GetProperty("payload").GetProperty("height").GetInt32());
    Assert.Equal("dock", upserted.GetProperty("placement").GetString());
    Assert.Equal(42000, upserted.GetProperty("payload").GetProperty("data").GetProperty("mrr").GetInt32());
    var frameToken = upserted.GetProperty("frameToken").GetString();
    Assert.False(string.IsNullOrWhiteSpace(frameToken));

    // 4a. Missing or invalid frame token -> 401
    var missingTokenRes = await client.GetAsync("/api/windows/chart-1/frame?theme=dark");
    Assert.Equal(HttpStatusCode.Unauthorized, missingTokenRes.StatusCode);

    var wrongTokenRes = await client.GetAsync("/api/windows/chart-1/frame?theme=dark&token=invalid");
    Assert.Equal(HttpStatusCode.Unauthorized, wrongTokenRes.StatusCode);

    // 4b. Active authorized frame -> 200
    var frameRes = await client.GetAsync($"/api/windows/chart-1/frame?theme=dark&token={Uri.EscapeDataString(frameToken!)}");
    Assert.Equal(HttpStatusCode.OK, frameRes.StatusCode);
    Assert.Equal("text/html", frameRes.Content.Headers.ContentType?.MediaType);
    Assert.True(frameRes.Headers.TryGetValues("Content-Security-Policy", out var cspValues));
    var csp = string.Join(" ", cspValues);
    Assert.Contains("default-src 'none'", csp);
    Assert.Contains("script-src 'unsafe-inline'", csp);
    Assert.Contains("connect-src 'none'", csp);

    var frameHtml = await frameRes.Content.ReadAsStringAsync();
    Assert.Contains("data-theme=\"dark\"", frameHtml);
    Assert.Contains("--canvas: #1c1714;", frameHtml);
    Assert.Contains("--code-bg: #201d1b;", frameHtml);
    Assert.Contains("window.quixote=", frameHtml);
    Assert.Contains("qx:resize", frameHtml);
    Assert.Contains("document.body.getBoundingClientRect().height", frameHtml);
    Assert.Contains("qx:error", frameHtml);
    Assert.Contains("qx:data", frameHtml);
    Assert.Contains("qx:theme", frameHtml);
    Assert.Contains("<canvas id='c'></canvas>", frameHtml);
    Assert.DoesNotContain("</script><img src=x>", frameHtml); // safely escaped

    // 4c. Closing window revokes frame access for previously valid URL -> 404
    using var closeReq = new HttpRequestMessage(HttpMethod.Delete, "/api/windows/chart-1");
    closeReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", host.SessionToken);
    Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(closeReq)).StatusCode);

    var closedFrameRes = await client.GetAsync($"/api/windows/chart-1/frame?theme=dark&token={Uri.EscapeDataString(frameToken!)}");
    Assert.Equal(HttpStatusCode.NotFound, closedFrameRes.StatusCode);

    // 5. Non-html window returns 404 on /frame
    using var codeReq = new HttpRequestMessage(HttpMethod.Post, "/api/windows");
    codeReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", host.SessionToken);
    codeReq.Content = new StringContent("""{"id":"code-1","type":"code","payload":{"code":"1"}}""", Encoding.UTF8, "application/json");
    Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(codeReq)).StatusCode);

    var nonHtmlFrame = await client.GetAsync("/api/windows/code-1/frame");
    Assert.Equal(HttpStatusCode.NotFound, nonHtmlFrame.StatusCode);

    var missingFrame = await client.GetAsync("/api/windows/does-not-exist/frame");
    Assert.Equal(HttpStatusCode.NotFound, missingFrame.StatusCode);
  }

  [Fact]
  public async Task QxCli_HtmlAndData_RoundTrip()
  {
    if (OperatingSystem.IsWindows())
    {
      return;
    }

    await using var host = await QuixoteHostSession.StartAsync(
      new QuixoteHostOptions { RequireWebUi = false });

    var qxPath = Path.Combine(AppContext.BaseDirectory, "scripts", "qx");
    Assert.True(File.Exists(qxPath), $"Expected qx script at {qxPath}");

    var tempHtml = Path.Combine(Path.GetTempPath(), $"qx-test-{Guid.NewGuid():N}.html");
    await File.WriteAllTextAsync(tempHtml, "<h1>Revenue &amp; Growth</h1><script>window.quixote.onData(console.log)</script>");
    try
    {
      async Task<string> RunQxAsync(params string[] args)
      {
        var psi = new ProcessStartInfo("/bin/sh")
        {
          RedirectStandardOutput = true,
          RedirectStandardError = true,
          UseShellExecute = false
        };
        psi.ArgumentList.Add(qxPath);
        foreach (var a in args)
        {
          psi.ArgumentList.Add(a);
        }
        psi.Environment["QUIXOTE_HOST_URL"] = host.WebUiUrl;
        psi.Environment["QUIXOTE_SESSION_TOKEN"] = host.SessionToken;

        using var proc = Process.Start(psi)!;
        var stdout = await proc.StandardOutput.ReadToEndAsync();
        var stderr = await proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync();
        Assert.True(proc.ExitCode == 0, $"qx {string.Join(' ', args)} failed ({proc.ExitCode}): {stderr}");
        return stdout;
      }

      var createOut = await RunQxAsync(
        "win", "html", "--id", "sim-1", "--title", "Q3 Revenue & Growth", "--file", tempHtml, "--height", "360");
      using var createdDoc = JsonDocument.Parse(createOut);
      Assert.Equal("sim-1", createdDoc.RootElement.GetProperty("id").GetString());
      Assert.Equal("html", createdDoc.RootElement.GetProperty("type").GetString());
      Assert.Equal("Q3 Revenue & Growth", createdDoc.RootElement.GetProperty("title").GetString());
      Assert.Equal(360, createdDoc.RootElement.GetProperty("payload").GetProperty("height").GetInt32());

      var dataOut = await RunQxAsync("win", "data", "sim-1", "--json", "{\"rate\":0.15,\"mrr\":42000}");
      Assert.Contains("\"version\":2", dataOut);
      Assert.Contains("\"mrr\":42000", dataOut);

      // Add another window so sim-1 is no longer last, then bump sim-1 via qx win html --bump and qx win data --bump
      var secondOut = await RunQxAsync(
        "win", "html", "--id", "sim-2", "--title", "Second Window", "--file", tempHtml);
      Assert.Contains("\"id\":\"sim-2\"", secondOut);

      using var http = new HttpClient { BaseAddress = new Uri(host.WebUiUrl) };
      var beforeBump = await http.GetFromJsonAsync<JsonElement>("/api/session");
      var beforeIds = beforeBump.GetProperty("messages").EnumerateArray()
        .Select(m => m.GetProperty("windowId").GetString()).ToArray();
      Assert.Equal(["sim-1", "sim-2"], beforeIds);

      await RunQxAsync("win", "html", "--id", "sim-1", "--title", "Bumped Sim", "--file", tempHtml, "--bump");
      var afterHtmlBump = await http.GetFromJsonAsync<JsonElement>("/api/session");
      var afterHtmlIds = afterHtmlBump.GetProperty("messages").EnumerateArray()
        .Select(m => m.GetProperty("windowId").GetString()).ToArray();
      Assert.Equal(["sim-2", "sim-1"], afterHtmlIds);

      await RunQxAsync("win", "data", "sim-2", "--bump", "--json", "{\"step\":2}");
      var afterDataBump = await http.GetFromJsonAsync<JsonElement>("/api/session");
      var afterDataIds = afterDataBump.GetProperty("messages").EnumerateArray()
        .Select(m => m.GetProperty("windowId").GetString()).ToArray();
      Assert.Equal(["sim-1", "sim-2"], afterDataIds);
    }
    finally
    {
      if (File.Exists(tempHtml))
      {
        File.Delete(tempHtml);
      }
    }
  }

  [Fact]
  public void QxWinPermissionPolicy_RequiresApprovalForFileReads_AutoApprovesInlineData()
  {
    var options = new[] { new PermissionOption("allow_once", "Allow once", "allow_once") };

    // File-backed commands must require explicit approval
    var htmlFileReq = new PermissionRequest(
      "req-html",
      null,
      "Run command",
      """{"command":"qx win html --id sim-1 --title \"Revenue\" --file /tmp/sim.html --height 420"}""",
      options);
    Assert.Null(QxWinPermissionPolicy.TryAutoApprove(htmlFileReq));

    var dataFileReq = new PermissionRequest(
      "req-data-file",
      null,
      "Run command",
      """{"command":"qx win data sim-1 --file /tmp/state.json"}""",
      options);
    Assert.Null(QxWinPermissionPolicy.TryAutoApprove(dataFileReq));

    // Inline data updates remain auto-approved
    var dataReq = new PermissionRequest(
      "req-data",
      null,
      "Run command",
      """{"command":"qx win data sim-1 --json '{\"mrr\":42000}'"}""",
      options);
    Assert.Equal("allow_once", QxWinPermissionPolicy.TryAutoApprove(dataReq));

    var pipedReq = new PermissionRequest(
      "req-pipe",
      null,
      "Run command",
      """{"command":"cat /tmp/sim.html | qx win html --id sim-1"}""",
      options);
    Assert.Null(QxWinPermissionPolicy.TryAutoApprove(pipedReq));
  }

  [Fact]
  public async Task AgentThreadService_InjectsFramingOncePerSession_WithoutPollutingMessages()
  {
    var runtime = new RecordingRuntime();
    await using var thread = new AgentThreadService(runtime, "FRAMING_SNIPPET");
    await thread.StartAsync("/tmp", null, new RuntimeStartOptions("copilot"));

    await thread.SendPromptAsync([new PromptBlock("text", "First prompt")]);
    await thread.SendPromptAsync([new PromptBlock("text", "Second prompt")]);

    Assert.Equal(2, runtime.SentPrompts.Count);
    Assert.Equal(2, runtime.SentPrompts[0].Count);
    Assert.Equal("FRAMING_SNIPPET", runtime.SentPrompts[0][0].Text);
    Assert.Equal("First prompt", runtime.SentPrompts[0][1].Text);

    Assert.Single(runtime.SentPrompts[1]);
    Assert.Equal("Second prompt", runtime.SentPrompts[1][0].Text);

    var snapshot = thread.GetSnapshot();
    Assert.Equal(2, snapshot.Messages.Count);
    Assert.Equal("First prompt", snapshot.Messages[0].Text);
    Assert.Equal("Second prompt", snapshot.Messages[1].Text);

    // Restarting session resets framing flag so next prompt gets framing again
    await thread.StartAsync("/tmp", null, new RuntimeStartOptions("copilot"));
    await thread.SendPromptAsync([new PromptBlock("text", "After restart")]);
    Assert.Equal(3, runtime.SentPrompts.Count);
    Assert.Equal(2, runtime.SentPrompts[2].Count);
    Assert.Equal("FRAMING_SNIPPET", runtime.SentPrompts[2][0].Text);
    Assert.Equal("After restart", runtime.SentPrompts[2][1].Text);
  }

  [Fact]
  public async Task WindowBump_RepositionsAnchorWithoutDuplication_AndHandlesErrors()
  {
    await using var host = await QuixoteHostSession.StartAsync(
      new QuixoteHostOptions { RequireWebUi = false });
    using var client = new HttpClient { BaseAddress = new Uri(host.WebUiUrl) };
    client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", host.SessionToken);

    // Create win-a then win-b
    Assert.Equal(HttpStatusCode.OK, (await client.PostAsync(
      "/api/windows?id=win-a&title=A", new StringContent("<div>A</div>", Encoding.UTF8, "text/html"))).StatusCode);
    Assert.Equal(HttpStatusCode.OK, (await client.PostAsync(
      "/api/windows?id=win-b&title=B", new StringContent("<div>B</div>", Encoding.UTF8, "text/html"))).StatusCode);

    // Update win-a WITHOUT bump -> stays in place before win-b
    Assert.Equal(HttpStatusCode.OK, (await client.PatchAsync(
      "/api/windows/win-a", new StringContent("""{"title":"A2"}""", Encoding.UTF8, "application/json"))).StatusCode);

    var snap1 = await client.GetFromJsonAsync<JsonElement>("/api/session");
    Assert.Equal(["win-a", "win-b"], snap1.GetProperty("messages").EnumerateArray().Select(m => m.GetProperty("windowId").GetString()).ToArray());

    // Update win-a WITH JSON bump: true -> moves to end, no duplicate
    Assert.Equal(HttpStatusCode.OK, (await client.PatchAsync(
      "/api/windows/win-a", new StringContent("""{"bump":true,"payload":{"data":{"v":2}}}""", Encoding.UTF8, "application/json"))).StatusCode);

    var snap2 = await client.GetFromJsonAsync<JsonElement>("/api/session");
    Assert.Equal(["win-b", "win-a"], snap2.GetProperty("messages").EnumerateArray().Select(m => m.GetProperty("windowId").GetString()).ToArray());

    // POST /api/windows?bump=true on win-b -> moves win-b to end, no duplicate
    Assert.Equal(HttpStatusCode.OK, (await client.PostAsync(
      "/api/windows?id=win-b&bump=true", new StringContent("<div>B2</div>", Encoding.UTF8, "text/html"))).StatusCode);

    var snap3 = await client.GetFromJsonAsync<JsonElement>("/api/session");
    Assert.Equal(["win-a", "win-b"], snap3.GetProperty("messages").EnumerateArray().Select(m => m.GetProperty("windowId").GetString()).ToArray());

    // Bumping non-existent window -> 404
    var missingRes = await client.PatchAsync(
      "/api/windows/nope", new StringContent("""{"bump":true}""", Encoding.UTF8, "application/json"));
    Assert.Equal(HttpStatusCode.NotFound, missingRes.StatusCode);

    // Invalid bump value -> 400
    var invalidBumpRes = await client.PatchAsync(
      "/api/windows/win-a?bump=maybe", new StringContent("""{}""", Encoding.UTF8, "application/json"));
    Assert.Equal(HttpStatusCode.BadRequest, invalidBumpRes.StatusCode);

    // Closing win-a then bumping -> 409
    Assert.Equal(HttpStatusCode.OK, (await client.DeleteAsync("/api/windows/win-a")).StatusCode);
    var closedRes = await client.PatchAsync(
      "/api/windows/win-a", new StringContent("""{"bump":true}""", Encoding.UTF8, "application/json"));
    Assert.Equal(HttpStatusCode.Conflict, closedRes.StatusCode);
  }

  private sealed class RecordingRuntime : IProviderRuntime
  {
    public List<IReadOnlyList<PromptBlock>> SentPrompts { get; } = [];
    public RuntimeConnectionState State { get; private set; } = RuntimeConnectionState.Offline;
    public string? ProviderId => "copilot";
    public string? Cwd => "/tmp";
    public string? SessionId => "sess-1";
    public IReadOnlyList<ModelOption> AvailableModels => [];
    public string? CurrentModelId => null;
    public Task SetModelAsync(string modelId, CancellationToken ct = default) => Task.CompletedTask;
    public event Action<RuntimeConnectionState, string?>? OnStateChanged;
#pragma warning disable CS0067
    public event Action<string>? OnTextChunk;
    public event Action<string>? OnThoughtChunk;
    public event Action<string?>? OnPlanUpdated;
    public event Action<ToolUpdate>? OnToolUpdate;
    public event Action<PermissionRequest>? OnPermissionRequested;
#pragma warning restore CS0067
    public event Action<TurnResult>? OnTurnCompleted;

    public Task<string> StartAsync(string cwd, IReadOnlyList<McpServerConfig>? mcpServers, RuntimeStartOptions options, CancellationToken ct = default)
    {
      State = RuntimeConnectionState.Ready;
      OnStateChanged?.Invoke(State, null);
      return Task.FromResult("sess-1");
    }

    public Task<TurnResult> SendPromptAsync(IReadOnlyList<PromptBlock> blocks, CancellationToken ct = default)
    {
      SentPrompts.Add(blocks);
      var result = new TurnResult("end_turn");
      OnTurnCompleted?.Invoke(result);
      return Task.FromResult(result);
    }

    public Task CancelTurnAsync(CancellationToken ct = default) => Task.CompletedTask;
    public Task RespondPermissionAsync(string requestId, string? optionId, CancellationToken ct = default) => Task.CompletedTask;
    public Task SetConfigOptionAsync(string key, string value, CancellationToken ct = default) => Task.CompletedTask;
    public Task StopAsync(CancellationToken ct = default) => Task.CompletedTask;
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
  }
}
