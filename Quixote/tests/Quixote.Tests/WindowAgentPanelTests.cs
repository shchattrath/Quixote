using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Quixote.Engine;
using Quixote.Host;
using Xunit;

namespace Quixote.Tests;

public sealed class WindowAgentPanelTests
{
  // Every turn thinks, asks for permission, then stays running until it is cancelled.
  private sealed class HeldRuntime : IProviderRuntime
  {
    public readonly List<string> Prompts = [];
    public string? Answered;
    private TaskCompletionSource<string> _turn = new(TaskCreationOptions.RunContinuationsAsynchronously);
    /// <summary>True to hold each turn separately, ended by Finish or Cancel.</summary>
    public bool Releases;
    public void Finish() => _turn.TrySetResult("end_turn");
    public TaskCompletionSource? Starting;
    public RuntimeConnectionState State { get; private set; } = RuntimeConnectionState.Offline;
    public string? ProviderId => "claude";
    public string? Cwd => ".";
    public string? SessionId => "held";
    public IReadOnlyList<ModelOption> AvailableModels => [];
    public string? CurrentModelId => null;

#pragma warning disable CS0067
    public event Action<RuntimeConnectionState, string?>? OnStateChanged;
    public event Action<string>? OnTextChunk;
    public event Action<string>? OnThoughtChunk;
    public event Action<string?>? OnPlanUpdated;
    public event Action<ToolUpdate>? OnToolUpdate;
    public event Action<PermissionRequest>? OnPermissionRequested;
    public event Action<TurnResult>? OnTurnCompleted;
#pragma warning restore CS0067

    public async Task<string> StartAsync(string cwd, IReadOnlyList<McpServerConfig>? mcpServers, RuntimeStartOptions options, CancellationToken ct = default)
    {
      if (Starting is not null) await Starting.Task.WaitAsync(ct);
      State = RuntimeConnectionState.Ready;
      return "held";
    }

    public async Task<TurnResult> SendPromptAsync(IReadOnlyList<PromptBlock> blocks, CancellationToken ct = default)
    {
      if (Releases) _turn = new(TaskCreationOptions.RunContinuationsAsynchronously);
      var turn = _turn;
      lock (Prompts) Prompts.Add(string.Join("\n", blocks.Select(b => b.Text ?? "")));
      OnThoughtChunk?.Invoke("checking the files");
      OnPermissionRequested?.Invoke(new PermissionRequest("p1", null, "Run a command", "rm build", [new PermissionOption("allow", "Allow", "allow_once")]));
      return new TurnResult(await turn.Task.WaitAsync(ct));
    }

    public Task CancelTurnAsync(CancellationToken ct = default)
    {
      _turn.TrySetResult("cancelled");
      return Task.CompletedTask;
    }
    public Task RespondPermissionAsync(string requestId, string? optionId, CancellationToken ct = default)
    {
      Answered = optionId;
      return Task.CompletedTask;
    }
    public Task SetConfigOptionAsync(string key, string value, CancellationToken ct = default) => Task.CompletedTask;
    public Task SetModelAsync(string modelId, CancellationToken ct = default) => Task.CompletedTask;
    public Task StopAsync(CancellationToken ct = default) => Task.CompletedTask;
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
  }

  private static async Task<JsonElement> UntilAsync(HttpClient client, Func<JsonElement, bool> done)
  {
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    while (true)
    {
      using var doc = JsonDocument.Parse(await client.GetStringAsync("/api/windows/w_agent/agent", timeout.Token));
      if (done(doc.RootElement)) return doc.RootElement.Clone();
      await Task.Delay(20, timeout.Token);
    }
  }

  [Fact]
  public async Task OnlyTheUserCanSteerAWindowAgent_AndStopDropsQueuedMessages()
  {
    var runtimes = new List<HeldRuntime>();
    await using var host = await QuixoteHostSession.StartAsync(new QuixoteHostOptions
    {
      RequireWebUi = false,
      AllowAll = false,
      RuntimeFactory = () =>
      {
        var runtime = new HeldRuntime();
        runtimes.Add(runtime);
        return runtime;
      }
    });
    using var client = new HttpClient { BaseAddress = new Uri(host.WebUiUrl) };

    using var create = new HttpRequestMessage(HttpMethod.Post, "/api/windows") { Content = new StringContent("<p>x</p>", Encoding.UTF8, "text/html") };
    create.Headers.Authorization = new AuthenticationHeaderValue("Bearer", host.SessionToken);
    create.Headers.Add("X-Quixote-Id", "w_agent");
    (await client.SendAsync(create)).EnsureSuccessStatusCode();

    Task<HttpResponseMessage> Post(string path, string body, bool asUser)
    {
      var request = new HttpRequestMessage(HttpMethod.Post, $"/api/windows/w_agent/agent/{path}") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
      request.Headers.Add("Origin", host.WebUiUrl.TrimEnd('/'));
      if (asUser) request.Headers.Add("X-Quixote-Ui-Token", host.UiApprovalToken);
      else request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", host.SessionToken);
      return client.SendAsync(request);
    }

    foreach (var path in new[] { "message", "stop", "permissions/p1" })
      Assert.Equal(HttpStatusCode.Forbidden, (await Post(path, """{"text":"hi","optionId":"allow"}""", asUser: false)).StatusCode);

    Assert.True((await Post("message", """{"text":"first"}""", asUser: true)).IsSuccessStatusCode);
    var waiting = await UntilAsync(client, v => v.GetProperty("pendingPermissions").GetArrayLength() == 1);
    Assert.True(waiting.GetProperty("working").GetBoolean());
    Assert.Contains("checking the files", waiting.GetProperty("messages").ToString());

    var agent = runtimes[^1];
    Assert.True((await Post("permissions/p1", """{"optionId":"allow"}""", asUser: true)).IsSuccessStatusCode);
    Assert.Equal("allow", agent.Answered);

    Assert.True((await Post("message", """{"text":"second"}""", asUser: true)).IsSuccessStatusCode);
    await UntilAsync(client, v => v.GetProperty("queued").GetInt32() == 1);
    Assert.True((await Post("stop", "{}", asUser: true)).IsSuccessStatusCode);
    await UntilAsync(client, v => !v.GetProperty("working").GetBoolean() && v.GetProperty("queued").GetInt32() == 0);
    Assert.Single(agent.Prompts);
  }

  [Fact]
  public async Task EverySessionStartsAllowAll_SoNoPermissionIsLeftWaiting()
  {
    var runtimes = new List<HeldRuntime>();
    await using var host = await QuixoteHostSession.StartAsync(new QuixoteHostOptions
    {
      RequireWebUi = false,
      RuntimeFactory = () =>
      {
        var runtime = new HeldRuntime();
        runtimes.Add(runtime);
        return runtime;
      }
    });
    using var client = new HttpClient { BaseAddress = new Uri(host.WebUiUrl) };
    client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", host.SessionToken);
    using var create = new HttpRequestMessage(HttpMethod.Post, "/api/windows") { Content = new StringContent("<p>x</p>", Encoding.UTF8, "text/html") };
    create.Headers.Add("X-Quixote-Id", "w_agent");
    (await client.SendAsync(create)).EnsureSuccessStatusCode();

    using var foreign = new HttpRequestMessage(HttpMethod.Post, "/api/session/prompt") { Content = new StringContent("""{"text":"hi"}""") };
    foreign.Headers.Add("Sec-Fetch-Site", "cross-site");
    Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(foreign)).StatusCode);

    var session = await client.GetStringAsync("/api/session");
    Assert.Contains("\"allowAll\":true", session);

    using var send = new HttpRequestMessage(HttpMethod.Post, "/api/windows/w_agent/agent/message") { Content = new StringContent("""{"text":"go"}""", Encoding.UTF8, "application/json") };
    send.Headers.Add("Origin", host.WebUiUrl.TrimEnd('/'));
    send.Headers.Add("X-Quixote-Ui-Token", host.UiApprovalToken);
    using var user = new HttpClient { BaseAddress = client.BaseAddress };
    (await user.SendAsync(send)).EnsureSuccessStatusCode();

    var view = await UntilAsync(client, v => v.GetProperty("messages").ToString().Contains("checking the files") && runtimes[^1].Answered is not null);
    Assert.Equal("allow", runtimes[^1].Answered);
    Assert.Equal(0, view.GetProperty("pendingPermissions").GetArrayLength());
  }

  [Fact]
  public async Task AnInterruptingMessageRunsNext_AndTheOthersStayQueued()
  {
    var runtime = new HeldRuntime { Releases = true };
    await using var pool = new WindowAgentPool(() => runtime, allowAll: true);
    var options = new RuntimeStartOptions("claude");
    Task<TurnResult> Send(string text, bool interrupt = false) =>
      pool.SendActionAsync("a", text, ".", options, null, CancellationToken.None, out _, interrupt);

    var first = Send("first");
    await UntilPromptsAsync(runtime, 1);
    var waiting = Send("waiting");
    var urgent = Send("urgent", interrupt: true);

    await UntilPromptsAsync(runtime, 2);
    Assert.Equal("urgent", runtime.Prompts[1]);
    Assert.Equal(1, pool.View("a").Queued);
    Assert.Equal("cancelled", pool.View("a").LastStopReason);

    runtime.Finish();
    await urgent;
    await UntilPromptsAsync(runtime, 3);
    Assert.Equal("waiting", runtime.Prompts[2]);
    runtime.Finish();
    await waiting;
    Assert.Equal(("end_turn", 3), (pool.View("a").LastStopReason, pool.View("a").EndedTurns));
    Assert.True(first.IsCompleted);
  }

  [Fact]
  public async Task InterruptingAnAgentThatIsStillStarting_KeepsTheFirstMessage()
  {
    var runtime = new HeldRuntime { Releases = true, Starting = new(TaskCreationOptions.RunContinuationsAsynchronously) };
    await using var pool = new WindowAgentPool(() => runtime, allowAll: true);
    Task<TurnResult> Send(string text, bool interrupt = false) =>
      pool.SendActionAsync("a", text, ".", new RuntimeStartOptions("claude"), null, CancellationToken.None, out _, interrupt);

    var first = Send("first");
    var urgent = Send("urgent", interrupt: true);
    runtime.Starting.SetResult();

    await UntilPromptsAsync(runtime, 2);
    Assert.Equal(["first", "urgent"], runtime.Prompts);
    runtime.Finish();
    await Task.WhenAll(first, urgent);
  }

  private static async Task UntilPromptsAsync(HeldRuntime runtime, int count)
  {
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    while (true)
    {
      lock (runtime.Prompts) if (runtime.Prompts.Count >= count) return;
      await Task.Delay(20, timeout.Token);
    }
  }

  [Fact]
  public async Task FullPoolRefusesAtOnce_AndStopOrCloseEndsQueuedTurns()
  {
    var runtimes = new List<HeldRuntime>();
    await using var pool = new WindowAgentPool(() =>
    {
      var runtime = new HeldRuntime();
      runtimes.Add(runtime);
      return runtime;
    }, maxConcurrentAgents: 1);
    var options = new RuntimeStartOptions("claude");
    Task<TurnResult> Send(string window) => pool.SendActionAsync(window, "go", ".", options, null, CancellationToken.None, out _);

    // Stop pressed before the provider has even started still ends the turn.
    var early = Send("a");
    await pool.StopTurnsAsync("a");
    await Task.WhenAny(early, Task.Delay(TimeSpan.FromSeconds(10)));
    Assert.True(early.IsCompleted);
    await pool.CloseWindowAsync("a");

    var running = Send("a");
    var queued = Send("a");
    var refused = Assert.Throws<WindowBridgeException>(() => { _ = Send("b"); });
    Assert.Equal("POOL_EXHAUSTED", refused.Code);

    await pool.CloseWindowAsync("a");
    var both = Task.WhenAll(running, queued);
    await Task.WhenAny(both, Task.Delay(TimeSpan.FromSeconds(10)));
    Assert.True(running.IsCompleted && queued.IsCompleted);
    Assert.False(pool.View("a").HasAgent);
  }
}
