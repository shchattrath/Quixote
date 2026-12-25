using System.Net.Http.Json;
using Quixote.Engine;
using Quixote.Host;

namespace Quixote.Tests;

public sealed class AllowAllForSessionTests
{
  [Fact]
  public async Task AllowAllForSession_ResolvesBothPermissions_CompletesTurnWithoutCancel_AndResetsOnNewSession()
  {
    var runtime = new TwoPermissionRuntime();
    await using var thread = new AgentThreadService(runtime);

    await thread.StartAsync("/tmp", null, new RuntimeStartOptions("copilot"));

    // Start a single turn that will ask for two sequential permissions.
    var turnTask = thread.SendPromptAsync([new PromptBlock("text", "Run build and tests")]);
    await runtime.WaitForPermissionRequestedAsync("perm-1");

    // Approve perm-1 with allowAllForSession = true.
    await thread.RespondPermissionAsync("perm-1", "opt-once", allowAllForSession: true);

    // The turn should auto-approve perm-2 with allow_once and finish cleanly.
    var result = await turnTask.WaitAsync(TimeSpan.FromSeconds(5));

    Assert.Equal("end_turn", result.StopReason);
    Assert.Equal(0, runtime.CancelCount);
    Assert.Equal(1, runtime.PromptCount);
    Assert.Equal(
      [("perm-1", "opt-once"), ("perm-2", "opt-once")],
      runtime.ResolvedPermissions);

    var snapshot = thread.GetSnapshot();
    Assert.Contains(snapshot.Messages, m => m.Role == "assistant" && m.Text.Contains("All checks passed."));
    Assert.Empty(snapshot.PendingPermissions);

    // A fresh session must clear the session-local policy and ask again.
    await thread.StartAsync("/tmp", null, new RuntimeStartOptions("copilot"));
    var turn2Task = thread.SendPromptAsync([new PromptBlock("text", "Second session turn")]);
    await runtime.WaitForPermissionRequestedAsync("perm-3");

    var freshSnapshot = thread.GetSnapshot();
    Assert.Single(freshSnapshot.PendingPermissions);
    Assert.Equal("perm-3", freshSnapshot.PendingPermissions[0].RequestId);

    // Cleanly resolve perm-3 and perm-4 so turn2 finishes.
    await thread.RespondPermissionAsync("perm-3", "opt-once");
    await runtime.WaitForPermissionRequestedAsync("perm-4");
    await thread.RespondPermissionAsync("perm-4", "opt-once");
    await turn2Task.WaitAsync(TimeSpan.FromSeconds(5));
  }

  private sealed class TwoPermissionRuntime : IProviderRuntime
  {
    private readonly object _gate = new();
    private readonly Dictionary<string, TaskCompletionSource<string?>> _pending = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TaskCompletionSource> _requested = new(StringComparer.Ordinal);
    private int _permSeq;

    public RuntimeConnectionState State { get; private set; } = RuntimeConnectionState.Offline;
    public string? ProviderId { get; private set; }
    public string? Cwd { get; private set; }
    public string? SessionId { get; private set; }
    public IReadOnlyList<ModelOption> AvailableModels => [];
    public string? CurrentModelId => null;
    public Task SetModelAsync(string modelId, CancellationToken ct = default) => Task.CompletedTask;
    public int CancelCount { get; private set; }
    public int PromptCount { get; private set; }
    public List<(string RequestId, string? OptionId)> ResolvedPermissions { get; } = [];

    public event Action<RuntimeConnectionState, string?>? OnStateChanged;
    public event Action<string>? OnTextChunk;
    public event Action<string>? OnThoughtChunk;
    public event Action<string?>? OnPlanUpdated;
    public event Action<ToolUpdate>? OnToolUpdate;
    public event Action<PermissionRequest>? OnPermissionRequested;
    public event Action<TurnResult>? OnTurnCompleted;

    public Task<string> StartAsync(string cwd, IReadOnlyList<McpServerConfig>? mcpServers, RuntimeStartOptions options, CancellationToken ct = default)
    {
      ProviderId = options.ProviderId;
      Cwd = cwd;
      SessionId = Guid.NewGuid().ToString("N");
      SetState(RuntimeConnectionState.Ready, null);
      return Task.FromResult(SessionId);
    }

    public async Task<TurnResult> SendPromptAsync(IReadOnlyList<PromptBlock> blocks, CancellationToken ct = default)
    {
      PromptCount += 1;
      SetState(RuntimeConnectionState.Working, null);

      var firstId = $"perm-{Interlocked.Increment(ref _permSeq)}";
      await RequestPermissionAsync(firstId, "Run build").ConfigureAwait(false);

      var secondId = $"perm-{Interlocked.Increment(ref _permSeq)}";
      await RequestPermissionAsync(secondId, "Run tests").ConfigureAwait(false);

      OnTextChunk?.Invoke("All checks passed.");
      var result = new TurnResult("end_turn");
      SetState(RuntimeConnectionState.Ready, null);
      OnTurnCompleted?.Invoke(result);
      return result;
    }

    public Task CancelTurnAsync(CancellationToken ct = default)
    {
      CancelCount += 1;
      return Task.CompletedTask;
    }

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

    public Task StopAsync(CancellationToken ct = default)
    {
      SetState(RuntimeConnectionState.Offline, null);
      return Task.CompletedTask;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    public Task WaitForPermissionRequestedAsync(string requestId)
    {
      lock (_gate)
      {
        if (!_requested.TryGetValue(requestId, out var tcs))
        {
          tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
          _requested[requestId] = tcs;
        }
        return tcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
      }
    }

    private async Task RequestPermissionAsync(string requestId, string title)
    {
      var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
      TaskCompletionSource? requestedSignal;
      lock (_gate)
      {
        _pending[requestId] = tcs;
        if (!_requested.TryGetValue(requestId, out requestedSignal))
        {
          requestedSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
          _requested[requestId] = requestedSignal;
        }
      }

      SetState(RuntimeConnectionState.WaitingPermission, "Permission needed");
      OnPermissionRequested?.Invoke(new PermissionRequest(
        requestId,
        $"tool-{requestId}",
        title,
        title,
        [
          new PermissionOption("opt-always", "Allow always", "allow_always"),
          new PermissionOption("opt-once", "Allow once", "allow_once"),
        ]));
      requestedSignal.TrySetResult();

      await tcs.Task.ConfigureAwait(false);
      SetState(RuntimeConnectionState.Working, null);
    }

    private void SetState(RuntimeConnectionState state, string? reason)
    {
      State = state;
      OnStateChanged?.Invoke(state, reason);
    }
  }
}
