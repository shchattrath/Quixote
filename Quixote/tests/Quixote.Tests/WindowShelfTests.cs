using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Quixote.Host;
using Xunit;

namespace Quixote.Tests;

public sealed class WindowShelfTests
{
  private static async Task<(QuixoteHostSession host, HttpClient client, string token)> StartHostAsync()
  {
    var host = await QuixoteHostSession.StartAsync(new QuixoteHostOptions { RequireWebUi = false });
    var client = new HttpClient { BaseAddress = new Uri(host.WebUiUrl) };
    return (host, client, host.SessionToken);
  }

  [Fact]
  public void ShelfIndexJson_MatchesShippedItemsAndVersions()
  {
    var root = WindowShelf.ResolveDefaultRoot();
    Assert.NotNull(root);
    var indexPath = Path.Combine(root!, "shelf.json");
    Assert.True(File.Exists(indexPath), "Expected shelf/shelf.json index file to exist.");

    using var doc = JsonDocument.Parse(File.ReadAllText(indexPath));
    var indexed = doc.RootElement.GetProperty("packages")
      .EnumerateArray()
      .ToDictionary(
        e => e.GetProperty("name").GetString()!,
        e => e.GetProperty("version").GetString()!,
        StringComparer.OrdinalIgnoreCase);

    var shelf = WindowShelf.LoadDefault();
    var items = shelf.ListAll();
    Assert.Equal(4, items.Count);
    Assert.Equal(indexed.Count, items.Count);
    foreach (var item in items)
    {
      Assert.True(indexed.TryGetValue(item.Name, out var indexedVersion), $"Missing '{item.Name}' in shelf.json");
      Assert.Equal(item.Version, indexedVersion);
      Assert.True(item.Bytes > 0);
    }
  }

  [Fact]
  public void PlainWordSearch_FindsExpectedShelfItems()
  {
    var shelf = WindowShelf.LoadDefault();
    var chartMatches = shelf.Search("bar chart plot");
    Assert.NotEmpty(chartMatches);
    Assert.Equal("chartjs", chartMatches[0].Name);

    var reactMatches = shelf.Search("react components");
    Assert.NotEmpty(reactMatches);
    Assert.Equal("preact-htm", reactMatches[0].Name);

    var iconMatches = shelf.Search("svg icons");
    Assert.NotEmpty(iconMatches);
    Assert.Equal("lucide-icons", iconMatches[0].Name);

    var ex = Assert.Throws<ShelfItemException>(() => shelf.Resolve(["chartjs@9.9.9"]));
    Assert.Equal("UNKNOWN_SHELF_ITEM", ex.Code);
    Assert.Contains("4.4.7", ex.Message);
  }

  [Fact]
  public void PathTraversalInManifest_IsRejected()
  {
    var tempRoot = Path.Combine(Path.GetTempPath(), $"qx-shelf-test-{Guid.NewGuid():N}");
    var itemDir = Path.Combine(tempRoot, "evil");
    Directory.CreateDirectory(itemDir);
    try
    {
      File.WriteAllText(Path.Combine(itemDir, "manifest.json"), """
        {
          "name": "evil",
          "version": "1.0.0",
          "kind": "lib",
          "description": "bad",
          "files": [{ "path": "../secret.js", "type": "js" }]
        }
        """);

      Assert.Throws<InvalidDataException>(() => new WindowShelf(tempRoot));
    }
    finally
    {
      Directory.Delete(tempRoot, recursive: true);
    }
  }

  [Fact]
  public async Task ShelfApi_AndFrameInlining_WorkOffline_AndExcludeShelfFrom512KbLimit()
  {
    var (host, client, token) = await StartHostAsync();
    await using var _ = host;

    // 1. Discovery API returns shipped items with globals & usage.
    using var listReq = new HttpRequestMessage(HttpMethod.Get, "/api/shelf?q=react");
    listReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
    using var listRes = await client.SendAsync(listReq);
    Assert.Equal(HttpStatusCode.OK, listRes.StatusCode);
    var listJson = await listRes.Content.ReadAsStringAsync();
    Assert.Contains("preact-htm", listJson);
    Assert.Contains("window.preact", listJson);

    // 2. Unknown shelf item returns 400 UNKNOWN_SHELF_ITEM with available list + hint.
    using var badReq = new HttpRequestMessage(HttpMethod.Post, "/api/windows")
    {
      Content = new StringContent(
        JsonSerializer.Serialize(new { id = "w_bad", type = "html", title = "Bad", libs = new[] { "does-not-exist" }, payload = new { html = "<p>hi</p>" } }),
        Encoding.UTF8,
        "application/json")
    };
    badReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
    using var badRes = await client.SendAsync(badReq);
    Assert.Equal(HttpStatusCode.BadRequest, badRes.StatusCode);
    var badBody = await badRes.Content.ReadAsStringAsync();
    Assert.Contains("UNKNOWN_SHELF_ITEM", badBody);
    Assert.Contains("preact-htm@", badBody);

    // 3. Create HTML window via text/html + X-Quixote-Libs (same path as `qx win html --lib`).
    // Use ~420KB HTML + chartjs (201KB) so combined rendered frame > 512KB, proving shelf bytes don't count against 512KB body limit.
    var padding = new string('a', 420 * 1024);
    using var htmlReq = new HttpRequestMessage(HttpMethod.Post, "/api/windows")
    {
      Content = new StringContent($"<div id='app'>hello</div><!-- {padding} -->", Encoding.UTF8, "text/html")
    };
    htmlReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
    htmlReq.Headers.Add("X-Quixote-Id", "w_shelf");
    htmlReq.Headers.Add("X-Quixote-Title", "Shelf App");
    htmlReq.Headers.Add("X-Quixote-Libs", "preact-htm, quixote-ui, chartjs");
    using var htmlRes = await client.SendAsync(htmlReq);
    Assert.Equal(HttpStatusCode.OK, htmlRes.StatusCode);
    using var winDoc = JsonDocument.Parse(await htmlRes.Content.ReadAsStringAsync());
    var frameToken = winDoc.RootElement.GetProperty("frameToken").GetString()!;

    // 4. Rendered frame inlines shelf CSS/JS + WindowFonts + strict CSP unchanged.
    using var frameRes = await client.GetAsync($"/api/windows/w_shelf/frame?token={Uri.EscapeDataString(frameToken)}");
    Assert.Equal(HttpStatusCode.OK, frameRes.StatusCode);
    var csp = string.Join(", ", frameRes.Headers.GetValues("Content-Security-Policy"));
    Assert.Contains("connect-src 'none'", csp);
    Assert.Contains("form-action 'none'", csp);
    var frameHtml = await frameRes.Content.ReadAsStringAsync();
    Assert.Contains("data-quixote-shelf=\"preact-htm@", frameHtml);
    Assert.Contains("data-quixote-shelf=\"quixote-ui@", frameHtml);
    Assert.Contains("data-quixote-shelf=\"chartjs@", frameHtml);
    Assert.Contains("data-quixote-fonts", frameHtml);
    Assert.True(Encoding.UTF8.GetByteCount(frameHtml) > QuixoteHostSession.MaxWindowBodyBytes);
  }
}
