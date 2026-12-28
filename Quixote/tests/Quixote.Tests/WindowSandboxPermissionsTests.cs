using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Quixote.Engine;
using Quixote.Host;
using Xunit;

namespace Quixote.Tests;

public sealed class WindowSandboxPermissionsTests
{
  private static async Task<(QuixoteHostSession host, HttpClient client, string token)> StartHostAsync()
  {
    var host = await QuixoteHostSession.StartAsync(new QuixoteHostOptions { RequireWebUi = false });
    var client = new HttpClient { BaseAddress = new Uri(host.WebUiUrl) };
    return (host, client, host.SessionToken);
  }

  [Fact]
  public async Task InternetApproval_EnforcedByHostCsp_BlockedForAgentAndIframe_ResetsOnNewHtml()
  {
    var (host, client, token) = await StartHostAsync();
    await using var _ = host;

    // 1. Create an HTML window as the agent.
    using var createReq = new HttpRequestMessage(HttpMethod.Post, "/api/windows")
    {
      Content = new StringContent(
        JsonSerializer.Serialize(new { id = "w_net", type = "html", title = "Rates", payload = new { html = "<p>v1</p>" } }),
        Encoding.UTF8,
        "application/json")
    };
    createReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
    using var createRes = await client.SendAsync(createReq);
    Assert.True(createRes.IsSuccessStatusCode);
    using var createDoc = JsonDocument.Parse(await createRes.Content.ReadAsStringAsync());
    var frameToken = createDoc.RootElement.GetProperty("frameToken").GetString()!;

    // 2. Default frame serves strict connect-src 'none' + form-action 'none' and hasInternet=false.
    using var frameBefore = await client.GetAsync($"/api/windows/w_net/frame?token={Uri.EscapeDataString(frameToken)}");
    Assert.Equal(HttpStatusCode.OK, frameBefore.StatusCode);
    var cspBefore = string.Join(", ", frameBefore.Headers.GetValues("Content-Security-Policy"));
    Assert.Contains("connect-src 'none'", cspBefore);
    Assert.Contains("form-action 'none'", cspBefore);
    var bodyBefore = await frameBefore.Content.ReadAsStringAsync();
    Assert.Contains("hasInternet=false", bodyBefore);

    // 3. Agent (Bearer token), iframe (X-Quixote-Frame-Token), and null-origin requests cannot self-approve.
    using var agentApprove = new HttpRequestMessage(HttpMethod.Post, "/api/windows/w_net/internet")
    {
      Content = new StringContent("{\"approved\":true}", Encoding.UTF8, "application/json")
    };
    agentApprove.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
    Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(agentApprove)).StatusCode);

    using var iframeApprove = new HttpRequestMessage(HttpMethod.Post, "/api/windows/w_net/internet")
    {
      Content = new StringContent("{\"approved\":true}", Encoding.UTF8, "application/json")
    };
    iframeApprove.Headers.Add("X-Quixote-Frame-Token", frameToken);
    Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(iframeApprove)).StatusCode);

    using var nullOriginApprove = new HttpRequestMessage(HttpMethod.Post, "/api/windows/w_net/internet")
    {
      Content = new StringContent("{\"approved\":true}", Encoding.UTF8, "application/json")
    };
    nullOriginApprove.Headers.Add("Origin", "null");
    Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(nullOriginApprove)).StatusCode);

    // 3b. Forged-Origin request from a local process/agent (no UI approval token, wrong token, or session token) is refused.
    using var forgedOriginNoToken = new HttpRequestMessage(HttpMethod.Post, "/api/windows/w_net/internet")
    {
      Content = new StringContent("{\"approved\":true}", Encoding.UTF8, "application/json")
    };
    forgedOriginNoToken.Headers.Add("Origin", host.WebUiUrl.TrimEnd('/'));
    Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(forgedOriginNoToken)).StatusCode);

    using var forgedOriginSessionToken = new HttpRequestMessage(HttpMethod.Post, "/api/windows/w_net/internet")
    {
      Content = new StringContent("{\"approved\":true}", Encoding.UTF8, "application/json")
    };
    forgedOriginSessionToken.Headers.Add("Origin", host.WebUiUrl.TrimEnd('/'));
    forgedOriginSessionToken.Headers.Add("X-Quixote-Ui-Token", token);
    Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(forgedOriginSessionToken)).StatusCode);

    // 3c. Verify UI approval token is never exposed in host endpoints or frame HTML.
    var healthText = await client.GetStringAsync("/api/health");
    var sessionText = await client.GetStringAsync("/api/session");
    Assert.DoesNotContain(host.UiApprovalToken, healthText);
    Assert.DoesNotContain(host.UiApprovalToken, sessionText);
    Assert.DoesNotContain(host.UiApprovalToken, bodyBefore);

    // 4. App UI approves internet access with same-origin + UI-only approval token.
    using var uiApprove = new HttpRequestMessage(HttpMethod.Post, "/api/windows/w_net/internet")
    {
      Content = new StringContent("{\"approved\":true}", Encoding.UTF8, "application/json")
    };
    uiApprove.Headers.Add("Origin", host.WebUiUrl.TrimEnd('/'));
    uiApprove.Headers.Add("X-Quixote-Ui-Token", host.UiApprovalToken);
    using var uiApproveRes = await client.SendAsync(uiApprove);
    Assert.Equal(HttpStatusCode.OK, uiApproveRes.StatusCode);

    // 5. Frame now serves HTTPS-only connect-src https: (blocks loopback http://127.0.0.1/localhost/[::1]), keeps form-action 'none'.
    using var frameAfter = await client.GetAsync($"/api/windows/w_net/frame?token={Uri.EscapeDataString(frameToken)}");
    Assert.Equal(HttpStatusCode.OK, frameAfter.StatusCode);
    var cspAfter = string.Join(", ", frameAfter.Headers.GetValues("Content-Security-Policy"));
    Assert.Contains("connect-src https:", cspAfter);
    Assert.DoesNotContain("connect-src http:", cspAfter);
    Assert.Contains("form-action 'none'", cspAfter);
    var bodyAfter = await frameAfter.Content.ReadAsStringAsync();
    Assert.Contains("hasInternet=true", bodyAfter);

    // 6. Publishing a new HTML version resets internet approval and reverts CSP to connect-src 'none'.
    using var updateReq = new HttpRequestMessage(HttpMethod.Post, "/api/windows")
    {
      Content = new StringContent(
        JsonSerializer.Serialize(new { id = "w_net", type = "html", title = "Rates", payload = new { html = "<p>v2</p>" } }),
        Encoding.UTF8,
        "application/json")
    };
    updateReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
    using var updateRes = await client.SendAsync(updateReq);
    Assert.Equal(HttpStatusCode.OK, updateRes.StatusCode);

    using var frameV2 = await client.GetAsync($"/api/windows/w_net/frame?token={Uri.EscapeDataString(frameToken)}");
    var cspV2 = string.Join(", ", frameV2.Headers.GetValues("Content-Security-Policy"));
    Assert.Contains("connect-src 'none'", cspV2);
    var bodyV2 = await frameV2.Content.ReadAsStringAsync();
    Assert.Contains("hasInternet=false", bodyV2);
  }

  [Fact]
  public void DefaultAgentFraming_DocumentsSandboxCapabilitiesAndInternetApproval()
  {
    var framing = QuixoteHostSession.DefaultAgentFraming;
    Assert.Contains("<form>", framing);
    Assert.Contains("download", framing);
    Assert.Contains("confirm()", framing);
    Assert.Contains("requestInternet", framing);
    Assert.Contains("new HTML version resets approval", framing);
    Assert.Contains("127.0.0.1", framing);
  }
}
