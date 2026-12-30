using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Quixote.Engine;
using Quixote.Host;

namespace Quixote.Tests;

public sealed class ChatsTests : IDisposable
{
  private readonly string _data = Directory.CreateTempSubdirectory("quixote-chats-").FullName;
  private readonly List<Runtime> _runtimes = [];

  public void Dispose() => Directory.Delete(_data, recursive: true);

  [Fact]
  public async Task Chats_SurviveRestart_WithWindows_AndResumeTheAgent()
  {
    string id;
    await using (var host = await StartAsync())
    {
      using var http = Client(host);
      await Post(http, "/api/session/prompt", new { text = "plan the trip" });
      await Post(http, "/api/windows", new { id = "map", type = "mermaid", title = "Map", payload = new { source = "graph LR; A-->B;" } });
      id = (await Threads(http)).Single().Id;
    }

    await using var again = await StartAsync();
    using var client = Client(again);
    var chat = (await Threads(client)).Single();
    Assert.Equal((id, "plan the trip"), (chat.Id, chat.Title));
    var snapshot = await client.GetFromJsonAsync<SessionSnapshot>("/api/session");
    Assert.Contains(snapshot!.Messages, m => m.Text == "plan the trip");
    Assert.Contains(snapshot.Messages, m => m.WindowId == "map");

    await Post(client, "/api/session/prompt", new { text = "and book it" });
    Assert.Equal("session-1", _runtimes[^1].Resumed);
  }

  [Fact]
  public async Task Chats_RunSideBySide_UpToTheLimit_AndDeleteRemovesTheFile()
  {
    await using var host = await StartAsync();
    using var http = Client(host);
    var ids = new List<string> { (await Threads(http)).Single().Id };
    for (var i = 0; i < 4; i++)
    {
      var created = await Post(http, "/api/threads", new { });
      ids.Add((await created.Content.ReadFromJsonAsync<ChatSummary>())!.Id);
    }

    var working = ids.Take(4).Select(id => Post(http, $"/api/session/prompt?thread={id}", new { text = "hold" })).ToList();
    await WaitFor(async () => (await Threads(http)).Count(t => t.Status == "working") == 4);

    var fifth = await http.PostAsJsonAsync($"/api/session/prompt?thread={ids[4]}", new { text = "me too" });
    Assert.Equal(HttpStatusCode.Conflict, fifth.StatusCode);

    foreach (var runtime in _runtimes) runtime.Release();
    await Task.WhenAll(working);

    // With the others idle, one of them makes room.
    await Post(http, $"/api/session/prompt?thread={ids[4]}", new { text = "me too" });
    Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync("/api/session?thread=nope")).StatusCode);

    // One chat's agent cannot take over another chat's window.
    var window = new { id = "todo", type = "mermaid", title = "Todo", payload = new { source = "graph LR; A-->B;" } };
    async Task<HttpStatusCode> CreateAs(string chat)
    {
      using var request = new HttpRequestMessage(HttpMethod.Post, "/api/windows") { Content = JsonContent.Create(window) };
      request.Headers.Add("X-Quixote-Thread", chat);
      return (await http.SendAsync(request)).StatusCode;
    }

    Assert.Equal(HttpStatusCode.OK, await CreateAs(ids[1]));
    Assert.Equal(HttpStatusCode.Conflict, await CreateAs(ids[2]));

    var path = Path.Combine(_data, "chats", ids[0] + ".json");
    Assert.True(File.Exists(path));
    (await http.DeleteAsync($"/api/threads/{ids[0]}")).EnsureSuccessStatusCode();
    Assert.False(File.Exists(path));
    Assert.Equal(4, (await Threads(http)).Count);
  }

  [Fact]
  public async Task Chats_ShowTheirLatestMessages_AndWhatTheyAskToRun_InEveryOpenChat()
  {
    await using var host = await StartAsync(allowAll: false);
    using var http = Client(host);
    var asking = (await Threads(http)).Single().Id;
    var watching = (await (await Post(http, "/api/threads", new { })).Content.ReadFromJsonAsync<ChatSummary>())!.Id;

    // The page follows only the chat it shows, so that chat's stream must carry news of the others.
    using var stream = new StreamReader(await http.GetStreamAsync($"/api/events?thread={watching}"));
    async Task<ChatSummary> Told(Func<ChatSummary, bool> match)
    {
      using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
      for (var name = ""; ;)
      {
        var line = await stream.ReadLineAsync(limit.Token) ?? throw new EndOfStreamException();
        if (line.StartsWith("event: ")) name = line[7..];
        if (name != "chats" || !line.StartsWith("data: ")) continue;
        var chat = JsonSerializer.Deserialize<ThreadList>(line[6..], JsonSerializerOptions.Web)!.Threads.Single(t => t.Id == asking);
        if (match(chat)) return chat;
      }
    }

    var prompt = Post(http, $"/api/session/prompt?thread={asking}", new { text = "ask twice\n" + new string('x', 300) });
    var chat = await Told(c => c.Pending is not null);
    Assert.Equal(("one", "npm test"), (chat.Pending!.RequestId, chat.Pending.Detail));
    Assert.Equal("user", chat.Tail.Single().Role);
    Assert.Equal(201, chat.Tail.Single().Text.Length);

    // Answering the first shows the second, and answering that shows none.
    await Post(http, $"/api/session/permissions/one?thread={asking}", new { optionId = "allow" });
    await Told(c => c.Pending?.RequestId == "two");
    await Post(http, $"/api/session/permissions/two?thread={asking}", new { optionId = "allow" });
    await Told(c => c.Pending is null);

    foreach (var runtime in _runtimes) runtime.Release();
    await prompt;
    chat = await Told(c => c.Status == "idle" && c.Tail.Count == 2);
    // The window check's own lines are not part of what the agent said.
    Assert.Equal(("assistant", "Both ran."), (chat.Tail[1].Role, chat.Tail[1].Text));
    Assert.Equal("Both ran.", chat.Preview);
  }

  [Fact]
  public async Task WindowsWithNoSavedConversation_AreKeptButJoinNoChat()
  {
    await using (var host = await StartAsync())
    {
      using var http = Client(host);
      await Post(http, "/api/windows", new { id = "map", type = "mermaid", title = "Map", payload = new { source = "graph LR; A-->B;" } });
    }

    Directory.Delete(Path.Combine(_data, "chats"), recursive: true);

    await using var again = await StartAsync();
    using var client = Client(again);
    var snapshot = await client.GetFromJsonAsync<SessionSnapshot>("/api/session");
    Assert.Empty(snapshot!.Messages);
    Assert.True(snapshot.Windows!.ContainsKey("map"));

    // Clearing a chat must not take a window it never showed.
    await Post(client, "/api/session/start", new { providerId = "claude", cwd = _data, reset = true });
    snapshot = await client.GetFromJsonAsync<SessionSnapshot>("/api/session");
    Assert.True(snapshot!.Windows!.ContainsKey("map"));
  }

  private Task<QuixoteHostSession> StartAsync(bool allowAll = true) => QuixoteHostSession.StartAsync(new QuixoteHostOptions
  {
    RequireWebUi = false,
    InstallExternalIntegrations = false,
    PersistWindows = true,
    AllowAll = allowAll,
    QuixoteDataDirectory = _data,
    RuntimeFactory = () =>
    {
      var runtime = new Runtime();
      lock (_runtimes) _runtimes.Add(runtime);
      return runtime;
    }
  });

  private static HttpClient Client(QuixoteHostSession host)
  {
    var http = new HttpClient { BaseAddress = new Uri(host.WebUiUrl) };
    http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", host.SessionToken);
    return http;
  }

  private static async Task<HttpResponseMessage> Post(HttpClient http, string path, object body)
  {
    var response = await http.PostAsJsonAsync(path, body);
    Assert.True(response.IsSuccessStatusCode, $"{path}: {response.StatusCode} {await response.Content.ReadAsStringAsync()}");
    return response;
  }

  private static async Task<IReadOnlyList<ChatSummary>> Threads(HttpClient http) =>
    (await http.GetFromJsonAsync<ThreadList>("/api/threads"))!.Threads;

  private static async Task WaitFor(Func<Task<bool>> done)
  {
    for (var i = 0; i < 200 && !await done(); i++) await Task.Delay(25);
    Assert.True(await done());
  }

  private sealed record ThreadList(IReadOnlyList<ChatSummary> Threads);

  private sealed class Runtime : IProviderRuntime
  {
    private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public string? Resumed { get; private set; }
    public RuntimeConnectionState State { get; private set; } = RuntimeConnectionState.Offline;
    public string? ProviderId { get; private set; }
    public string? Cwd { get; private set; }
    public string? SessionId { get; private set; }
    public IReadOnlyList<ModelOption> AvailableModels => [];
    public string? CurrentModelId => null;
    public void Release() => _release.TrySetResult();

    public event Action<RuntimeConnectionState, string?>? OnStateChanged;
    public event Action<TurnResult>? OnTurnCompleted;
#pragma warning disable CS0067
    public event Action<string>? OnTextChunk;
    public event Action<string>? OnThoughtChunk;
    public event Action<string?>? OnPlanUpdated;
    public event Action<ToolUpdate>? OnToolUpdate;
    public event Action<PermissionRequest>? OnPermissionRequested;
#pragma warning restore CS0067

    public Task<string> StartAsync(string cwd, IReadOnlyList<McpServerConfig>? mcpServers, RuntimeStartOptions options, CancellationToken ct = default)
    {
      (ProviderId, Cwd, Resumed, SessionId) = (options.ProviderId, cwd, options.ResumeSessionId, "session-1");
      Set(RuntimeConnectionState.Ready);
      return Task.FromResult(SessionId);
    }

    public async Task<TurnResult> SendPromptAsync(IReadOnlyList<PromptBlock> blocks, CancellationToken ct = default)
    {
      Set(RuntimeConnectionState.Working);
      if (blocks.Any(b => b.Text?.Contains("hold") == true)) await _release.Task.WaitAsync(ct);
      if (blocks.Any(b => b.Text?.Contains("ask twice") == true))
      {
        Set(RuntimeConnectionState.WaitingPermission);
        foreach (var id in (string[])["one", "two"])
        {
          OnPermissionRequested?.Invoke(new PermissionRequest(id, null, "Run the tests", "npm test", [new PermissionOption("allow", "Allow once", "allow_once")]));
        }

        await _release.Task.WaitAsync(ct);
        OnTextChunk?.Invoke("Both ran.\nSEEN: a chart");
      }
      var result = new TurnResult("end_turn");
      Set(RuntimeConnectionState.Ready);
      OnTurnCompleted?.Invoke(result);
      return result;
    }

    public Task SetModelAsync(string modelId, CancellationToken ct = default) => Task.CompletedTask;
    public Task CancelTurnAsync(CancellationToken ct = default) => Task.CompletedTask;
    public Task RespondPermissionAsync(string requestId, string? optionId, CancellationToken ct = default) => Task.CompletedTask;
    public Task SetConfigOptionAsync(string key, string value, CancellationToken ct = default) => Task.CompletedTask;

    public Task StopAsync(CancellationToken ct = default)
    {
      Set(RuntimeConnectionState.Offline);
      return Task.CompletedTask;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private void Set(RuntimeConnectionState state)
    {
      State = state;
      OnStateChanged?.Invoke(state, null);
    }
  }
}
