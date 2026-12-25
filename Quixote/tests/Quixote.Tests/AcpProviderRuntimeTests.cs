using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Quixote.Engine;
using Quixote.Engine.Acp;
using Quixote.Host;

namespace Quixote.Tests;

public sealed class AcpProviderRuntimeTests
{
  [Fact]
  public async Task HappyPath_StreamsTextThoughtToolAndPermission_AndReturnsStopReason()
  {
    FakeAcpTransport? fake = null;
    fake = new FakeAcpTransport(async (msg, reply) =>
    {
      var id = msg["id"]?.GetValue<long>();
      var method = msg["method"]?.GetValue<string>();
      switch (method)
      {
        case "initialize":
          reply(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = new JsonObject { ["protocolVersion"] = 1 } });
          break;
        case "session/new":
          reply(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = new JsonObject { ["sessionId"] = "sess-1" } });
          break;
        case "session/prompt":
          reply(new JsonObject
          {
            ["jsonrpc"] = "2.0",
            ["method"] = "session/update",
            ["params"] = new JsonObject
            {
              ["sessionId"] = "sess-1",
              ["update"] = new JsonObject
              {
                ["sessionUpdate"] = "agent_thought_chunk",
                ["content"] = new JsonObject { ["type"] = "text", ["text"] = "Thinking..." }
              }
            }
          });
          reply(new JsonObject
          {
            ["jsonrpc"] = "2.0",
            ["method"] = "session/update",
            ["params"] = new JsonObject
            {
              ["sessionId"] = "sess-1",
              ["update"] = new JsonObject
              {
                ["sessionUpdate"] = "tool_call",
                ["toolCallId"] = "tc-1",
                ["title"] = "Read file",
                ["status"] = "running",
                ["kind"] = "fs_read"
              }
            }
          });
          reply(new JsonObject
          {
            ["jsonrpc"] = "2.0",
            ["id"] = 99,
            ["method"] = "session/request_permission",
            ["params"] = new JsonObject
            {
              ["sessionId"] = "sess-1",
              ["toolCall"] = new JsonObject { ["toolCallId"] = "tc-1", ["title"] = "Edit main.cs" },
              ["options"] = new JsonArray
              {
                new JsonObject { ["optionId"] = "allow_once", ["name"] = "Allow Once", ["kind"] = "allow" }
              }
            }
          });
          var permResponse = await fake!.WaitForClientResponseAsync(99);
          Assert.Equal("allow_once", permResponse["result"]?["outcome"]?["optionId"]?.GetValue<string>());

          reply(new JsonObject
          {
            ["jsonrpc"] = "2.0",
            ["method"] = "session/update",
            ["params"] = new JsonObject
            {
              ["sessionId"] = "sess-1",
              ["update"] = new JsonObject
              {
                ["sessionUpdate"] = "agent_message_chunk",
                ["content"] = new JsonObject { ["type"] = "text", ["text"] = "Done!" }
              }
            }
          });
          reply(new JsonObject
          {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["result"] = new JsonObject { ["stopReason"] = "end_turn" }
          });
          break;
      }
    });

    await using var runtime = new AcpProviderRuntime(new SingleTransportFactory(fake));
    var texts = new List<string>();
    var thoughts = new List<string>();
    var tools = new List<ToolUpdate>();
    runtime.OnTextChunk += t => texts.Add(t);
    runtime.OnThoughtChunk += t => thoughts.Add(t);
    runtime.OnToolUpdate += t => tools.Add(t);
    runtime.OnPermissionRequested += req => _ = runtime.RespondPermissionAsync(req.RequestId, "allow_once");

    var sessionId = await runtime.StartAsync(Path.GetTempPath(), null, new RuntimeStartOptions("copilot"));
    Assert.Equal("sess-1", sessionId);
    Assert.Equal(RuntimeConnectionState.Ready, runtime.State);

    var result = await runtime.SendPromptAsync([new PromptBlock("text", "hi")]);
    Assert.Equal("end_turn", result.StopReason);
    Assert.Null(result.Error);
    Assert.Equal(["Done!"], texts);
    Assert.Equal(["Thinking..."], thoughts);
    Assert.Single(tools);
    Assert.Equal("tc-1", tools[0].Id);
    Assert.Equal(RuntimeConnectionState.Ready, runtime.State);
  }

  [Fact]
  public async Task AuthRequiredError_TransitionsToAuthRequiredWithProviderHint()
  {
    var fake = new FakeAcpTransport((msg, reply) =>
    {
      var id = msg["id"]?.GetValue<long>();
      var method = msg["method"]?.GetValue<string>();
      if (method == "initialize")
      {
        reply(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = new JsonObject { ["protocolVersion"] = 1 } });
      }
      else if (method == "session/new")
      {
        reply(new JsonObject
        {
          ["jsonrpc"] = "2.0",
          ["id"] = id,
          ["error"] = new JsonObject { ["code"] = -32000, ["message"] = "Authentication required" }
        });
      }
      return Task.CompletedTask;
    });

    await using var runtime = new AcpProviderRuntime(new SingleTransportFactory(fake));
    var states = new List<(RuntimeConnectionState State, string? Reason)>();
    runtime.OnStateChanged += (s, r) => states.Add((s, r));

    var ex = await Assert.ThrowsAsync<InvalidOperationException>(
      () => runtime.StartAsync(Path.GetTempPath(), null, new RuntimeStartOptions("antigravity")));

    Assert.Contains("agy", ex.Message, StringComparison.OrdinalIgnoreCase);
    Assert.Equal(RuntimeConnectionState.AuthRequired, runtime.State);
    Assert.Contains(states, s => s.State == RuntimeConnectionState.AuthRequired);
  }

  [Fact]
  public async Task InactivityWatchdog_TransitionsToStalled_AndCancelRecoversToReady()
  {
    var cancelReceived = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    var fake = new FakeAcpTransport((msg, reply) =>
    {
      var id = msg["id"]?.GetValue<long>();
      var method = msg["method"]?.GetValue<string>();
      if (method == "initialize")
      {
        reply(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = new JsonObject { ["protocolVersion"] = 1 } });
      }
      else if (method == "session/new")
      {
        reply(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = new JsonObject { ["sessionId"] = "sess-hang" } });
      }
      else if (method == "session/cancel")
      {
        cancelReceived.TrySetResult(true);
      }
      // Deliberately never reply to session/prompt (simulates offline / Wi-Fi hang).
      return Task.CompletedTask;
    });

    await using var runtime = new AcpProviderRuntime(
      new SingleTransportFactory(fake),
      defaultInactivityTimeout: TimeSpan.FromMilliseconds(150));

    var stalled = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
    runtime.OnStateChanged += (state, reason) =>
    {
      if (state == RuntimeConnectionState.Stalled)
      {
        stalled.TrySetResult(reason);
      }
    };

    await runtime.StartAsync(Path.GetTempPath(), null, new RuntimeStartOptions("copilot"));
    var promptTask = runtime.SendPromptAsync([new PromptBlock("text", "hello offline")]);

    var stallReason = await stalled.Task.WaitAsync(TimeSpan.FromSeconds(3));
    Assert.NotNull(stallReason);
    Assert.Equal(RuntimeConnectionState.Stalled, runtime.State);

    await runtime.CancelTurnAsync();
    Assert.True(await cancelReceived.Task.WaitAsync(TimeSpan.FromSeconds(2)));

    var result = await promptTask.WaitAsync(TimeSpan.FromSeconds(2));
    Assert.Equal("cancelled", result.StopReason);
    Assert.Equal(RuntimeConnectionState.Ready, runtime.State);
  }

  [Fact]
  public async Task UnexpectedEof_TransitionsToErrorAndSurfacesTrailingStderr()
  {
    FakeAcpTransport? fake = null;
    fake = new FakeAcpTransport((msg, reply) =>
    {
      var id = msg["id"]?.GetValue<long>();
      var method = msg["method"]?.GetValue<string>();
      if (method == "initialize")
      {
        reply(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = new JsonObject { ["protocolVersion"] = 1 } });
      }
      else if (method == "session/new")
      {
        reply(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = new JsonObject { ["sessionId"] = "sess-eof" } });
      }
      else if (method == "session/prompt")
      {
        fake!.SetStderr("fatal: network unreachable");
        fake.SimulateEof();
      }
      return Task.CompletedTask;
    });

    await using var runtime = new AcpProviderRuntime(new SingleTransportFactory(fake));
    await runtime.StartAsync(Path.GetTempPath(), null, new RuntimeStartOptions("gemini"));

    var result = await runtime.SendPromptAsync([new PromptBlock("text", "crash")]);
    Assert.Equal("error", result.StopReason);
    Assert.Contains("network unreachable", result.Error);
    Assert.Equal(RuntimeConnectionState.Error, runtime.State);
  }

  [Fact]
  public async Task HostSession_HttpAndSse_RoundTripWorks()
  {
    var fake = new FakeAcpTransport((msg, reply) =>
    {
      var id = msg["id"]?.GetValue<long>();
      var method = msg["method"]?.GetValue<string>();
      if (method == "initialize")
      {
        reply(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = new JsonObject { ["protocolVersion"] = 1 } });
      }
      else if (method == "session/new")
      {
        reply(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = new JsonObject { ["sessionId"] = "sess-http" } });
      }
      else if (method == "session/prompt")
      {
        reply(new JsonObject
        {
          ["jsonrpc"] = "2.0",
          ["method"] = "session/update",
          ["params"] = new JsonObject
          {
            ["sessionId"] = "sess-http",
            ["update"] = new JsonObject
            {
              ["sessionUpdate"] = "agent_message_chunk",
              ["content"] = new JsonObject { ["type"] = "text", ["text"] = "Hello from host" }
            }
          }
        });
        reply(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = new JsonObject { ["stopReason"] = "end_turn" } });
      }
      return Task.CompletedTask;
    });

    await using var host = await QuixoteHostSession.StartAsync(new QuixoteHostOptions
    {
      RequireWebUi = false,
      PersistThreads = false,
      RuntimeFactory = () => new AcpProviderRuntime(new SingleTransportFactory(fake))
    });

    using var http = new HttpClient { BaseAddress = new Uri(host.WebUiUrl) };
    var health = await http.GetStringAsync("/api/health");
    Assert.Contains("copilot", health);
    Assert.Contains("gemini", health);
    Assert.Contains("claude", health);

    var startRes = await http.PostAsJsonAsync("/api/session/start", new
    {
      providerId = "copilot",
      cwd = Path.GetTempPath()
    });
    startRes.EnsureSuccessStatusCode();

    var promptRes = await http.PostAsJsonAsync("/api/session/prompt", new { text = "ping" });
    promptRes.EnsureSuccessStatusCode();
    var turn = await promptRes.Content.ReadFromJsonAsync<TurnResult>();
    Assert.Equal("end_turn", turn?.StopReason);

    var snapshot = await http.GetFromJsonAsync<SessionSnapshot>("/api/session");
    Assert.NotNull(snapshot);
    Assert.Equal(RuntimeConnectionState.Ready, snapshot!.State);
    Assert.Contains(snapshot.Messages, m => m.Role == "user" && m.Text == "ping");
    Assert.Contains(snapshot.Messages, m => m.Role == "assistant" && m.Text == "Hello from host");

    // Verify malformed JSON returns 400 (not 500).
    var badRes = await http.PostAsync("/api/session/prompt", new StringContent("{bad json", Encoding.UTF8, "application/json"));
    Assert.Equal(System.Net.HttpStatusCode.BadRequest, badRes.StatusCode);

    // Verify SSE /api/events emits initial state, text_chunk (with messageId), and turn_completed.
    using var sseCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    using var sseReq = new HttpRequestMessage(HttpMethod.Get, "/api/events");
    using var sseRes = await http.SendAsync(sseReq, HttpCompletionOption.ResponseHeadersRead, sseCts.Token);
    sseRes.EnsureSuccessStatusCode();
    await using var sseStream = await sseRes.Content.ReadAsStreamAsync(sseCts.Token);
    using var sseReader = new StreamReader(sseStream, Encoding.UTF8);

    var initialEvent = await sseReader.ReadLineAsync(sseCts.Token);
    Assert.Equal("event: state", initialEvent);
    var initialData = await sseReader.ReadLineAsync(sseCts.Token);
    Assert.Contains("\"Ready\"", initialData);
    await sseReader.ReadLineAsync(sseCts.Token); // blank line

    var secondPromptTask = http.PostAsJsonAsync("/api/session/prompt", new { text = "ping2" }, sseCts.Token);
    var seenEvents = new List<string>();
    while (!seenEvents.Any(e => e.StartsWith("event: turn_completed", StringComparison.Ordinal)))
    {
      var line = await sseReader.ReadLineAsync(sseCts.Token);
      if (line is null) break;
      if (line.Length > 0) seenEvents.Add(line);
    }
    await secondPromptTask;
    Assert.Contains(seenEvents, l => l.Contains("\"messageId\"", StringComparison.Ordinal) && l.Contains("Hello from host", StringComparison.Ordinal));
  }

  [Fact]
  public async Task ConcurrentPrompt_IsRejectedWithoutCorruptingState()
  {
    var releasePrompt = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    var fake = new FakeAcpTransport(async (msg, reply) =>
    {
      var id = msg["id"]?.GetValue<long>();
      var method = msg["method"]?.GetValue<string>();
      if (method == "initialize")
      {
        reply(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = new JsonObject { ["protocolVersion"] = 1 } });
      }
      else if (method == "session/new")
      {
        reply(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = new JsonObject { ["sessionId"] = "sess-conc" } });
      }
      else if (method == "session/prompt")
      {
        await releasePrompt.Task;
        reply(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = new JsonObject { ["stopReason"] = "end_turn" } });
      }
    });

    await using var runtime = new AcpProviderRuntime(new SingleTransportFactory(fake));
    await runtime.StartAsync(Path.GetTempPath(), null, new RuntimeStartOptions("copilot"));

    var firstTurn = runtime.SendPromptAsync([new PromptBlock("text", "first")]);
    await Assert.ThrowsAsync<InvalidOperationException>(
      () => runtime.SendPromptAsync([new PromptBlock("text", "second")]));

    releasePrompt.SetResult(true);
    var result = await firstTurn.WaitAsync(TimeSpan.FromSeconds(2));
    Assert.Equal("end_turn", result.StopReason);
    Assert.Equal(RuntimeConnectionState.Ready, runtime.State);
  }

  [Fact]
  public async Task UnsupportedServerRequest_ReturnsMethodNotFound()
  {
    FakeAcpTransport? fake = null;
    fake = new FakeAcpTransport(async (msg, reply) =>
    {
      var id = msg["id"]?.GetValue<long>();
      var method = msg["method"]?.GetValue<string>();
      if (method == "initialize")
      {
        reply(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = new JsonObject { ["protocolVersion"] = 1 } });
      }
      else if (method == "session/new")
      {
        reply(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = new JsonObject { ["sessionId"] = "sess-rpc" } });
      }
      else if (method == "session/prompt")
      {
        reply(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 77, ["method"] = "unknown/method", ["params"] = new JsonObject() });
        var resp = await fake!.WaitForClientResponseAsync(77);
        Assert.Equal(-32601, resp["error"]?["code"]?.GetValue<int>());
        reply(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = new JsonObject { ["stopReason"] = "end_turn" } });
      }
    });

    await using var runtime = new AcpProviderRuntime(new SingleTransportFactory(fake));
    await runtime.StartAsync(Path.GetTempPath(), null, new RuntimeStartOptions("copilot"));
    var result = await runtime.SendPromptAsync([new PromptBlock("text", "test")]);
    Assert.Equal("end_turn", result.StopReason);
  }

  [Fact]
  public async Task PermissionCancellation_AndDoubleStop_AreHandledCleanly()
  {
    FakeAcpTransport? fake = null;
    fake = new FakeAcpTransport(async (msg, reply) =>
    {
      var id = msg["id"]?.GetValue<long>();
      var method = msg["method"]?.GetValue<string>();
      if (method == "initialize")
      {
        reply(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = new JsonObject { ["protocolVersion"] = 1 } });
      }
      else if (method == "session/new")
      {
        reply(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = new JsonObject { ["sessionId"] = "sess-perm" } });
      }
      else if (method == "session/prompt")
      {
        reply(new JsonObject
        {
          ["jsonrpc"] = "2.0",
          ["id"] = 42,
          ["method"] = "session/request_permission",
          ["params"] = new JsonObject
          {
            ["sessionId"] = "sess-perm",
            ["toolCall"] = new JsonObject { ["toolCallId"] = "tc-2", ["title"] = "Delete file" },
            ["options"] = new JsonArray
            {
              new JsonObject { ["optionId"] = "allow_once", ["name"] = "Allow", ["kind"] = "allow" }
            }
          }
        });
        var resp = await fake!.WaitForClientResponseAsync(42);
        Assert.Equal("cancelled", resp["result"]?["outcome"]?["outcome"]?.GetValue<string>());
        reply(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = new JsonObject { ["stopReason"] = "end_turn" } });
      }
    });

    await using var runtime = new AcpProviderRuntime(new SingleTransportFactory(fake));
    runtime.OnPermissionRequested += req => _ = runtime.RespondPermissionAsync(req.RequestId, null);

    await runtime.StartAsync(Path.GetTempPath(), null, new RuntimeStartOptions("copilot"));
    var result = await runtime.SendPromptAsync([new PromptBlock("text", "delete")]);
    Assert.Equal("end_turn", result.StopReason);

    await runtime.StopAsync();
    await runtime.StopAsync();
    Assert.Equal(RuntimeConnectionState.Offline, runtime.State);
  }

  [Fact]
  public async Task SessionNew_ParsesAndDeduplicatesAvailableModels_AndSwitchesLiveViaHttp()
  {
    string? receivedSetModel = null;
    var fake = new FakeAcpTransport((msg, reply) =>
    {
      var id = msg["id"]?.GetValue<long>();
      var method = msg["method"]?.GetValue<string>();
      switch (method)
      {
        case "initialize":
          reply(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = new JsonObject { ["protocolVersion"] = 1 } });
          break;
        case "session/new":
          reply(new JsonObject
          {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["result"] = new JsonObject
            {
              ["sessionId"] = "sess-models",
              ["models"] = new JsonObject
              {
                ["currentModelId"] = "claude-sonnet-5.5",
                ["availableModels"] = new JsonArray
                {
                  new JsonObject { ["modelId"] = "auto", ["name"] = "Auto", ["description"] = "Let Copilot pick" },
                  new JsonObject { ["modelId"] = "auto", ["name"] = "Auto", ["description"] = "Duplicate" },
                  new JsonObject { ["modelId"] = "claude-sonnet-5.5", ["name"] = "Claude Sonnet 5.5", ["description"] = "Versatile" },
                  new JsonObject { ["modelId"] = "claude-haiku-4.5", ["name"] = "Claude Haiku 4.5", ["description"] = "Fast" }
                }
              }
            }
          });
          break;
        case "session/set_model":
          receivedSetModel = msg["params"]?["modelId"]?.GetValue<string>();
          reply(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = new JsonObject() });
          break;
      }
      return Task.CompletedTask;
    });

    await using var runtime = new AcpProviderRuntime(new SingleTransportFactory(fake));
    await using var host = await QuixoteHostSession.StartAsync(new QuixoteHostOptions
    {
      RequireWebUi = false,
      PersistThreads = false,
      RuntimeFactory = () => runtime
    });

    using var http = new HttpClient { BaseAddress = new Uri(host.WebUiUrl) };

    var offlineRes = await http.PostAsJsonAsync("/api/session/model", new { modelId = "claude-haiku-4.5" });
    Assert.Equal(HttpStatusCode.Conflict, offlineRes.StatusCode);

    var startRes = await http.PostAsJsonAsync("/api/session/start", new
    {
      providerId = "copilot",
      cwd = Path.GetTempPath()
    });
    startRes.EnsureSuccessStatusCode();

    var sessionJson = await http.GetFromJsonAsync<JsonElement>("/api/session");
    Assert.Equal("claude-sonnet-5.5", sessionJson.GetProperty("currentModelId").GetString());
    var models = sessionJson.GetProperty("availableModels").EnumerateArray().ToList();
    Assert.Equal(3, models.Count);
    Assert.Equal("auto", models[0].GetProperty("id").GetString());
    Assert.Equal("Let Copilot pick", models[0].GetProperty("description").GetString());
    Assert.Equal("claude-sonnet-5.5", models[1].GetProperty("id").GetString());
    Assert.Equal("claude-haiku-4.5", models[2].GetProperty("id").GetString());

    var badRes = await http.PostAsJsonAsync("/api/session/model", new { modelId = "   " });
    Assert.Equal(HttpStatusCode.BadRequest, badRes.StatusCode);

    var switchRes = await http.PostAsJsonAsync("/api/session/model", new { modelId = "claude-haiku-4.5" });
    switchRes.EnsureSuccessStatusCode();
    var switchJson = await switchRes.Content.ReadFromJsonAsync<JsonElement>();
    Assert.Equal("claude-haiku-4.5", switchJson.GetProperty("modelId").GetString());
    Assert.Equal("claude-haiku-4.5", receivedSetModel);

    var updatedSession = await http.GetFromJsonAsync<JsonElement>("/api/session");
    Assert.Equal("claude-haiku-4.5", updatedSession.GetProperty("currentModelId").GetString());

    await http.PostAsync("/api/session/stop", null);
    var stoppedSession = await http.GetFromJsonAsync<JsonElement>("/api/session");
    Assert.Empty(stoppedSession.GetProperty("availableModels").EnumerateArray());
    Assert.Equal(JsonValueKind.Null, stoppedSession.GetProperty("currentModelId").ValueKind);
  }

  [Fact]
  public async Task SessionNew_FallsBackToConfigOptions_AndSetModelFallsBackToSetConfigOptionOnMethodNotFound()
  {
    string? setConfigKey = null;
    string? setConfigValue = null;
    var fake = new FakeAcpTransport((msg, reply) =>
    {
      var id = msg["id"]?.GetValue<long>();
      var method = msg["method"]?.GetValue<string>();
      switch (method)
      {
        case "initialize":
          reply(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = new JsonObject { ["protocolVersion"] = 1 } });
          break;
        case "session/new":
          reply(new JsonObject
          {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["result"] = new JsonObject
            {
              ["sessionId"] = "sess-cfg",
              ["configOptions"] = new JsonArray
              {
                new JsonObject
                {
                  ["id"] = "model",
                  ["category"] = "model",
                  ["currentValue"] = "gemini-2.5-pro",
                  ["options"] = new JsonArray
                  {
                    new JsonObject { ["value"] = "gemini-2.5-pro", ["name"] = "Gemini 2.5 Pro" },
                    new JsonObject { ["value"] = "gemini-2.5-flash", ["name"] = "Gemini 2.5 Flash" }
                  }
                }
              }
            }
          });
          break;
        case "session/set_model":
          reply(new JsonObject
          {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["error"] = new JsonObject { ["code"] = -32601, ["message"] = "Method not found" }
          });
          break;
        case "session/set_config_option":
          setConfigKey = msg["params"]?["configId"]?.GetValue<string>();
          setConfigValue = msg["params"]?["value"]?.GetValue<string>();
          reply(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = new JsonObject() });
          break;
      }
      return Task.CompletedTask;
    });

    await using var runtime = new AcpProviderRuntime(new SingleTransportFactory(fake));
    await runtime.StartAsync(Path.GetTempPath(), null, new RuntimeStartOptions("gemini"));

    Assert.Equal("gemini-2.5-pro", runtime.CurrentModelId);
    Assert.Equal(2, runtime.AvailableModels.Count);
    Assert.Equal("gemini-2.5-flash", runtime.AvailableModels[1].Id);

    await runtime.SetModelAsync("gemini-2.5-flash");
    Assert.Equal("model", setConfigKey);
    Assert.Equal("gemini-2.5-flash", setConfigValue);
    Assert.Equal("gemini-2.5-flash", runtime.CurrentModelId);
  }

  [Fact]
  public async Task StartAsync_WithResumeSessionId_CallsSessionLoad_SuppressesReplay_AndSetsSessionResumed()
  {
    string? loadedSessionId = null;
    var observedText = new List<string>();
    var observedTools = new List<ToolUpdate>();

    var fake = new FakeAcpTransport((msg, reply) =>
    {
      var id = msg["id"]?.GetValue<long>();
      var method = msg["method"]?.GetValue<string>();
      switch (method)
      {
        case "initialize":
          reply(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = new JsonObject { ["protocolVersion"] = 1 } });
          break;
        case "session/load":
          loadedSessionId = msg["params"]?["sessionId"]?.GetValue<string>();
          // Emit historical replay updates during session/load that must be suppressed
          reply(new JsonObject
          {
            ["jsonrpc"] = "2.0",
            ["method"] = "session/update",
            ["params"] = new JsonObject
            {
              ["sessionId"] = loadedSessionId,
              ["update"] = new JsonObject
              {
                ["sessionUpdate"] = "agent_message_chunk",
                ["content"] = new JsonObject { ["type"] = "text", ["text"] = "Replayed old answer" }
              }
            }
          });
          reply(new JsonObject
          {
            ["jsonrpc"] = "2.0",
            ["method"] = "session/update",
            ["params"] = new JsonObject
            {
              ["sessionId"] = loadedSessionId,
              ["update"] = new JsonObject
              {
                ["sessionUpdate"] = "tool_call",
                ["toolCallId"] = "old-tc",
                ["title"] = "Old tool",
                ["status"] = "completed"
              }
            }
          });
          // Omit sessionId in result (returning models only) to verify fallback to requested sessionId
          reply(new JsonObject
          {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["result"] = new JsonObject
            {
              ["models"] = new JsonObject
              {
                ["currentModelId"] = "claude-sonnet-5.5",
                ["availableModels"] = new JsonArray
                {
                  new JsonObject { ["modelId"] = "claude-sonnet-5.5", ["name"] = "Claude Sonnet 5.5" }
                }
              }
            }
          });
          break;
        case "session/prompt":
          reply(new JsonObject
          {
            ["jsonrpc"] = "2.0",
            ["method"] = "session/update",
            ["params"] = new JsonObject
            {
              ["sessionId"] = loadedSessionId,
              ["update"] = new JsonObject
              {
                ["sessionUpdate"] = "agent_message_chunk",
                ["content"] = new JsonObject { ["type"] = "text", ["text"] = "Live reply" }
              }
            }
          });
          reply(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = new JsonObject { ["stopReason"] = "end_turn" } });
          break;
      }
      return Task.CompletedTask;
    });

    await using var runtime = new AcpProviderRuntime(new SingleTransportFactory(fake));
    runtime.OnTextChunk += text => observedText.Add(text);
    runtime.OnToolUpdate += tool => observedTools.Add(tool);

    var resolvedId = await runtime.StartAsync(
      Path.GetTempPath(),
      null,
      new RuntimeStartOptions("copilot", ResumeSessionId: "sess-old-42"));

    Assert.Equal("sess-old-42", loadedSessionId);
    Assert.Equal("sess-old-42", resolvedId);
    Assert.True(runtime.SessionResumed);
    Assert.Equal("claude-sonnet-5.5", runtime.CurrentModelId);
    Assert.Empty(observedText);
    Assert.Empty(observedTools);

    var turn = await runtime.SendPromptAsync([new PromptBlock("text", "Continue")]);
    Assert.Equal("end_turn", turn.StopReason);
    Assert.Equal(["Live reply"], observedText);

    await runtime.StopAsync();
    Assert.False(runtime.SessionResumed);
  }

  [Fact]
  public async Task StartAsync_WhenSessionLoadUnsupportedOrAuthRequired_HandlesFallbackAndAuthProperly()
  {
    var fakeFallback = new FakeAcpTransport((msg, reply) =>
    {
      var id = msg["id"]?.GetValue<long>();
      var method = msg["method"]?.GetValue<string>();
      switch (method)
      {
        case "initialize":
          reply(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = new JsonObject { ["protocolVersion"] = 1 } });
          break;
        case "session/load":
          reply(new JsonObject
          {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["error"] = new JsonObject { ["code"] = -32601, ["message"] = "Method not found" }
          });
          break;
        case "session/new":
          reply(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = new JsonObject { ["sessionId"] = "sess-fresh-1" } });
          break;
      }
      return Task.CompletedTask;
    });

    await using var runtime1 = new AcpProviderRuntime(new SingleTransportFactory(fakeFallback));
    var sid = await runtime1.StartAsync(
      Path.GetTempPath(),
      null,
      new RuntimeStartOptions("copilot", ResumeSessionId: "sess-expired"));

    Assert.Equal("sess-fresh-1", sid);
    Assert.Equal(RuntimeConnectionState.Ready, runtime1.State);
    Assert.False(runtime1.SessionResumed);

    // -32000 AuthRequired must NOT fall back to session/new
    var newCalled = false;
    var fakeAuth = new FakeAcpTransport((msg, reply) =>
    {
      var id = msg["id"]?.GetValue<long>();
      var method = msg["method"]?.GetValue<string>();
      if (method == "initialize")
      {
        reply(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = new JsonObject { ["protocolVersion"] = 1 } });
      }
      else if (method == "session/load")
      {
        reply(new JsonObject
        {
          ["jsonrpc"] = "2.0",
          ["id"] = id,
          ["error"] = new JsonObject { ["code"] = -32000, ["message"] = "Auth required" }
        });
      }
      else if (method == "session/new")
      {
        newCalled = true;
      }
      return Task.CompletedTask;
    });

    await using var runtime2 = new AcpProviderRuntime(new SingleTransportFactory(fakeAuth));
    await Assert.ThrowsAsync<InvalidOperationException>(() =>
      runtime2.StartAsync(Path.GetTempPath(), null, new RuntimeStartOptions("copilot", ResumeSessionId: "sess-auth")));
    Assert.Equal(RuntimeConnectionState.AuthRequired, runtime2.State);
    Assert.False(runtime2.SessionResumed);
    Assert.False(newCalled);
  }

  private sealed class SingleTransportFactory(IAcpTransport transport) : IAcpTransportFactory
  {
    public IAcpTransport Create(ProviderDescriptor provider, string cwd, RuntimeStartOptions options) => transport;
  }

  private sealed class FakeAcpTransport : IAcpTransport
  {
    private readonly Channel<string> _serverToClient = Channel.CreateUnbounded<string>();
    private readonly Dictionary<long, TaskCompletionSource<JsonObject>> _clientResponses = new();
    private readonly Func<JsonObject, Action<JsonObject>, Task> _onClientMessage;
    private string _stderr = "";

    public FakeAcpTransport(Func<JsonObject, Action<JsonObject>, Task> onClientMessage)
    {
      _onClientMessage = onClientMessage;
      Reader = new ChannelTextReader(_serverToClient.Reader);
      Writer = new CallbackTextWriter(HandleClientLine);
    }

    public TextReader Reader { get; }
    public TextWriter Writer { get; }

    public void SetStderr(string text) => _stderr = text;
    public string GetTrailingStderr() => _stderr;
    public void SimulateEof() => _serverToClient.Writer.TryComplete();

    public Task<JsonObject> WaitForClientResponseAsync(long id)
    {
      lock (_clientResponses)
      {
        if (!_clientResponses.TryGetValue(id, out var tcs))
        {
          tcs = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
          _clientResponses[id] = tcs;
        }
        return tcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
      }
    }

    public ValueTask DisposeAsync()
    {
      _serverToClient.Writer.TryComplete();
      return ValueTask.CompletedTask;
    }

    private void HandleClientLine(string line)
    {
      var node = JsonNode.Parse(line)?.AsObject();
      if (node is null)
      {
        return;
      }

      if (node["method"] is null && node["id"] is JsonValue idVal && idVal.TryGetValue<long>(out var respId))
      {
        lock (_clientResponses)
        {
          if (!_clientResponses.TryGetValue(respId, out var tcs))
          {
            tcs = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
            _clientResponses[respId] = tcs;
          }
          tcs.TrySetResult(node);
        }
        return;
      }

      _ = _onClientMessage(node, reply => _serverToClient.Writer.TryWrite(reply.ToJsonString()));
    }

    private sealed class ChannelTextReader(ChannelReader<string> reader) : TextReader
    {
      public override async Task<string?> ReadLineAsync()
      {
        while (await reader.WaitToReadAsync().ConfigureAwait(false))
        {
          if (reader.TryRead(out var line))
          {
            return line;
          }
        }
        return null;
      }
    }

    private sealed class CallbackTextWriter(Action<string> onLine) : TextWriter
    {
      public override Encoding Encoding => Encoding.UTF8;
      public override void WriteLine(string? value)
      {
        if (!string.IsNullOrWhiteSpace(value))
        {
          onLine(value);
        }
      }
      public override Task WriteLineAsync(string? value)
      {
        WriteLine(value);
        return Task.CompletedTask;
      }
      public override Task FlushAsync() => Task.CompletedTask;
    }
  }
}
