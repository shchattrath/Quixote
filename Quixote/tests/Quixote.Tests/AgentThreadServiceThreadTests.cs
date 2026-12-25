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
  public async Task SwitchDuringActiveTurn_StopsOldRuntimeAndIsolatesLateEvents()
  {
    var store = new ThreadStore(_tempDir);
    var runtime = new FakeThreadRuntime(holdTurnUntilCancelled: true);
    await using var svc = new AgentThreadService(runtime, null, store);

    var (t1, _) = await svc.CreateNewThreadAsync(title: "Thread 1");
    await svc.StartAsync("/tmp", null, new RuntimeStartOptions("copilot"));
    var promptTask = svc.SendPromptAsync([new PromptBlock("text", "Long running prompt")]);
    await runtime.WaitForTurnStartedAsync();

    runtime.EmitText("partial reply");
    var (t2, _) = await svc.CreateNewThreadAsync(title: "Thread 2");
    await promptTask.WaitAsync(TimeSpan.FromSeconds(5));

    // Late out-of-band text emitted after switch must be ignored
    runtime.EmitText("late stale chunk");

    Assert.Equal(t2.Id, svc.GetSnapshot().ActiveThreadId);
    Assert.Empty(svc.GetSnapshot().Messages);
    Assert.Equal(RuntimeConnectionState.Offline, svc.GetSnapshot().State);
    Assert.Equal(1, runtime.StopCount);

    var persistedT1 = store.Load(t1.Id)!;
    Assert.Equal(2, persistedT1.Messages.Count);
    Assert.Equal("partial reply", persistedT1.Messages[1].Text);
  }

  [Fact]
  public async Task SelectThread_InactiveRename_SetModelAndDeleteFallback_WorkCleanly()
  {
    var store = new ThreadStore(_tempDir);
    var runtime = new FakeThreadRuntime();
    await using var svc = new AgentThreadService(runtime, null, store);

    var (t1, _) = await svc.CreateNewThreadAsync(title: "One");
    await svc.StartAsync("/tmp", null, new RuntimeStartOptions("copilot", Model: "gpt-5"));
    await svc.SendPromptAsync([new PromptBlock("text", "Hello one")]);
    await svc.SetModelAsync("claude-sonnet-5.5");

    var (t2, _) = await svc.CreateNewThreadAsync(title: "Two");
    await svc.StartAsync("/tmp", null, new RuntimeStartOptions("gemini"));
    await svc.SendPromptAsync([new PromptBlock("text", "Hello two")]);

    // Selecting already-active thread is a no-op (does not stop live runtime)
    var noopSnap = await svc.SelectThreadAsync(t2.Id);
    Assert.Equal(RuntimeConnectionState.Ready, noopSnap.State);
    Assert.Equal(t2.Id, noopSnap.ActiveThreadId);

    // Rename inactive thread t1 without stopping t2
    var renamedT1 = svc.RenameThread(t1.Id, "One Renamed");
    Assert.Equal("One Renamed", renamedT1.Title);

    // Switch to t1: stops t2, hydrates t1 messages + saved modelId
    var t1Snap = await svc.SelectThreadAsync(t1.Id);
    Assert.Equal(t1.Id, t1Snap.ActiveThreadId);
    Assert.Equal(RuntimeConnectionState.Offline, t1Snap.State);
    Assert.Equal("copilot", t1Snap.ProviderId);
    Assert.Equal("claude-sonnet-5.5", t1Snap.CurrentModelId);
    Assert.Single(t1Snap.Messages);
    Assert.Equal("Hello one", t1Snap.Messages[0].Text);

    // Starting a different provider on t1 clears old modelId from copilot
    var switchedProviderSnap = await svc.StartAsync("/tmp", null, new RuntimeStartOptions("gemini"));
    Assert.Null(switchedProviderSnap.CurrentModelId);

    // Unknown thread ID throws KeyNotFoundException
    await Assert.ThrowsAsync<KeyNotFoundException>(() => svc.SelectThreadAsync("thr_does_not_exist"));

    // Deleting active t1 falls back to hydrating t2
    var (deletedId, fallbackSnap) = await svc.DeleteThreadAsync(t1.Id);
    Assert.Equal(t1.Id, deletedId);
    Assert.Equal(t2.Id, fallbackSnap.ActiveThreadId);
    Assert.Single(fallbackSnap.Messages);
    Assert.Equal("Hello two", fallbackSnap.Messages[0].Text);
  }

  [Fact]
  public async Task DeleteActiveAndInactiveThreads_BehavesCleanly()
  {
    var store = new ThreadStore(_tempDir);
    var runtime = new FakeThreadRuntime();
    await using var svc = new AgentThreadService(runtime, null, store);

    var (t1, _) = await svc.CreateNewThreadAsync(title: "First");
    await Task.Delay(15);
    var (t2, _) = await svc.CreateNewThreadAsync(title: "Second");
    await svc.StartAsync("/tmp", null, new RuntimeStartOptions("copilot"));

    // Deleting inactive t1 leaves active t2 and running runtime untouched
    var (_, afterInactiveDelete) = await svc.DeleteThreadAsync(t1.Id);
    Assert.Equal(t2.Id, afterInactiveDelete.ActiveThreadId);
    Assert.Equal(RuntimeConnectionState.Ready, afterInactiveDelete.State);
    Assert.Equal(0, runtime.StopCount);

    // Deleting active t2 stops runtime and resets to empty Offline state
    var (_, afterActiveDelete) = await svc.DeleteThreadAsync(t2.Id);
    Assert.Null(afterActiveDelete.ActiveThreadId);
    Assert.Empty(afterActiveDelete.Messages);
    Assert.Equal(RuntimeConnectionState.Offline, afterActiveDelete.State);
    Assert.Equal(1, runtime.StopCount);
    Assert.Empty(svc.ListThreads());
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

    // 2. First prompt fails -> context must NOT be consumed
    await svc.SendPromptAsync([new PromptBlock("text", "Retryable question")]);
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

  private sealed class FakeThreadRuntime(bool holdTurnUntilCancelled = false) : IProviderRuntime
  {
    private readonly TaskCompletionSource _turnStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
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

    public Task WaitForTurnStartedAsync() => _turnStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
    public void EmitText(string text) => OnTextChunk?.Invoke(text);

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
      SentPrompts.Add(blocks);
      SetState(RuntimeConnectionState.Working);
      _turnStarted.TrySetResult();

      if (!holdTurnUntilCancelled)
      {
        var done = NextPromptResult ?? new TurnResult("end_turn");
        SetState(RuntimeConnectionState.Ready);
        OnTurnCompleted?.Invoke(done);
        return done;
      }

      _heldTurn = new TaskCompletionSource<TurnResult>(TaskCreationOptions.RunContinuationsAsynchronously);
      var result = await _heldTurn.Task.ConfigureAwait(false);
      SetState(RuntimeConnectionState.Offline);
      OnTurnCompleted?.Invoke(result);
      return result;
    }

    public Task CancelTurnAsync(CancellationToken ct = default)
    {
      _heldTurn?.TrySetResult(new TurnResult("cancelled"));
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
      _heldTurn?.TrySetResult(new TurnResult("cancelled"));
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
