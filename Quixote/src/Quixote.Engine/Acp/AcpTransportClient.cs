using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Quixote.Engine.Acp;

public sealed class AcpRpcException(int code, string message) : Exception(message)
{
  public int Code { get; } = code;
}

/// <summary>
/// Minimal JSON-RPC 2.0 client over NDJSON stdio for ACP (Agent Client Protocol).
/// </summary>
public sealed record AcpSessionResult(
  string SessionId,
  IReadOnlyList<ModelOption> AvailableModels,
  string? CurrentModelId);

public sealed class AcpTransportClient(TextReader reader, TextWriter writer) : IAsyncDisposable
{
  private const int MaxDetailChars = 20_000; // long enough to show a whole file change before allowing it
  private static readonly TimeSpan ShutdownWait = TimeSpan.FromMilliseconds(250);

  private readonly SemaphoreSlim _writeGate = new(1, 1);
  private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> _pending = new();
  private readonly CancellationTokenSource _stop = new();
  private long _nextId;
  private int _disposed;
  private volatile bool _closed;
  private Task? _readLoop;

  public Action? OnActivity { get; set; }
  public Action<string>? OnTextChunk { get; set; }
  public Action<string>? OnThoughtChunk { get; set; }
  public Action<string?>? OnPlanUpdated { get; set; }
  public Action<ToolUpdate>? OnToolUpdate { get; set; }
  public Func<PermissionRequest, CancellationToken, Task<string?>>? OnPermissionRequested { get; set; }
  public Action<Exception?>? OnClosed { get; set; }

  public void Start()
  {
    if (_readLoop is not null)
    {
      throw new InvalidOperationException("The ACP transport client is already started.");
    }
    _readLoop = Task.Run(ReadLoopAsync);
  }

  public Task<JsonElement> InitializeAsync(
    string clientName = "Quixote",
    string clientVersion = "1.0.0",
    CancellationToken ct = default)
  {
    return SendRequestAsync(
      "initialize",
      new JsonObject
      {
        ["protocolVersion"] = 1,
        ["clientInfo"] = new JsonObject
        {
          ["name"] = clientName,
          ["version"] = clientVersion
        },
        ["clientCapabilities"] = new JsonObject()
      },
      ct);
  }

  public async Task<AcpSessionResult> NewSessionAsync(
    string cwd,
    IReadOnlyList<McpServerConfig>? mcpServers = null,
    CancellationToken ct = default)
  {
    var result = await SendRequestAsync(
      "session/new",
      new JsonObject
      {
        ["cwd"] = cwd,
        ["mcpServers"] = BuildMcpServersArray(mcpServers)
      },
      ct).ConfigureAwait(false);

    if (result.ValueKind == JsonValueKind.Object &&
      result.TryGetProperty("sessionId", out var id) &&
      id.ValueKind == JsonValueKind.String &&
      !string.IsNullOrEmpty(id.GetString()))
    {
      var (models, currentModelId) = ParseModels(result);
      return new AcpSessionResult(id.GetString()!, models, currentModelId);
    }

    throw new InvalidDataException("session/new did not return a sessionId.");
  }

  public async Task<AcpSessionResult> LoadSessionAsync(
    string sessionId,
    string cwd,
    IReadOnlyList<McpServerConfig>? mcpServers = null,
    CancellationToken ct = default)
  {
    var result = await SendRequestAsync(
      "session/load",
      new JsonObject
      {
        ["sessionId"] = sessionId,
        ["cwd"] = cwd,
        ["mcpServers"] = BuildMcpServersArray(mcpServers)
      },
      ct).ConfigureAwait(false);

    if (result.ValueKind != JsonValueKind.Object)
    {
      return new AcpSessionResult(sessionId, [], null);
    }

    var resolvedId = ReadNonEmptyString(result, "sessionId") ?? sessionId;
    var (models, currentModelId) = ParseModels(result);
    return new AcpSessionResult(resolvedId, models, currentModelId);
  }

  private static JsonArray BuildMcpServersArray(IReadOnlyList<McpServerConfig>? mcpServers)
  {
    var servers = new JsonArray();
    if (mcpServers is null)
    {
      return servers;
    }

    foreach (var server in mcpServers)
    {
      var args = new JsonArray();
      if (server.Args is not null)
      {
        foreach (var arg in server.Args)
        {
          args.Add(arg);
        }
      }

      var env = new JsonArray();
      if (server.Env is not null)
      {
        foreach (var (key, value) in server.Env)
        {
          env.Add(new JsonObject { ["name"] = key, ["value"] = value });
        }
      }

      servers.Add(new JsonObject
      {
        ["name"] = server.Name,
        ["command"] = server.Command,
        ["args"] = args,
        ["env"] = env
      });
    }

    return servers;
  }

  private static (IReadOnlyList<ModelOption> Models, string? CurrentModelId) ParseModels(JsonElement result)
  {
    var models = new List<ModelOption>();
    var seen = new HashSet<string>(StringComparer.Ordinal);
    string? currentModelId = null;

    if (result.TryGetProperty("models", out var modelsObj) && modelsObj.ValueKind == JsonValueKind.Object)
    {
      currentModelId = ReadNonEmptyString(modelsObj, "currentModelId");

      if (modelsObj.TryGetProperty("availableModels", out var available) && available.ValueKind == JsonValueKind.Array)
      {
        foreach (var item in available.EnumerateArray())
        {
          if (item.ValueKind != JsonValueKind.Object) continue;
          var modelId = ReadNonEmptyString(item, "modelId") ?? ReadNonEmptyString(item, "id");
          if (modelId is null || !seen.Add(modelId)) continue;
          var name = ReadNonEmptyString(item, "name") ?? modelId;
          var description = ReadNonEmptyString(item, "description");
          models.Add(new ModelOption(modelId, name, description));
        }
      }
    }

    if (models.Count == 0 &&
      result.TryGetProperty("configOptions", out var configOptions) &&
      configOptions.ValueKind == JsonValueKind.Array)
    {
      foreach (var opt in configOptions.EnumerateArray())
      {
        if (opt.ValueKind != JsonValueKind.Object) continue;
        var optId = ReadNonEmptyString(opt, "id");
        var category = ReadNonEmptyString(opt, "category");
        if (!string.Equals(optId, "model", StringComparison.OrdinalIgnoreCase) &&
          !string.Equals(category, "model", StringComparison.OrdinalIgnoreCase))
        {
          continue;
        }

        currentModelId ??= ReadNonEmptyString(opt, "currentValue");
        if (opt.TryGetProperty("options", out var optionsArr) && optionsArr.ValueKind == JsonValueKind.Array)
        {
          foreach (var entry in optionsArr.EnumerateArray())
          {
            if (entry.ValueKind != JsonValueKind.Object) continue;
            var value = ReadNonEmptyString(entry, "value") ?? ReadNonEmptyString(entry, "id");
            if (value is null || !seen.Add(value)) continue;
            var name = ReadNonEmptyString(entry, "name") ?? value;
            var description = ReadNonEmptyString(entry, "description");
            models.Add(new ModelOption(value, name, description));
          }
        }
        break;
      }
    }

    return (models, currentModelId);
  }

  private static string? ReadNonEmptyString(JsonElement obj, string property) =>
    obj.TryGetProperty(property, out var prop) && prop.ValueKind == JsonValueKind.String
      ? (string.IsNullOrWhiteSpace(prop.GetString()) ? null : prop.GetString())
      : null;

  public async Task<string> PromptAsync(
    string sessionId,
    IReadOnlyList<PromptBlock> blocks,
    CancellationToken ct = default)
  {
    var prompt = new JsonArray();
    foreach (var block in blocks)
    {
      prompt.Add(block.Type == "image"
        ? new JsonObject { ["type"] = "image", ["data"] = block.Data, ["mimeType"] = block.MimeType }
        : new JsonObject
        {
          ["type"] = string.IsNullOrWhiteSpace(block.Type) ? "text" : block.Type,
          ["text"] = block.Text
        });
    }

    var result = await SendRequestAsync(
      "session/prompt",
      new JsonObject
      {
        ["sessionId"] = sessionId,
        ["prompt"] = prompt
      },
      ct).ConfigureAwait(false);

    return result.ValueKind == JsonValueKind.Object &&
      result.TryGetProperty("stopReason", out var reason) &&
      reason.ValueKind == JsonValueKind.String
        ? reason.GetString()!
        : "end_turn";
  }

  public Task CancelAsync(string sessionId, CancellationToken ct = default)
  {
    return WriteAsync(
      new JsonObject
      {
        ["jsonrpc"] = "2.0",
        ["method"] = "session/cancel",
        ["params"] = new JsonObject { ["sessionId"] = sessionId }
      },
      ct);
  }

  public Task<JsonElement> SetConfigOptionAsync(
    string sessionId,
    string configId,
    string value,
    CancellationToken ct = default)
  {
    return SendRequestAsync(
      "session/set_config_option",
      new JsonObject
      {
        ["sessionId"] = sessionId,
        ["configId"] = configId,
        ["value"] = value
      },
      ct);
  }

  public Task<JsonElement> SetModelAsync(
    string sessionId,
    string modelId,
    CancellationToken ct = default)
  {
    return SendRequestAsync(
      "session/set_model",
      new JsonObject
      {
        ["sessionId"] = sessionId,
        ["modelId"] = modelId
      },
      ct);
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
    CancellationToken ct)
  {
    if (_readLoop is null)
    {
      throw new InvalidOperationException("The ACP transport client is not started.");
    }

    var id = Interlocked.Increment(ref _nextId);
    var completion = new TaskCompletionSource<JsonElement>(
      TaskCreationOptions.RunContinuationsAsynchronously);
    _pending[id] = completion;
    using var registration = ct.Register(() => completion.TrySetCanceled(ct));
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
        ct).ConfigureAwait(false);
      return await completion.Task.ConfigureAwait(false);
    }
    finally
    {
      _pending.TryRemove(id, out _);
    }
  }

  private async Task WriteAsync(JsonNode message, CancellationToken ct)
  {
    await _writeGate.WaitAsync(ct).ConfigureAwait(false);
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

        Invoke(() => OnActivity?.Invoke());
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

      Invoke(() => OnClosed?.Invoke(failure));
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
        var stopToken = _stop.Token;
        _ = Task.Run(() => HandleRequestAsync(requestId, method, parameters, stopToken));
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
    if (method != "session/update" || parameters.ValueKind != JsonValueKind.Object)
    {
      return;
    }

    if (!parameters.TryGetProperty("update", out var update) || update.ValueKind != JsonValueKind.Object)
    {
      return;
    }

    var kind = GetString(update, "sessionUpdate") ?? GetString(update, "type");
    switch (kind)
    {
      case "agent_message_chunk":
      case "agent_message":
        if (ExtractText(update) is { Length: > 0 } text)
        {
          Invoke(() => OnTextChunk?.Invoke(text));
        }
        break;

      case "agent_thought_chunk":
      case "agent_thought":
        if (ExtractText(update) is { Length: > 0 } thought)
        {
          Invoke(() => OnThoughtChunk?.Invoke(thought));
        }
        break;

      case "plan":
        Invoke(() => OnPlanUpdated?.Invoke(ExtractPlanText(update)));
        break;

      case "tool_call":
      case "tool_call_update":
        if (GetString(update, "toolCallId") is { } toolCallId)
        {
          var tool = new ToolUpdate(
            toolCallId,
            GetString(update, "title"),
            GetString(update, "status"),
            GetString(update, "kind"));
          Invoke(() => OnToolUpdate?.Invoke(tool));
        }
        break;
    }
  }

  private async Task HandleRequestAsync(JsonElement id, string method, JsonElement parameters, CancellationToken stopToken)
  {
    JsonObject? result = null;
    if (method == "session/request_permission")
    {
      var request = ParsePermission(id, parameters);
      string? optionId = null;
      if (OnPermissionRequested is not null)
      {
        try
        {
          optionId = await OnPermissionRequested(request, stopToken).ConfigureAwait(false);
        }
        catch (Exception error) when (error is OperationCanceledException or ObjectDisposedException)
        {
          optionId = null;
        }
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
      await WriteAsync(message, stopToken).ConfigureAwait(false);
    }
    catch (Exception error) when (
      error is IOException or ObjectDisposedException or OperationCanceledException)
    {
    }
  }

  private static string? ExtractPlanText(JsonElement update)
  {
    if (!update.TryGetProperty("entries", out var entries) || entries.ValueKind != JsonValueKind.Array)
    {
      return null;
    }

    var lines = new List<string>();
    foreach (var entry in entries.EnumerateArray())
    {
      if (entry.ValueKind != JsonValueKind.Object)
      {
        continue;
      }
      var text = GetString(entry, "content") ?? GetString(entry, "title");
      if (string.IsNullOrWhiteSpace(text))
      {
        continue;
      }
      var status = GetString(entry, "status");
      lines.Add(string.IsNullOrWhiteSpace(status) ? $"- {text}" : $"- [{status}] {text}");
    }

    return lines.Count > 0 ? string.Join('\n', lines) : null;
  }

  private static string? ExtractText(JsonElement update)
  {
    if (update.TryGetProperty("content", out var content) &&
      content.ValueKind == JsonValueKind.Object &&
      GetString(content, "type") == "text")
    {
      return GetString(content, "text");
    }
    return null;
  }

  private static PermissionRequest ParsePermission(JsonElement id, JsonElement parameters)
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

    var options = new List<PermissionOption>();
    if (parameters.ValueKind == JsonValueKind.Object &&
      parameters.TryGetProperty("options", out var array) &&
      array.ValueKind == JsonValueKind.Array)
    {
      foreach (var option in array.EnumerateArray())
      {
        if (option.ValueKind == JsonValueKind.Object)
        {
          var optionId = GetString(option, "optionId") ?? GetString(option, "id");
          if (optionId is not null)
          {
            options.Add(new PermissionOption(
              optionId,
              GetString(option, "name") ?? optionId,
              GetString(option, "kind") ?? ""));
          }
        }
      }
    }

    return new PermissionRequest(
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
