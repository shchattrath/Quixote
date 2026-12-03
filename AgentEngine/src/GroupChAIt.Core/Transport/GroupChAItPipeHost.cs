using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text.Json;
using GroupChAIt.Core.Protocol;
using Microsoft.Win32.SafeHandles;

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

  public async Task RunAsync(CancellationToken cancellationToken)
  {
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
      pipeName,
      PipeDirection.InOut,
      16,
      PipeTransmissionMode.Byte,
      PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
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

        while (!cancellationToken.IsCancellationRequested)
        {
          PipeCommand command;
          try
          {
            command = await PipeFrameCodec.ReadAsync<PipeCommand>(
              stream,
              cancellationToken);
          }
          catch (PipeProtocolException error)
          {
            await WriteFailureAsync(stream, string.Empty, error, cancellationToken);
            // An invalid length leaves unread payload bytes, so the stream cannot be resynchronized.
            if (error.ErrorCode == RoomErrorCodes.TooLarge)
            {
              return;
            }

            continue;
          }

          try
          {
            using var clientGone =
              CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var monitor = CancelWhenClientDisconnectsAsync(stream, clientGone);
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
            finally
            {
              clientGone.Cancel();
              await monitor;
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

  private static async Task CancelWhenClientDisconnectsAsync(
    NamedPipeServerStream stream,
    CancellationTokenSource clientGone)
  {
    if (!OperatingSystem.IsWindows())
    {
      return;
    }

    try
    {
      while (!clientGone.IsCancellationRequested)
      {
        if (IsClientBroken(stream))
        {
          clientGone.Cancel();
          return;
        }

        await Task.Delay(TimeSpan.FromMilliseconds(250), clientGone.Token);
      }
    }
    catch (OperationCanceledException)
    {
    }
    catch (ObjectDisposedException)
    {
    }
  }

  // PeekNamedPipe reads nothing, so it can probe a quiet pipe for a closed client.
  private static bool IsClientBroken(NamedPipeServerStream stream)
  {
    return !PeekNamedPipe(
        stream.SafePipeHandle,
        IntPtr.Zero,
        0,
        IntPtr.Zero,
        out _,
        IntPtr.Zero) &&
      Marshal.GetLastWin32Error() == ErrorBrokenPipe;
  }

  private const int ErrorBrokenPipe = 109;

  [DllImport("kernel32.dll", SetLastError = true)]
  [return: MarshalAs(UnmanagedType.Bool)]
  private static extern bool PeekNamedPipe(
    SafePipeHandle hNamedPipe,
    IntPtr lpBuffer,
    uint nBufferSize,
    IntPtr lpBytesRead,
    out uint lpTotalBytesAvail,
    IntPtr lpBytesLeftThisMessage);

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
