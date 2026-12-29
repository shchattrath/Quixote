using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Quixote.Engine;
using Quixote.Engine.Acp;
using Quixote.Host;

namespace Quixote.Tests;

public sealed class InterruptOnSendTests
{
  [Theory]
  [InlineData(RuntimeConnectionState.Working)]
  [InlineData(RuntimeConnectionState.Stalled)]
  public async Task SendPromptAsync_InterruptsInFlightTurn_AndExecutesNewPrompt(RuntimeConnectionState busyState)
  {
    var runtime = new InterruptibleRuntime(busyState);
    await using var thread = new AgentThreadService(runtime);
    await thread.StartAsync("/tmp", null, new RuntimeStartOptions("copilot"));

    var turn1Task = thread.SendPromptAsync([new PromptBlock("text", "First long prompt")]);
    await runtime.WaitUntilTurnStartedAsync(1);

    // Send a second prompt while Turn 1 is still Working or Stalled
    var turn2Result = await thread.SendPromptAsync([new PromptBlock("text", "Second prompt")]);
    var turn1Result = await turn1Task;

    Assert.Equal("cancelled", turn1Result.StopReason);
    Assert.Equal("end_turn", turn2Result.StopReason);
    Assert.Equal(1, runtime.CancelCount);
    Assert.Equal(["First long prompt", "Second prompt"], runtime.ReceivedPrompts);

    var snapshot = thread.GetSnapshot();
    Assert.Equal(RuntimeConnectionState.Ready, snapshot.State);
    Assert.Equal(["First long prompt", "Second prompt"], snapshot.Messages.Select(m => m.Text).ToArray());
  }

  [Fact]
  public async Task SendPromptAsync_WhileWaitingPermission_ClearsPermissionsAndInterrupts()
  {
    var runtime = new InterruptibleRuntime(RuntimeConnectionState.WaitingPermission);
    await using var thread = new AgentThreadService(runtime);
    await thread.StartAsync("/tmp", null, new RuntimeStartOptions("copilot"));

    var (subId, reader) = thread.Subscribe();
    try
    {
      var turn1Task = thread.SendPromptAsync([new PromptBlock("text", "Prompt needing permission")]);
      await runtime.WaitUntilTurnStartedAsync(1);
      runtime.EmitPermission(new PermissionRequest(
        "perm-1",
        "tool-1",
        "Run shell",
        "rm -rf /tmp/x",
        [new PermissionOption("allow_once", "Allow once", "allow_once")]));

      Assert.Single(thread.GetSnapshot().PendingPermissions);

      var turn2Result = await thread.SendPromptAsync([new PromptBlock("text", "Nevermind, do this instead")]);
      var turn1Result = await turn1Task;

      Assert.Equal("cancelled", turn1Result.StopReason);
      Assert.Equal("end_turn", turn2Result.StopReason);
      Assert.Empty(thread.GetSnapshot().PendingPermissions);

      var resolvedEvents = new List<SseEvent>();
      while (reader.TryRead(out var evt))
      {
        if (evt.Type == "permission_resolved")
        {
          resolvedEvents.Add(evt);
        }
      }
      Assert.Contains(resolvedEvents, e => e.JsonData.Contains("\"requestId\":\"perm-1\""));
    }
    finally
    {
      thread.Unsubscribe(subId);
    }
  }

  [Fact]
  public async Task AcpTransportClient_SendsImageBlocksWithDataAndMimeType()
  {
    var sent = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
    var pipe = new TransportPipeFake((message, reply) =>
    {
      sent.TrySetResult(message);
      reply(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = message["id"]!.GetValue<int>(), ["result"] = new JsonObject() });
      return Task.CompletedTask;
    });
    await using var client = new AcpTransportClient(pipe.Reader, pipe.Writer);
    client.Start();
    await client.PromptAsync("s1", [new PromptBlock("image", "", "QUJD", "image/png")]);

    var block = (await sent.Task)["params"]!["prompt"]![0]!;
    Assert.Equal("""{"type":"image","data":"QUJD","mimeType":"image/png"}""", block.ToJsonString());
  }

  [Fact]
  public async Task AcpTransportClient_MapsPlanSessionUpdate_ToOnPlanUpdated()
  {
    var planJson = """
      {"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"s1","update":{"sessionUpdate":"plan","entries":[{"content":"Inspect host","status":"completed"},{"content":"Add interrupt-on-send","status":"in_progress"}]}}}
      """;
    using var reader = new StringReader(planJson + "\n");
    using var writer = new StringWriter();

    var plans = new List<string?>();
    var closedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    await using var client = new AcpTransportClient(reader, writer)
    {
      OnPlanUpdated = p => plans.Add(p),
      OnClosed = _ => closedTcs.TrySetResult()
    };
    client.Start();
    await closedTcs.Task.WaitAsync(TimeSpan.FromSeconds(2));

    var plan = Assert.Single(plans);
    Assert.NotNull(plan);
    Assert.Contains("- [completed] Inspect host", plan);
    Assert.Contains("- [in_progress] Add interrupt-on-send", plan);
  }

  [Fact]
  public async Task AgentThreadService_ReplacesPlanOnRevision_AndClearsOnEmpty_WhilePreservingThoughts()
  {
    var runtime = new InterruptibleRuntime(RuntimeConnectionState.Working);
    await using var thread = new AgentThreadService(runtime);
    await thread.StartAsync("/tmp", null, new RuntimeStartOptions("copilot"));

    runtime.EmitThought("Checking codebase...");
    runtime.EmitPlan("- [pending] Step 1");

    var afterRev1 = thread.GetSnapshot().Messages.Where(m => m.Role == "thought").Select(m => m.Text).ToArray();
    Assert.Equal(["Checking codebase...", "- [pending] Step 1"], afterRev1);

    // Revision 2 replaces Revision 1 in-place (no duplicate pending copy)
    runtime.EmitPlan("- [completed] Step 1");
    var afterRev2 = thread.GetSnapshot().Messages.Where(m => m.Role == "thought").Select(m => m.Text).ToArray();
    Assert.Equal(["Checking codebase...", "- [completed] Step 1"], afterRev2);

    // Empty plan clears the plan entry while unrelated thought text survives
    runtime.EmitPlan(null);
    var afterEmpty = thread.GetSnapshot().Messages.Where(m => m.Role == "thought").Select(m => m.Text).ToArray();
    Assert.Equal(["Checking codebase..."], afterEmpty);
  }

  [Fact]
  public async Task SendPromptAsync_TransportBoundary_WaitsForProviderCancelAck_SoOldChunksDoNotLeakIntoNewTurn()
  {
    var turn1PromptReceived = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
    var cancelReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var promptCount = 0;

    TransportPipeFake? fake = null;
    fake = new TransportPipeFake(async (msg, reply) =>
    {
      var method = msg["method"]?.GetValue<string>();
      var id = msg["id"]?.GetValue<int>() ?? 0;

      if (method == "initialize")
      {
        reply(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = new JsonObject { ["protocolVersion"] = 1 } });
      }
      else if (method == "session/new")
      {
        reply(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = new JsonObject { ["sessionId"] = "sess-1" } });
      }
      else if (method == "session/prompt")
      {
        var current = Interlocked.Increment(ref promptCount);
        if (current == 1)
        {
          // Hold Turn A's response until session/cancel arrives, then emit a trailing "OLD" chunk before acking cancel.
          turn1PromptReceived.TrySetResult(id);
          await cancelReceived.Task.WaitAsync(TimeSpan.FromSeconds(3));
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
                ["content"] = new JsonObject { ["type"] = "text", ["text"] = "OLD" }
              }
            }
          });
          reply(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = new JsonObject { ["stopReason"] = "cancelled" } });
        }
        else
        {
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
                ["content"] = new JsonObject { ["type"] = "text", ["text"] = "NEW" }
              }
            }
          });
          reply(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = new JsonObject { ["stopReason"] = "end_turn" } });
        }
      }
      else if (method == "session/cancel")
      {
        cancelReceived.TrySetResult();
      }
    });

    var runtime = new AcpProviderRuntime(
      transportFactory: new InlineTransportFactory(fake),
      cancelAckTimeout: TimeSpan.FromSeconds(5));
    await using var thread = new AgentThreadService(runtime);
    await thread.StartAsync(Path.GetTempPath(), null, new RuntimeStartOptions("copilot"));

    var turn1Task = thread.SendPromptAsync([new PromptBlock("text", "Prompt A")]);
    await turn1PromptReceived.Task.WaitAsync(TimeSpan.FromSeconds(2));

    var turn2Result = await thread.SendPromptAsync([new PromptBlock("text", "Prompt B")]);
    var turn1Result = await turn1Task;

    Assert.Equal("cancelled", turn1Result.StopReason);
    Assert.Equal("end_turn", turn2Result.StopReason);

    var assistantMessages = thread.GetSnapshot().Messages
      .Where(m => m.Role == "assistant")
      .Select(m => m.Text)
      .ToArray();
    Assert.Equal(["OLD", "NEW"], assistantMessages);
  }

  [Fact]
  public async Task SendPromptAsync_WhenOffline_ThrowsWithoutCancelling()
  {
    var runtime = new InterruptibleRuntime(RuntimeConnectionState.Working);
    await using var thread = new AgentThreadService(runtime);

    await Assert.ThrowsAsync<InvalidOperationException>(
      () => thread.SendPromptAsync([new PromptBlock("text", "Hello")]));
    Assert.Equal(0, runtime.CancelCount);
  }

  private sealed class InterruptibleRuntime(RuntimeConnectionState firstTurnState) : IProviderRuntime
  {
    private readonly TaskCompletionSource _turn1Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TaskCompletionSource<TurnResult>? _turn1Completion;
    private int _turnCount;

    public List<string> ReceivedPrompts { get; } = [];
    public int CancelCount { get; private set; }
    public RuntimeConnectionState State { get; private set; } = RuntimeConnectionState.Offline;
    public string? ProviderId => "copilot";
    public string? Cwd => "/tmp";
    public string? SessionId => "sess-interrupt";
    public IReadOnlyList<ModelOption> AvailableModels => [];
    public string? CurrentModelId => null;
    public Task SetModelAsync(string modelId, CancellationToken ct = default) => Task.CompletedTask;

    public event Action<RuntimeConnectionState, string?>? OnStateChanged;
#pragma warning disable CS0067
    public event Action<string>? OnTextChunk;
    public event Action<ToolUpdate>? OnToolUpdate;
#pragma warning restore CS0067
    public event Action<string>? OnThoughtChunk;
    public event Action<string?>? OnPlanUpdated;
    public event Action<PermissionRequest>? OnPermissionRequested;
    public event Action<TurnResult>? OnTurnCompleted;

    public Task WaitUntilTurnStartedAsync(int turn) =>
      turn == 1 ? _turn1Started.Task.WaitAsync(TimeSpan.FromSeconds(2)) : Task.CompletedTask;

    public void EmitPermission(PermissionRequest req) => OnPermissionRequested?.Invoke(req);
    public void EmitThought(string text) => OnThoughtChunk?.Invoke(text);
    public void EmitPlan(string? planText) => OnPlanUpdated?.Invoke(planText);

    public Task<string> StartAsync(string cwd, IReadOnlyList<McpServerConfig>? mcpServers, RuntimeStartOptions options, CancellationToken ct = default)
    {
      SetState(RuntimeConnectionState.Ready);
      return Task.FromResult("sess-interrupt");
    }

    public async Task<TurnResult> SendPromptAsync(IReadOnlyList<PromptBlock> blocks, CancellationToken ct = default)
    {
      var turn = Interlocked.Increment(ref _turnCount);
      ReceivedPrompts.Add(string.Join("\n", blocks.Select(b => b.Text)));

      if (turn == 1)
      {
        _turn1Completion = new TaskCompletionSource<TurnResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        SetState(firstTurnState);
        _turn1Started.TrySetResult();
        var result = await _turn1Completion.Task.WaitAsync(ct).ConfigureAwait(false);
        SetState(RuntimeConnectionState.Ready);
        OnTurnCompleted?.Invoke(result);
        return result;
      }

      SetState(RuntimeConnectionState.Working);
      var ok = new TurnResult("end_turn");
      SetState(RuntimeConnectionState.Ready);
      OnTurnCompleted?.Invoke(ok);
      return ok;
    }

    public Task CancelTurnAsync(CancellationToken ct = default)
    {
      CancelCount++;
      _turn1Completion?.TrySetResult(new TurnResult("cancelled"));
      return Task.CompletedTask;
    }

    public Task RespondPermissionAsync(string requestId, string? optionId, CancellationToken ct = default) => Task.CompletedTask;
    public Task SetConfigOptionAsync(string key, string value, CancellationToken ct = default) => Task.CompletedTask;
    public Task StopAsync(CancellationToken ct = default) => Task.CompletedTask;
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private void SetState(RuntimeConnectionState state)
    {
      State = state;
      OnStateChanged?.Invoke(state, null);
    }
  }

  private sealed class InlineTransportFactory(IAcpTransport transport) : IAcpTransportFactory
  {
    public IAcpTransport Create(ProviderDescriptor provider, string cwd, RuntimeStartOptions options) => transport;
  }

  private sealed class TransportPipeFake : IAcpTransport
  {
    private readonly Channel<string> _agentToClient = Channel.CreateUnbounded<string>();
    private readonly Func<JsonObject, Action<JsonObject>, Task> _handler;

    public TransportPipeFake(Func<JsonObject, Action<JsonObject>, Task> handler)
    {
      _handler = handler;
      Reader = new ChannelTextReader(_agentToClient.Reader);
      Writer = new CallbackTextWriter(OnClientLine);
    }

    public TextReader Reader { get; }
    public TextWriter Writer { get; }
    public string GetTrailingStderr() => string.Empty;

    public ValueTask DisposeAsync()
    {
      _agentToClient.Writer.TryComplete();
      return ValueTask.CompletedTask;
    }

    private void OnClientLine(string line)
    {
      if (JsonNode.Parse(line) is JsonObject obj)
      {
        _ = Task.Run(() => _handler(obj, msg => _agentToClient.Writer.TryWrite(msg.ToJsonString())));
      }
    }

    private sealed class ChannelTextReader(ChannelReader<string> reader) : TextReader
    {
      public override Task<string?> ReadLineAsync() => ReadLineAsync(CancellationToken.None).AsTask();

      public override async ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken)
      {
        try
        {
          return await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (ChannelClosedException)
        {
          return null;
        }
      }
    }

    private sealed class CallbackTextWriter(Action<string> onLine) : TextWriter
    {
      private readonly StringBuilder _buf = new();
      public override Encoding Encoding => Encoding.UTF8;
      public override void Write(char value)
      {
        if (value == '\n')
        {
          var line = _buf.ToString().TrimEnd('\r');
          _buf.Clear();
          if (line.Length > 0) onLine(line);
        }
        else
        {
          _buf.Append(value);
        }
      }
      public override void WriteLine(string? value)
      {
        if (value is not null) onLine(value);
      }
      public override Task WriteLineAsync(string? value)
      {
        if (value is not null) onLine(value);
        return Task.CompletedTask;
      }
      public override Task WriteLineAsync(ReadOnlyMemory<char> buffer, CancellationToken cancellationToken = default)
      {
        onLine(buffer.ToString());
        return Task.CompletedTask;
      }
    }
  }
}
