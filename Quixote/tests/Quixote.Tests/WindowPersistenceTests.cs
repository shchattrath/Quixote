using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Quixote.Host;
using Xunit;

namespace Quixote.Tests;

public sealed class WindowPersistenceTests : IDisposable
{
  private readonly string _dir = Directory.CreateTempSubdirectory("quixote-windows-").FullName;
  private string Saved => Path.Combine(_dir, "windows.json");

  public void Dispose() => Directory.Delete(_dir, recursive: true);

  private Task<QuixoteHostSession> StartHost() => QuixoteHostSession.StartAsync(
    new QuixoteHostOptions { RequireWebUi = false, QuixoteDataDirectory = _dir, PersistWindows = true });

  private static HttpClient Client(QuixoteHostSession host)
  {
    var client = new HttpClient { BaseAddress = new Uri(host.WebUiUrl) };
    client.DefaultRequestHeaders.Add("Authorization", $"Bearer {host.SessionToken}");
    return client;
  }

  private static async Task<JsonNode> Post(HttpClient client, string path, string json)
  {
    var response = await client.PostAsync(path, new StringContent(json, Encoding.UTF8, "application/json"));
    response.EnsureSuccessStatusCode();
    return JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
  }

  [Fact]
  public async Task OpenWindowsComeBackAfterAHostRestart_ClosedOnesStayClosed_AndNoTokenIsSaved()
  {
    string oldFrameToken, oldSessionToken;
    await using (var host = await StartHost())
    {
      using var client = Client(host);
      var created = await Post(client, "/api/windows",
        """{"id":"keep","type":"html","title":"Board","payload":{"html":"<p>board</p>","data":{"n":1}}}""");
      oldFrameToken = (string)created["frameToken"]!;
      oldSessionToken = host.SessionToken;
      await Post(client, "/api/windows", """{"id":"gone","type":"markdown","payload":{"markdown":"bye"}}""");
      await Post(client, "/api/windows", """{"id":"half","type":"markdown","status":"streaming"}""");
      (await client.PutAsync("/api/windows/keep/state",
        new StringContent("""{"state":{"pick":"b"},"expectedRevision":0}""", Encoding.UTF8, "application/json"))).EnsureSuccessStatusCode();
      (await client.DeleteAsync("/api/windows/gone")).EnsureSuccessStatusCode();

      var recordPath = Path.Combine(_dir, "windows", WindowStateFile.EncodeId("keep"), "record.json");
      var file = await File.ReadAllTextAsync(recordPath);
      Assert.DoesNotContain(oldFrameToken, file);
      Assert.DoesNotContain(oldSessionToken, file);
    }

    await using var restarted = await StartHost();
    using var again = Client(restarted);
    var snapshot = JsonNode.Parse(await again.GetStringAsync("/api/session"))!;
    var windows = snapshot["windows"]!.AsObject();
    Assert.Equal(["half", "keep"], windows.Select(w => w.Key).Order());
    var keep = windows["keep"]!;
    Assert.Equal("Board", (string?)keep["title"]);
    Assert.Equal("<p>board</p>", (string?)keep["payload"]!["html"]);
    Assert.Equal(1, (int)keep["payload"]!["data"]!["n"]!);
    Assert.Equal("b", (string?)keep["state"]!["pick"]);
    Assert.Equal(1, (int)keep["revision"]!);
    Assert.Equal("error", (string?)windows["half"]!["status"]);
    Assert.Equal(["half", "keep"], snapshot["messages"]!.AsArray()
      .Where(m => (string?)m!["role"] == "window").Select(m => (string)m!["windowId"]!).Order());

    var token = (string)keep["frameToken"]!;
    Assert.NotEqual(oldFrameToken, token);
    Assert.Equal(HttpStatusCode.OK, (await again.GetAsync($"/api/windows/keep/frame?token={token}")).StatusCode);
    Assert.NotEqual(HttpStatusCode.OK, (await again.GetAsync($"/api/windows/keep/frame?token={oldFrameToken}")).StatusCode);

    // No session yet: a click in a restored window must not start an agent in a guessed folder.
    var send = await again.PostAsync("/api/windows/keep/send", new StringContent("""{"action":"go"}""", Encoding.UTF8, "application/json"));
    Assert.Equal(HttpStatusCode.Conflict, send.StatusCode);
  }

  [Fact]
  public void ApprovalIsNotKept_AndASecondOwnerLeavesTheFileAlone()
  {
    using (var file = new WindowStateFile(_dir))
    {
      var store = new ChatWindowStore(file);
      store.UpsertHtml("<p/>", "w");
      store.SetInternetApproved("w", true);

      using var second = new WindowStateFile(_dir);
      new ChatWindowStore(second).UpsertHtml("<p/>", "intruder");
    }

    using var reopened = new WindowStateFile(_dir);
    var restored = new ChatWindowStore(reopened);
    Assert.False(restored.Get("w")!.InternetApproved);
    Assert.Null(restored.Get("intruder"));
    restored.Clear();
    Assert.Empty(reopened.Load());
  }

  [Theory]
  [InlineData("not json", true)]
  [InlineData("""{"version":99,"windows":[]}""", false)]
  public void AFileThatCannotBeUsedIsNeverLost(string content, bool replaced)
  {
    File.WriteAllText(Saved, content);
    using (var file = new WindowStateFile(_dir))
      new ChatWindowStore(file).UpsertHtml("<p/>", "w");

    if (replaced)
      Assert.Equal(content, File.ReadAllText(Directory.GetFiles(_dir, "*.corrupt").Single()));
    else
      Assert.Equal(content, File.ReadAllText(Saved));
  }
}
