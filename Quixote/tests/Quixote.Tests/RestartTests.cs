using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Quixote.Engine;
using Quixote.Host;

namespace Quixote.Tests;

/// <summary>What the user finds after quitting Quixote, or after it dies, and opening it again.</summary>
public sealed class RestartTests : IDisposable
{
  private readonly string _root = Directory.CreateTempSubdirectory("quixote-restart-").FullName;
  private readonly List<Runtime> _runtimes = [];
  private string Data => Path.Combine(_root, "data");

  // What the fake provider does next.
  private bool _canResume = true;

  public void Dispose() => Directory.Delete(_root, recursive: true);

  [Fact]
  public async Task NothingDone_StaysOneEmptyChat_AndWritesNoChatFile()
  {
    for (var launch = 0; launch < 3; launch++)
    {
      await using var app = await OpenAsync();
      var chat = Assert.Single(await app.Threads());
      Assert.Equal(("New chat", 0, "idle"), (chat.Title, chat.MessageCount, chat.Status));
      var snapshot = await app.Session();
      Assert.Empty(snapshot.Messages);
      Assert.Empty(snapshot.Windows!);
    }

    Assert.Empty(ChatFiles());
  }

  [Fact]
  public async Task SeveralChats_KeepTheirOwnMessagesWindowsAndNames_AndTheLatestOpens()
  {
    string first, second;
    await using (var app = await OpenAsync())
    {
      first = (await app.Threads()).Single().Id;
      await app.Say("alpha", first);
      await app.Window("a-window", first);
      second = await app.NewChat();
      await app.Say("beta", second);
      await app.Window("b-window", second);
      await app.Rename(first, "Alpha work");
      await app.NewChat(); // never used, so it should not come back
    }

    await using var again = await OpenAsync();
    Assert.Equal([(second, "beta"), (first, "Alpha work")], (await again.Threads()).Select(t => (t.Id, t.Title)));
    var latest = await again.Session();
    Assert.Equal(second, latest.ThreadId);
    Assert.Equal(["b-window"], Anchors(latest));
    Assert.Equal(["beta"], Said(latest));
    var older = await again.Session(first);
    Assert.Equal(["a-window"], Anchors(older));
    Assert.Equal(["alpha"], Said(older));
  }

  [Fact]
  public async Task ManyLaunchesWithNoAction_ChangeNothing_AndStartNoAgent()
  {
    await using (var app = await OpenAsync())
    {
      await app.Say("plan the trip");
      await app.Window("map");
    }

    var saved = Saved();
    var windows = File.ReadAllText(Path.Combine(Data, "windows.json"));
    var started = _runtimes.Sum(r => r.Starts);
    for (var launch = 0; launch < 3; launch++)
    {
      await using var app = await OpenAsync();
      var snapshot = await app.Session();
      Assert.Equal(RuntimeConnectionState.Offline, snapshot.State);
      Assert.Equal(["map"], Anchors(snapshot));
      Assert.Equal("idle", (await app.Threads()).Single().Status);
    }

    Assert.Equal(started, _runtimes.Sum(r => r.Starts));
    Assert.Equal(saved, Saved());
    Assert.Equal(windows, File.ReadAllText(Path.Combine(Data, "windows.json")));
  }

  [Fact]
  public async Task DeletedChat_StaysDeleted_AndItsWindowMovesToTheChatThatIsLeft()
  {
    string kept, gone;
    await using (var app = await OpenAsync())
    {
      kept = (await app.Threads()).Single().Id;
      await app.Say("keep me", kept);
      gone = await app.NewChat();
      await app.Say("delete me", gone);
      await app.Window("orphan", gone);
      (await app.Http.DeleteAsync($"/api/threads/{gone}")).EnsureSuccessStatusCode();
    }

    await using var again = await OpenAsync();
    Assert.Equal(kept, Assert.Single(await again.Threads()).Id);
    Assert.Equal(["orphan"], Anchors(await again.Session()));
  }

  [Fact]
  public async Task ClearedChat_StaysCleared()
  {
    await using (var app = await OpenAsync())
    {
      await app.Say("old");
      await app.Window("old-window");
      await app.Post("/api/session/start", new { providerId = "claude", cwd = _root, reset = true });
    }

    await using var again = await OpenAsync();
    var snapshot = await again.Session();
    Assert.Empty(snapshot.Messages);
    Assert.Empty(snapshot.Windows!);
  }

  [Fact]
  public async Task ClosedWindow_DoesNotComeBack()
  {
    await using (var app = await OpenAsync())
    {
      await app.Say("hi");
      await app.Window("stays");
      await app.Window("goes");
      (await app.Http.PatchAsJsonAsync("/api/windows/goes", new { status = "closed" })).EnsureSuccessStatusCode();
    }

    await using var again = await OpenAsync();
    var snapshot = await again.Session();
    Assert.Equal(["stays"], Anchors(snapshot));
    Assert.Equal(["stays"], snapshot.Windows!.Keys);
  }

  [Fact]
  public async Task QuitMidReply_KeepsWhatHadArrived_AndComesBackIdle()
  {
    await using (var app = await OpenAsync())
    {
      _ = app.StartTurn("hold please");
      await WaitFor(() => _runtimes.Any(r => r.Working));
      _runtimes.Single(r => r.Working).Say("half an ans");
    }

    await using var again = await OpenAsync();
    var snapshot = await again.Session();
    Assert.Equal(["hold please", "half an ans"], Said(snapshot));
    Assert.Equal(RuntimeConnectionState.Offline, snapshot.State);
    Assert.Equal("idle", (await again.Threads()).Single().Status);
  }

  [Fact]
  public async Task KilledMidReply_KeepsTheQuestion_LosesThePartialReply_AndAcceptsTheNextMessage()
  {
    var afterKill = Path.Combine(_root, "after-kill");
    await using (var app = await OpenAsync())
    {
      await app.Say("first");
      _ = app.StartTurn("hold please");
      await WaitFor(() => _runtimes.Any(r => r.Working));
      _runtimes.Single(r => r.Working).Say("half an ans");
      // The disk as it is now is all a force quit leaves behind.
      Copy(Data, afterKill);
    }

    await using var again = await OpenAsync(afterKill);
    Assert.Equal(["first", "hold please"], Said(await again.Session()));
    Assert.Equal("idle", (await again.Threads()).Single().Status);
    await again.Say("are you there");
    Assert.Equal("session-1", _runtimes[^1].Resumed);
  }

  [Fact]
  public async Task QuitWhileAskingForApproval_ComesBackWithNothingToApprove()
  {
    await using (var app = await OpenAsync())
    {
      _ = app.StartTurn("hold please");
      await WaitFor(() => _runtimes.Any(r => r.Working));
      _runtimes.Single(r => r.Working).Ask();
      Assert.Single((await app.Session()).PendingPermissions);
    }

    await using var again = await OpenAsync();
    Assert.Empty((await again.Session()).PendingPermissions);
    Assert.Equal("idle", (await again.Threads()).Single().Status);
  }

  [Fact]
  public async Task AgentThatForgot_GetsTheSavedMessages_AndSaysSoOnlyOnce()
  {
    await using (var app = await OpenAsync())
    {
      await app.Say("remember the blue door");
    }

    _canResume = false;
    for (var launch = 0; launch < 2; launch++)
    {
      await using var app = await OpenAsync();
      await app.Say("again " + launch);
      Assert.Contains("remember the blue door", _runtimes[^1].LastPrompt);
      Assert.Single((await app.Session()).Messages, m => m.Role == "system" && m.Text.StartsWith("Could not restore"));
    }
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task WindowAgentInterruptedMidTask_DoesNotStartAgain_AndItsWindowTakesANewMessage(bool killed)
  {
    var data = Data;
    await using (var app = await OpenAsync())
    {
      await app.Say("build me a map");
      await app.Window("map");
      await app.TellWindow("map", "hold please");
      await WaitFor(() => _runtimes.Any(r => r.Working));
      await app.TellWindow("map", "queued behind it");
      await WaitFor(async () => (await app.WindowAgent("map")).GetProperty("queued").GetInt32() == 1);
      if (killed) Copy(Data, data = Path.Combine(_root, "after-kill"));
    }

    var started = _runtimes.Sum(r => r.Starts);
    await using var again = await OpenAsync(data);
    Assert.Equal(["map"], Anchors(await again.Session()));
    var view = await again.WindowAgent("map");
    Assert.False(view.GetProperty("working").GetBoolean());
    Assert.Equal(0, view.GetProperty("queued").GetInt32());
    // Its own conversation is not saved.
    Assert.Equal(0, view.GetProperty("messages").GetArrayLength());
    Assert.Equal(started, _runtimes.Sum(r => r.Starts));

    await again.TellWindow("map", "carry on");
    await WaitFor(() => _runtimes[^1].LastPrompt.Contains("carry on"));
    Assert.DoesNotContain("queued behind it", _runtimes[^1].LastPrompt);
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task TheNextMessage_UsesTheSavedProviderAndFolder_UnlessTheFolderIsGone(bool deleted)
  {
    var project = Directory.CreateDirectory(Path.Combine(_root, "project")).FullName;
    await using (var app = await OpenAsync())
    {
      await app.Post("/api/session/prompt", new { text = "here", cwd = project, providerId = "claude" });
    }

    if (deleted) Directory.Delete(project);

    await using var again = await OpenAsync();
    Assert.Equal(deleted ? null : project, (await again.Session()).Cwd);
    await again.Post("/api/session/prompt", new { text = "still here?" });
    Assert.Equal("claude", _runtimes[^1].ProviderId);
    Assert.Equal(deleted ? Directory.GetCurrentDirectory() : project, _runtimes[^1].Cwd);
  }

  [Fact]
  public async Task WindowOpenedBeforeAnythingWasTyped_IsStillInThatNewChatAfterRestart()
  {
    await using (var app = await OpenAsync()) await app.Window("early");

    await using var again = await OpenAsync();
    var chat = Assert.Single(await again.Threads());
    Assert.Equal(("New chat", 0), (chat.Title, chat.MessageCount));
    Assert.Equal(["early"], Anchors(await again.Session()));
  }

  [Fact]
  public async Task OneDamagedChatFile_DoesNotTakeTheOthersWithIt()
  {
    await using (var app = await OpenAsync())
    {
      await app.Say("good chat");
    }

    var damaged = Path.Combine(Data, "chats", "damaged.json");
    File.WriteAllText(damaged, "{ half a fi");
    File.WriteAllText(Path.Combine(Data, "chats", "interrupted.json.tmp"), "{");

    await using (var app = await OpenAsync())
    {
      Assert.Equal("good chat", Assert.Single(await app.Threads()).Title);
    }

    Assert.Equal("{ half a fi", File.ReadAllText(damaged));
  }

  [Theory(Skip = "Known bug: chats load without the windows, save that, and never get them back.")]
  [InlineData("damaged")]
  [InlineData("held by another Quixote")]
  public async Task WindowsFileThatCannotBeRead_DoesNotUnlinkWindowsFromTheirChatForGood(string problem)
  {
    await using (var app = await OpenAsync())
    {
      await app.Say("show me a map");
      await app.Window("map");
    }

    var path = Path.Combine(Data, "windows.json");
    var good = File.ReadAllText(path);
    FileStream? other = null;
    if (problem == "damaged") File.WriteAllText(path, "{ half a fi");
    else other = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

    await using (await OpenAsync())
    {
    }

    // The file is readable again: restored from a copy, or the other Quixote has quit.
    other?.Dispose();
    File.WriteAllText(path, good);

    await using var again = await OpenAsync();
    Assert.Equal(["map"], Anchors(await again.Session()));
  }

  [Fact(Skip = "Known bug: the port is new on every launch, so the theme and chat list setting are forgotten.")]
  public async Task TheAppKeepsItsAddress_SoWhatThePageRemembersSurvives()
  {
    // The page keeps the theme and the open or closed chat list in localStorage, which belongs to one address.
    string first;
    await using (var app = await OpenAsync()) first = app.Address;
    await using var again = await OpenAsync();
    Assert.Equal(first, again.Address);
  }

  private static string[] Anchors(SessionSnapshot s) => [.. s.Messages.Where(m => m.WindowId is not null).Select(m => m.WindowId!)];

  private static string[] Said(SessionSnapshot s) => [.. s.Messages.Where(m => m.Role is "user" or "assistant").Select(m => m.Text)];

  private string[] ChatFiles() =>
    Directory.Exists(Path.Combine(Data, "chats")) ? Directory.GetFiles(Path.Combine(Data, "chats"), "*.json") : [];

  private string Saved() => string.Join('\n', ChatFiles().Order().Select(File.ReadAllText));

  private static void Copy(string from, string to)
  {
    Directory.CreateDirectory(to);
    foreach (var directory in Directory.GetDirectories(from)) Copy(directory, Path.Combine(to, Path.GetFileName(directory)));
    foreach (var file in Directory.GetFiles(from).Where(f => !f.EndsWith(".lock")))
    {
      File.Copy(file, Path.Combine(to, Path.GetFileName(file)));
    }
  }

  private static async Task WaitFor(Func<bool> done)
  {
    for (var i = 0; i < 200 && !done(); i++) await Task.Delay(25);
    Assert.True(done());
  }

  private static async Task WaitFor(Func<Task<bool>> done)
  {
    for (var i = 0; i < 200 && !await done(); i++) await Task.Delay(25);
    Assert.True(await done());
  }

  private async Task<App> OpenAsync(string? data = null)
  {
    var host = await QuixoteHostSession.StartAsync(new QuixoteHostOptions
    {
      RequireWebUi = false,
      InstallExternalIntegrations = false,
      PersistWindows = true,
      QuixoteDataDirectory = data ?? Data,
      RuntimeFactory = () =>
      {
        var runtime = new Runtime(() => _canResume);
        lock (_runtimes) _runtimes.Add(runtime);
        return runtime;
      }
    });
    return new App(host, _root);
  }

  private sealed class App : IAsyncDisposable
  {
    private readonly QuixoteHostSession _host;
    private readonly string _cwd;

    public App(QuixoteHostSession host, string cwd)
    {
      (_host, _cwd) = (host, cwd);
      Http = new HttpClient { BaseAddress = new Uri(host.WebUiUrl) };
      Http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", host.SessionToken);
    }

    public HttpClient Http { get; }
    public string Address => Http.BaseAddress!.GetLeftPart(UriPartial.Authority);

    public async Task<HttpResponseMessage> Post(string path, object body)
    {
      var response = await Http.PostAsJsonAsync(path, body);
      Assert.True(response.IsSuccessStatusCode, $"{path}: {response.StatusCode} {await response.Content.ReadAsStringAsync()}");
      return response;
    }

    private static string In(string? chat) => chat is null ? "" : $"?thread={chat}";

    public Task Say(string text, string? chat = null) => Post("/api/session/prompt" + In(chat), new { text, cwd = _cwd });

    /// <summary>A turn still running when the app goes away, so its request may fail.</summary>
    public Task StartTurn(string text) => Http.PostAsJsonAsync("/api/session/prompt", new { text, cwd = _cwd });

    public async Task Window(string id, string? chat = null)
    {
      using var request = new HttpRequestMessage(HttpMethod.Post, "/api/windows")
      {
        Content = JsonContent.Create(new { id, type = "mermaid", title = id, payload = new { source = "graph LR; A-->B;" } })
      };
      if (chat is not null) request.Headers.Add("X-Quixote-Thread", chat);
      (await Http.SendAsync(request)).EnsureSuccessStatusCode();
    }

    /// <summary>What the user types into a window's own agent.</summary>
    public async Task TellWindow(string id, string text)
    {
      // Not Http: its token marks a request as an agent's, and only the user may do this.
      using var user = new HttpClient { BaseAddress = Http.BaseAddress };
      using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/windows/{id}/agent/message") { Content = JsonContent.Create(new { text }) };
      request.Headers.Add("Origin", Address);
      request.Headers.Add("X-Quixote-Ui-Token", _host.UiApprovalToken);
      var response = await user.SendAsync(request);
      Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode} {await response.Content.ReadAsStringAsync()}");
    }

    public async Task<JsonElement> WindowAgent(string id) =>
      await Http.GetFromJsonAsync<JsonElement>($"/api/windows/{id}/agent");

    public async Task<string> NewChat() =>
      (await (await Post("/api/threads", new { })).Content.ReadFromJsonAsync<ChatSummary>())!.Id;

    public async Task Rename(string id, string title) =>
      (await Http.PatchAsJsonAsync($"/api/threads/{id}", new { title })).EnsureSuccessStatusCode();

    public async Task<IReadOnlyList<ChatSummary>> Threads() =>
      (await Http.GetFromJsonAsync<ThreadList>("/api/threads"))!.Threads;

    public async Task<SessionSnapshot> Session(string? chat = null) =>
      (await Http.GetFromJsonAsync<SessionSnapshot>("/api/session" + In(chat)))!;

    public async ValueTask DisposeAsync()
    {
      await _host.DisposeAsync();
      Http.Dispose();
    }
  }

  private sealed record ThreadList(IReadOnlyList<ChatSummary> Threads);

  private sealed class Runtime(Func<bool> canResume) : IProviderRuntime
  {
    private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public int Starts { get; private set; }
    public bool Working { get; private set; }
    public string? Resumed { get; private set; }
    public string LastPrompt { get; private set; } = "";
    public bool SessionResumed => Resumed is not null && canResume();
    public RuntimeConnectionState State { get; private set; } = RuntimeConnectionState.Offline;
    public string? ProviderId { get; private set; }
    public string? Cwd { get; private set; }
    public string? SessionId { get; private set; }
    public IReadOnlyList<ModelOption> AvailableModels => [];
    public string? CurrentModelId => null;

    public event Action<RuntimeConnectionState, string?>? OnStateChanged;
    public event Action<string>? OnTextChunk;
    public event Action<PermissionRequest>? OnPermissionRequested;
    public event Action<TurnResult>? OnTurnCompleted;
#pragma warning disable CS0067
    public event Action<string>? OnThoughtChunk;
    public event Action<string?>? OnPlanUpdated;
    public event Action<ToolUpdate>? OnToolUpdate;
#pragma warning restore CS0067

    public void Say(string text) => OnTextChunk?.Invoke(text);

    public void Ask()
    {
      Set(RuntimeConnectionState.WaitingPermission);
      OnPermissionRequested?.Invoke(new PermissionRequest("p1", null, "Run a command", null, [new PermissionOption("no", "Reject", "reject_once")]));
    }

    public Task<string> StartAsync(string cwd, IReadOnlyList<McpServerConfig>? mcpServers, RuntimeStartOptions options, CancellationToken ct = default)
    {
      Starts++;
      (ProviderId, Cwd, Resumed, SessionId) = (options.ProviderId, cwd, options.ResumeSessionId, "session-1");
      Set(RuntimeConnectionState.Ready);
      return Task.FromResult(SessionId);
    }

    public async Task<TurnResult> SendPromptAsync(IReadOnlyList<PromptBlock> blocks, CancellationToken ct = default)
    {
      LastPrompt = string.Join('\n', blocks.Select(b => b.Text));
      Set(RuntimeConnectionState.Working);
      if (LastPrompt.Contains("hold please"))
      {
        Working = true;
        await _release.Task.WaitAsync(ct);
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

    public ValueTask DisposeAsync()
    {
      _release.TrySetCanceled();
      return ValueTask.CompletedTask;
    }

    private void Set(RuntimeConnectionState state)
    {
      State = state;
      OnStateChanged?.Invoke(state, null);
    }
  }
}
