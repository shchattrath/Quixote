using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using GroupChAIt.Core.Acp;
using GroupChAIt.Core.Connections;
using GroupChAIt.Core.Profiles;
using GroupChAIt.Core.Rooms;
using GroupChAIt.Core.Transport;
using GroupChAIt.Core.Web;

namespace GroupChAIt.Tests;

public sealed class AcpClientTests : IAsyncDisposable
{
  private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

  private readonly LinePipe _toAgent = new();
  private readonly LinePipe _fromAgent = new();
  private readonly AcpClient _client;

  public AcpClientTests()
  {
    _client = new AcpClient(_fromAgent.Reader, _toAgent.Writer);
  }

  public async ValueTask DisposeAsync()
  {
    _fromAgent.Complete();
    await _client.DisposeAsync();
  }

  [Fact]
  public async Task InitializeAndNewSessionSendExpectedRequests()
  {
    _client.Start();
    var initialize = _client.InitializeAsync();
    var request = await _toAgent.ReadJsonAsync();
    Assert.Equal("initialize", request.GetProperty("method").GetString());
    var parameters = request.GetProperty("params");
    Assert.Equal(1, parameters.GetProperty("protocolVersion").GetInt32());
    Assert.Equal("GroupChAIt", parameters.GetProperty("clientInfo").GetProperty("name").GetString());
    var events = parameters.GetProperty("clientCapabilities").GetProperty("_meta")
      .GetProperty("github.com/copilot").GetProperty("events");
    Assert.Equal(
      ["assistant.turn_start", "assistant.idle", "session.idle"],
      events.EnumerateArray().Select(item => item.GetString()));
    _fromAgent.Send(Reply(request, "\"result\":{\"protocolVersion\":1}"));
    await initialize.WaitAsync(Timeout);

    var created = _client.NewSessionAsync(@"C:\work");
    request = await _toAgent.ReadJsonAsync();
    Assert.Equal("session/new", request.GetProperty("method").GetString());
    Assert.Equal(@"C:\work", request.GetProperty("params").GetProperty("cwd").GetString());
    Assert.Equal(0, request.GetProperty("params").GetProperty("mcpServers").GetArrayLength());
    _fromAgent.Send(Reply(request, "\"result\":{\"sessionId\":\"s-1\"}"));
    Assert.Equal("s-1", await created.WaitAsync(Timeout));
  }

  [Fact]
  public async Task PromptStreamsChunksToolCallsAndSessionEvents()
  {
    var chunks = new List<string>();
    var tools = new List<AcpToolCallUpdate>();
    var events = new List<string>();
    _client.MessageChunk = chunks.Add;
    _client.ToolCall = tools.Add;
    _client.SessionEvent = events.Add;
    _client.Start();

    var prompt = _client.PromptAsync("s-1", "hello");
    var request = await _toAgent.ReadJsonAsync();
    Assert.Equal("session/prompt", request.GetProperty("method").GetString());
    var parameters = request.GetProperty("params");
    Assert.Equal("s-1", parameters.GetProperty("sessionId").GetString());
    Assert.Equal("text", parameters.GetProperty("prompt")[0].GetProperty("type").GetString());
    Assert.Equal("hello", parameters.GetProperty("prompt")[0].GetProperty("text").GetString());

    _fromAgent.Send("""{"jsonrpc":"2.0","method":"github.com/copilot/sessionEvent","params":{"type":"assistant.turn_start"}}""");
    _fromAgent.Send("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"s-1","update":{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"Hel"}}}}""");
    _fromAgent.Send("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"s-1","update":{"sessionUpdate":"tool_call","toolCallId":"t1","title":"Run tests","status":"pending"}}}""");
    _fromAgent.Send("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"s-1","update":{"sessionUpdate":"tool_call_update","toolCallId":"t1","status":"completed"}}}""");
    _fromAgent.Send("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"s-1","update":{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"lo"}}}}""");
    _fromAgent.Send("""{"jsonrpc":"2.0","method":"github.com/copilot/sessionEvent","params":{"type":"session.idle"}}""");
    _fromAgent.Send(Reply(request, "\"result\":{\"stopReason\":\"end_turn\"}"));

    Assert.Equal("end_turn", await prompt.WaitAsync(Timeout));
    Assert.Equal(["Hel", "lo"], chunks);
    Assert.Equal(["assistant.turn_start", "session.idle"], events);
    Assert.Equal(
      [("t1", "Run tests", "pending"), ("t1", null, "completed")],
      tools.Select(tool => (tool.ToolCallId, tool.Title, tool.Status)));
  }

  [Theory]
  [InlineData("allow-once", "selected")]
  [InlineData(null, "cancelled")]
  public async Task PermissionRequestRoundTrip(string? chosen, string expectedOutcome)
  {
    var gate = new TaskCompletionSource<AcpPermissionRequest>(
      TaskCreationOptions.RunContinuationsAsynchronously);
    var release = new TaskCompletionSource<string?>(
      TaskCreationOptions.RunContinuationsAsynchronously);
    _client.PermissionRequested = (request, _) =>
    {
      gate.TrySetResult(request);
      return release.Task;
    };
    _client.Start();

    _fromAgent.Send("""{"jsonrpc":"2.0","id":77,"method":"session/request_permission","params":{"sessionId":"s-1","toolCall":{"toolCallId":"t9","title":"Write file","rawInput":{"path":"a.txt"}},"options":[{"optionId":"allow-once","name":"Allow","kind":"allow_once"},{"optionId":"reject-once","name":"Deny","kind":"reject_once"}]}}""");
    var request = await gate.Task.WaitAsync(Timeout);
    Assert.Equal("77", request.RequestId);
    Assert.Equal("t9", request.ToolCallId);
    Assert.Equal("Write file", request.Title);
    Assert.Contains("a.txt", request.Detail);
    Assert.Equal(["allow-once", "reject-once"], request.Options.Select(option => option.OptionId));
    Assert.Equal("allow_once", request.Options[0].Kind);

    release.SetResult(chosen);
    var reply = await _toAgent.ReadJsonAsync();
    Assert.Equal(77, reply.GetProperty("id").GetInt32());
    var outcome = reply.GetProperty("result").GetProperty("outcome");
    Assert.Equal(expectedOutcome, outcome.GetProperty("outcome").GetString());
    if (chosen is null)
    {
      Assert.False(outcome.TryGetProperty("optionId", out _));
    }
    else
    {
      Assert.Equal(chosen, outcome.GetProperty("optionId").GetString());
    }
  }

  [Fact]
  public async Task CancelSendsNotificationAndUnknownRequestsGetMethodNotFound()
  {
    _client.Start();
    await _client.CancelAsync("s-1");
    var cancel = await _toAgent.ReadJsonAsync();
    Assert.Equal("session/cancel", cancel.GetProperty("method").GetString());
    Assert.False(cancel.TryGetProperty("id", out _));
    Assert.Equal("s-1", cancel.GetProperty("params").GetProperty("sessionId").GetString());

    _fromAgent.Send("""{"jsonrpc":"2.0","id":"x","method":"fs/read_text_file","params":{}}""");
    var reply = await _toAgent.ReadJsonAsync();
    Assert.Equal("x", reply.GetProperty("id").GetString());
    Assert.Equal(-32601, reply.GetProperty("error").GetProperty("code").GetInt32());
  }

  [Fact]
  public async Task ErrorResponsesAndStreamEndFailPendingRequests()
  {
    var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    _client.Closed = _ => closed.TrySetResult();
    _client.Start();

    var failing = _client.PromptAsync("s-1", "a");
    var request = await _toAgent.ReadJsonAsync();
    _fromAgent.Send(Reply(request, "\"error\":{\"code\":-32000,\"message\":\"boom\"}"));
    var error = await Assert.ThrowsAsync<AcpRpcException>(() => failing.WaitAsync(Timeout));
    Assert.Equal("boom", error.Message);

    var orphan = _client.PromptAsync("s-1", "b");
    await _toAgent.ReadJsonAsync();
    _fromAgent.Complete();
    await Assert.ThrowsAsync<IOException>(() => orphan.WaitAsync(Timeout));
    await closed.Task.WaitAsync(Timeout);
    await Assert.ThrowsAsync<IOException>(() => _client.PromptAsync("s-1", "c").WaitAsync(Timeout));
  }

  private static string Reply(JsonElement request, string body) =>
    "{\"jsonrpc\":\"2.0\",\"id\":" + request.GetProperty("id").GetRawText() + "," + body + "}";

  private sealed class LinePipe
  {
    private readonly Channel<string?> _lines = Channel.CreateUnbounded<string?>();

    public LinePipe()
    {
      Reader = new ChannelReader(_lines.Reader);
      Writer = new ChannelWriter(_lines.Writer);
    }

    public TextReader Reader { get; }
    public TextWriter Writer { get; }

    public void Send(string line) => _lines.Writer.TryWrite(line);

    public void Complete() => _lines.Writer.TryComplete();

    public async Task<JsonElement> ReadJsonAsync()
    {
      using var cts = new CancellationTokenSource(Timeout);
      var line = await _lines.Reader.ReadAsync(cts.Token);
      return JsonDocument.Parse(line!).RootElement.Clone();
    }

    private sealed class ChannelReader(System.Threading.Channels.ChannelReader<string?> lines) : TextReader
    {
      public override async Task<string?> ReadLineAsync()
      {
        return await lines.WaitToReadAsync()
          ? await lines.ReadAsync()
          : null;
      }
    }

    private sealed class ChannelWriter(System.Threading.Channels.ChannelWriter<string?> lines) : TextWriter
    {
      public override Encoding Encoding => Encoding.UTF8;

      public override Task WriteLineAsync(string? value)
      {
        lines.TryWrite(value);
        return Task.CompletedTask;
      }

      public override Task FlushAsync() => Task.CompletedTask;

      protected override void Dispose(bool disposing)
      {
        lines.TryComplete();
        base.Dispose(disposing);
      }
    }
  }
}

public sealed class AcpWebApiTests : IAsyncLifetime
{
  private readonly string _root = Path.Combine(
    Path.GetTempPath(),
    "groupchait-acp-" + Guid.NewGuid().ToString("N"));
  private SqliteProfileRepository _profiles = null!;
  private AcpSessionManager _acp = null!;
  private LocalWebApiServer _server = null!;
  private HttpClient _http = null!;
  private string _profileId = "";

  public async Task InitializeAsync()
  {
    Directory.CreateDirectory(Path.Combine(_root, "wwwroot"));
    var db = Path.Combine(_root, "room.db");
    _profiles = new SqliteProfileRepository(db);
    var rooms = new SqliteRoomRepository(db);
    await _profiles.InitializeAsync();
    await rooms.InitializeAsync();
    _profileId = (await _profiles.CreateAsync(new ProfileInput("Ada", "#112233", "Be kind."))).Profile.Id;

    var configWriter = new CopilotConnectionConfigWriter(Path.Combine(_root, "configs"));
    _acp = new AcpSessionManager(_profiles, configWriter);
    _server = new LocalWebApiServer(new LocalWebApiOptions(
      Path.Combine(_root, "wwwroot"),
      _profiles,
      rooms,
      new ProfileConnectionRegistry(),
      new RoomEventNotifier(),
      new RoomSignalWriter(Path.Combine(_root, "signals")),
      configWriter,
      Path.Combine(_root, "bridge.exe"),
      "test-pipe",
      db,
      Path.Combine(_root, "extension.mjs"),
      Acp: _acp));
    _server.Start();
    _http = new HttpClient { BaseAddress = new Uri(_server.BaseUrl!) };
  }

  public async Task DisposeAsync()
  {
    _http.Dispose();
    await _server.DisposeAsync();
    await _acp.DisposeAsync();
    Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    try
    {
      Directory.Delete(_root, true);
    }
    catch (IOException)
    {
    }
  }

  [Fact]
  public async Task UnstartedProfileReturnsStoppedSnapshotAndStateListsNoSessions()
  {
    var response = await _http.GetAsync($"/api/acp/{_profileId}");
    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    var snapshot = await response.Content.ReadFromJsonAsync<JsonElement>();
    Assert.Equal(_profileId, snapshot.GetProperty("profileId").GetString());
    Assert.Equal("stopped", snapshot.GetProperty("status").GetString());
    Assert.False(snapshot.GetProperty("isWorking").GetBoolean());
    Assert.Equal(0, snapshot.GetProperty("messages").GetArrayLength());
    Assert.Equal(0, snapshot.GetProperty("permissions").GetArrayLength());

    var state = await _http.GetFromJsonAsync<JsonElement>("/api/state");
    Assert.Equal(0, state.GetProperty("acpSessions").GetArrayLength());
  }

  [Fact]
  public async Task RejectsUnknownProfilesAndInvalidRequests()
  {
    Assert.Equal(HttpStatusCode.BadRequest, (await _http.GetAsync("/api/acp/not-an-id")).StatusCode);
    Assert.Equal(
      HttpStatusCode.NotFound,
      (await _http.PostAsync($"/api/acp/{Guid.NewGuid():N}/stop", null)).StatusCode);

    var badCwd = await _http.PostAsJsonAsync(
      $"/api/acp/{_profileId}/start",
      new { cwd = Path.Combine(_root, "missing") });
    Assert.Equal(HttpStatusCode.BadRequest, badCwd.StatusCode);

    var missingConfig = await _http.PostAsJsonAsync($"/api/acp/{_profileId}/start", new { cwd = _root });
    Assert.Equal(HttpStatusCode.Conflict, missingConfig.StatusCode);
    Assert.Contains("Regenerate", await missingConfig.Content.ReadAsStringAsync());

    var empty = await _http.PostAsJsonAsync($"/api/acp/{_profileId}/prompt", new { text = " " });
    Assert.Equal(HttpStatusCode.BadRequest, empty.StatusCode);
    var tooLarge = await _http.PostAsJsonAsync(
      $"/api/acp/{_profileId}/prompt",
      new { text = new string('x', AcpSessionManager.MaxPromptBytes + 1) });
    Assert.Equal(HttpStatusCode.BadRequest, tooLarge.StatusCode);
    var notRunning = await _http.PostAsJsonAsync($"/api/acp/{_profileId}/prompt", new { text = "hi" });
    Assert.Equal(HttpStatusCode.Conflict, notRunning.StatusCode);

    var noRequestId = await _http.PostAsJsonAsync($"/api/acp/{_profileId}/permission", new { });
    Assert.Equal(HttpStatusCode.BadRequest, noRequestId.StatusCode);
    var noSession = await _http.PostAsJsonAsync(
      $"/api/acp/{_profileId}/permission",
      new { requestId = "1", optionId = "allow" });
    Assert.Equal(HttpStatusCode.NotFound, noSession.StatusCode);
    Assert.Equal(
      HttpStatusCode.Conflict,
      (await _http.PostAsync($"/api/acp/{_profileId}/cancel", null)).StatusCode);

    var stop = await _http.PostAsync($"/api/acp/{_profileId}/stop", null);
    Assert.Equal(HttpStatusCode.OK, stop.StatusCode);
    Assert.Equal(
      "stopped",
      (await stop.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("status").GetString());
  }

  [Fact]
  public async Task RegenerateAndDeleteStopTheProfileAcpSession()
  {
    var configPath = Path.Combine(_root, "configs", _profileId + ".json");
    Directory.CreateDirectory(Path.GetDirectoryName(configPath)!);
    File.WriteAllText(configPath, "{}");

    Assert.Equal(
      HttpStatusCode.OK,
      (await _http.PostAsync($"/api/profiles/{_profileId}/regenerate", null)).StatusCode);
    Assert.Equal(HttpStatusCode.OK, (await _http.DeleteAsync($"/api/profiles/{_profileId}")).StatusCode);

    var snapshot = await _http.GetFromJsonAsync<JsonElement>($"/api/acp/{_profileId}");
    Assert.Equal("stopped", snapshot.GetProperty("status").GetString());
  }
}

public sealed class AcpSessionManagerTests : IAsyncLifetime
{
  private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

  internal static string FakeAgentExecutablePath => Path.Combine(
    AppContext.BaseDirectory,
    "fake-acp-agent",
    OperatingSystem.IsWindows() ? "FakeAcpAgent.exe" : "FakeAcpAgent");

  private readonly string _root = Path.Combine(
    Path.GetTempPath(),
    "groupchait-acpmgr-" + Guid.NewGuid().ToString("N"));
  private AcpSessionManager _acp = null!;
  private SqliteProfileRepository _profiles = null!;
  private string _profileId = "";

  public async Task InitializeAsync()
  {
    Directory.CreateDirectory(_root);
    var db = Path.Combine(_root, "room.db");
    _profiles = new SqliteProfileRepository(db);
    await _profiles.InitializeAsync();
    _profileId = (await _profiles.CreateAsync(
      new ProfileInput("Ada", "#112233", "Be kind.", WorkingDirectory: _root))).Profile.Id;

    var configWriter = new CopilotConnectionConfigWriter(Path.Combine(_root, "configs"));
    Directory.CreateDirectory(Path.Combine(_root, "configs"));
    File.WriteAllText(configWriter.GetPath(_profileId), "{}");
    Assert.True(File.Exists(FakeAgentExecutablePath), $"Missing portable fake ACP agent at '{FakeAgentExecutablePath}'.");
    _acp = new AcpSessionManager(_profiles, configWriter, FakeAgentExecutablePath);
    await _acp.StartAsync(_profileId, _root, false);
    await WaitAsync(() => Snapshot().Messages.Any(message => message.Role == "assistant") && !Snapshot().IsWorking);
  }

  public async Task DisposeAsync()
  {
    await _acp.DisposeAsync();
    Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    try
    {
      Directory.Delete(_root, true);
    }
    catch (IOException)
    {
    }
  }

  [Fact]
  public async Task CancelTurnDropsQueuedPrompts()
  {
    await _acp.SendPromptAsync(_profileId, "hold one");
    await WaitAsync(() => ReadPrompts().Contains("hold one"));
    await _acp.SendPromptAsync(_profileId, "queued a");
    await _acp.SendPromptAsync(_profileId, "queued b");

    await _acp.CancelTurnAsync(_profileId);
    await WaitAsync(() => !Snapshot().IsWorking);
    await Task.Delay(500);

    Assert.DoesNotContain(ReadPrompts(), text => text.StartsWith("queued", StringComparison.Ordinal));
  }

  [Fact]
  public async Task UserMessageIsListedBeforeTheAssistantReply()
  {
    await _acp.SendPromptAsync(_profileId, "hello");
    await WaitAsync(() => Snapshot().Messages.Any(message => message.Text == "echo: hello"));

    var messages = Snapshot().Messages.ToList();
    var user = messages.FindIndex(message => message.Role == "user" && message.Text == "hello");
    var assistant = messages.FindIndex(message => message.Text == "echo: hello");
    Assert.True(user >= 0 && user < assistant);
  }

  [Fact]
  public async Task ClearContextPreservesLaunchPermissionsAndWorkingDirectory()
  {
    await _acp.ClearContextAsync(_profileId);
    await WaitAsync(() => Snapshot().Messages.Any(message => message.Role == "assistant") && !Snapshot().IsWorking);

    Assert.Equal(_root, Snapshot().Cwd);
    var launches = File.ReadAllLines(Path.Combine(_root, "args.txt"));
    Assert.Equal(2, launches.Length);
    Assert.DoesNotContain("--allow-tool", launches[^1]);
    Assert.DoesNotContain("--allow-all", launches[^1]);
  }

  [Fact]
  public async Task ClearContext_ReappliesPersistedCopilotModel()
  {
    await _profiles.SetModelSettingsAsync(_profileId, "gpt-5.6-sol", "high");

    await _acp.ClearContextAsync(_profileId);
    await WaitAsync(() =>
      Snapshot().Messages.Any(message => message.Role == "assistant") &&
      !Snapshot().IsWorking);

    var launches = File.ReadAllLines(Path.Combine(_root, "args.txt"));
    Assert.Contains("--model gpt-5.6-sol", launches[^1], StringComparison.Ordinal);
    Assert.Contains("--reasoning-effort high", launches[^1], StringComparison.Ordinal);
  }

  [Fact]
  public async Task ColdWake_DeduplicatesConcurrentStartsAndQueuesOneRead()
  {
    await _acp.StopAsync(_profileId);
    var launchCount = File.ReadAllLines(Path.Combine(_root, "args.txt")).Length;

    var accepted = await Task.WhenAll(
      Enumerable.Range(0, 6)
        .Select(_ => _acp.TryWakeAsync(_profileId, "read pending")));

    // The session can be idle between the startup /join and the queued wake.
    await WaitAsync(() => ReadPrompts().Contains("read pending") && !Snapshot().IsWorking);
    var launches = File.ReadAllLines(Path.Combine(_root, "args.txt"));

    Assert.Single(accepted, value => value);
    Assert.Equal(launchCount + 1, launches.Length);
    Assert.Equal("ready", Snapshot().Status);
    Assert.Equal(
      1,
      ReadPrompts().Count(text => text == "read pending"));
  }

  [Fact]
  public async Task ColdWake_ConfigurationFailureBecomesObservableError()
  {
    await _acp.StopAsync(_profileId);
    var missingLater = Path.Combine(_root, "cold-cwd");
    Directory.CreateDirectory(missingLater);
    await _profiles.UpdateAsync(
      _profileId,
      new ProfileInput(
        "Ada",
        "#112233",
        "Be kind.",
        WorkingDirectory: missingLater));
    Directory.Delete(missingLater);

    var error = await Assert.ThrowsAsync<AcpSessionException>(
      () => _acp.TryWakeAsync(_profileId, "read pending"));

    Assert.Contains("working directory", error.Message, StringComparison.OrdinalIgnoreCase);
    var snapshot = Snapshot();
    Assert.Equal("error", snapshot.Status);
    Assert.Contains("retry", snapshot.Error, StringComparison.OrdinalIgnoreCase);
  }

  private AcpSessionSnapshot Snapshot() => _acp.GetSnapshot(_profileId);

  private string[] ReadPrompts()
  {
    try
    {
      return [.. Directory.GetFiles(_root, "prompt-*.txt").Select(file => File.ReadAllText(file).Trim())];
    }
    catch (IOException)
    {
      return [];
    }
  }

  private static async Task WaitAsync(Func<bool> condition)
  {
    using var cts = new CancellationTokenSource(Timeout);
    while (!condition())
    {
      await Task.Delay(50, cts.Token);
    }
  }
}

public sealed class ChildProcessJobTests
{
  [Fact]
  public async Task DisposingJobKillsAssignedProcess()
  {
    var psi = OperatingSystem.IsWindows()
      ? new System.Diagnostics.ProcessStartInfo("ping", "-n 30 127.0.0.1")
      : new System.Diagnostics.ProcessStartInfo("/bin/sleep", "30");
    psi.CreateNoWindow = true;
    psi.UseShellExecute = false;
    psi.RedirectStandardOutput = true;

    using var process = System.Diagnostics.Process.Start(psi)!;
    var job = new ChildProcessJob();
    Assert.True(job.IsActive);
    Assert.True(job.TryAssign(process));
    Assert.False(process.HasExited);

    job.Dispose();
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    await process.WaitForExitAsync(timeout.Token);
    Assert.True(process.HasExited);
  }

  [Fact]
  public async Task OwnerDeathKillsAssignedChildAndGrandchildOnUnix()
  {
    if (OperatingSystem.IsWindows())
    {
      return;
    }

    var psi = new System.Diagnostics.ProcessStartInfo(AcpSessionManagerTests.FakeAgentExecutablePath)
    {
      RedirectStandardInput = true,
      RedirectStandardOutput = true,
      UseShellExecute = false,
      CreateNoWindow = true
    };
    psi.ArgumentList.Add("--owner-death-helper");

    using var owner = System.Diagnostics.Process.Start(psi)!;
    var pidsLine = await owner.StandardOutput.ReadLineAsync()
      .WaitAsync(TimeSpan.FromSeconds(10));
    Assert.False(string.IsNullOrWhiteSpace(pidsLine));
    var parts = pidsLine!.Split('|');
    var childPid = int.Parse(parts[0]);
    var grandchildPid = int.Parse(parts[1]);

    // Simulate an ungraceful host crash (SIGKILL) with no DisposeAsync opportunity.
    owner.Kill(entireProcessTree: false);
    await owner.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));

    var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(5);
    while (DateTimeOffset.UtcNow < deadline &&
           (IsUnixProcessAlive(childPid) || IsUnixProcessAlive(grandchildPid)))
    {
      await Task.Delay(50);
    }

    Assert.False(IsUnixProcessAlive(childPid), $"Child PID {childPid} survived owner SIGKILL.");
    Assert.False(IsUnixProcessAlive(grandchildPid), $"Grandchild PID {grandchildPid} survived owner SIGKILL.");
  }

  [Fact]
  public void ResolveCopilot_FindsExecutableInFallbackDirectoryUnderMinimalPath()
  {
    var tempDir = Path.Combine(Path.GetTempPath(), "groupchait-resolve-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(tempDir);
    try
    {
      var binName = OperatingSystem.IsWindows() ? "copilot.cmd" : "copilot";
      var binPath = Path.Combine(tempDir, binName);
      File.WriteAllText(binPath, "#!/bin/sh\n");

      if (!OperatingSystem.IsWindows())
      {
        // Non-executable file must be ignored on Unix.
        File.SetUnixFileMode(binPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        Assert.Null(CopilotAcpSessionRunnerFactory.ResolveCopilot("", [tempDir]));

        File.SetUnixFileMode(binPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
      }

      Assert.Equal(binPath, CopilotAcpSessionRunnerFactory.ResolveCopilot("/usr/bin:/bin", [tempDir]));
    }
    finally
    {
      Directory.Delete(tempDir, true);
    }
  }

  private static bool IsUnixProcessAlive(int pid)
  {
    try
    {
      using var process = System.Diagnostics.Process.GetProcessById(pid);
      return !process.HasExited;
    }
    catch (ArgumentException)
    {
      return false;
    }
  }
}

public sealed class RoomWakeCoordinatorTests : IDisposable
{
  private readonly string _root = Path.Combine(
    Path.GetTempPath(),
    "groupchait-wake-" + Guid.NewGuid().ToString("N"));
  private readonly RoomSignalWriter _signals;
  private readonly ProfileConnectionRegistry _connections = new();
  private readonly FakeWakeTarget _acp = new();
  private RoomWakeCoordinator? _coordinator;
  private long _seq;

  public RoomWakeCoordinatorTests()
  {
    _signals = new RoomSignalWriter(_root);
  }

  public void Dispose()
  {
    _coordinator?.Dispose();
    try
    {
      Directory.Delete(_root, true);
    }
    catch (IOException)
    {
    }
  }

  [Fact]
  public void DirectMentionWakesImmediatelyWithoutJitter()
  {
    Start(() => TimeSpan.FromMinutes(1));
    Ready("a");

    Send(["a"], broadcast: false);

    Assert.Equal(["a"], _acp.Wakes);
  }

  [Fact]
  public async Task DirectMentionColdStartsAgentNotPresentInReadyList()
  {
    Start(() => TimeSpan.FromMinutes(1));

    Send(["a"], broadcast: false);

    var deadline = DateTime.UtcNow.AddSeconds(5);
    while (_acp.Wakes.Count == 0 && DateTime.UtcNow < deadline)
    {
      await Task.Delay(20);
    }

    Assert.Equal(["a"], _acp.Wakes);
  }

  [Fact]
  public void DirectMentionAppliesPerMessageFramingToWakePrompt()
  {
    Start(() => TimeSpan.FromMinutes(1));
    Ready("a");

    Send(
      ["a"],
      broadcast: false,
      new AgentFraming("Quixote framing.", "Reviewer", "Inspect before writing."));

    var prompt = Assert.Single(_acp.Prompts);
    Assert.StartsWith("Quixote framing.", prompt);
    Assert.Contains("Role: Reviewer", prompt);
    Assert.Contains("Inspect before writing.", prompt);
    Assert.Contains(RoomWakeCoordinator.WakePrompt, prompt);
  }

  [Fact]
  public void BusyAgentSkipsBroadcastButAnswersDirectMention()
  {
    Start(() => TimeSpan.Zero);
    Ready("a", status: "Busy: editing");

    Send([], broadcast: true);
    Assert.Empty(_acp.Wakes);

    Send(["a"], broadcast: false);
    Assert.Equal(["a"], _acp.Wakes);
  }

  [Fact]
  public void PausedRoomOrProfileSuppressesWakeUntilResumed()
  {
    Start(() => TimeSpan.Zero);
    Ready("a");

    _signals.UpdatePauseState(true);
    Send(["a"], broadcast: false);
    _signals.UpdatePauseState(false, ["a"]);
    Assert.Empty(_acp.Wakes);

    _signals.UpdatePauseState(false);
    Assert.Equal(["a"], _acp.Wakes);
  }

  [Fact]
  public async Task BroadcastWaitsForJitterThenWakes()
  {
    var jitterCalls = 0;
    Start(() =>
    {
      Interlocked.Increment(ref jitterCalls);
      return TimeSpan.FromMilliseconds(200);
    });
    Ready("a");

    Send([], broadcast: true);
    Assert.Empty(_acp.Wakes);
    Assert.Equal(1, jitterCalls);

    var deadline = DateTime.UtcNow.AddSeconds(5);
    while (_acp.Wakes.Count == 0 && DateTime.UtcNow < deadline)
    {
      await Task.Delay(20);
    }

    Assert.Equal(["a"], _acp.Wakes);
  }

  [Fact]
  public async Task BroadcastIsDroppedWhenAgentBecomesBusyDuringJitter()
  {
    Start(() => TimeSpan.FromMilliseconds(150));
    Ready("a");

    Send([], broadcast: true);
    _acp.Working.Add("a");
    await Task.Delay(500);

    Assert.Empty(_acp.Wakes);

    _acp.Working.Clear();
    _acp.RaiseIdle("a");
    var deadline = DateTime.UtcNow.AddSeconds(5);
    while (_acp.Wakes.Count == 0 && DateTime.UtcNow < deadline)
    {
      await Task.Delay(20);
    }

    Assert.Equal(["a"], _acp.Wakes);
  }

  [Fact]
  public void PerProfileTargetedSeqSurvivesLaterMessageToSomeoneElse()
  {
    Start(() => TimeSpan.Zero);
    Ready("a");
    Ready("b");
    _acp.Accept = id => id != "a";

    Send(["a"], broadcast: false);
    Send(["b"], broadcast: false);
    Assert.Equal(["b"], _acp.Wakes);

    _acp.Accept = _ => true;
    _acp.RaiseIdle("a");
    Assert.Equal(["b", "a"], _acp.Wakes);

    _acp.RaiseIdle("a");
    Assert.Equal(["b", "a"], _acp.Wakes);
  }

  private void Start(Func<TimeSpan> jitter)
  {
    _coordinator = new RoomWakeCoordinator(_signals, _connections, _acp, jitter);
  }

  private void Ready(string profileId, string status = "ready")
  {
    var now = DateTimeOffset.UtcNow;
    var info = new PipeConnectionInfo(Guid.NewGuid().ToString("N"), "copilot-cli", "1", null);
    Assert.True(_connections.TryReserve(
      new AgentProfile(profileId, profileId, "#123456", "p", now, now),
      info));
    Assert.True(_connections.TryJoin(info, @"C:\work", status, 0));
    _acp.Ready.Add(profileId);
  }

  private void Send(string[] targets, bool broadcast, AgentFraming? framing = null)
  {
    _signals.Write(new RoomSignal(
      ++_seq,
      null,
      RoomEventKinds.Message,
      targets,
      DateTimeOffset.UtcNow,
      IsBroadcast: broadcast,
      Framing: framing));
  }

  private sealed class FakeWakeTarget : IAcpWakeTarget
  {
    private readonly object _gate = new();
    private readonly List<string> _wakes = [];

    public event Action<string>? SessionBecameIdle;

    public List<string> Ready { get; } = [];
    public HashSet<string> Working { get; } = [];
    public Func<string, bool> Accept { get; set; } = _ => true;
    public List<string> Prompts { get; } = [];

    public List<string> Wakes
    {
      get
      {
        lock (_gate)
        {
          return [.. _wakes];
        }
      }
    }

    public IReadOnlyList<string> ListReadyProfileIds() => [.. Ready];

    public bool IsSessionWorking(string profileId) => Working.Contains(profileId);

    public Task<bool> TryWakeAsync(
      string profileId,
      string prompt,
      CancellationToken cancellationToken = default)
    {
      cancellationToken.ThrowIfCancellationRequested();
      if (!Accept(profileId))
      {
        return Task.FromResult(false);
      }

      lock (_gate)
      {
        _wakes.Add(profileId);
        Prompts.Add(prompt);
      }

      return Task.FromResult(true);
    }

    public void RaiseIdle(string profileId) => SessionBecameIdle?.Invoke(profileId);
  }
}
