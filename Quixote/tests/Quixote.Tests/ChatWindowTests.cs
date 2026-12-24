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
}
