using System.IO.Pipes;
using System.Text.Json;
using GroupChAIt.Core.Protocol;

namespace GroupChAIt.Core.Transport;

public sealed class GroupChAItPipeClient : IAsyncDisposable
{
  private readonly NamedPipeClientStream _stream;
  private readonly SemaphoreSlim _writeGate = new(1, 1);

  private GroupChAItPipeClient(NamedPipeClientStream stream)
  {
    _stream = stream;
  }

  public static async Task<GroupChAItPipeClient> ConnectAsync(
    string pipeName,
    BridgeHandshake handshake,
    CancellationToken cancellationToken)
  {
    var stream = new NamedPipeClientStream(
      ".",
      PipeNameProvider.ResolveEndpoint(pipeName),
      PipeDirection.InOut,
      PipeOptions.Asynchronous);

    using var timeout =
      CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
    timeout.CancelAfter(TimeSpan.FromSeconds(5));

    try
    {
      await stream.ConnectAsync(timeout.Token);
      await PipeFrameCodec.WriteAsync(stream, handshake, timeout.Token);
      var result = await PipeFrameCodec.ReadAsync<BridgeHandshakeResult>(
        stream,
        timeout.Token);

      if (!result.Accepted)
      {
        stream.Dispose();
        throw new PipeProtocolException(
          result.ErrorCode ?? RoomErrorCodes.HostUnavailable,
          result.Message ?? "The GroupChAIt host rejected the connection.");
      }

      return new GroupChAItPipeClient(stream);
    }
    catch
    {
      stream.Dispose();
      throw;
    }
  }

  public async Task<PipeCommandResult> SendAsync<TPayload>(
    string name,
    TPayload payload,
    CancellationToken cancellationToken)
  {
    await _writeGate.WaitAsync(cancellationToken);

    try
    {
      var command = new PipeCommand(
        Guid.NewGuid().ToString("N"),
        name,
        JsonSerializer.SerializeToElement(payload, JsonSerializerOptions.Web));
      await PipeFrameCodec.WriteAsync(_stream, command, cancellationToken);
      var response = await PipeFrameCodec.ReadAsync<PipeCommandResult>(
        _stream,
        cancellationToken);

      if (!string.Equals(response.RequestId, command.RequestId, StringComparison.Ordinal))
      {
        throw new PipeProtocolException(
          RoomErrorCodes.InvalidArgument,
          "The host response did not match the request.");
      }

      return response;
    }
    finally
    {
      _writeGate.Release();
    }
  }

  public ValueTask DisposeAsync()
  {
    _writeGate.Dispose();
    _stream.Dispose();
    return ValueTask.CompletedTask;
  }
}
