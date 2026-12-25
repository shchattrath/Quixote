using System.Net;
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
}
