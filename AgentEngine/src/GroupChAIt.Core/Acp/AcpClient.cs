using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace GroupChAIt.Core.Acp;

public sealed record AcpPermissionRequest(
  string RequestId,
  string? ToolCallId,
  string Title,
  string? Detail,
  IReadOnlyList<AcpPermissionOption> Options);

public sealed record AcpToolCallUpdate(
  string ToolCallId,
  string? Title,
  string? Status);

public sealed class AcpRpcException(int code, string message) : Exception(message)
{
  public int Code { get; } = code;
}

// NDJSON JSON-RPC 2.0 client for `copilot --acp --stdio`, driven over any reader/writer pair.
public sealed class AcpClient(TextReader reader, TextWriter writer) : IAsyncDisposable
{
  private const int MaxDetailChars = 1000;
  private static readonly TimeSpan ShutdownWait = TimeSpan.FromMilliseconds(250);

  private readonly SemaphoreSlim _writeGate = new(1, 1);
  private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> _pending = new();
  private readonly CancellationTokenSource _stop = new();
  private long _nextId;
  private int _disposed;
  private volatile bool _closed;
  private Task? _readLoop;

  public Action<string>? MessageChunk { get; set; }
  public Action<AcpToolCallUpdate>? ToolCall { get; set; }

  // Receives params.type of github.com/copilot/sessionEvent (e.g. assistant.turn_start, session.idle).
  public Action<string>? SessionEvent { get; set; }

  // Returns the chosen optionId, or null to cancel the request.
  public Func<AcpPermissionRequest, CancellationToken, Task<string?>>? PermissionRequested { get; set; }

  // Raised once when the incoming stream ends or breaks.
  public Action<Exception?>? Closed { get; set; }

  public void Start()
  {
    if (_readLoop is not null)
    {
      throw new InvalidOperationException("The ACP client is already started.");
    }

    _readLoop = Task.Run(ReadLoopAsync);
  }

  public async Task<JsonElement> InitializeAsync(
    string clientName = "GroupChAIt",
    string clientVersion = "1.0.0",
    CancellationToken cancellationToken = default)
  {
    return await SendRequestAsync(
      "initialize",
      new JsonObject
      {
        ["protocolVersion"] = 1,
        ["clientInfo"] = new JsonObject
        {
          ["name"] = clientName,
          ["version"] = clientVersion
        },
        ["clientCapabilities"] = new JsonObject
        {
          ["_meta"] = new JsonObject
          {
            ["github.com/copilot"] = new JsonObject
            {
              ["events"] = new JsonArray(
                "assistant.turn_start",
                "assistant.idle",
                "session.idle")
            }
          }
        }
      },
      cancellationToken).ConfigureAwait(false);
  }

  public async Task<string> NewSessionAsync(
    string cwd,
    CancellationToken cancellationToken = default,
    JsonArray? mcpServers = null)
  {
    var result = await SendRequestAsync(
      "session/new",
      new JsonObject { ["cwd"] = cwd, ["mcpServers"] = mcpServers ?? new JsonArray() },
      cancellationToken).ConfigureAwait(false);
    if (result.ValueKind == JsonValueKind.Object &&
      result.TryGetProperty("sessionId", out var id) &&
      id.ValueKind == JsonValueKind.String &&
      !string.IsNullOrEmpty(id.GetString()))
    {
      return id.GetString()!;
    }

    throw new InvalidDataException("session/new did not return a sessionId.");
  }

  public Task<JsonElement> SetSessionConfigOptionAsync(
    string sessionId,
    string configId,
    string value,
    CancellationToken cancellationToken = default)
  {
    return SendRequestAsync(
      "session/set_config_option",
      new JsonObject
      {
        ["sessionId"] = sessionId,
        ["configId"] = configId,
        ["value"] = value
      },
      cancellationToken);
  }

  // Completes when the turn ends; returns the stop reason.
  public async Task<string> PromptAsync(
    string sessionId,
    string text,
    CancellationToken cancellationToken = default)
  {
    var result = await SendRequestAsync(
      "session/prompt",
      new JsonObject
      {
        ["sessionId"] = sessionId,
        ["prompt"] = new JsonArray(new JsonObject
        {
          ["type"] = "text",
          ["text"] = text
        })
      },
      cancellationToken).ConfigureAwait(false);
    return result.ValueKind == JsonValueKind.Object &&
      result.TryGetProperty("stopReason", out var reason) &&
      reason.ValueKind == JsonValueKind.String
        ? reason.GetString()!
        : "end_turn";
  }

  public Task CancelAsync(string sessionId, CancellationToken cancellationToken = default)
  {
    return WriteAsync(
      new JsonObject
      {
        ["jsonrpc"] = "2.0",
        ["method"] = "session/cancel",
        ["params"] = new JsonObject { ["sessionId"] = sessionId }
      },
      cancellationToken);
  }

  public async ValueTask DisposeAsync()
  {
    if (Interlocked.Exchange(ref _disposed, 1) == 1)
    {
      return;
    }

    _stop.Cancel();
    try
    {
      writer.Dispose();
    }
    catch (Exception error) when (error is IOException or ObjectDisposedException)
    {
    }

    if (_readLoop is null)
    {
      ReleaseResources();
      return;
    }

    // The loop and in-flight request handlers still use these until the stream ends.
    _ = _readLoop.ContinueWith(_ => ReleaseResources(), TaskScheduler.Default);
    await Task.WhenAny(_readLoop, Task.Delay(ShutdownWait)).ConfigureAwait(false);
  }

  private void ReleaseResources()
  {
    _stop.Dispose();
    _writeGate.Dispose();
  }

  private async Task<JsonElement> SendRequestAsync(
    string method,
    JsonObject parameters,
    CancellationToken cancellationToken)
  {
    if (_readLoop is null)
    {
      throw new InvalidOperationException("The ACP client is not started.");
    }

    var id = Interlocked.Increment(ref _nextId);
    var completion = new TaskCompletionSource<JsonElement>(
      TaskCreationOptions.RunContinuationsAsynchronously);
    _pending[id] = completion;
    using var registration = cancellationToken.Register(
      () => completion.TrySetCanceled(cancellationToken));
    try
    {
      if (_closed)
      {
        throw new IOException("The ACP connection is closed.");
      }

      await WriteAsync(
        new JsonObject
        {
          ["jsonrpc"] = "2.0",
          ["id"] = id,
          ["method"] = method,
          ["params"] = parameters
        },
        cancellationToken).ConfigureAwait(false);
      return await completion.Task.ConfigureAwait(false);
    }
    finally
    {
      _pending.TryRemove(id, out _);
    }
  }

  // Writes are serialized by _writeGate so concurrent callers never interleave NDJSON lines.
  private async Task WriteAsync(JsonNode message, CancellationToken cancellationToken)
  {
    await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
    try
    {
      await writer.WriteLineAsync(message.ToJsonString()).ConfigureAwait(false);
      await writer.FlushAsync().ConfigureAwait(false);
    }
    finally
    {
      _writeGate.Release();
    }
  }

  private async Task ReadLoopAsync()
  {
    Exception? failure = null;
    try
    {
      while (!_stop.IsCancellationRequested)
      {
        var line = await reader.ReadLineAsync().ConfigureAwait(false);
        if (line is null)
        {
          break;
        }

        if (string.IsNullOrWhiteSpace(line))
        {
          continue;
        }

        try
        {
          using var document = JsonDocument.Parse(line);
          Dispatch(document.RootElement);
        }
        catch (JsonException)
        {
        }
      }
    }
    catch (Exception error) when (error is IOException or ObjectDisposedException)
    {
      failure = error;
    }
    finally
    {
      _closed = true;
      var closed = new IOException("The ACP connection was closed.", failure);
      foreach (var pending in _pending.Values)
      {
        pending.TrySetException(closed);
      }

      Invoke(() => Closed?.Invoke(failure));
    }
  }

  private void Dispatch(JsonElement root)
  {
    if (root.ValueKind != JsonValueKind.Object)
    {
      return;
    }

    var hasId = root.TryGetProperty("id", out var id) && id.ValueKind != JsonValueKind.Null;
    if (root.TryGetProperty("method", out var methodElement) &&
      methodElement.ValueKind == JsonValueKind.String)
    {
      var method = methodElement.GetString()!;
      var parameters = root.TryGetProperty("params", out var p) ? p.Clone() : default;
      if (hasId)
      {
        var requestId = id.Clone();
        _ = Task.Run(() => HandleRequestAsync(requestId, method, parameters));
      }
      else
      {
        HandleNotification(method, parameters);
      }

      return;
    }

    if (hasId && id.ValueKind == JsonValueKind.Number && id.TryGetInt64(out var responseId) &&
      _pending.TryGetValue(responseId, out var completion))
    {
      if (root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object)
      {
        var code = error.TryGetProperty("code", out var c) && c.TryGetInt32(out var value) ? value : 0;
        var message = error.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String
          ? m.GetString()!
          : "ACP request failed.";
        completion.TrySetException(new AcpRpcException(code, message));
      }
      else
      {
        completion.TrySetResult(root.TryGetProperty("result", out var result) ? result.Clone() : default);
      }
    }
  }

  private void HandleNotification(string method, JsonElement parameters)
  {
    if (parameters.ValueKind != JsonValueKind.Object)
    {
      return;
    }

    switch (method)
    {
      case "session/update":
        if (parameters.TryGetProperty("update", out var update) &&
          update.ValueKind == JsonValueKind.Object)
        {
          HandleUpdate(update);
        }

        break;

      case "github.com/copilot/sessionEvent":
        if (GetString(parameters, "type") is { } type)
        {
          Invoke(() => SessionEvent?.Invoke(type));
        }

        break;
    }
  }

  private void HandleUpdate(JsonElement update)
  {
    switch (GetString(update, "sessionUpdate"))
    {
      case "agent_message_chunk":
        if (update.TryGetProperty("content", out var content) &&
          content.ValueKind == JsonValueKind.Object &&
          GetString(content, "type") == "text" &&
          GetString(content, "text") is { Length: > 0 } text)
        {
          Invoke(() => MessageChunk?.Invoke(text));
        }

        break;

      case "tool_call":
      case "tool_call_update":
        if (GetString(update, "toolCallId") is { } toolCallId)
        {
          var tool = new AcpToolCallUpdate(
            toolCallId,
            GetString(update, "title"),
            GetString(update, "status"));
          Invoke(() => ToolCall?.Invoke(tool));
        }

        break;
    }
  }

  // Agent-initiated requests (e.g. permission) are answered asynchronously; a permission request
  // stays pending on a TaskCompletionSource until the UI resolves it or the session is cancelled.
  private async Task HandleRequestAsync(JsonElement id, string method, JsonElement parameters)
  {
    JsonNode? result = null;
    if (method == "session/request_permission" && PermissionRequested is { } handler)
    {
      string? optionId = null;
      try
      {
        optionId = await handler(ParsePermission(id, parameters), _stop.Token).ConfigureAwait(false);
      }
      catch (Exception error) when (error is not OutOfMemoryException)
      {
      }

      result = new JsonObject
      {
        ["outcome"] = optionId is null
          ? new JsonObject { ["outcome"] = "cancelled" }
          : new JsonObject { ["outcome"] = "selected", ["optionId"] = optionId }
      };
    }

    var message = new JsonObject
    {
      ["jsonrpc"] = "2.0",
      ["id"] = JsonNode.Parse(id.GetRawText())
    };
    if (result is null)
    {
      message["error"] = new JsonObject
      {
        ["code"] = -32601,
        ["message"] = $"Method not supported: {method}"
      };
    }
    else
    {
      message["result"] = result;
    }

    try
    {
      await WriteAsync(message, _stop.Token).ConfigureAwait(false);
    }
    catch (Exception error) when (
      error is IOException or ObjectDisposedException or OperationCanceledException)
    {
    }
  }

  private static AcpPermissionRequest ParsePermission(JsonElement id, JsonElement parameters)
  {
    var requestId = id.ValueKind == JsonValueKind.String ? id.GetString()! : id.GetRawText();
    string? toolCallId = null;
    string? title = null;
    string? detail = null;
    if (parameters.ValueKind == JsonValueKind.Object &&
      parameters.TryGetProperty("toolCall", out var toolCall) &&
      toolCall.ValueKind == JsonValueKind.Object)
    {
      toolCallId = GetString(toolCall, "toolCallId");
      title = GetString(toolCall, "title");
      if (toolCall.TryGetProperty("rawInput", out var raw) && raw.ValueKind != JsonValueKind.Null)
      {
        var text = raw.ValueKind == JsonValueKind.String ? raw.GetString()! : raw.GetRawText();
        detail = text.Length > MaxDetailChars ? text[..MaxDetailChars] + "…" : text;
      }
    }

    var options = new List<AcpPermissionOption>();
    if (parameters.ValueKind == JsonValueKind.Object &&
      parameters.TryGetProperty("options", out var array) &&
      array.ValueKind == JsonValueKind.Array)
    {
      foreach (var option in array.EnumerateArray())
      {
        if (option.ValueKind == JsonValueKind.Object && GetString(option, "optionId") is { } optionId)
        {
          options.Add(new AcpPermissionOption(
            optionId,
            GetString(option, "name") ?? optionId,
            GetString(option, "kind") ?? ""));
        }
      }
    }

    return new AcpPermissionRequest(
      requestId,
      toolCallId,
      title ?? "Permission requested",
      detail,
      options);
  }

  private static string? GetString(JsonElement element, string name)
  {
    return element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
      ? value.GetString()
      : null;
  }

  private static void Invoke(Action callback)
  {
    try
    {
      callback();
    }
    catch (Exception error) when (error is not OutOfMemoryException)
    {
      Console.Error.WriteLine(error);
    }
  }
}
