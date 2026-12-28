using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Quixote.Host;
using Xunit;

namespace Quixote.Tests;

public sealed class WindowScriptErrorTests
{
  [Fact]
  public void ScriptError_IsCapped_NotSerialized_AndClearedOnlyByNewHtml()
  {
    var store = new ChatWindowStore();
    store.UpsertHtml("<p>1</p>", "w");
    store.ReportError("w", new string('x', 900));
    Assert.Equal(500, store.GetState("w")!.LastError!.Length);
    Assert.DoesNotContain("xxxx", JsonSerializer.Serialize(store.Get("w")));

    store.Patch("w", JsonNode.Parse("""{"payload":{"data":{"a":1}}}""")!.AsObject());
    store.UpsertHtml("<p>1</p>", "w");
    Assert.NotNull(store.GetState("w")!.LastError);

    store.UpsertHtml("<p>2</p>", "w");
    Assert.Null(store.GetState("w")!.LastError);
  }

  [Fact]
  public async Task ErrorRoute_NeedsTheFrameToken_AndShowsInState()
  {
    await using var host = await QuixoteHostSession.StartAsync(new QuixoteHostOptions { RequireWebUi = false });
    using var client = new HttpClient { BaseAddress = new Uri(host.WebUiUrl) };
    using var cli = new HttpClient { BaseAddress = new Uri(host.WebUiUrl) };
    cli.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", host.SessionToken);

    using var create = new HttpRequestMessage(HttpMethod.Post, "/api/windows")
    {
      Content = new StringContent("<p>x</p>", Encoding.UTF8, "text/html")
    };
    create.Headers.Add("X-Quixote-Id", "err");
    using var created = JsonDocument.Parse(await (await cli.SendAsync(create)).Content.ReadAsStringAsync());
    var token = created.RootElement.GetProperty("frameToken").GetString()!;

    HttpRequestMessage Report(string? frameToken)
    {
      var req = new HttpRequestMessage(HttpMethod.Post, "/api/windows/err/error")
      {
        Content = new StringContent("""{"message":"boom"}""", Encoding.UTF8, "application/json")
      };
      if (frameToken is not null) req.Headers.Add("X-Quixote-Frame-Token", frameToken);
      return req;
    }

    Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(Report(null))).StatusCode);
    (await client.SendAsync(Report(token))).EnsureSuccessStatusCode();
    Assert.Contains("\"lastError\":\"boom\"", await cli.GetStringAsync("/api/windows/err/state"));
  }
}
