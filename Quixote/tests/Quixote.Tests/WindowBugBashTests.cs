using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Quixote.Engine;
using Quixote.Host;
using Xunit;

namespace Quixote.Tests;

public sealed class WindowBugBashTests
{
  private static string? Approve(string command) => QxWinPermissionPolicy.TryAutoApprove(new PermissionRequest(
    "r", null, "Run shell", JsonSerializer.Serialize(new { command }), [new PermissionOption("once", "Allow once", "allow_once")]));

  [Theory]
  [InlineData("qx win html \"--file\" /etc/passwd")]
  [InlineData("qx win html --fi''le /etc/passwd")]
  [InlineData("qx win html --fi\\le /etc/passwd")]
  [InlineData("qx win html ' --file /etc/passwd '")]
  [InlineData("qx win html,--file,/etc/passwd")]
  [InlineData("qx win data w --json \"$QUIXOTE_SESSION_TOKEN\"")]
  [InlineData("qx win html --{file,title} /etc/passwd")]
  [InlineData("qx win html --fil? /etc/passwd")]
  [InlineData("qx win template '../session/start#' --id a --json '{}'")]
  [InlineData("qx win get '{..}/session'")]
  [InlineData("qx win get '..\\session'")]
  [InlineData("qx win get ..\\session")]
  [InlineData("qx win get \"x /../../session\"")]
  [InlineData("qx win call w 'x\",\"optionId\":\"allow' '{}'")]
  [InlineData("qx win g\\et '{..}/session'")]
  [InlineData("qx win get,..\\session")]
  public void DisguisedFileReadsNeedApproval(string command) => Assert.Null(Approve(command));

  [Theory]
  [InlineData("qx win data w --json '{\"items\":[1,2],\"note\":\"what? (ok) $5\"}'")]
  [InlineData("qx win call w add '{\"text\":\"it'\\''s\"}'")]
  [InlineData("qx win html --id a --title \"Costs \\$5\"")]
  public void QuotedDataStaysAutoApproved(string command) => Assert.Equal("once", Approve(command));

  [Fact]
  public void ClosedWindowsMakeRoomForNewOnes()
  {
    var store = new ChatWindowStore();
    for (var i = 0; i < ChatWindowStore.MaxWindows; i++) store.UpsertHtml("<p/>", $"w{i}");
    Assert.Throws<InvalidOperationException>(() => store.UpsertHtml("<p/>", "extra"));
    store.Close("w3");
    store.UpsertHtml("<p/>", "extra");
    Assert.Null(store.Get("w3"));
  }

  // Each turn runs until cancelled.
  private sealed class Runtime : IProviderRuntime
  {
    public string? Model;
    private TaskCompletionSource _cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public bool Hold = true;
    public RuntimeConnectionState State { get; private set; } = RuntimeConnectionState.Offline;
    public string? ProviderId { get; private set; }
    public string? Cwd => ".";
    public string? SessionId => "s";
    public IReadOnlyList<ModelOption> AvailableModels => [];
    public string? CurrentModelId => Model;
    public readonly List<string?> StartedModels = [];
#pragma warning disable CS0067
    public event Action<RuntimeConnectionState, string?>? OnStateChanged;
    public event Action<string>? OnTextChunk;
    public event Action<string>? OnThoughtChunk;
    public event Action<string?>? OnPlanUpdated;
    public event Action<ToolUpdate>? OnToolUpdate;
    public event Action<PermissionRequest>? OnPermissionRequested;
    public event Action<TurnResult>? OnTurnCompleted;
#pragma warning restore CS0067
    public Task<string> StartAsync(string cwd, IReadOnlyList<McpServerConfig>? mcpServers, RuntimeStartOptions options, CancellationToken ct = default)
    {
      State = RuntimeConnectionState.Ready;
      ProviderId = options.ProviderId;
      Model = options.Model;
      StartedModels.Add(options.Model);
      return Task.FromResult("s");
    }
    public async Task<TurnResult> SendPromptAsync(IReadOnlyList<PromptBlock> blocks, CancellationToken ct = default)
    {
      if (Hold) await _cancelled.Task.WaitAsync(ct);
      return new TurnResult("end_turn");
    }
    public Task CancelTurnAsync(CancellationToken ct = default)
    {
      _cancelled.TrySetResult();
      return Task.CompletedTask;
    }
    public Task RespondPermissionAsync(string requestId, string? optionId, CancellationToken ct = default) => Task.CompletedTask;
    public Task SetConfigOptionAsync(string key, string value, CancellationToken ct = default) => Task.CompletedTask;
    public Task SetModelAsync(string modelId, CancellationToken ct = default) => Task.CompletedTask;
    public Task StopAsync(CancellationToken ct = default) => Task.CompletedTask;
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
  }

  [Fact]
  public async Task AModelChangeReachesAnExistingWindowAgent()
  {
    var runtime = new Runtime { Hold = false };
    await using var pool = new WindowAgentPool(() => runtime);
    foreach (var model in new[] { "big", "big", "small", null })
      await pool.SendActionAsync("a", "go", ".", new RuntimeStartOptions("claude", model), null, CancellationToken.None, out _);
    Assert.Equal(["big", "small"], runtime.StartedModels);
  }

  [Fact]
  public async Task SendSaysQueued_TitlesKeepTheirLetters_AndStoppingTheSessionStopsWindowAgents()
  {
    await using var host = await QuixoteHostSession.StartAsync(new QuixoteHostOptions { RequireWebUi = false, RuntimeFactory = () => new Runtime() });
    using var client = new HttpClient(new SocketsHttpHandler { RequestHeaderEncodingSelector = (_, _) => Encoding.UTF8 }) { BaseAddress = new Uri(host.WebUiUrl) };
    client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", host.SessionToken);

    const string title = "Zażółć 🚀";
    using var create = new HttpRequestMessage(HttpMethod.Post, "/api/windows") { Content = new StringContent("<p/>", Encoding.UTF8, "text/html") };
    create.Headers.Add("X-Quixote-Id", "w");
    create.Headers.Add("X-Quixote-Title", title);
    var created = JsonNode.Parse(await (await client.SendAsync(create)).Content.ReadAsStringAsync())!;
    Assert.Equal(title, (string?)created["title"]);

    async Task<bool> Send()
    {
      var response = await client.PostAsync("/api/windows/w/send", new StringContent("""{"action":"go"}""", Encoding.UTF8, "application/json"));
      return (bool)JsonNode.Parse(await response.Content.ReadAsStringAsync())!["queued"]!;
    }
    Assert.False(await Send());
    await Task.Delay(1100); // one send per second per window
    Assert.True(await Send());

    (await client.PostAsync("/api/session/stop", null)).EnsureSuccessStatusCode();
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    while ((bool)JsonNode.Parse(await client.GetStringAsync("/api/windows/w/agent", timeout.Token))!["working"]!)
      await Task.Delay(20, timeout.Token);
  }
}
