using System.Text.Json;
using System.Text.Json.Nodes;

namespace Quixote.Host;

public sealed record WindowToolDescriptor(
  string Name,
  string Description,
  JsonElement? InputSchema = null,
  bool MutatesState = false);

public sealed record WindowToolsSnapshot(
  int Generation,
  IReadOnlyList<WindowToolDescriptor> Tools);

public sealed record WindowToolCallResponse(
  bool Ok,
  int Revision,
  JsonElement? Result);

public sealed class WindowBridgeException : Exception
{
  public string Code { get; }
  public int HttpStatus { get; }
  public int? CurrentRevision { get; }

  public WindowBridgeException(string code, string message, int httpStatus, int? currentRevision = null)
    : base(message)
  {
    Code = code;
    HttpStatus = httpStatus;
    CurrentRevision = currentRevision;
  }

  public object ToErrorPayload() => CurrentRevision.HasValue
    ? new { ok = false, error = new { code = Code, message = Message, currentRevision = CurrentRevision.Value } }
    : new { ok = false, error = new { code = Code, message = Message } };
}

/// <summary>
/// Per-thread ephemeral runtime router for Interactive Windows: owns tool registrations,
/// mount generations, per-window mutation locks, pending tool calls, bounded idempotency
/// cache, and /send rate limiting.
/// </summary>
internal sealed class WindowBridgeRouter : IDisposable
{
  public const int ProtocolVersion = 1;
  private const int MaxCachedCallsPerWindow = 16;
  private static readonly TimeSpan DefaultCallTimeout = TimeSpan.FromSeconds(15);
  private static readonly TimeSpan SendCooldown = TimeSpan.FromSeconds(1);

  private readonly object _gate = new();
  private readonly Dictionary<string, WindowEntry> _entries = new(StringComparer.Ordinal);
  private bool _disposed;

  private sealed class PendingCall
  {
    public required string CallId { get; init; }
    public required int Generation { get; init; }
    public required TaskCompletionSource<WindowToolCallResponse> Tcs { get; init; }
  }

  private sealed class WindowEntry
  {
    public SemaphoreSlim MutationGate { get; } = new(1, 1);
    public int Generation { get; set; }
    public IReadOnlyList<WindowToolDescriptor> Tools { get; set; } = [];
    public Dictionary<string, PendingCall> Pending { get; } = new(StringComparer.Ordinal);
    public Queue<string> CachedOrder { get; } = new();
    public Dictionary<string, WindowToolCallResponse> CachedResults { get; } = new(StringComparer.Ordinal);
    public DateTimeOffset LastSendAt { get; set; } = DateTimeOffset.MinValue;
  }

  public WindowToolsSnapshot RegisterTools(string windowId, IReadOnlyList<WindowToolDescriptor> tools)
  {
    List<PendingCall> toCancel;
    int generation;
    lock (_gate)
    {
      ThrowIfDisposed();
      var entry = GetOrCreateLocked(windowId);
      entry.Generation++;
      generation = entry.Generation;
      entry.Tools = tools.ToArray();
      toCancel = entry.Pending.Values.ToList();
      entry.Pending.Clear();
    }

    foreach (var pending in toCancel)
    {
      pending.Tcs.TrySetException(new WindowBridgeException(
        "WINDOW_NOT_READY",
        "Window remounted and registered a new tool generation.",
        409));
    }

    return new WindowToolsSnapshot(generation, tools);
  }

  public WindowToolsSnapshot ListTools(string windowId)
  {
    lock (_gate)
    {
      if (!_entries.TryGetValue(windowId, out var entry))
      {
        return new WindowToolsSnapshot(0, []);
      }

      return new WindowToolsSnapshot(entry.Generation, entry.Tools);
    }
  }

  public async Task<WindowToolCallResponse> CallToolAsync(
    string windowId,
    string toolName,
    JsonElement args,
    int? expectedRevision,
    string? requestId,
    Func<ChatWindow?> getWindow,
    Action<object> emitSse,
    CancellationToken ct,
    TimeSpan? timeout = null)
  {
    var window = getWindow()
      ?? throw new WindowBridgeException("WINDOW_NOT_FOUND", $"Window '{windowId}' not found.", 404);
    if (string.Equals(window.Status, "closed", StringComparison.Ordinal))
    {
      throw new WindowBridgeException("WINDOW_CLOSED", $"Window '{windowId}' is closed.", 409);
    }

    WindowEntry entry;
    WindowToolDescriptor tool;
    int generation;
    var callId = string.IsNullOrWhiteSpace(requestId) ? $"call_{Guid.NewGuid():N}"[..16] : requestId.Trim();

    lock (_gate)
    {
      ThrowIfDisposed();
      if (!_entries.TryGetValue(windowId, out entry!) || entry.Generation == 0)
      {
        throw new WindowBridgeException(
          "WINDOW_NOT_READY",
          $"Window '{windowId}' has not registered any tools yet.",
          409);
      }

      if (entry.CachedResults.TryGetValue(callId, out var cached))
      {
        return cached;
      }

      tool = entry.Tools.FirstOrDefault(t => string.Equals(t.Name, toolName, StringComparison.Ordinal))
        ?? throw new WindowBridgeException("TOOL_NOT_FOUND", $"Tool '{toolName}' is not registered on window '{windowId}'.", 404);

      generation = entry.Generation;
    }

    ValidateArgs(tool, args);

    await entry.MutationGate.WaitAsync(ct).ConfigureAwait(false);
    try
    {
      // Re-check window status & revision inside the per-window mutation lock.
      window = getWindow()
        ?? throw new WindowBridgeException("WINDOW_NOT_FOUND", $"Window '{windowId}' not found.", 404);
      if (string.Equals(window.Status, "closed", StringComparison.Ordinal))
      {
        throw new WindowBridgeException("WINDOW_CLOSED", $"Window '{windowId}' is closed.", 409);
      }

      if (tool.MutatesState && expectedRevision.HasValue && expectedRevision.Value != window.Revision)
      {
        throw new WindowBridgeException(
          "STALE_REVISION",
          $"Expected revision {expectedRevision.Value}, but current revision is {window.Revision}.",
          409,
          currentRevision: window.Revision);
      }

      var tcs = new TaskCompletionSource<WindowToolCallResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
      var pending = new PendingCall { CallId = callId, Generation = generation, Tcs = tcs };

      lock (_gate)
      {
        ThrowIfDisposed();
        if (entry.CachedResults.TryGetValue(callId, out var cached))
        {
          return cached;
        }
        if (entry.Generation != generation)
        {
          throw new WindowBridgeException("WINDOW_NOT_READY", "Window remounted before call dispatch.", 409);
        }
        entry.Pending[callId] = pending;
      }

      try
      {
        emitSse(new
        {
          protocolVersion = ProtocolVersion,
          requestId = callId,
          windowId,
          generation,
          tool = tool.Name,
          expectedRevision = expectedRevision ?? window.Revision,
          args
        });

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout ?? DefaultCallTimeout);
        using var reg = timeoutCts.Token.Register(() =>
        {
          if (ct.IsCancellationRequested)
          {
            tcs.TrySetException(new WindowBridgeException("WINDOW_CLOSED", "Call cancelled.", 499));
          }
          else
          {
            tcs.TrySetException(new WindowBridgeException("TIMEOUT", $"Tool '{tool.Name}' timed out.", 504));
          }
        });

        var response = await tcs.Task.ConfigureAwait(false);
        lock (_gate)
        {
          if (!entry.CachedResults.ContainsKey(callId))
          {
            entry.CachedResults[callId] = response;
            entry.CachedOrder.Enqueue(callId);
            while (entry.CachedOrder.Count > MaxCachedCallsPerWindow)
            {
              var oldest = entry.CachedOrder.Dequeue();
              entry.CachedResults.Remove(oldest);
            }
          }
        }
        return response;
      }
      finally
      {
        lock (_gate)
        {
          entry.Pending.Remove(callId);
        }
      }
    }
    finally
    {
      entry.MutationGate.Release();
    }
  }

  public StateCommitResult? CompleteToolCall(
    string windowId,
    string callId,
    int? generation,
    bool ok,
    JsonElement? result,
    JsonElement? nextState,
    int? expectedRevision,
    string? errorCode,
    string? errorMessage,
    int currentRevision,
    Func<JsonElement, int, StateCommitResult> commitState)
  {
    PendingCall? pending;
    lock (_gate)
    {
      if (!_entries.TryGetValue(windowId, out var entry) ||
          !entry.Pending.TryGetValue(callId, out pending))
      {
        throw new WindowBridgeException("CALL_NOT_FOUND", $"No pending call '{callId}' for window '{windowId}'.", 404);
      }

      if (generation.HasValue && generation.Value != pending.Generation)
      {
        throw new WindowBridgeException("WINDOW_NOT_READY", "Stale registration generation.", 409);
      }

      // Claim single-winner completion atomically so concurrent result callbacks cannot double-commit.
      entry.Pending.Remove(callId);
    }

    if (!ok)
    {
      var code = string.IsNullOrWhiteSpace(errorCode) ? "TOOL_ERROR" : errorCode;
      var msg = string.IsNullOrWhiteSpace(errorMessage) ? "Window tool execution failed." : errorMessage;
      pending.Tcs.TrySetException(new WindowBridgeException(code, msg, 400));
      return null;
    }

    StateCommitResult? commitResult = null;
    var finalRevision = currentRevision;
    if (nextState is { ValueKind: not JsonValueKind.Undefined and not JsonValueKind.Null } stateValue)
    {
      commitResult = commitState(stateValue, expectedRevision ?? currentRevision);
      if (!commitResult.Ok)
      {
        pending.Tcs.TrySetException(new WindowBridgeException(
          commitResult.ErrorCode ?? "STALE_REVISION",
          commitResult.ErrorMessage ?? "State commit failed.",
          409,
          commitResult.CurrentRevision));
        return commitResult;
      }
      finalRevision = commitResult.Revision;
    }

    pending.Tcs.TrySetResult(new WindowToolCallResponse(true, finalRevision, result?.Clone()));
    return commitResult;
  }

  public void CheckSendAllowed(string windowId, bool turnInFlight)
  {
    if (turnInFlight)
    {
      throw new WindowBridgeException("FORBIDDEN", "A turn is already in progress on this thread.", 409);
    }

    lock (_gate)
    {
      ThrowIfDisposed();
      var entry = GetOrCreateLocked(windowId);
      var now = DateTimeOffset.UtcNow;
      if (now - entry.LastSendAt < SendCooldown)
      {
        throw new WindowBridgeException("FORBIDDEN", "Too many window requests; please wait a moment.", 429);
      }
      entry.LastSendAt = now;
    }
  }

  public void OnWindowClosed(string windowId)
  {
    List<PendingCall> toCancel = [];
    lock (_gate)
    {
      if (_entries.Remove(windowId, out var entry))
      {
        toCancel = entry.Pending.Values.ToList();
        entry.Pending.Clear();
      }
    }

    foreach (var pending in toCancel)
    {
      pending.Tcs.TrySetException(new WindowBridgeException("WINDOW_CLOSED", $"Window '{windowId}' was closed.", 409));
    }
  }

  public void Dispose()
  {
    List<PendingCall> toCancel = [];
    lock (_gate)
    {
      if (_disposed) return;
      _disposed = true;
      foreach (var entry in _entries.Values)
      {
        toCancel.AddRange(entry.Pending.Values);
        entry.Pending.Clear();
      }
      _entries.Clear();
    }

    foreach (var pending in toCancel)
    {
      pending.Tcs.TrySetException(new WindowBridgeException("WINDOW_CLOSED", "Session closed.", 409));
    }
  }

  private WindowEntry GetOrCreateLocked(string windowId)
  {
    if (!_entries.TryGetValue(windowId, out var entry))
    {
      entry = new WindowEntry();
      _entries[windowId] = entry;
    }
    return entry;
  }

  private void ThrowIfDisposed()
  {
    if (_disposed)
    {
      throw new WindowBridgeException("WINDOW_CLOSED", "Session is closed.", 409);
    }
  }

  // shortcut: lightweight flat JSON Schema validator for Phase 1; full JSON Schema ($ref/oneOf) deferred.
  private static void ValidateArgs(WindowToolDescriptor tool, JsonElement args)
  {
    if (tool.InputSchema is not { ValueKind: JsonValueKind.Object } schema)
    {
      return;
    }

    if (schema.TryGetProperty("type", out var rootType) &&
        rootType.ValueKind == JsonValueKind.String &&
        !MatchesJsonType(args, rootType.GetString()!))
    {
      throw new WindowBridgeException("INVALID_ARGS", $"Arguments must be of type '{rootType.GetString()}'.", 400);
    }

    if (args.ValueKind != JsonValueKind.Object)
    {
      return;
    }

    if (schema.TryGetProperty("required", out var reqProp) && reqProp.ValueKind == JsonValueKind.Array)
    {
      foreach (var item in reqProp.EnumerateArray())
      {
        var field = item.GetString();
        if (!string.IsNullOrEmpty(field) && !args.TryGetProperty(field, out _))
        {
          throw new WindowBridgeException("INVALID_ARGS", $"Missing required argument '{field}'.", 400);
        }
      }
    }

    if (schema.TryGetProperty("properties", out var props) && props.ValueKind == JsonValueKind.Object)
    {
      foreach (var prop in props.EnumerateObject())
      {
        if (!args.TryGetProperty(prop.Name, out var val) || prop.Value.ValueKind != JsonValueKind.Object)
        {
          continue;
        }

        if (prop.Value.TryGetProperty("type", out var propType) &&
            propType.ValueKind == JsonValueKind.String &&
            !MatchesJsonType(val, propType.GetString()!))
        {
          throw new WindowBridgeException("INVALID_ARGS", $"Argument '{prop.Name}' must be of type '{propType.GetString()}'.", 400);
        }

        if (prop.Value.TryGetProperty("enum", out var enumProp) && enumProp.ValueKind == JsonValueKind.Array)
        {
          var matched = enumProp.EnumerateArray().Any(e => e.GetRawText() == val.GetRawText());
          if (!matched)
          {
            throw new WindowBridgeException("INVALID_ARGS", $"Argument '{prop.Name}' must match one of the allowed enum values.", 400);
          }
        }
      }
    }
  }

  private static bool MatchesJsonType(JsonElement el, string expected) => expected switch
  {
    "object" => el.ValueKind == JsonValueKind.Object,
    "array" => el.ValueKind == JsonValueKind.Array,
    "string" => el.ValueKind == JsonValueKind.String,
    "boolean" => el.ValueKind is JsonValueKind.True or JsonValueKind.False,
    "number" => el.ValueKind == JsonValueKind.Number,
    "integer" => el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out _),
    "null" => el.ValueKind == JsonValueKind.Null,
    _ => true
  };
}
