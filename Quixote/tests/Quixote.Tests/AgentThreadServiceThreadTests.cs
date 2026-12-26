using System.Text.Json;
using Quixote.Engine;
using Quixote.Host;

namespace Quixote.Tests;

public sealed class AgentThreadServiceThreadTests : IDisposable
{
  private readonly string _tempDir = Path.Combine(
    Path.GetTempPath(),
    $"quixote-threadservice-{Guid.NewGuid():N}");

  public void Dispose()
  {
    if (Directory.Exists(_tempDir))
    {
      Directory.Delete(_tempDir, recursive: true);
    }
  }

  [Fact]
  public async Task HydratesMostRecentThread_PreservesMessagesAndRegeneratesHtmlFrameTokenAcrossRestart()
  {
    var store = new ThreadStore(_tempDir);
    var runtime1 = new FakeThreadRuntime();

    await using (var svc1 = new AgentThreadService(runtime1, "FRAMING", store))
    {
      var (created, _) = await svc1.CreateNewThreadAsync(providerId: "copilot", cwd: "/tmp/proj");
      await svc1.StartAsync("/tmp/proj", null, new RuntimeStartOptions("copilot", Model: "claude-sonnet-5.5"));
      await svc1.SendPromptAsync([new PromptBlock("text", "Build a dashboard\nwith charts")]);
      svc1.UpsertHtmlWindow("<h1>Hi</h1>", id: "dash-1", title: "Dashboard", status: "streaming");

      var snap1 = svc1.GetSnapshot();
      Assert.Equal(created.Id, snap1.ActiveThreadId);
      Assert.Equal("Build a dashboard with charts", svc1.ListThreads().Single().Title);
    }

    // Strip frameToken on disk to verify restoration regenerates one and resets "streaming" -> "ready"
    var savedId = store.List().Single().Id;
    var loaded = store.Load(savedId)!;
    var strippedWin = loaded.Windows["dash-1"] with { FrameToken = null };
    store.Save(loaded with { Windows = new Dictionary<string, ChatWindow> { ["dash-1"] = strippedWin } });

    var runtime2 = new FakeThreadRuntime();
    await using var svc2 = new AgentThreadService(runtime2, "FRAMING", store);
    var hydrated = svc2.GetSnapshot();

    Assert.Equal(RuntimeConnectionState.Offline, hydrated.State);
    Assert.Equal(savedId, hydrated.ActiveThreadId);
    Assert.Equal("copilot", hydrated.ProviderId);
    Assert.Equal("/tmp/proj", hydrated.Cwd);
    Assert.Equal("claude-sonnet-5.5", hydrated.CurrentModelId);
    Assert.Equal(2, hydrated.Messages.Count); // user + window anchor
    Assert.True(hydrated.Windows.TryGetValue("dash-1", out var restoredWin));
    Assert.Equal("ready", restoredWin.Status);
    Assert.False(string.IsNullOrWhiteSpace(restoredWin.FrameToken));

    // Reconnecting StartAsync preserves loaded messages & windows and sends framing once
    var startedSnap = await svc2.StartAsync("/tmp/proj", null, new RuntimeStartOptions("copilot"));
    Assert.Equal(2, startedSnap.Messages.Count);
    Assert.True(startedSnap.Windows.ContainsKey("dash-1"));

    await svc2.SendPromptAsync([new PromptBlock("text", "Follow up")]);
    Assert.Equal("FRAMING", runtime2.SentPrompts[0][0].Text);
  }

  [Fact]
  public async Task ManualRenameBeforeFirstPrompt_IsNotOverwrittenByAutoTitle()
  {
    var store = new ThreadStore(_tempDir);
    var runtime = new FakeThreadRuntime();
    await using var svc = new AgentThreadService(runtime, null, store);

    var (created, _) = await svc.CreateNewThreadAsync();
    var renamed = svc.RenameThread(created.Id, "My Custom Thread");
    Assert.Equal("My Custom Thread", renamed.Title);

    await svc.StartAsync("/tmp", null, new RuntimeStartOptions("copilot"));
    await svc.SendPromptAsync([new PromptBlock("text", "This should not overwrite the custom title")]);

    Assert.Equal("My Custom Thread", svc.ListThreads().Single().Title);
  }

  [Fact]
  public async Task MultipleRunningSessions_SwitchingDoesNotStopAndBothContinueIndependently()
  {
    var store = new ThreadStore(_tempDir);
    var pool = new FakeRuntimePool(new FakeThreadRuntime(holdTurnUntilCancelled: true), new FakeThreadRuntime(holdTurnUntilCancelled: true));
    await using var svc = new AgentThreadService(pool.Create, null, store);

    var (t1, _) = await svc.CreateNewThreadAsync(title: "Thread A");
    await svc.StartAsync(t1.Id, "/tmp", null, new RuntimeStartOptions("copilot"));
    var runtimeA = pool.Created[0];
    var promptA = svc.SendPromptAsync(t1.Id, [new PromptBlock("text", "Long running prompt")]);
    await runtimeA.WaitForTurnStartedAsync();
    runtimeA.EmitText("partial A");

    // Creating and starting another conversation must not stop A's running session.
    var (t2, _) = await svc.CreateNewThreadAsync(title: "Thread B");
    Assert.Equal(t2.Id, svc.GetSnapshot().ActiveThreadId);
    Assert.Equal(0, runtimeA.StopCount);
    Assert.Equal(RuntimeConnectionState.Working, svc.GetSnapshot(t1.Id).State);

    await svc.StartAsync(t2.Id, "/tmp", null, new RuntimeStartOptions("gemini"));
    Assert.Equal(2, pool.Created.Count);
    var runtimeB = pool.Created[1];
    Assert.NotSame(runtimeA, runtimeB);
    Assert.Equal(RuntimeConnectionState.Working, svc.GetSnapshot(t1.Id).State);
    Assert.Equal(RuntimeConnectionState.Ready, svc.GetSnapshot(t2.Id).State);

    var promptB = svc.SendPromptAsync(t2.Id, [new PromptBlock("text", "Quick question B")]);
    await runtimeB.WaitForTurnStartedAsync();
    runtimeB.EmitText("reply B");
    runtimeB.CompleteHeldTurn(new TurnResult("end_turn"));
    var resultB = await promptB.WaitAsync(TimeSpan.FromSeconds(5));
    Assert.Equal("end_turn", resultB.StopReason);

    // A kept streaming into its own thread while B ran and finished.
    runtimeA.EmitText(" and more A");
    Assert.Equal(0, runtimeA.StopCount);
    Assert.Equal(RuntimeConnectionState.Working, svc.GetSnapshot(t1.Id).State);
    var snapshotB = svc.GetSnapshot(t2.Id);
    Assert.Equal(RuntimeConnectionState.Ready, snapshotB.State);
    Assert.Equal(2, snapshotB.Messages.Count);
    Assert.Equal("Quick question B", snapshotB.Messages[0].Text);
    Assert.Equal("reply B", snapshotB.Messages[1].Text);
    Assert.DoesNotContain(snapshotB.Messages, m => m.Text.Contains("partial A", StringComparison.Ordinal));

    // Switching back shows A still running with its partial transcript intact.
    var backA = await svc.SelectThreadAsync(t1.Id);
    Assert.Equal(t1.Id, backA.ActiveThreadId);
    Assert.Equal(RuntimeConnectionState.Working, backA.State);
    Assert.Equal("copilot", backA.ProviderId);
    Assert.Equal(2, backA.Messages.Count);
    Assert.Equal("Long running prompt", backA.Messages[0].Text);
    Assert.Equal("partial A and more A", backA.Messages[1].Text);
    Assert.Equal(0, runtimeA.StopCount);
    Assert.Equal(0, runtimeB.StopCount);

    // Sending again in A interrupts only A's old turn, then runs the new prompt on A's runtime.
    var followUp = svc.SendPromptAsync(t1.Id, [new PromptBlock("text", "Follow up A")]);
    await runtimeA.WaitForTurnStartedAsync(2);
    var cancelledResult = await promptA.WaitAsync(TimeSpan.FromSeconds(5));
    Assert.Equal("cancelled", cancelledResult.StopReason);
    runtimeA.CompleteHeldTurn(new TurnResult("end_turn"));
    await followUp.WaitAsync(TimeSpan.FromSeconds(5));

    Assert.Equal(2, runtimeA.SentPrompts.Count);
    Assert.Equal("Follow up A", runtimeA.SentPrompts[1].Single().Text);
    Assert.Single(runtimeB.SentPrompts);
    Assert.Equal(0, runtimeB.StopCount);
    Assert.Equal(RuntimeConnectionState.Ready, runtimeB.State);
  }

  [Fact]
  public async Task SelectThread_InactiveRename_SetModelAndDeleteFallback_WorkCleanly()
  {
    var store = new ThreadStore(_tempDir);
    var pool = new FakeRuntimePool();
    await using var svc = new AgentThreadService(pool.Create, null, store);

    var (t1, _) = await svc.CreateNewThreadAsync(title: "One");
    await svc.StartAsync(t1.Id, "/tmp", null, new RuntimeStartOptions("copilot", Model: "gpt-5"));
    await svc.SendPromptAsync(t1.Id, [new PromptBlock("text", "Hello one")]);
    await svc.SetModelAsync(t1.Id, "claude-sonnet-5.5");
    var runtimeT1 = pool.Created[0];

    var (t2, _) = await svc.CreateNewThreadAsync(title: "Two");
    await svc.StartAsync(t2.Id, "/tmp", null, new RuntimeStartOptions("gemini"));
    await svc.SendPromptAsync(t2.Id, [new PromptBlock("text", "Hello two")]);
    var runtimeT2 = pool.Created[1];

    // Selecting already-active thread is a no-op (does not stop live runtime)
    var noopSnap = await svc.SelectThreadAsync(t2.Id);
    Assert.Equal(RuntimeConnectionState.Ready, noopSnap.State);
    Assert.Equal(t2.Id, noopSnap.ActiveThreadId);

    // Rename inactive thread t1 without stopping t2
    var renamedT1 = svc.RenameThread(t1.Id, "One Renamed");
    Assert.Equal("One Renamed", renamedT1.Title);
    Assert.Equal(RuntimeConnectionState.Ready, runtimeT2.State);

    // Switching to t1 keeps both runtimes alive; t1 shows its own live transcript and saved modelId
    var t1Snap = await svc.SelectThreadAsync(t1.Id);
    Assert.Equal(t1.Id, t1Snap.ActiveThreadId);
    Assert.Equal(RuntimeConnectionState.Ready, t1Snap.State);
    Assert.Equal("copilot", t1Snap.ProviderId);
    Assert.Equal("claude-sonnet-5.5", t1Snap.CurrentModelId);
    Assert.Equal("Hello one", Assert.Single(t1Snap.Messages).Text);
    Assert.Equal(RuntimeConnectionState.Ready, runtimeT2.State);
    Assert.Equal(0, runtimeT1.StopCount);
    Assert.Equal(0, runtimeT2.StopCount);

    // Starting a different provider on t1 clears old modelId from copilot (restarting stops only t1's runtime)
    var switchedProviderSnap = await svc.StartAsync(t1.Id, "/tmp", null, new RuntimeStartOptions("gemini"));
    Assert.Null(switchedProviderSnap.CurrentModelId);
    Assert.Equal(1, runtimeT1.StopCount);
    Assert.Equal(0, runtimeT2.StopCount);
    var t1StopsBeforeDelete = runtimeT1.StopCount;

    // Unknown thread ID throws KeyNotFoundException
    await Assert.ThrowsAsync<KeyNotFoundException>(() => svc.SelectThreadAsync("thr_does_not_exist"));

    // Deleting active t1 stops only t1's runtime and falls back to still-live t2
    var (deletedId, fallbackSnap) = await svc.DeleteThreadAsync(t1.Id);
    Assert.Equal(t1.Id, deletedId);
    Assert.Equal(t2.Id, fallbackSnap.ActiveThreadId);
    Assert.Equal(RuntimeConnectionState.Ready, fallbackSnap.State);
    Assert.Equal("Hello two", Assert.Single(fallbackSnap.Messages).Text);
    Assert.Equal(t1StopsBeforeDelete + 1, runtimeT1.StopCount);
    Assert.Equal(0, runtimeT2.StopCount);
  }

  [Fact]
  public async Task DeleteActiveAndInactiveThreads_BehavesCleanly()
  {
    var store = new ThreadStore(_tempDir);
    var pool = new FakeRuntimePool();
    await using var svc = new AgentThreadService(pool.Create, null, store);

    var (t1, _) = await svc.CreateNewThreadAsync(title: "First");
    await Task.Delay(15);
    var (t2, _) = await svc.CreateNewThreadAsync(title: "Second");
    await svc.StartAsync(t2.Id, "/tmp", null, new RuntimeStartOptions("copilot"));
    var runtimeT2 = pool.Created[0];

    // Deleting inactive t1 leaves active t2 and running runtime untouched
    var (_, afterInactiveDelete) = await svc.DeleteThreadAsync(t1.Id);
    Assert.Equal(t2.Id, afterInactiveDelete.ActiveThreadId);
    Assert.Equal(RuntimeConnectionState.Ready, afterInactiveDelete.State);
    Assert.Equal(0, runtimeT2.StopCount);

    // Deleting active t2 stops its runtime and resets to empty Offline state
    var (_, afterActiveDelete) = await svc.DeleteThreadAsync(t2.Id);
    Assert.Null(afterActiveDelete.ActiveThreadId);
    Assert.Empty(afterActiveDelete.Messages);
    Assert.Equal(RuntimeConnectionState.Offline, afterActiveDelete.State);
    Assert.Equal(1, runtimeT2.StopCount);
    Assert.Empty(svc.ListThreads());
  }

  [Fact]
  public async Task StartOnInactiveThread_DoesNotChangeActiveThreadOrStopItsRuntime()
  {
    var store = new ThreadStore(_tempDir);
    var pool = new FakeRuntimePool();
    await using var svc = new AgentThreadService(pool.Create, null, store);

    var (t1, _) = await svc.CreateNewThreadAsync(title: "One");
    await svc.StartAsync(t1.Id, "/tmp", null, new RuntimeStartOptions("copilot"));
    var (t2, _) = await svc.CreateNewThreadAsync(title: "Two");
    await svc.StartAsync(t2.Id, "/tmp", null, new RuntimeStartOptions("gemini"));
    var runtimeT1 = pool.Created[0];
    var runtimeT2 = pool.Created[1];

    runtimeT1.EmitText("one");
    var snapshot = await svc.StartAsync(t1.Id, "/tmp", null, new RuntimeStartOptions("copilot"));
    Assert.Equal(t1.Id, snapshot.ActiveThreadId);
    Assert.Equal("copilot", snapshot.ProviderId);
    Assert.Equal(RuntimeConnectionState.Ready, runtimeT2.State);
    Assert.Equal(0, runtimeT2.StopCount);
    Assert.Equal(t2.Id, svc.GetSnapshot().ActiveThreadId);
  }

  [Fact]
  public async Task ColdThreadResume_NativeSessionLoad_SkipsContextInjection()
  {
    var store = new ThreadStore(_tempDir);
    var runtime1 = new FakeThreadRuntime();
    string threadId;
    string savedSessionId;

    await using (var svc1 = new AgentThreadService(runtime1, "FRAMING", store))
    {
      var (created, _) = await svc1.CreateNewThreadAsync(providerId: "copilot", cwd: _tempDir);
      threadId = created.Id;
      await svc1.StartAsync(_tempDir, null, new RuntimeStartOptions("copilot"));
      savedSessionId = svc1.GetSnapshot().SessionId!;
      await svc1.SendPromptAsync([new PromptBlock("text", "Remember secret word: pierogi")]);
      runtime1.EmitText("Noted.");
    }

    var runtime2 = new FakeThreadRuntime { NextSessionResumed = true };
    await using var svc2 = new AgentThreadService(runtime2, "FRAMING", store);
    await svc2.StartAsync(_tempDir, null, new RuntimeStartOptions("copilot"));

    Assert.Equal(savedSessionId, runtime2.LastStartOptions?.ResumeSessionId);
    await svc2.SendPromptAsync([new PromptBlock("text", "What was the secret?")]);

    Assert.Single(runtime2.SentPrompts);
    Assert.Equal(2, runtime2.SentPrompts[0].Count);
    Assert.Equal("FRAMING", runtime2.SentPrompts[0][0].Text);
    Assert.Equal("What was the secret?", runtime2.SentPrompts[0][1].Text);
    Assert.DoesNotContain(svc2.GetSnapshot().Messages, m => m.Text.Contains("<prior_conversation_context>", StringComparison.Ordinal));
    Assert.Equal(threadId, svc2.GetSnapshot().ActiveThreadId);
  }

  [Fact]
  public async Task ColdThreadResume_FallbackToContextInjection_SurvivesFailedTurnAndRestart_AndInjectsOnce()
  {
    var store = new ThreadStore(_tempDir);
    var now = DateTimeOffset.UtcNow;
    store.Save(new PersistedThread(
      "thr_cold",
      "Cold thread",
      "copilot",
      null,
      _tempDir,
      "acp-old",
      now,
      now,
      "Answer",
      4,
      [
        new ThreadMessage("m1", "user", "First question", now),
        new ThreadMessage("m2", "thought", "Internal thinking noise", now),
        new ThreadMessage("m3", "tool", "ls -la", now, ToolCallId: "tc-1", ToolStatus: "completed"),
        new ThreadMessage("m4", "assistant", "First answer", now)
      ],
      new Dictionary<string, ChatWindow>()));

    var runtime = new FakeThreadRuntime
    {
      NextSessionResumed = false,
      NextPromptResult = new TurnResult("error", "Transient failure")
    };
    await using var svc = new AgentThreadService(runtime, "FRAMING", store);

    // 1. Cold start falls back to session/new (NextSessionResumed = false)
    await svc.StartAsync(_tempDir, null, new RuntimeStartOptions("copilot"));
    Assert.Equal("acp-old", runtime.LastStartOptions?.ResumeSessionId);

    // 2. First prompt fails -> context must NOT be consumed and failed turn is rolled back
    await svc.SendPromptAsync([new PromptBlock("text", "Retryable question")]);
    Assert.Equal(4, svc.GetSnapshot().Messages.Count);
    Assert.DoesNotContain(svc.GetSnapshot().Messages, m => m.Text == "Retryable question");
    Assert.Equal(3, runtime.SentPrompts[0].Count);
    Assert.Equal("FRAMING", runtime.SentPrompts[0][0].Text);
    Assert.Contains("<prior_conversation_context>", runtime.SentPrompts[0][1].Text);
    Assert.Contains("User: First question", runtime.SentPrompts[0][1].Text);
    Assert.Contains("Assistant: First answer", runtime.SentPrompts[0][1].Text);
    Assert.DoesNotContain("Internal thinking noise", runtime.SentPrompts[0][1].Text);
    Assert.DoesNotContain("ls -la", runtime.SentPrompts[0][1].Text);
    Assert.DoesNotContain("Retryable question", runtime.SentPrompts[0][1].Text);
    Assert.Equal("Retryable question", runtime.SentPrompts[0][2].Text);

    // 3. Even across full AgentThreadService restart & session/load returning SessionResumed = true on new empty session, sticky NeedsContextHydration still injects once
    await svc.DisposeAsync();
    var runtime2 = new FakeThreadRuntime { NextSessionResumed = true };
    await using var svc2 = new AgentThreadService(runtime2, "FRAMING", store);
    await svc2.StartAsync(_tempDir, null, new RuntimeStartOptions("copilot"));
    await svc2.SendPromptAsync([new PromptBlock("text", "Second attempt")]);
    Assert.Equal(3, runtime2.SentPrompts[0].Count);
    Assert.Equal("FRAMING", runtime2.SentPrompts[0][0].Text);
    Assert.Contains("<prior_conversation_context>", runtime2.SentPrompts[0][1].Text);
    Assert.Equal("Second attempt", runtime2.SentPrompts[0][2].Text);

    // 4. Subsequent turn after success does NOT repeat <prior_conversation_context>
    await svc2.SendPromptAsync([new PromptBlock("text", "Third turn")]);
    Assert.Single(runtime2.SentPrompts[1]);
    Assert.Equal("Third turn", runtime2.SentPrompts[1][0].Text);

    // Synthetic blocks never appear in UI Messages
    Assert.DoesNotContain(svc2.GetSnapshot().Messages, m => m.Text.Contains("<prior_conversation_context>", StringComparison.Ordinal));
    Assert.DoesNotContain(svc2.GetSnapshot().Messages, m => m.Text == "FRAMING");
  }

  [Fact]
  public async Task ColdThreadResume_ProviderOrCwdMismatch_SkipsResumeSessionId()
  {
    var store = new ThreadStore(_tempDir);
    var now = DateTimeOffset.UtcNow;
    var otherDir = Path.GetTempPath();
    store.Save(new PersistedThread(
      "thr_mismatch",
      "Mismatch",
      "copilot",
      null,
      _tempDir,
      "acp-copilot-1",
      now,
      now,
      "Hi",
      1,
      [new ThreadMessage("m1", "user", "Hi", now)],
      new Dictionary<string, ChatWindow>()));

    var runtime = new FakeThreadRuntime { NextSessionResumed = false };
    await using var svc = new AgentThreadService(runtime, null, store);

    // Switching provider skips old copilot ResumeSessionId
    await svc.StartAsync(_tempDir, null, new RuntimeStartOptions("gemini"));
    Assert.Null(runtime.LastStartOptions?.ResumeSessionId);

    // Switching cwd also skips ResumeSessionId
    await svc.StartAsync(otherDir, null, new RuntimeStartOptions("gemini"));
    Assert.Null(runtime.LastStartOptions?.ResumeSessionId);
  }

  [Fact]
  public void BuildPriorConversationContext_BoundsTurnsAndCharsAndSkipsNonChatMessages()
  {
    var now = DateTimeOffset.UtcNow;
    Assert.Null(AgentThreadService.BuildPriorConversationContext([
      new ThreadMessage("w1", "window", "Chart", now, WindowId: "win-1"),
      new ThreadMessage("t1", "tool", "cat file", now)
    ]));

    var many = Enumerable.Range(1, 30)
      .Select(i => new ThreadMessage($"m{i}", i % 2 == 1 ? "user" : "assistant", $"Turn {i}", now))
      .ToList();
    var bounded = AgentThreadService.BuildPriorConversationContext(many, maxTurns: 5, maxChars: 200)!;
    Assert.DoesNotContain("Turn 25", bounded);
    Assert.Contains("Turn 26", bounded);
    Assert.Contains("Turn 30", bounded);
    Assert.True(bounded.IndexOf("Turn 26", StringComparison.Ordinal) < bounded.IndexOf("Turn 30", StringComparison.Ordinal));

    // Single oversized latest turn is truncated cleanly without splitting surrogate pairs
    var oversized = new string('a', 99) + "😀rest";
    var single = AgentThreadService.BuildPriorConversationContext(
      [new ThreadMessage("m1", "user", oversized, now)],
      maxTurns: 20,
      maxChars: 106)!; // "User: " (6) + 99 'a's + high surrogate would be 106
    Assert.Contains("<prior_conversation_context>", single);
    Assert.DoesNotContain('\uD83D', single);
    Assert.Contains("User: " + new string('a', 99), single);
  }

  private sealed class FakeRuntimePool
  {
    private readonly Queue<FakeThreadRuntime> _pending = new();

    public FakeRuntimePool(params FakeThreadRuntime[] initial)
    {
      foreach (var runtime in initial)
      {
        _pending.Enqueue(runtime);
      }
    }

    public List<FakeThreadRuntime> Created { get; } = [];

    public IProviderRuntime Create()
    {
      var runtime = _pending.Count > 0 ? _pending.Dequeue() : new FakeThreadRuntime();
      Created.Add(runtime);
      return runtime;
    }
  }

  private sealed class FakeThreadRuntime(bool holdTurnUntilCancelled = false) : IProviderRuntime
  {
    private readonly object _sync = new();
    private TaskCompletionSource<TurnResult>? _heldTurn;

    public List<IReadOnlyList<PromptBlock>> SentPrompts { get; } = [];
    public RuntimeStartOptions? LastStartOptions { get; private set; }
    public bool NextSessionResumed { get; set; }
    public TurnResult? NextPromptResult { get; set; }
    public bool SessionResumed { get; private set; }
    public int StopCount { get; private set; }
    public RuntimeConnectionState State { get; private set; } = RuntimeConnectionState.Offline;
    public string? SessionId { get; private set; }
    public string? ProviderId { get; private set; }
    public string? Cwd { get; private set; }
    public IReadOnlyList<ModelOption> AvailableModels => [];
    public string? CurrentModelId { get; private set; }

    public event Action<RuntimeConnectionState, string?>? OnStateChanged;
    public event Action<string>? OnTextChunk;
#pragma warning disable CS0067
    public event Action<string>? OnThoughtChunk;
    public event Action<string?>? OnPlanUpdated;
    public event Action<ToolUpdate>? OnToolUpdate;
    public event Action<PermissionRequest>? OnPermissionRequested;
#pragma warning restore CS0067
    public event Action<TurnResult>? OnTurnCompleted;

    public async Task WaitForTurnStartedAsync(int count = 1)
    {
      var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
      while (DateTime.UtcNow < deadline)
      {
        lock (_sync)
        {
          if (SentPrompts.Count >= count && State == RuntimeConnectionState.Working && _heldTurn is not null)
          {
            return;
          }
        }
        await Task.Delay(10);
      }
      throw new TimeoutException($"Timed out waiting for prompt #{count} to start (sent={SentPrompts.Count}, state={State}).");
    }

    public void EmitText(string text) => OnTextChunk?.Invoke(text);

    public void CompleteHeldTurn(TurnResult result)
    {
      TaskCompletionSource<TurnResult>? held;
      lock (_sync)
      {
        held = _heldTurn;
      }
      held?.TrySetResult(result);
    }

    public Task<string> StartAsync(string cwd, IReadOnlyList<McpServerConfig>? mcpServers, RuntimeStartOptions options, CancellationToken ct = default)
    {
      LastStartOptions = options;
      ProviderId = options.ProviderId;
      Cwd = cwd;
      CurrentModelId = options.Model;
      SessionResumed = NextSessionResumed && !string.IsNullOrWhiteSpace(options.ResumeSessionId);
      SessionId = SessionResumed ? options.ResumeSessionId : "acp-" + Guid.NewGuid().ToString("N")[..8];
      SetState(RuntimeConnectionState.Ready);
      return Task.FromResult(SessionId!);
    }

    public async Task<TurnResult> SendPromptAsync(IReadOnlyList<PromptBlock> blocks, CancellationToken ct = default)
    {
      TaskCompletionSource<TurnResult>? tcs = null;
      lock (_sync)
      {
        SentPrompts.Add(blocks);
        if (holdTurnUntilCancelled)
        {
          tcs = new TaskCompletionSource<TurnResult>(TaskCreationOptions.RunContinuationsAsynchronously);
          _heldTurn = tcs;
        }
      }
      SetState(RuntimeConnectionState.Working);

      if (tcs is null)
      {
        var done = NextPromptResult ?? new TurnResult("end_turn");
        SetState(RuntimeConnectionState.Ready);
        OnTurnCompleted?.Invoke(done);
        return done;
      }

      var result = await tcs.Task.ConfigureAwait(false);
      lock (_sync)
      {
        if (ReferenceEquals(_heldTurn, tcs))
        {
          _heldTurn = null;
        }
      }
      if (State != RuntimeConnectionState.Offline)
      {
        SetState(RuntimeConnectionState.Ready);
      }
      OnTurnCompleted?.Invoke(result);
      return result;
    }

    public Task CancelTurnAsync(CancellationToken ct = default)
    {
      CompleteHeldTurn(new TurnResult("cancelled"));
      return Task.CompletedTask;
    }

    public Task RespondPermissionAsync(string requestId, string? optionId, CancellationToken ct = default) => Task.CompletedTask;
    public Task SetConfigOptionAsync(string key, string value, CancellationToken ct = default) => Task.CompletedTask;
    public Task SetModelAsync(string modelId, CancellationToken ct = default)
    {
      CurrentModelId = modelId;
      return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken ct = default)
    {
      StopCount++;
      CompleteHeldTurn(new TurnResult("cancelled"));
      SessionId = null;
      SetState(RuntimeConnectionState.Offline);
      return Task.CompletedTask;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private void SetState(RuntimeConnectionState next)
    {
      State = next;
      OnStateChanged?.Invoke(next, null);
    }
  }
}
