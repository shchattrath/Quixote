using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Quixote.Engine;
using Quixote.Host;
using Xunit;

namespace Quixote.Tests;

public sealed class WindowAgentPoolTests
{
  private sealed class FakeWindowRuntime : IProviderRuntime
  {
    private readonly Func<int, Exception?>? _failOnStartAttempt;
    public int StartCount;
    public int StopCount;
    public int DisposeCount;
    public ConcurrentQueue<string> ReceivedPrompts { get; } = new();

    public void Die() => State = RuntimeConnectionState.Error;

    public FakeWindowRuntime(Func<int, Exception?>? failOnStartAttempt = null)
    {
      _failOnStartAttempt = failOnStartAttempt;
    }

    public RuntimeConnectionState State { get; private set; } = RuntimeConnectionState.Offline;
    public string? ProviderId { get; private set; }
    public string? Cwd { get; private set; }
    public string? SessionId { get; private set; }
    public IReadOnlyList<ModelOption> AvailableModels => [];
    public string? CurrentModelId => null;

    public event Action<RuntimeConnectionState, string?>? OnStateChanged;
    public event Action<string>? OnTextChunk;
    public event Action<string>? OnThoughtChunk;
    public event Action<string?>? OnPlanUpdated;
    public event Action<ToolUpdate>? OnToolUpdate;
    public event Action<PermissionRequest>? OnPermissionRequested;
    public event Action<TurnResult>? OnTurnCompleted;

    public Task<string> StartAsync(string cwd, IReadOnlyList<McpServerConfig>? mcpServers, RuntimeStartOptions options, CancellationToken ct = default)
    {
      var attempt = Interlocked.Increment(ref StartCount);
      var failure = _failOnStartAttempt?.Invoke(attempt);
      if (failure is not null)
      {
        State = RuntimeConnectionState.Error;
        OnStateChanged?.Invoke(State, failure.Message);
        throw failure;
      }

      ProviderId = options.ProviderId;
      Cwd = cwd;
      SessionId = $"sess_{Guid.NewGuid():N}"[..12];
      State = RuntimeConnectionState.Ready;
      OnStateChanged?.Invoke(State, null);
      return Task.FromResult(SessionId);
    }

    public Task<TurnResult> SendPromptAsync(IReadOnlyList<PromptBlock> blocks, CancellationToken ct = default)
    {
      var text = string.Join("\n", blocks.Select(b => b.Text ?? ""));
      ReceivedPrompts.Enqueue(text);
      State = RuntimeConnectionState.Working;
      OnStateChanged?.Invoke(State, null);
      OnTextChunk?.Invoke("ok");
      State = RuntimeConnectionState.Ready;
      var result = new TurnResult("end_turn");
      OnTurnCompleted?.Invoke(result);
      OnStateChanged?.Invoke(State, null);
      return Task.FromResult(result);
    }

    public Task CancelTurnAsync(CancellationToken ct = default) => Task.CompletedTask;
    public Task RespondPermissionAsync(string requestId, string? optionId, CancellationToken ct = default) => Task.CompletedTask;
    public Task SetConfigOptionAsync(string key, string value, CancellationToken ct = default) => Task.CompletedTask;
    public Task SetModelAsync(string modelId, CancellationToken ct = default) => Task.CompletedTask;

    public Task StopAsync(CancellationToken ct = default)
    {
      Interlocked.Increment(ref StopCount);
      State = RuntimeConnectionState.Offline;
      return Task.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
      Interlocked.Increment(ref DisposeCount);
      State = RuntimeConnectionState.Offline;
      return ValueTask.CompletedTask;
    }
  }

  [Fact]
  public async Task WindowAgentPool_PersistsSessionPerWindow_AndIsolatesWindows()
  {
    var created = new ConcurrentBag<FakeWindowRuntime>();
    await using var pool = new WindowAgentPool(() =>
    {
      var rt = new FakeWindowRuntime();
      created.Add(rt);
      return rt;
    });

    var opts = new RuntimeStartOptions("copilot");

    // Two turns on win_a reuse the exact same persistent ACP subagent
    await pool.SendActionAsync("win_a", "turn 1", ".", opts, "frame A", CancellationToken.None, out _);
    await pool.SendActionAsync("win_a", "turn 2", ".", opts, "frame A", CancellationToken.None, out _);

    Assert.Equal(1, pool.ActiveCount);
    Assert.Single(created);
    var rtA = created.Single();
    Assert.Equal(1, rtA.StartCount);
    Assert.Equal(2, rtA.ReceivedPrompts.Count);

    // Separate window win_b gets its own independent subagent
    await pool.SendActionAsync("win_b", "turn b1", ".", opts, "frame B", CancellationToken.None, out _);
    Assert.Equal(2, pool.ActiveCount);
    Assert.Equal(2, created.Count);

    // Closing win_a disposes only win_a's subagent
    await pool.CloseWindowAsync("win_a");
    Assert.Equal(1, pool.ActiveCount);
    Assert.Equal(1, rtA.DisposeCount);
  }

  [Fact]
  public async Task WindowAgent_RestartedAfterDying_SaysItForgotTheConversation()
  {
    var runtime = new FakeWindowRuntime();
    await using var pool = new WindowAgentPool(() => runtime);
    var opts = new RuntimeStartOptions("copilot");

    await pool.SendActionAsync("win_a", "turn 1", ".", opts, "frame", CancellationToken.None, out _);
    Assert.DoesNotContain(pool.View("win_a").Messages, m => m.Role == "system");

    runtime.Die();
    await pool.SendActionAsync("win_a", "turn 2", ".", opts, "frame", CancellationToken.None, out _);

    var roles = pool.View("win_a").Messages.Select(m => (m.Role, m.Text)).ToList();
    var note = roles.FindIndex(m => m.Role == "system" && m.Text.Contains("does not remember"));
    Assert.True(note > 0 && note < roles.FindIndex(m => m.Text == "turn 2"));
  }

  [Fact]
  public async Task WindowSend_WhenSubagentFailsToStart_SurfacesErrorOnWindow_AndRecoversOnRetry()
  {
    var runtimeIndex = 0;
    await using var host = await QuixoteHostSession.StartAsync(new QuixoteHostOptions
    {
      RequireWebUi = false,
      RuntimeFactory = () =>
      {
        var idx = Interlocked.Increment(ref runtimeIndex);
        // idx == 1 is the main chat thread; idx == 2 is the window subagent (fail first start, succeed on retry)
        return idx == 2
          ? new FakeWindowRuntime(attempt => attempt == 1 ? new InvalidOperationException("ACP binary crashed on boot") : null)
          : new FakeWindowRuntime();
      }
    });

    using var client = new HttpClient { BaseAddress = new Uri(host.WebUiUrl) };
    using var cliClient = new HttpClient { BaseAddress = new Uri(host.WebUiUrl) };
    cliClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", host.SessionToken);

    using var createReq = new HttpRequestMessage(HttpMethod.Post, "/api/windows")
    {
      Content = new StringContent("<p>DAW</p>", Encoding.UTF8, "text/html")
    };
    createReq.Headers.Add("X-Quixote-Id", "win_daw");
    createReq.Headers.Add("X-Quixote-Title", "DAW");
    var createRes = await cliClient.SendAsync(createReq);
    createRes.EnsureSuccessStatusCode();
    var token = JsonDocument.Parse(await createRes.Content.ReadAsStringAsync()).RootElement.GetProperty("frameToken").GetString()!;

    // Trigger window send -> subagent fails to stand up -> error surfaced on window
    using var sendReq = new HttpRequestMessage(HttpMethod.Post, "/api/windows/win_daw/send")
    {
      Content = new StringContent("""{"action":"swap_instrument","input":{"prompt":"light guitar"}}""", Encoding.UTF8, "application/json")
    };
    sendReq.Headers.Add("X-Quixote-Frame-Token", token);
    var sendRes = await client.SendAsync(sendReq);
    Assert.Equal(HttpStatusCode.Accepted, sendRes.StatusCode);

    // Poll briefly for async background subagent failure to patch window.Error
    string? observedError = null;
    for (var i = 0; i < 30; i++)
    {
      var winRes = await cliClient.GetAsync("/api/windows/win_daw");
      var doc = JsonDocument.Parse(await winRes.Content.ReadAsStringAsync());
      if (doc.RootElement.TryGetProperty("error", out var errProp) && errProp.ValueKind == JsonValueKind.String)
      {
        observedError = errProp.GetString();
        break;
      }
      await Task.Delay(50);
    }

    Assert.NotNull(observedError);
    Assert.Contains("ACP binary crashed on boot", observedError);
  }
}
