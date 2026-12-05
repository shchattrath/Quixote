namespace GroupChAIt.Core.Acp;

public abstract record AcpReplayEvent;

public sealed record AcpReplaySessionEvent(string Type) : AcpReplayEvent;

public sealed record AcpReplayMessageChunk(string Text) : AcpReplayEvent;

public sealed record AcpReplayToolUpdate(
  string ToolCallId,
  string Title,
  string Status) : AcpReplayEvent;

public sealed record AcpReplayToolInvocation(
  string ToolCallId,
  string Operation) : AcpReplayEvent;

public sealed record AcpReplayTurn(
  string Prompt,
  IReadOnlyList<AcpReplayEvent> Events,
  string StopReason = "end_turn");

public sealed record AcpReplayTranscript(
  string ProfileId,
  string SessionId,
  IReadOnlyList<AcpReplayTurn> Turns);

public sealed record AcpReplayTraceEntry(
  long Sequence,
  string Kind,
  string? Detail);

public sealed class AcpReplayException(string message) : InvalidOperationException(message);

public delegate Task AcpReplayToolExecutor(
  string profileId,
  AcpReplayToolInvocation invocation,
  CancellationToken cancellationToken);

public sealed class AcpReplaySessionRunnerFactory :
  IAcpSessionRunnerFactory
{
  private readonly Dictionary<string, AcpReplayTranscript> _transcripts;
  private readonly Func<AcpSessionLaunch, AcpReplayTranscript>? _transcriptFactory;
  private readonly AcpReplayToolExecutor? _toolExecutor;
  private readonly List<AcpReplaySessionRunner> _runners = [];
  private readonly object _gate = new();

  public AcpReplaySessionRunnerFactory(
    IEnumerable<AcpReplayTranscript> transcripts,
    AcpReplayToolExecutor? toolExecutor = null)
  {
    ArgumentNullException.ThrowIfNull(transcripts);
    _transcripts = transcripts
      .Select(CopyTranscript)
      .ToDictionary(
        transcript => transcript.ProfileId,
        StringComparer.Ordinal);
    _toolExecutor = toolExecutor;
  }

  public AcpReplaySessionRunnerFactory(
    Func<AcpSessionLaunch, AcpReplayTranscript> transcriptFactory,
    AcpReplayToolExecutor? toolExecutor = null)
  {
    ArgumentNullException.ThrowIfNull(transcriptFactory);
    _transcripts = new(StringComparer.Ordinal);
    _transcriptFactory = transcriptFactory;
    _toolExecutor = toolExecutor;
  }

  public IReadOnlyList<AcpReplaySessionRunner> Runners
  {
    get
    {
      lock (_gate)
      {
        return [.. _runners];
      }
    }
  }

  public IAcpSessionRunner Create(AcpSessionLaunch launch)
  {
    if (!_transcripts.TryGetValue(launch.ProfileId, out var transcript) &&
      _transcriptFactory is null)
    {
      throw new AcpReplayException(
        $"No replay transcript exists for profile '{launch.ProfileId}'.");
    }
    transcript ??= CopyTranscript(_transcriptFactory!(launch));

    var runner = new AcpReplaySessionRunner(
      transcript,
      launch,
      _toolExecutor);
    lock (_gate)
    {
      if (_runners.Any(existing => existing.ProfileId == launch.ProfileId && !existing.IsDisposed))
      {
        throw new AcpReplayException(
          $"Replay runner for profile '{launch.ProfileId}' already exists.");
      }
      _runners.Add(runner);
    }
    return runner;
  }

  public void AssertComplete()
  {
    var runners = Runners;
    foreach (var transcript in _transcripts.Values)
    {
      if (!runners.Any(runner => runner.ProfileId == transcript.ProfileId))
      {
        throw new AcpReplayException(
          $"Replay profile '{transcript.ProfileId}' was never created.");
      }
    }
    foreach (var runner in runners)
    {
      runner.AssertComplete();
    }
  }

  private static AcpReplayTranscript CopyTranscript(
    AcpReplayTranscript transcript) =>
    new(
      transcript.ProfileId,
      transcript.SessionId,
      [.. transcript.Turns.Select(turn =>
        new AcpReplayTurn(
          turn.Prompt,
          [.. turn.Events],
          turn.StopReason))]);
}

public sealed class AcpReplaySessionRunner : IAcpSessionRunner
{
  private readonly AcpReplayTranscript _transcript;
  private readonly AcpSessionLaunch _launch;
  private readonly AcpReplayToolExecutor? _toolExecutor;
  private readonly List<AcpReplayTraceEntry> _trace = [];
  private int _turnIndex;
  private int _started;
  private int _disposed;
  private long _sequence;

  internal AcpReplaySessionRunner(
    AcpReplayTranscript transcript,
    AcpSessionLaunch launch,
    AcpReplayToolExecutor? toolExecutor)
  {
    _transcript = transcript;
    _launch = launch;
    _toolExecutor = toolExecutor;
  }

  public string ProfileId => _transcript.ProfileId;
  public bool IsDisposed => Volatile.Read(ref _disposed) != 0;
  public IReadOnlyList<AcpReplayTraceEntry> Trace
  {
    get
    {
      lock (_trace)
      {
        return [.. _trace];
      }
    }
  }

  public Task<string> StartAsync(CancellationToken cancellationToken)
  {
    cancellationToken.ThrowIfCancellationRequested();
    if (Interlocked.CompareExchange(ref _started, 1, 0) != 0)
    {
      throw new AcpReplayException("Replay session was started more than once.");
    }
    AddTrace("start", _transcript.SessionId);
    return Task.FromResult(_transcript.SessionId);
  }

  public async Task<string> PromptAsync(
    string text,
    CancellationToken cancellationToken)
  {
    EnsureStarted();
    if (_turnIndex >= _transcript.Turns.Count)
    {
      throw new AcpReplayException(
        $"Unexpected replay prompt after {_turnIndex} turns: {text}");
    }

    var turn = _transcript.Turns[_turnIndex];
    if (!string.Equals(turn.Prompt, text, StringComparison.Ordinal))
    {
      throw new AcpReplayException(
        $"Replay turn {_turnIndex + 1} expected prompt '{turn.Prompt}', received '{text}'.");
    }

    AddTrace("prompt", text);
    foreach (var item in turn.Events)
    {
      cancellationToken.ThrowIfCancellationRequested();
      switch (item)
      {
        case AcpReplaySessionEvent sessionEvent:
          _launch.SessionEvent(sessionEvent.Type);
          AddTrace("session", sessionEvent.Type);
          break;
        case AcpReplayMessageChunk message:
          _launch.MessageChunk(message.Text);
          AddTrace("message", message.Text);
          break;
        case AcpReplayToolUpdate tool:
          _launch.ToolCall(new AcpToolCallUpdate(
            tool.ToolCallId,
            tool.Title,
            tool.Status));
          AddTrace("tool", $"{tool.ToolCallId}:{tool.Status}");
          break;
        case AcpReplayToolInvocation invocation:
          if (_toolExecutor is null)
          {
            throw new AcpReplayException(
              $"Replay invoked tool operation '{invocation.Operation}' without an executor.");
          }
          await _toolExecutor(
            _transcript.ProfileId,
            invocation,
            cancellationToken).ConfigureAwait(false);
          AddTrace("tool-invoke", invocation.Operation);
          break;
        default:
          throw new AcpReplayException(
            $"Unsupported replay event '{item.GetType().Name}'.");
      }
    }
    AddTrace("complete", turn.StopReason);
    _turnIndex++;
    return turn.StopReason;
  }

  public Task CancelAsync(CancellationToken cancellationToken)
  {
    cancellationToken.ThrowIfCancellationRequested();
    AddTrace("unexpected-cancel", null);
    throw new AcpReplayException(
      $"Unexpected cancellation for replay profile '{_transcript.ProfileId}'.");
  }

  public ValueTask DisposeAsync()
  {
    if (Interlocked.Exchange(ref _disposed, 1) == 1)
    {
      return ValueTask.CompletedTask;
    }
    AddTrace("dispose", null);
    return ValueTask.CompletedTask;
  }

  public void AssertComplete()
  {
    if (_turnIndex != _transcript.Turns.Count)
    {
      throw new AcpReplayException(
        $"Replay profile '{_transcript.ProfileId}' consumed {_turnIndex} of " +
        $"{_transcript.Turns.Count} expected turns.");
    }
  }

  private void EnsureStarted()
  {
    if (Volatile.Read(ref _started) == 0)
    {
      throw new AcpReplayException("Replay session was not started.");
    }
    ObjectDisposedException.ThrowIf(IsDisposed, this);
  }

  private void AddTrace(string kind, string? detail)
  {
    lock (_trace)
    {
      _trace.Add(new AcpReplayTraceEntry(
        Interlocked.Increment(ref _sequence),
        kind,
        detail));
    }
  }

}
