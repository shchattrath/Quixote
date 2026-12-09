using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Threading.Channels;
using GroupChAIt.Core.Protocol;

namespace GroupChAIt.Core.Transport;

/// <summary>Named-pipe server; each client must pass the handshake before commands are dispatched. Concurrent connections are capped by <c>_connectionSlots</c>.</summary>
public sealed class GroupChAItPipeHost(
  string pipeName,
  IBridgeHandshakeValidator handshakeValidator,
  IPipeCommandHandler commandHandler,
  Action<Exception>? connectionFault = null,
  IPipeConnectionObserver? connectionObserver = null)
{
  private readonly ConcurrentDictionary<Task, byte> _connections = new();
  private readonly SemaphoreSlim _connectionSlots = new(16, 16);
  private readonly string _resolvedPipeName = PipeNameProvider.ResolveEndpoint(pipeName);

  public async Task RunAsync(CancellationToken cancellationToken)
  {
    TryRemoveStaleUnixSocket(_resolvedPipeName);

    while (!cancellationToken.IsCancellationRequested)
    {
      await _connectionSlots.WaitAsync(cancellationToken);
      NamedPipeServerStream? server = null;

      try
      {
        server = CreateServer();
        await server.WaitForConnectionAsync(cancellationToken);
      }
      catch (Exception error)
      {
        server?.Dispose();
        _connectionSlots.Release();

        if (error is OperationCanceledException &&
            cancellationToken.IsCancellationRequested)
        {
          throw;
        }

        connectionFault?.Invoke(error);
        await Task.Delay(TimeSpan.FromMilliseconds(250), cancellationToken);
        continue;
      }

      var connection = HandleClientAsync(server, cancellationToken);
      _connections.TryAdd(connection, 0);
      // Completed connections are dropped so the set only holds live handlers.
      _ = connection.ContinueWith(
        static (task, state) =>
          ((ConcurrentDictionary<Task, byte>)state!).TryRemove(task, out _),
        _connections,
        CancellationToken.None,
        TaskContinuationOptions.ExecuteSynchronously,
        TaskScheduler.Default);
    }
  }

  public async Task StopAsync(CancellationToken cancellationToken)
  {
    var activeConnections = _connections.Keys.ToArray();
    if (activeConnections.Length > 0)
    {
      await Task.WhenAll(activeConnections).WaitAsync(cancellationToken);
    }
  }

  private NamedPipeServerStream CreateServer()
  {
    return new NamedPipeServerStream(
      _resolvedPipeName,
      PipeDirection.InOut,
      16,
      PipeTransmissionMode.Byte,
      PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
  }

  private static void TryRemoveStaleUnixSocket(string socketPath)
  {
    if (OperatingSystem.IsWindows() || !Path.Exists(socketPath))
    {
      return;
    }

    try
    {
      using var probe = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
      probe.Connect(new UnixDomainSocketEndPoint(socketPath));
    }
    catch (SocketException error) when (error.SocketErrorCode == SocketError.ConnectionRefused)
    {
      try
      {
        File.Delete(socketPath);
      }
      catch (IOException)
      {
      }
    }
    catch (SocketException)
    {
    }
  }

  private async Task HandleClientAsync(
    NamedPipeServerStream stream,
    CancellationToken cancellationToken)
  {
    PipeConnectionInfo? connection = null;

    try
    {
      using (stream)
      {
        using var helloTimeout =
          CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        helloTimeout.CancelAfter(TimeSpan.FromSeconds(5));

        var handshake = await PipeFrameCodec.ReadAsync<BridgeHandshake>(
          stream,
          helloTimeout.Token);
        var result = await ValidateHandshakeAsync(handshake, helloTimeout.Token);

        if (result.Accepted && !string.IsNullOrWhiteSpace(result.ConnectionId))
        {
          connection = new PipeConnectionInfo(
            result.ConnectionId,
            handshake.ClientKind,
            handshake.BridgeVersion,
            handshake.ClientVersion);
        }

        await PipeFrameCodec.WriteAsync(stream, result, helloTimeout.Token);

        if (connection is null)
        {
          return;
        }

        connectionObserver?.OnConnected(connection);

        // One reader loop owns all stream reads so EOF cancels an active waiting command on every OS
        // without competing readers stealing framed protocol bytes.
        using var clientGone =
          CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var incoming = Channel.CreateBounded<PipeReadItem>(new BoundedChannelOptions(4)
        {
          SingleReader = true,
          SingleWriter = true,
          FullMode = BoundedChannelFullMode.Wait
        });
        var readerTask = ReadCommandsAsync(stream, incoming.Writer, clientGone);

        try
        {
          await foreach (var item in incoming.Reader.ReadAllAsync(cancellationToken))
          {
            if (item.Error is not null)
            {
              await WriteFailureAsync(stream, string.Empty, item.Error, cancellationToken);
              // An invalid length leaves unread payload bytes, so the stream cannot be resynchronized.
              if (item.Error.ErrorCode == RoomErrorCodes.TooLarge)
              {
                return;
              }

              continue;
            }

            var command = item.Command!;
            try
            {
              PipeCommandResult response;
              try
              {
                response = await commandHandler.HandleAsync(
                  connection,
                  command,
                  clientGone.Token);
              }
              catch (OperationCanceledException) when (
                clientGone.IsCancellationRequested &&
                !cancellationToken.IsCancellationRequested)
              {
                // The bridge died mid-command; return so the profile is released immediately.
                return;
              }

              await PipeFrameCodec.WriteAsync(stream, response, cancellationToken);
            }
            catch (PipeProtocolException error)
            {
              await WriteFailureAsync(
                stream,
                command.RequestId,
                error,
                cancellationToken);
            }
          }
        }
        finally
        {
          clientGone.Cancel();
          stream.Dispose();
          await readerTask;
        }
      }
    }
    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
    {
    }
    catch (EndOfStreamException)
    {
    }
    catch (IOException) when (stream.IsConnected is false)
    {
    }
    catch (Exception error)
    {
      connectionFault?.Invoke(error);
    }
    finally
    {
      if (connection is not null)
      {
        connectionObserver?.OnDisconnected(connection);
      }

      _connectionSlots.Release();
    }
  }

  private static async Task ReadCommandsAsync(
    NamedPipeServerStream stream,
    ChannelWriter<PipeReadItem> writer,
    CancellationTokenSource clientGone)
  {
    var token = clientGone.Token;
    try
    {
      while (!token.IsCancellationRequested)
      {
        PipeCommand command;
        try
        {
          command = await PipeFrameCodec.ReadAsync<PipeCommand>(stream, token);
        }
        catch (PipeProtocolException error)
        {
          await writer.WriteAsync(new PipeReadItem(null, error), token);
          if (error.ErrorCode == RoomErrorCodes.TooLarge)
          {
            return;
          }

          continue;
        }

        await writer.WriteAsync(new PipeReadItem(command, null), token);
      }
    }
    catch (Exception error) when (
      error is EndOfStreamException or IOException or ObjectDisposedException)
    {
      clientGone.Cancel();
    }
    catch (OperationCanceledException)
    {
    }
    finally
    {
      writer.TryComplete();
    }
  }

  private readonly record struct PipeReadItem(PipeCommand? Command, PipeProtocolException? Error);

  private static Task WriteFailureAsync(
    Stream stream,
    string requestId,
    PipeProtocolException error,
    CancellationToken cancellationToken)
  {
    return PipeFrameCodec.WriteAsync(
      stream,
      new PipeCommandResult(requestId, false, null, error.ErrorCode, error.Message),
      cancellationToken);
  }

  private async ValueTask<BridgeHandshakeResult> ValidateHandshakeAsync(
    BridgeHandshake handshake,
    CancellationToken cancellationToken)
  {
    if (handshake.ProtocolVersion != GroupChAItProtocol.Version)
    {
      return new BridgeHandshakeResult(
        false,
        null,
        RoomErrorCodes.IncompatibleVersion,
        $"Expected protocol version {GroupChAItProtocol.Version}.");
    }

    return await handshakeValidator.ValidateAsync(handshake, cancellationToken);
  }
}
