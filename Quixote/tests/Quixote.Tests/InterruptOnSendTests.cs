using System.Text.Json;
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
  public async Task AcpTransportClient_MapsPlanSessionUpdate_ToOnThoughtChunk()
  {
    var planJson = """
      {"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"s1","update":{"sessionUpdate":"plan","entries":[{"content":"Inspect host","status":"completed"},{"content":"Add interrupt-on-send","status":"in_progress"}]}}}
      """;
    using var reader = new StringReader(planJson + "\n");
    using var writer = new StringWriter();

    var thoughts = new List<string>();
    var closedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    await using var client = new AcpTransportClient(reader, writer)
    {
      OnThoughtChunk = t => thoughts.Add(t),
      OnClosed = _ => closedTcs.TrySetResult()
    };
    client.Start();
    await closedTcs.Task.WaitAsync(TimeSpan.FromSeconds(2));

    var thought = Assert.Single(thoughts);
    Assert.StartsWith("\n", thought);
    Assert.Contains("- [completed] Inspect host", thought);
    Assert.Contains("- [in_progress] Add interrupt-on-send", thought);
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

    public event Action<RuntimeConnectionState, string?>? OnStateChanged;
#pragma warning disable CS0067
    public event Action<string>? OnTextChunk;
    public event Action<string>? OnThoughtChunk;
    public event Action<ToolUpdate>? OnToolUpdate;
#pragma warning restore CS0067
    public event Action<PermissionRequest>? OnPermissionRequested;
    public event Action<TurnResult>? OnTurnCompleted;

    public Task WaitUntilTurnStartedAsync(int turn) =>
      turn == 1 ? _turn1Started.Task.WaitAsync(TimeSpan.FromSeconds(2)) : Task.CompletedTask;

    public void EmitPermission(PermissionRequest req) => OnPermissionRequested?.Invoke(req);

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
}
