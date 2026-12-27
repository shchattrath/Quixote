using System.Text.Json;
using Quixote.Engine;
using Quixote.Host;

namespace Quixote.Tests;

public sealed class ReconnectPreservationTests
{
  [Fact]
  public async Task Reconnect_PreservesMessagesToolHistoryAndWindowsWithState()
  {
    var runtime = new ReconnectFakeRuntime();
    await using var thread = new AgentThreadService(runtime);

    await thread.StartAsync("/tmp", null, new RuntimeStartOptions("copilot"));
    await thread.SendPromptAsync([new PromptBlock("text", "Build a kanban board")]);

    var win = thread.UpsertHtmlWindow("<div>Board</div>", id: "win_board", title: "Kanban");
    var stateDoc = JsonDocument.Parse("""{"cards":3}""");
    thread.CommitWindowState(win.Id, stateDoc.RootElement.Clone(), expectedRevision: 0);

    // Reconnect (retry) without explicit reset.
    var afterReconnect = await thread.StartAsync("/tmp", null, new RuntimeStartOptions("copilot"));

    Assert.Contains(afterReconnect.Messages, m => m.Role == "user" && m.Text.Contains("Build a kanban board"));
    Assert.Contains(afterReconnect.Messages, m => m.Role == "tool" && m.ToolCallId == "call_1");
    Assert.Contains(afterReconnect.Messages, m => m.Role == "assistant" && m.Text.Contains("Reply #1"));
    Assert.True(afterReconnect.Windows.TryGetValue("win_board", out var preservedWin));
    Assert.Equal(1, preservedWin.Revision);
    Assert.Equal(3, preservedWin.State!.Value.GetProperty("cards").GetInt32());

    // A new turn reusing tool ID "call_1" must append a new tool message rather than overwriting the pre-reconnect one.
    await thread.SendPromptAsync([new PromptBlock("text", "Next step")]);
    var afterTurn2 = thread.GetSnapshot();
    var toolMessages = afterTurn2.Messages.Where(m => m.Role == "tool" && m.ToolCallId == "call_1").ToList();
    Assert.Equal(2, toolMessages.Count);
  }

  [Fact]
  public async Task FailedAndRepeatedReconnect_PreservesWorkspaceAndErrorReason()
  {
    var runtime = new ReconnectFakeRuntime();
    await using var thread = new AgentThreadService(runtime);

    await thread.StartAsync("/tmp", null, new RuntimeStartOptions("copilot"));
    await thread.SendPromptAsync([new PromptBlock("text", "Keep my work")]);
    thread.UpsertHtmlWindow("<p>Notes</p>", id: "win_notes", title: "Notes");

    // Simulate a failed reconnect attempt.
    runtime.FailNextStartWith = "ACP process exited unexpectedly";
    await Assert.ThrowsAsync<InvalidOperationException>(() =>
      thread.StartAsync("/tmp", null, new RuntimeStartOptions("copilot")));

    var afterFailure = thread.GetSnapshot();
    Assert.Contains(afterFailure.Messages, m => m.Role == "user" && m.Text.Contains("Keep my work"));
    Assert.Contains(afterFailure.Messages, m => m.Role == "assistant" && m.Text.Contains("Reply #1"));
    Assert.True(afterFailure.Windows.ContainsKey("win_notes"));
    Assert.Equal("ACP process exited unexpectedly", afterFailure.Reason);

    // Retry succeeds: workspace is still intact and Reason is cleared.
    runtime.FailNextStartWith = null;
    var afterRetry = await thread.StartAsync("/tmp", null, new RuntimeStartOptions("copilot"));
    Assert.Contains(afterRetry.Messages, m => m.Role == "user" && m.Text.Contains("Keep my work"));
    Assert.True(afterRetry.Windows.ContainsKey("win_notes"));
    Assert.Null(afterRetry.Reason);
  }

  [Fact]
  public async Task Reconnect_InvalidatesStalePermissions_AndIgnoresLateResponse()
  {
    var runtime = new ReconnectFakeRuntime { RequestPermissionOnTurn = true };
    await using var thread = new AgentThreadService(runtime);

    await thread.StartAsync("/tmp", null, new RuntimeStartOptions("copilot"));
    var (subId, reader) = thread.Subscribe();
    try
    {
      var turn1 = thread.SendPromptAsync([new PromptBlock("text", "Need approval")]);
      await runtime.WaitForPermissionRequestedAsync("perm-1");

      // Reconnect while perm-1 is still pending.
      var afterReconnect = await thread.StartAsync("/tmp", null, new RuntimeStartOptions("copilot"));
      Assert.Empty(afterReconnect.PendingPermissions);

      // Verify SSE broadcast permission_resolved for perm-1.
      var sawResolved = false;
      while (reader.TryRead(out var evt))
      {
        if (evt.Type == "permission_resolved" && evt.JsonData.Contains("\"perm-1\""))
        {
          sawResolved = true;
        }
      }
      Assert.True(sawResolved, "Expected permission_resolved SSE event for stale perm-1 on reconnect.");

      // A late response for stale perm-1 (even with allowAllForSession: true) must NOT reach the runtime or flip auto-approve.
      await thread.RespondPermissionAsync("perm-1", "opt-once", allowAllForSession: true);
      Assert.DoesNotContain(runtime.ResolvedPermissions, p => p.RequestId == "perm-1");

      // Next turn on the reconnected runtime must still ask for permission (not auto-approved by stale call).
      var turn2 = thread.SendPromptAsync([new PromptBlock("text", "Second turn")]);
      await runtime.WaitForPermissionRequestedAsync("perm-2");
      var snap2 = thread.GetSnapshot();
      Assert.Single(snap2.PendingPermissions);
      Assert.Equal("perm-2", snap2.PendingPermissions[0].RequestId);

      // Clean up turn2.
      await thread.RespondPermissionAsync("perm-2", "opt-once");
      await turn2.WaitAsync(TimeSpan.FromSeconds(5));
      _ = turn1;
    }
    finally
    {
      thread.Unsubscribe(subId);
    }
  }

  [Fact]
  public async Task ExplicitNewChat_ResetTrue_ClearsMessagesAndWindows()
  {
    var runtime = new ReconnectFakeRuntime();
    await using var thread = new AgentThreadService(runtime);

    await thread.StartAsync("/tmp", null, new RuntimeStartOptions("copilot"));
    await thread.SendPromptAsync([new PromptBlock("text", "Old chat")]);
    var win = thread.UpsertHtmlWindow("<div>Old</div>", id: "win_old", title: "Old");
    thread.RegisterWindowTools(win.Id, [new WindowToolDescriptor("ping", "Ping")]);

    var fresh = await thread.StartAsync("/tmp", null, new RuntimeStartOptions("copilot"), reset: true);
    Assert.Empty(fresh.Messages);
    Assert.Empty(fresh.Windows);
    Assert.Empty(fresh.PendingPermissions);
  }

  private sealed class ReconnectFakeRuntime : IProviderRuntime
  {
    private readonly object _gate = new();
    private readonly Dictionary<string, TaskCompletionSource<string?>> _pending = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TaskCompletionSource> _requested = new(StringComparer.Ordinal);
    private int _turnSeq;
    private int _permSeq;

    public string? FailNextStartWith { get; set; }
    public bool RequestPermissionOnTurn { get; set; }
    public List<(string RequestId, string? OptionId)> ResolvedPermissions { get; } = [];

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
      // Cancel any old held permission waits from a previous runtime session.
      lock (_gate)
      {
        foreach (var tcs in _pending.Values)
        {
          tcs.TrySetCanceled();
        }
        _pending.Clear();
      }

      if (FailNextStartWith is not null)
      {
        SetState(RuntimeConnectionState.Error, FailNextStartWith);
        throw new InvalidOperationException(FailNextStartWith);
      }

      ProviderId = options.ProviderId;
      Cwd = cwd;
      SessionId = Guid.NewGuid().ToString("N");
      SetState(RuntimeConnectionState.Ready, null);
      return Task.FromResult(SessionId);
    }

    public async Task<TurnResult> SendPromptAsync(IReadOnlyList<PromptBlock> blocks, CancellationToken ct = default)
    {
      var seq = Interlocked.Increment(ref _turnSeq);
      SetState(RuntimeConnectionState.Working, null);

      if (RequestPermissionOnTurn)
      {
        var permId = $"perm-{Interlocked.Increment(ref _permSeq)}";
        var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource? reqWaiter;
        lock (_gate)
        {
          _pending[permId] = tcs;
          if (!_requested.TryGetValue(permId, out reqWaiter))
          {
            reqWaiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _requested[permId] = reqWaiter;
          }
        }
        OnPermissionRequested?.Invoke(new PermissionRequest(
          permId,
          "tool-1",
          "Approve tool",
          null,
          [new PermissionOption("opt-once", "Allow once", "allow_once")]));
        reqWaiter.TrySetResult();
        await tcs.Task.ConfigureAwait(false);
      }

      OnToolUpdate?.Invoke(new ToolUpdate("call_1", $"Tool run #{seq}", "completed", "execute"));
      OnTextChunk?.Invoke($"Reply #{seq}");
      var result = new TurnResult("end_turn");
      SetState(RuntimeConnectionState.Ready, null);
      OnTurnCompleted?.Invoke(result);
      return result;
    }

    public Task WaitForPermissionRequestedAsync(string requestId)
    {
      TaskCompletionSource waiter;
      lock (_gate)
      {
        if (!_requested.TryGetValue(requestId, out waiter!))
        {
          waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
          _requested[requestId] = waiter;
        }
      }
      return waiter.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    public Task CancelTurnAsync(CancellationToken ct = default) => Task.CompletedTask;

    public Task RespondPermissionAsync(string requestId, string? optionId, CancellationToken ct = default)
    {
      TaskCompletionSource<string?>? tcs;
      lock (_gate)
      {
        ResolvedPermissions.Add((requestId, optionId));
        _pending.Remove(requestId, out tcs);
      }
      tcs?.TrySetResult(optionId);
      return Task.CompletedTask;
    }

    public Task SetConfigOptionAsync(string key, string value, CancellationToken ct = default) => Task.CompletedTask;
    public Task SetModelAsync(string modelId, CancellationToken ct = default) => Task.CompletedTask;
    public Task StopAsync(CancellationToken ct = default)
    {
      SetState(RuntimeConnectionState.Offline, null);
      return Task.CompletedTask;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private void SetState(RuntimeConnectionState state, string? reason)
    {
      State = state;
      OnStateChanged?.Invoke(state, reason);
    }
  }
}
