using System.Reflection;
using System.Text.Json;
using GroupChAIt.Core.Protocol;
using GroupChAIt.Core.Transport;
using GroupChAIt.McpBridge.Adapters;
using ModelContextProtocol.Protocol;

namespace GroupChAIt.McpBridge;

/// <summary>
/// Per-bridge-process pipe session. The token comes only from the environment, never from tool
/// arguments. The pipe connects lazily; after a reconnect the last join is replayed, and
/// <c>_operationGate</c> serializes calls so replay and commands never interleave.
/// </summary>
public sealed class BridgeSession(
  CliBridgeAdapterRegistry adapterRegistry,
  Func<string, string?> getEnvironmentVariable)
  : IAsyncDisposable
{
  private readonly SemaphoreSlim _operationGate = new(1, 1);
  private GroupChAItPipeClient? _client;
  private string? _lastJoinCommand;
  private JsonElement? _lastJoinPayload;
  private BridgeConnectionSettings? _settings;

  public async Task<CallToolResult> InvokeAsync<TPayload>(
    string command,
    TPayload payload,
    CancellationToken cancellationToken)
  {
    await _operationGate.WaitAsync(cancellationToken);

    try
    {
      var pipePayload = JsonSerializer.SerializeToElement(payload);

      for (var attempt = 0; attempt < 2; attempt++)
      {
        try
        {
          var client = await EnsureClientAsync(cancellationToken);
          var result = await client.SendAsync(
            command,
            pipePayload,
            cancellationToken);

          if (IsClosedConnection(result))
          {
            await CloseClientAsync();
            if (attempt == 0)
            {
              continue;
            }
          }

          if (result.Succeeded && IsJoinCall(command, pipePayload))
          {
            _lastJoinCommand = command;
            _lastJoinPayload = pipePayload.Clone();
          }

          return ToMcpResult(result);
        }
        catch (PipeProtocolException error)
        {
          return Error(error.ErrorCode, error.Message);
        }
        catch (InvalidOperationException error)
          when (error.Message.Contains(
            GroupChAItProtocol.ProfileTokenEnvironmentVariable,
            StringComparison.Ordinal))
        {
          return Error(RoomErrorCodes.InvalidToken, error.Message);
        }
        catch (InvalidOperationException error)
          when (error.Message.Contains("Unsupported", StringComparison.Ordinal))
        {
          return Error(RoomErrorCodes.UnsupportedClient, error.Message);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
          // The abandoned request's response is still in flight; drop the pipe so it cannot be read as the next reply.
          await CloseClientAsync();
          throw;
        }
        catch (Exception error) when (IsReconnectable(error))
        {
          await CloseClientAsync();
          if (attempt == 1)
          {
            return Error(RoomErrorCodes.HostUnavailable, error.Message);
          }
        }
      }

      return Error(
        RoomErrorCodes.HostUnavailable,
        "The GroupChAIt host could not be reached.");
    }
    finally
    {
      _operationGate.Release();
    }
  }

  public async ValueTask DisposeAsync()
  {
    await _operationGate.WaitAsync();
    try
    {
      await CloseClientAsync();
    }
    finally
    {
      _operationGate.Release();
      _operationGate.Dispose();
    }
  }

  private async Task<GroupChAItPipeClient> EnsureClientAsync(
    CancellationToken cancellationToken)
  {
    if (_client is not null)
    {
      return _client;
    }

    _settings ??= adapterRegistry
      .Resolve(getEnvironmentVariable)
      .ReadConnectionSettings(
        getEnvironmentVariable,
        GetBridgeVersion());

    var pipeName = string.IsNullOrWhiteSpace(_settings.PipeNameOverride)
      ? PipeNameProvider.GetCurrentUserName()
      : _settings.PipeNameOverride;

    var client = await GroupChAItPipeClient.ConnectAsync(
      pipeName,
      new BridgeHandshake(
        GroupChAItProtocol.Version,
        _settings.ClientKind,
        _settings.BridgeVersion,
        _settings.ClientVersion,
        _settings.ProfileToken),
      cancellationToken);

    _client = client;

    if (_lastJoinPayload is JsonElement joinPayload &&
        _lastJoinCommand is not null)
    {
      var rejoin = await client.SendAsync(
        _lastJoinCommand,
        joinPayload,
        cancellationToken);

      if (!rejoin.Succeeded)
      {
        await CloseClientAsync();
        throw new PipeProtocolException(
          rejoin.ErrorCode ?? RoomErrorCodes.NotJoined,
          rejoin.Message ?? "The bridge could not restore its room identity.");
      }
    }

    return client;
  }

  private static bool IsJoinCall(string command, JsonElement payload)
  {
    if (string.Equals(command, RoomToolNames.Join, StringComparison.Ordinal))
    {
      return true;
    }

    if (string.Equals(command, RoomToolNames.Command, StringComparison.Ordinal) &&
        payload.TryGetProperty("input", out var inputElement) &&
        inputElement.ValueKind == JsonValueKind.String)
    {
      var trimmed = inputElement.GetString()?.Trim();
      return trimmed is not null &&
        (trimmed.Equals("/join", StringComparison.OrdinalIgnoreCase) ||
         trimmed.StartsWith("/join ", StringComparison.OrdinalIgnoreCase));
    }

    return false;
  }

  private static bool IsClosedConnection(PipeCommandResult result)
  {
    return !result.Succeeded &&
      string.Equals(
        result.ErrorCode,
        RoomErrorCodes.EpochClosed,
        StringComparison.Ordinal);
  }

  private static bool IsReconnectable(Exception error)
  {
    return error is IOException
      or EndOfStreamException
      or TimeoutException
      or OperationCanceledException;
  }

  private async ValueTask CloseClientAsync()
  {
    if (_client is null)
    {
      return;
    }

    var client = _client;
    _client = null;
    await client.DisposeAsync();
  }

  private static CallToolResult ToMcpResult(PipeCommandResult result)
  {
    if (!result.Succeeded)
    {
      return Error(
        result.ErrorCode ?? "ROOM_ERROR",
        result.Message ?? "The GroupChAIt room rejected the request.");
    }

    var payload = result.Payload;
    var structured = JsonSerializer.SerializeToElement(new
    {
      succeeded = true,
      requestId = result.RequestId,
      result = payload
    });

    return new CallToolResult
    {
      IsError = false,
      Content =
      [
        new TextContentBlock
        {
          Text = payload is JsonElement value
            ? value.GetRawText()
            : "{ \"succeeded\": true }"
        }
      ],
      StructuredContent = structured
    };
  }

  private static CallToolResult Error(string code, string message)
  {
    return new CallToolResult
    {
      IsError = true,
      Content = [new TextContentBlock { Text = $"{code}: {message}" }],
      StructuredContent = JsonSerializer.SerializeToElement(new
      {
        errorCode = code,
        message
      })
    };
  }

  private static string GetBridgeVersion()
  {
    return Assembly.GetExecutingAssembly()
      .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
      ?.InformationalVersion
      ?? "0.0.0";
  }
}
