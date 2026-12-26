using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Quixote.Engine;
using Quixote.Host;

namespace Quixote.Tests;

public sealed class ThreadsApiTests : IDisposable
{
  private readonly string _dataDir = Path.Combine(
    Path.GetTempPath(),
    $"quixote-threads-api-{Guid.NewGuid():N}");

  public void Dispose()
  {
    if (Directory.Exists(_dataDir))
    {
      Directory.Delete(_dataDir, recursive: true);
    }
  }

  [Fact]
  public async Task ThreadsEndpoints_AndSseEvents_AndRestartHydration_WorkEndToEnd()
  {
    var runtime = new ApiTestRuntime();
    await using var host1 = await QuixoteHostSession.StartAsync(new QuixoteHostOptions
    {
      RequireWebUi = false,
      QuixoteDataDirectory = _dataDir,
      RuntimeFactory = () => runtime
    });

    using var http = new HttpClient { BaseAddress = new Uri(host1.WebUiUrl) };

    // 1. Initial GET /api/threads -> empty
    var initial = await http.GetFromJsonAsync<JsonElement>("/api/threads");
    Assert.Equal(JsonValueKind.Null, initial.GetProperty("activeThreadId").ValueKind);
    Assert.Empty(initial.GetProperty("threads").EnumerateArray());

    // Subscribe to SSE /api/events
    using var sseCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    using var sseRes = await http.GetAsync("/api/events", HttpCompletionOption.ResponseHeadersRead, sseCts.Token);
    sseRes.EnsureSuccessStatusCode();
    await using var sseStream = await sseRes.Content.ReadAsStreamAsync(sseCts.Token);
    using var sseReader = new StreamReader(sseStream, Encoding.UTF8);

    // Drain initial state event
    var initialEvt = await ReadNextSseEventAsync(sseReader, sseCts.Token);
    Assert.Equal("state", initialEvt.Type);

    // 2. Empty-body POST /api/threads -> 200
    using var emptyPost = await http.PostAsync("/api/threads", new StringContent("", Encoding.UTF8, "application/json"));
    emptyPost.EnsureSuccessStatusCode();
    var created1 = await emptyPost.Content.ReadFromJsonAsync<JsonElement>();
    var t1Id = created1.GetProperty("activeThreadId").GetString()!;
    Assert.Equal("New chat", created1.GetProperty("thread").GetProperty("title").GetString());
    Assert.Equal(t1Id, created1.GetProperty("snapshot").GetProperty("activeThreadId").GetString());

    await WaitForSseEventAsync(sseReader, "thread_snapshot", sseCts.Token);
    await WaitForSseEventAsync(sseReader, "threads_changed", sseCts.Token);

    // Literal "null" body -> 400
    using var nullPost = await http.PostAsync("/api/threads", new StringContent("null", Encoding.UTF8, "application/json"));
    Assert.Equal(HttpStatusCode.BadRequest, nullPost.StatusCode);

    // Start session and send prompt on t1
    var start1 = await http.PostAsJsonAsync("/api/session/start", new { providerId = "copilot", cwd = Path.GetTempPath() });
    start1.EnsureSuccessStatusCode();
    var prompt1 = await http.PostAsJsonAsync("/api/session/prompt", new { text = "Hello from thread one" });
    prompt1.EnsureSuccessStatusCode();
    await WaitForSseEventAsync(sseReader, "threads_changed",
      d => d.GetProperty("threads").EnumerateArray().Any(t => t.GetProperty("id").GetString() == t1Id && t.GetProperty("title").GetString() == "Hello from thread one"),
      sseCts.Token);

    // Create t2 with explicit metadata
    var create2 = await http.PostAsJsonAsync("/api/threads", new
    {
      title = "Second Thread",
      providerId = "gemini",
      cwd = Path.GetTempPath()
    });
    create2.EnsureSuccessStatusCode();
    var created2 = await create2.Content.ReadFromJsonAsync<JsonElement>();
    var t2Id = created2.GetProperty("activeThreadId").GetString()!;
    Assert.Equal("Second Thread", created2.GetProperty("thread").GetProperty("title").GetString());
    await WaitForSseEventAsync(sseReader, "thread_snapshot", d => d.GetProperty("activeThreadId").GetString() == t2Id, sseCts.Token);
    await WaitForSseEventAsync(sseReader, "threads_changed", d => d.GetProperty("activeThreadId").GetString() == t2Id, sseCts.Token);

    // Select t1 -> 200 + preserves messages + emits thread_snapshot & threads_changed for t1
    var selectRes = await http.PostAsync($"/api/threads/{t1Id}/select", null);
    selectRes.EnsureSuccessStatusCode();
    var selectedJson = await selectRes.Content.ReadFromJsonAsync<JsonElement>();
    Assert.Equal(t1Id, selectedJson.GetProperty("activeThreadId").GetString());
    Assert.Single(selectedJson.GetProperty("snapshot").GetProperty("messages").EnumerateArray());
    await WaitForSseEventAsync(sseReader, "thread_snapshot", d => d.GetProperty("activeThreadId").GetString() == t1Id, sseCts.Token);
    await WaitForSseEventAsync(sseReader, "threads_changed", d => d.GetProperty("activeThreadId").GetString() == t1Id, sseCts.Token);

    // Reconnecting /api/session/start on t1 preserves its existing messages
    var reconnect = await http.PostAsJsonAsync("/api/session/start", new { providerId = "copilot", cwd = Path.GetTempPath() });
    reconnect.EnsureSuccessStatusCode();
    var reconnectSnap = await reconnect.Content.ReadFromJsonAsync<JsonElement>();
    Assert.Single(reconnectSnap.GetProperty("messages").EnumerateArray());

    // Selecting already-active t1 is a no-op (keeps state Ready)
    var noopSelect = await http.PostAsync($"/api/threads/{t1Id}/select", null);
    noopSelect.EnsureSuccessStatusCode();
    Assert.Equal("Ready", (await noopSelect.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("snapshot").GetProperty("state").GetString());

    // PATCH rename t2 -> 200 + emits threads_changed, blank/empty/{} -> 400, missing id -> 404
    var patchRes = await http.PatchAsJsonAsync($"/api/threads/{t2Id}", new { title = "Renamed Two" });
    patchRes.EnsureSuccessStatusCode();
    var patched = await patchRes.Content.ReadFromJsonAsync<JsonElement>();
    Assert.Equal("Renamed Two", patched.GetProperty("title").GetString());
    await WaitForSseEventAsync(sseReader, "threads_changed",
      d => d.GetProperty("threads").EnumerateArray().Any(t => t.GetProperty("id").GetString() == t2Id && t.GetProperty("title").GetString() == "Renamed Two"),
      sseCts.Token);

    var blankPatch = await http.PatchAsJsonAsync($"/api/threads/{t2Id}", new { title = "   " });
    Assert.Equal(HttpStatusCode.BadRequest, blankPatch.StatusCode);
    using var emptyObjPatch = await http.PatchAsync($"/api/threads/{t2Id}", new StringContent("{}", Encoding.UTF8, "application/json"));
    Assert.Equal(HttpStatusCode.BadRequest, emptyObjPatch.StatusCode);

    var missingPatch = await http.PatchAsJsonAsync("/api/threads/thr_missing", new { title = "Nope" });
    Assert.Equal(HttpStatusCode.NotFound, missingPatch.StatusCode);

    // Invalid IDs & unmatched routes -> 400 / 404 JSON
    var badSelect = await http.PostAsync("/api/threads/bad..id/select", null);
    Assert.Equal(HttpStatusCode.BadRequest, badSelect.StatusCode);
    var emptySegSelect = await http.PostAsync("/api/threads//select", null);
    Assert.Equal(HttpStatusCode.BadRequest, emptySegSelect.StatusCode);
    var missingSelect = await http.PostAsync("/api/threads/thr_missing/select", null);
    Assert.Equal(HttpStatusCode.NotFound, missingSelect.StatusCode);
    var unknownRoute = await http.GetAsync("/api/threads/unknown");
    Assert.Equal(HttpStatusCode.NotFound, unknownRoute.StatusCode);

    // DELETE t2 (inactive) -> 200, active stays t1
    var delRes = await http.DeleteAsync($"/api/threads/{t2Id}");
    delRes.EnsureSuccessStatusCode();
    var delJson = await delRes.Content.ReadFromJsonAsync<JsonElement>();
    Assert.Equal(t2Id, delJson.GetProperty("deletedId").GetString());
    Assert.Equal(t1Id, delJson.GetProperty("activeThreadId").GetString());

    var missingDel = await http.DeleteAsync($"/api/threads/{t2Id}");
    Assert.Equal(HttpStatusCode.NotFound, missingDel.StatusCode);

    // Create t3, then DELETE active t3 -> falls back to t1 with SSE thread_snapshot + threads_changed
    var create3 = await http.PostAsync("/api/threads", new StringContent("{\"title\":\"Temp Three\"}", Encoding.UTF8, "application/json"));
    create3.EnsureSuccessStatusCode();
    var t3Id = (await create3.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("activeThreadId").GetString()!;
    await WaitForSseEventAsync(sseReader, "thread_snapshot", d => d.GetProperty("activeThreadId").GetString() == t3Id, sseCts.Token);

    var delActive = await http.DeleteAsync($"/api/threads/{t3Id}");
    delActive.EnsureSuccessStatusCode();
    var delActiveJson = await delActive.Content.ReadFromJsonAsync<JsonElement>();
    Assert.Equal(t1Id, delActiveJson.GetProperty("activeThreadId").GetString());
    await WaitForSseEventAsync(sseReader, "thread_snapshot", d => d.GetProperty("activeThreadId").GetString() == t1Id, sseCts.Token);
    await WaitForSseEventAsync(sseReader, "threads_changed", d => d.GetProperty("activeThreadId").GetString() == t1Id, sseCts.Token);

    await host1.StopAsync();

    // 3. Restart fresh host against same QuixoteDataDirectory -> hydrates t1
    await using var host2 = await QuixoteHostSession.StartAsync(new QuixoteHostOptions
    {
      RequireWebUi = false,
      QuixoteDataDirectory = _dataDir,
      RuntimeFactory = () => new ApiTestRuntime()
    });
    using var http2 = new HttpClient { BaseAddress = new Uri(host2.WebUiUrl) };

    var restartedThreads = await http2.GetFromJsonAsync<JsonElement>("/api/threads");
    Assert.Equal(t1Id, restartedThreads.GetProperty("activeThreadId").GetString());
    Assert.Single(restartedThreads.GetProperty("threads").EnumerateArray());

    var restartedSession = await http2.GetFromJsonAsync<JsonElement>("/api/session");
    Assert.Equal(t1Id, restartedSession.GetProperty("activeThreadId").GetString());
    Assert.Single(restartedSession.GetProperty("messages").EnumerateArray());
    Assert.Equal("Hello from thread one", restartedSession.GetProperty("messages")[0].GetProperty("text").GetString());

    // Deleting last remaining thread sets activeThreadId to null
    var delLast = await http2.DeleteAsync($"/api/threads/{t1Id}");
    delLast.EnsureSuccessStatusCode();
    var delLastJson = await delLast.Content.ReadFromJsonAsync<JsonElement>();
    Assert.Equal(JsonValueKind.Null, delLastJson.GetProperty("activeThreadId").ValueKind);
  }

  [Fact]
  public async Task ConcurrentSessions_KeepIndependentRuntimes_AndTagSseEventsPerThread()
  {
    var pool = new HeldRuntimePool();
    await using var host = await QuixoteHostSession.StartAsync(new QuixoteHostOptions
    {
      RequireWebUi = false,
      QuixoteDataDirectory = _dataDir,
      RuntimeFactory = pool.Create
    });
    using var http = new HttpClient { BaseAddress = new Uri(host.WebUiUrl) };

    using var sseCts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
    using var sseRes = await http.GetAsync("/api/events", HttpCompletionOption.ResponseHeadersRead, sseCts.Token);
    await using var sseStream = await sseRes.Content.ReadAsStreamAsync(sseCts.Token);
    using var sseReader = new StreamReader(sseStream, Encoding.UTF8);
    var initial = await ReadNextSseEventAsync(sseReader, sseCts.Token);
    Assert.Equal("state", initial.Type);

    // Thread A created and started; its runtime is held in a running turn.
    var createdA = await (await http.PostAsync("/api/threads", new StringContent("", Encoding.UTF8, "application/json")))
      .Content.ReadFromJsonAsync<JsonElement>();
    var t1 = createdA.GetProperty("activeThreadId").GetString()!;
    (await http.PostAsJsonAsync("/api/session/start", new { threadId = t1, providerId = "copilot", cwd = Path.GetTempPath() })).EnsureSuccessStatusCode();
    var runtimeA = pool.Created[0];
    Assert.Equal(t1, runtimeA.LastStartOptions?.Environment?["QUIXOTE_THREAD_ID"]);

    var promptA1 = http.PostAsJsonAsync("/api/session/prompt", new { threadId = t1, text = "Long A" });
    await runtimeA.WaitForPromptAsync(1);
    runtimeA.EmitText("partial A");

    var chunkEvt = await WaitForSseEventAsync(sseReader, "text_chunk",
      d => d.TryGetProperty("threadId", out var tid) && tid.GetString() == t1 && d.GetProperty("text").GetString() == "partial A",
      sseCts.Token);
    var firstSeq = chunkEvt.Data.GetProperty("seq").GetInt64();
    Assert.True(firstSeq > 0);

    // Create + start thread B while A keeps running. A's runtime must not be stopped.
    var createdB = await (await http.PostAsJsonAsync("/api/threads", new { title = "Thread B" }))
      .Content.ReadFromJsonAsync<JsonElement>();
    var t2 = createdB.GetProperty("activeThreadId").GetString()!;
    Assert.NotEqual(t1, t2);
    Assert.Equal(0, runtimeA.StopCount);
    Assert.Equal("Working", (await http.GetFromJsonAsync<JsonElement>($"/api/session?threadId={t1}")).GetProperty("state").GetString());

    (await http.PostAsJsonAsync("/api/session/start", new { threadId = t2, providerId = "gemini", cwd = Path.GetTempPath() })).EnsureSuccessStatusCode();
    Assert.Equal(2, pool.Created.Count);
    var runtimeB = pool.Created[1];
    Assert.NotSame(runtimeA, runtimeB);
    Assert.NotEqual(runtimeA.LastStartOptions?.Environment?["QUIXOTE_THREAD_ID"], runtimeB.LastStartOptions?.Environment?["QUIXOTE_THREAD_ID"]);
    Assert.Equal(t2, runtimeB.LastStartOptions?.Environment?["QUIXOTE_THREAD_ID"]);

    var promptB = http.PostAsJsonAsync("/api/session/prompt", new { threadId = t2, text = "Quick B" });
    await runtimeB.WaitForPromptAsync(1);
    runtimeB.EmitText("reply B");
    runtimeB.CompleteTurn(new TurnResult("end_turn"));
    (await promptB.WaitAsync(TimeSpan.FromSeconds(10))).EnsureSuccessStatusCode();
    var bChunk = await WaitForSseEventAsync(sseReader, "text_chunk",
      d => d.TryGetProperty("threadId", out var tid) && tid.GetString() == t2,
      sseCts.Token);
    Assert.True(bChunk.Data.GetProperty("seq").GetInt64() > 0);

    // A is still running with its own transcript; B is Ready with its own.
    var snapA = await http.GetFromJsonAsync<JsonElement>($"/api/session?threadId={t1}");
    Assert.Equal("Working", snapA.GetProperty("state").GetString());
    Assert.Equal(t1, snapA.GetProperty("activeThreadId").GetString());
    Assert.Contains(snapA.GetProperty("messages").EnumerateArray(), m => m.GetProperty("text").GetString() == "partial A");
    Assert.DoesNotContain(snapA.GetProperty("messages").EnumerateArray(), m => m.GetProperty("text").GetString() == "Quick B");

    var threadsInfo = await http.GetFromJsonAsync<JsonElement>("/api/threads");
    Assert.Equal("Working", threadsInfo.GetProperty("threadStates").GetProperty(t1).GetString());
    Assert.Equal("Ready", threadsInfo.GetProperty("threadStates").GetProperty(t2).GetString());

    // Switching the active thread back to A keeps both runtimes alive and reports A's seq snapshot.
    var selectRes = await http.PostAsync($"/api/threads/{t1}/select", null);
    selectRes.EnsureSuccessStatusCode();
    var selected = await selectRes.Content.ReadFromJsonAsync<JsonElement>();
    Assert.Equal(t1, selected.GetProperty("activeThreadId").GetString());
    Assert.Equal("Working", selected.GetProperty("snapshot").GetProperty("state").GetString());
    Assert.True(selected.GetProperty("snapshot").GetProperty("eventSeq").GetInt64() >= firstSeq);
    Assert.Equal(0, runtimeA.StopCount);
    Assert.Equal(0, runtimeB.StopCount);

    // Sending a follow-up on A interrupts A's old turn only and runs on A's same runtime.
    var promptA2 = http.PostAsJsonAsync("/api/session/prompt", new { threadId = t1, text = "Follow up A" });
    var firstResult = await (await promptA1.WaitAsync(TimeSpan.FromSeconds(10))).Content.ReadFromJsonAsync<JsonElement>();
    Assert.Equal("cancelled", firstResult.GetProperty("stopReason").GetString());
    await runtimeA.WaitForPromptAsync(2);
    runtimeA.CompleteTurn(new TurnResult("end_turn"));
    (await promptA2.WaitAsync(TimeSpan.FromSeconds(10))).EnsureSuccessStatusCode();

    Assert.Equal(2, runtimeA.Prompts.Count);
    Assert.EndsWith("Long A", runtimeA.Prompts[0]);
    Assert.EndsWith("Follow up A", runtimeA.Prompts[1]);
    Assert.EndsWith("Quick B", Assert.Single(runtimeB.Prompts));
    Assert.Equal(0, runtimeB.StopCount);
    Assert.Equal("Ready", (await http.GetFromJsonAsync<JsonElement>($"/api/session?threadId={t2}")).GetProperty("state").GetString());

    // SSE seq for a thread is strictly monotonic across its events.
    var seqs = new List<long>();
    while (true)
    {
      var evt = await TryReadSseEventWithinAsync(sseReader, TimeSpan.FromMilliseconds(150), sseCts.Token);
      if (evt is null) break;
      if (evt.Value.Type is "text_chunk" or "state" or "turn_completed" or "user_message" &&
          evt.Value.Data.TryGetProperty("threadId", out var tid) && tid.GetString() == t1)
      {
        seqs.Add(evt.Value.Data.GetProperty("seq").GetInt64());
      }
    }
    Assert.True(seqs.Count >= 3);
    for (var i = 1; i < seqs.Count; i++)
    {
      Assert.True(seqs[i] > seqs[i - 1], $"Expected strictly increasing seq for t1 but got {seqs[i - 1]} then {seqs[i]}.");
    }
  }

  [Fact]
  public async Task Windows_AreScopedByThreadHeader_AndFrameRouteResolvesPerThread()
  {
    var pool = new HeldRuntimePool();
    await using var host = await QuixoteHostSession.StartAsync(new QuixoteHostOptions
    {
      RequireWebUi = false,
      QuixoteDataDirectory = _dataDir,
      RuntimeFactory = pool.Create
    });
    using var http = new HttpClient { BaseAddress = new Uri(host.WebUiUrl) };
    http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", host.SessionToken);

    var t1 = (await (await http.PostAsync("/api/threads", new StringContent("", Encoding.UTF8, "application/json")))
      .Content.ReadFromJsonAsync<JsonElement>()).GetProperty("activeThreadId").GetString()!;
    var t2 = (await (await http.PostAsJsonAsync("/api/threads", new { title = "Second" }))
      .Content.ReadFromJsonAsync<JsonElement>()).GetProperty("activeThreadId").GetString()!;

    // Create an HTML window attributed to t1 while t2 is the active thread.
    using var createReq = new HttpRequestMessage(HttpMethod.Post, "/api/windows")
    {
      Content = new StringContent("<h1>A window</h1>", Encoding.UTF8, "text/html")
    };
    createReq.Headers.Add("X-Quixote-Thread", t1);
    var createRes = await http.SendAsync(createReq);
    createRes.EnsureSuccessStatusCode();
    var created = await createRes.Content.ReadFromJsonAsync<JsonElement>();
    var winId = created.GetProperty("id").GetString()!;
    var frameToken = created.GetProperty("frameToken").GetString()!;

    // Listing without thread header targets the active thread (t2) and must not show t1's window.
    var t2Windows = await http.GetFromJsonAsync<JsonElement>("/api/windows");
    Assert.DoesNotContain(t2Windows.EnumerateArray(), w => w.GetProperty("id").GetString() == winId);

    using var listT1 = new HttpRequestMessage(HttpMethod.Get, "/api/windows");
    listT1.Headers.Add("X-Quixote-Thread", t1);
    var t1Windows = await (await http.SendAsync(listT1)).Content.ReadFromJsonAsync<JsonElement>();
    Assert.Contains(t1Windows.EnumerateArray(), w => w.GetProperty("id").GetString() == winId);

    // Frame resolves with the thread id query param even though t2 is active.
    var frameRes = await http.GetAsync($"/api/windows/{winId}/frame?token={Uri.EscapeDataString(frameToken)}&threadId={t1}");
    frameRes.EnsureSuccessStatusCode();
    Assert.Contains("A window", await frameRes.Content.ReadAsStringAsync());

    // A second window with the same id on t2 stays independent.
    using var createT2 = new HttpRequestMessage(HttpMethod.Post, "/api/windows")
    {
      Content = new StringContent("<h1>B window</h1>", Encoding.UTF8, "text/html")
    };
    createT2.Headers.Add("X-Quixote-Thread", t2);
    createT2.Headers.Add("X-Quixote-Id", winId);
    var createdB = await (await http.SendAsync(createT2)).Content.ReadFromJsonAsync<JsonElement>();
    Assert.Equal(winId, createdB.GetProperty("id").GetString());
    Assert.NotEqual(frameToken, createdB.GetProperty("frameToken").GetString());

    using var listT1Again = new HttpRequestMessage(HttpMethod.Get, "/api/windows");
    listT1Again.Headers.Add("X-Quixote-Thread", t1);
    var t1WindowsAgain = await (await http.SendAsync(listT1Again)).Content.ReadFromJsonAsync<JsonElement>();
    Assert.Contains(t1WindowsAgain.EnumerateArray(), w => w.GetProperty("id").GetString() == winId && w.GetProperty("frameToken").GetString() == frameToken);
  }

  private static async Task<(string Type, JsonElement Data)?> TryReadSseEventWithinAsync(
    StreamReader reader,
    TimeSpan timeout,
    CancellationToken ct)
  {
    using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
    timeoutCts.CancelAfter(timeout);
    try
    {
      return await ReadNextSseEventAsync(reader, timeoutCts.Token);
    }
    catch (OperationCanceledException)
    {
      return null;
    }
  }

  [Fact]
  public async Task PostThreads_WhenPersistThreadsDisabled_ReturnsConflict()
  {
    await using var host = await QuixoteHostSession.StartAsync(new QuixoteHostOptions
    {
      RequireWebUi = false,
      PersistThreads = false
    });
    using var http = new HttpClient { BaseAddress = new Uri(host.WebUiUrl) };
    var res = await http.PostAsync("/api/threads", new StringContent("", Encoding.UTF8, "application/json"));
    Assert.Equal(HttpStatusCode.Conflict, res.StatusCode);
  }

  private static Task<(string Type, JsonElement Data)> WaitForSseEventAsync(
    StreamReader reader,
    string expectedType,
    CancellationToken ct) =>
    WaitForSseEventAsync(reader, expectedType, _ => true, ct);

  private static async Task<(string Type, JsonElement Data)> WaitForSseEventAsync(
    StreamReader reader,
    string expectedType,
    Func<JsonElement, bool> predicate,
    CancellationToken ct)
  {
    while (true)
    {
      var evt = await ReadNextSseEventAsync(reader, ct);
      if (string.Equals(evt.Type, expectedType, StringComparison.Ordinal) && predicate(evt.Data))
      {
        return evt;
      }
    }
  }

  private static async Task<(string Type, JsonElement Data)> ReadNextSseEventAsync(
    StreamReader reader,
    CancellationToken ct)
  {
    string? eventType = null;
    string? dataLine = null;
    while (true)
    {
      var line = await reader.ReadLineAsync(ct);
      if (line is null)
      {
        throw new EndOfStreamException("SSE stream ended.");
      }

      if (line.Length == 0)
      {
        if (eventType is not null && dataLine is not null)
        {
          using var doc = JsonDocument.Parse(dataLine);
          return (eventType, doc.RootElement.Clone());
        }
        eventType = null;
        dataLine = null;
        continue;
      }

      if (line.StartsWith("event: ", StringComparison.Ordinal))
      {
        eventType = line["event: ".Length..];
      }
      else if (line.StartsWith("data: ", StringComparison.Ordinal))
      {
        dataLine = line["data: ".Length..];
      }
    }
  }

  private sealed class ApiTestRuntime : IProviderRuntime
  {
    public RuntimeConnectionState State { get; private set; } = RuntimeConnectionState.Offline;
    public string? SessionId { get; private set; }
    public string? ProviderId { get; private set; }
    public string? Cwd { get; private set; }
    public IReadOnlyList<ModelOption> AvailableModels => [];
    public string? CurrentModelId => null;

    public event Action<RuntimeConnectionState, string?>? OnStateChanged;
#pragma warning disable CS0067
    public event Action<string>? OnTextChunk;
    public event Action<string>? OnThoughtChunk;
    public event Action<string?>? OnPlanUpdated;
    public event Action<ToolUpdate>? OnToolUpdate;
    public event Action<PermissionRequest>? OnPermissionRequested;
#pragma warning restore CS0067
    public event Action<TurnResult>? OnTurnCompleted;

    public Task<string> StartAsync(string cwd, IReadOnlyList<McpServerConfig>? mcpServers, RuntimeStartOptions options, CancellationToken ct = default)
    {
      ProviderId = options.ProviderId;
      Cwd = cwd;
      SessionId = "sess-" + Guid.NewGuid().ToString("N")[..8];
      State = RuntimeConnectionState.Ready;
      OnStateChanged?.Invoke(State, null);
      return Task.FromResult(SessionId);
    }

    public Task<TurnResult> SendPromptAsync(IReadOnlyList<PromptBlock> blocks, CancellationToken ct = default)
    {
      var result = new TurnResult("end_turn");
      OnTurnCompleted?.Invoke(result);
      return Task.FromResult(result);
    }

    public Task CancelTurnAsync(CancellationToken ct = default) => Task.CompletedTask;
    public Task RespondPermissionAsync(string requestId, string? optionId, CancellationToken ct = default) => Task.CompletedTask;
    public Task SetConfigOptionAsync(string key, string value, CancellationToken ct = default) => Task.CompletedTask;
    public Task SetModelAsync(string modelId, CancellationToken ct = default) => Task.CompletedTask;

    public Task StopAsync(CancellationToken ct = default)
    {
      SessionId = null;
      State = RuntimeConnectionState.Offline;
      OnStateChanged?.Invoke(State, null);
      return Task.CompletedTask;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
  }
  private sealed class HeldRuntimePool
  {
    public List<HeldRuntime> Created { get; } = [];
    public IProviderRuntime Create()
    {
      var runtime = new HeldRuntime();
      Created.Add(runtime);
      return runtime;
    }
  }

  private sealed class HeldRuntime : IProviderRuntime
  {
    private readonly object _sync = new();
    private readonly List<TaskCompletionSource<TurnResult>> _turns = [];
    public List<string> Prompts { get; } = [];
    public RuntimeStartOptions? LastStartOptions { get; private set; }
    public int StopCount { get; private set; }
    public RuntimeConnectionState State { get; private set; } = RuntimeConnectionState.Offline;
    public string? SessionId { get; private set; }
    public string? ProviderId { get; private set; }
    public string? Cwd { get; private set; }
    public IReadOnlyList<ModelOption> AvailableModels => [];
    public string? CurrentModelId => null;

    public event Action<RuntimeConnectionState, string?>? OnStateChanged;
    public event Action<string>? OnTextChunk;
#pragma warning disable CS0067
    public event Action<string>? OnThoughtChunk;
    public event Action<string?>? OnPlanUpdated;
    public event Action<ToolUpdate>? OnToolUpdate;
    public event Action<PermissionRequest>? OnPermissionRequested;
#pragma warning restore CS0067
    public event Action<TurnResult>? OnTurnCompleted;

    public async Task WaitForPromptAsync(int count)
    {
      var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
      while (DateTime.UtcNow < deadline)
      {
        lock (_sync)
        {
          if (Prompts.Count >= count && _turns.Count >= count) return;
        }
        await Task.Delay(10);
      }
      throw new TimeoutException($"Timed out waiting for prompt #{count}.");
    }

    public void EmitText(string text) => OnTextChunk?.Invoke(text);

    public void CompleteTurn(TurnResult result)
    {
      TaskCompletionSource<TurnResult>? tcs;
      lock (_sync)
      {
        tcs = _turns.LastOrDefault(t => !t.Task.IsCompleted);
      }
      tcs?.TrySetResult(result);
    }

    public Task<string> StartAsync(string cwd, IReadOnlyList<McpServerConfig>? mcpServers, RuntimeStartOptions options, CancellationToken ct = default)
    {
      LastStartOptions = options;
      ProviderId = options.ProviderId;
      Cwd = cwd;
      SessionId = "sess-" + Guid.NewGuid().ToString("N")[..8];
      State = RuntimeConnectionState.Ready;
      OnStateChanged?.Invoke(State, null);
      return Task.FromResult(SessionId);
    }

    public async Task<TurnResult> SendPromptAsync(IReadOnlyList<PromptBlock> blocks, CancellationToken ct = default)
    {
      TaskCompletionSource<TurnResult> tcs;
      lock (_sync)
      {
        Prompts.Add(string.Join("\n", blocks.Select(b => b.Text)));
        tcs = new TaskCompletionSource<TurnResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        _turns.Add(tcs);
      }
      State = RuntimeConnectionState.Working;
      OnStateChanged?.Invoke(State, null);
      var result = await tcs.Task.ConfigureAwait(false);
      if (State != RuntimeConnectionState.Offline)
      {
        State = RuntimeConnectionState.Ready;
        OnStateChanged?.Invoke(State, null);
      }
      OnTurnCompleted?.Invoke(result);
      return result;
    }

    public Task CancelTurnAsync(CancellationToken ct = default)
    {
      CompleteTurn(new TurnResult("cancelled"));
      return Task.CompletedTask;
    }

    public Task RespondPermissionAsync(string requestId, string? optionId, CancellationToken ct = default) => Task.CompletedTask;
    public Task SetConfigOptionAsync(string key, string value, CancellationToken ct = default) => Task.CompletedTask;
    public Task SetModelAsync(string modelId, CancellationToken ct = default) => Task.CompletedTask;

    public Task StopAsync(CancellationToken ct = default)
    {
      StopCount++;
      CompleteTurn(new TurnResult("cancelled"));
      SessionId = null;
      State = RuntimeConnectionState.Offline;
      OnStateChanged?.Invoke(State, null);
      return Task.CompletedTask;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
  }
}
