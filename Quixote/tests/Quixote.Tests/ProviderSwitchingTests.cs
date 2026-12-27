using Quixote.Engine;
using Quixote.Host;

namespace Quixote.Tests;

public sealed class ProviderSwitchingTests
{
  [Fact]
  public async Task SwitchDuringIdle_PreservesVisibleHistory_MarksFreshContext_AndNeverSharesPriorMessages()
  {
    var runtime = new SwitchFakeRuntime();
    await using var thread = new AgentThreadService(runtime, sessionFraming: "[FRAMING]");

    await thread.StartAsync("/tmp", null, new RuntimeStartOptions("copilot"));
    await thread.SendPromptAsync([new PromptBlock("text", "Secret copilot prompt")]);

    // Switch provider while idle.
    var switched = await thread.StartAsync("/tmp", null, new RuntimeStartOptions("claude"));

    Assert.Equal("claude", switched.ProviderId);
    Assert.Contains(switched.Messages, m => m.Role == "user" && m.Text.Contains("Secret copilot prompt"));
    Assert.Contains(switched.Messages, m => m.Role == "assistant" && m.Text.Contains("copilot:reply-1"));
    Assert.Contains(switched.Messages, m => m.Role == "system" && m.Text.Contains("claude") && m.Text.Contains("not shared", StringComparison.OrdinalIgnoreCase));

    // Send prompt to new provider: must receive framing + new prompt ONLY (never prior messages).
    await thread.SendPromptAsync([new PromptBlock("text", "Hello claude")]);
    var claudeSent = runtime.SentPrompts.Last();
    Assert.Equal("claude", claudeSent.ProviderId);
    Assert.Equal(2, claudeSent.Blocks.Count);
    Assert.Equal("[FRAMING]", claudeSent.Blocks[0].Text);
    Assert.Equal("Hello claude", claudeSent.Blocks[1].Text);
    Assert.DoesNotContain(claudeSent.Blocks, b => b.Text.Contains("Secret copilot prompt"));
  }

  [Fact]
  public async Task SwitchDuringWork_CancelsOutgoingTurn_DropsStaleReplies_AndPreservesFramingForNewProvider()
  {
    var runtime = new SwitchFakeRuntime { HoldTurnOnProvider = "copilot", HoldStartForProvider = "claude" };
    await using var thread = new AgentThreadService(runtime, sessionFraming: "[FRAMING]");

    await thread.StartAsync("/tmp", null, new RuntimeStartOptions("copilot"));
    var turn1 = thread.SendPromptAsync([new PromptBlock("text", "Long copilot task")]);
    await runtime.WaitForTurnStartedAsync();

    // Switch to claude while copilot is actively working.
    var switchTask = thread.StartAsync("/tmp", null, new RuntimeStartOptions("claude"));
    await runtime.WaitForCancelCalledAsync();
    await runtime.WaitForStartEnteredAsync();

    // Simulate stale late chunk emitted by copilot mid-switch while claude is starting.
    runtime.EmitStaleText("STALE_COPILOT_LEAK");
    runtime.ReleaseHeldTurn();
    try { await turn1.WaitAsync(TimeSpan.FromSeconds(5)); } catch { /* cancelled/unwound */ }
    runtime.ReleaseHeldStart();

    var switched = await switchTask.WaitAsync(TimeSpan.FromSeconds(5));
    var settled = thread.GetSnapshot();

    Assert.Equal("claude", switched.ProviderId);
    Assert.DoesNotContain(settled.Messages, m => m.Text.Contains("STALE_COPILOT_LEAK"));
    Assert.DoesNotContain(settled.Messages, m => m.Text.Contains("copilot:reply-1"));

    // New provider must still get framing on its first turn (unwinding copilot turn must not flip _framingSent).
    await thread.SendPromptAsync([new PromptBlock("text", "First claude turn")]);
    var claudeSent = runtime.SentPrompts.Last();
    Assert.Equal("claude", claudeSent.ProviderId);
    Assert.Contains(claudeSent.Blocks, b => b.Text == "[FRAMING]");
  }

  [Fact]
  public async Task SwitchDuringApproval_ClearsPendingPermission_AndIgnoresLateResponse()
  {
    var runtime = new SwitchFakeRuntime { RequestPermissionOnProvider = "copilot" };
    await using var thread = new AgentThreadService(runtime);

    await thread.StartAsync("/tmp", null, new RuntimeStartOptions("copilot"));
    var turn1 = thread.SendPromptAsync([new PromptBlock("text", "Need tool approval")]);
    await runtime.WaitForPermissionRequestedAsync("perm-1");

    var switched = await thread.StartAsync("/tmp", null, new RuntimeStartOptions("claude"));
    Assert.Equal("claude", switched.ProviderId);
    Assert.Empty(switched.PendingPermissions);

    // Late response for copilot's permission must be ignored.
    await thread.RespondPermissionAsync("perm-1", "opt-once", allowAllForSession: true);
    Assert.DoesNotContain(runtime.ResolvedPermissions, p => p.RequestId == "perm-1");

    try { await turn1.WaitAsync(TimeSpan.FromSeconds(5)); } catch { /* cancelled */ }
  }

  [Fact]
  public async Task ConcurrentSwitches_AreSerialized_AndFailedSwitchRecoversCleanly()
  {
    var runtime = new SwitchFakeRuntime { HoldStartForProvider = "claude" };
    await using var thread = new AgentThreadService(runtime, sessionFraming: "[FRAMING]");

    await thread.StartAsync("/tmp", null, new RuntimeStartOptions("copilot"));
    await thread.SendPromptAsync([new PromptBlock("text", "Initial message")]);

    // Launch two concurrent switches; _lifecycleGate must prevent overlapping runtime starts.
    var s1 = thread.StartAsync("/tmp", null, new RuntimeStartOptions("claude"));
    await runtime.WaitForStartEnteredAsync();
    var s2 = thread.StartAsync("/tmp", null, new RuntimeStartOptions("gemini"));

    // Release s1 with failure; s2 should then proceed cleanly.
    runtime.ReleaseHeldStart(failWith: "claude auth required");
    await Assert.ThrowsAsync<InvalidOperationException>(() => s1);

    var finalSnap = await s2.WaitAsync(TimeSpan.FromSeconds(5));
    Assert.Equal(1, runtime.MaxConcurrentStarts);
    Assert.Equal("gemini", finalSnap.ProviderId);
    Assert.Single(finalSnap.Messages, m => m.Role == "system" && m.Text.Contains("gemini"));
    Assert.DoesNotContain(finalSnap.Messages, m => m.Role == "system" && m.Text.Contains("claude"));
  }

  private sealed class SwitchFakeRuntime : IProviderRuntime
  {
    private readonly object _gate = new();
    private readonly Dictionary<string, TaskCompletionSource<string?>> _pendingPerms = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TaskCompletionSource> _permWaiters = new(StringComparer.Ordinal);
    private TaskCompletionSource? _turnStarted;
    private TaskCompletionSource? _turnRelease;
    private TaskCompletionSource? _cancelCalled;
    private TaskCompletionSource? _startEntered;
    private TaskCompletionSource<string?>? _startRelease;
    private int _activeStarts;
    private int _turnSeq;
    private int _permSeq;

    public string? HoldTurnOnProvider { get; set; }
    public string? RequestPermissionOnProvider { get; set; }
    public string? HoldStartForProvider { get; set; }
    public int MaxConcurrentStarts { get; private set; }
    public List<(string ProviderId, IReadOnlyList<PromptBlock> Blocks)> SentPrompts { get; } = [];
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

    public void EmitStaleText(string text) => OnTextChunk?.Invoke(text);

    public void ReleaseHeldTurn()
    {
      lock (_gate) { _turnRelease?.TrySetResult(); }
    }

    public void ReleaseHeldStart(string? failWith = null)
    {
      lock (_gate) { _startRelease?.TrySetResult(failWith); }
    }

    public Task WaitForTurnStartedAsync()
    {
      lock (_gate)
      {
        _turnStarted ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        return _turnStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
      }
    }

    public Task WaitForCancelCalledAsync()
    {
      lock (_gate)
      {
        _cancelCalled ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        return _cancelCalled.Task.WaitAsync(TimeSpan.FromSeconds(5));
      }
    }

    public Task WaitForStartEnteredAsync()
    {
      lock (_gate)
      {
        _startEntered ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        return _startEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
      }
    }

    public Task WaitForPermissionRequestedAsync(string requestId)
    {
      lock (_gate)
      {
        if (!_permWaiters.TryGetValue(requestId, out var waiter))
        {
          waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
          _permWaiters[requestId] = waiter;
        }
        return waiter.Task.WaitAsync(TimeSpan.FromSeconds(5));
      }
    }

    public async Task<string> StartAsync(string cwd, IReadOnlyList<McpServerConfig>? mcpServers, RuntimeStartOptions options, CancellationToken ct = default)
    {
      var concurrent = Interlocked.Increment(ref _activeStarts);
      lock (_gate)
      {
        if (concurrent > MaxConcurrentStarts) MaxConcurrentStarts = concurrent;
        foreach (var tcs in _pendingPerms.Values) tcs.TrySetCanceled();
        _pendingPerms.Clear();
      }

      try
      {
        // Mimic AcpProviderRuntime mutating ProviderId before connecting.
        ProviderId = options.ProviderId;
        Cwd = cwd;

        if (string.Equals(HoldStartForProvider, options.ProviderId, StringComparison.OrdinalIgnoreCase))
        {
          TaskCompletionSource<string?> release;
          lock (_gate)
          {
            _startEntered ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _startEntered.TrySetResult();
            _startRelease = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            release = _startRelease;
          }
          var failMsg = await release.Task.ConfigureAwait(false);
          if (failMsg is not null)
          {
            SetState(RuntimeConnectionState.Error, failMsg);
            throw new InvalidOperationException(failMsg);
          }
        }

        SessionId = Guid.NewGuid().ToString("N");
        SetState(RuntimeConnectionState.Ready, null);
        return SessionId;
      }
      finally
      {
        Interlocked.Decrement(ref _activeStarts);
      }
    }

    public async Task<TurnResult> SendPromptAsync(IReadOnlyList<PromptBlock> blocks, CancellationToken ct = default)
    {
      var provider = ProviderId ?? "unknown";
      var seq = Interlocked.Increment(ref _turnSeq);
      lock (_gate) { SentPrompts.Add((provider, blocks)); }
      SetState(RuntimeConnectionState.Working, null);

      if (string.Equals(RequestPermissionOnProvider, provider, StringComparison.OrdinalIgnoreCase))
      {
        var permId = $"perm-{Interlocked.Increment(ref _permSeq)}";
        var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource waiter;
        lock (_gate)
        {
          _pendingPerms[permId] = tcs;
          if (!_permWaiters.TryGetValue(permId, out waiter!))
          {
            waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _permWaiters[permId] = waiter;
          }
        }
        SetState(RuntimeConnectionState.WaitingPermission, null);
        OnPermissionRequested?.Invoke(new PermissionRequest(
          permId, "tool-1", "Approve", null, [new PermissionOption("opt-once", "Allow once", "allow_once")]));
        waiter.TrySetResult();
        await tcs.Task.ConfigureAwait(false);
      }

      if (string.Equals(HoldTurnOnProvider, provider, StringComparison.OrdinalIgnoreCase))
      {
        TaskCompletionSource release;
        lock (_gate)
        {
          _turnStarted ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
          _turnStarted.TrySetResult();
          _turnRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
          release = _turnRelease;
        }
        await release.Task.ConfigureAwait(false);
      }

      OnTextChunk?.Invoke($"{provider}:reply-{seq}");
      var result = new TurnResult("end_turn");
      SetState(RuntimeConnectionState.Ready, null);
      OnTurnCompleted?.Invoke(result);
      return result;
    }

    public Task CancelTurnAsync(CancellationToken ct = default)
    {
      lock (_gate)
      {
        _cancelCalled ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _cancelCalled.TrySetResult();
        foreach (var tcs in _pendingPerms.Values) tcs.TrySetCanceled();
        _pendingPerms.Clear();
      }
      return Task.CompletedTask;
    }

    public Task RespondPermissionAsync(string requestId, string? optionId, CancellationToken ct = default)
    {
      TaskCompletionSource<string?>? tcs;
      lock (_gate)
      {
        ResolvedPermissions.Add((requestId, optionId));
        _pendingPerms.Remove(requestId, out tcs);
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
