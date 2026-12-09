using System.Buffers.Binary;
using System.Text.Json;
using GroupChAIt.Core.Protocol;
using GroupChAIt.Core.Transport;

namespace GroupChAIt.Tests;

public sealed class PipeTransportTests
{
  [Fact]
  public async Task Authenticated_handshake_opens_a_command_channel()
  {
    var pipeName = $"groupchait-test-{Guid.NewGuid():N}";
    var handledCommand = false;
    var host = new GroupChAItPipeHost(
      pipeName,
      new TestHandshakeValidator(expectedToken: "expected-token"),
      new DelegatePipeCommandHandler((_, command, _) =>
      {
        handledCommand = command.Name == "probe";
        return new PipeCommandResult(
          command.RequestId,
          true,
          JsonSerializer.SerializeToElement(new { value = "ok" }),
          null,
          null);
      }));
    using var stop = new CancellationTokenSource();
    var hostTask = host.RunAsync(stop.Token);

    await using var client = await GroupChAItPipeClient.ConnectAsync(
      pipeName,
      CreateHandshake("expected-token"),
      CancellationToken.None);
    var result = await client.SendAsync(
      "probe",
      new { cwd = @"C:\src\example" },
      CancellationToken.None);

    stop.Cancel();
    await IgnoreCancellationAsync(hostTask);
    await host.StopAsync(CancellationToken.None);

    Assert.True(result.Succeeded);
    Assert.True(handledCommand);
  }

  [Fact]
  public async Task Invalid_token_is_rejected_without_opening_a_command_channel()
  {
    var pipeName = $"groupchait-test-{Guid.NewGuid():N}";
    var host = new GroupChAItPipeHost(
      pipeName,
      new TestHandshakeValidator(expectedToken: "expected-token"),
      new DelegatePipeCommandHandler((_, _, _) =>
        throw new InvalidOperationException("A rejected client reached the handler.")));
    using var stop = new CancellationTokenSource();
    var hostTask = host.RunAsync(stop.Token);

    var error = await Assert.ThrowsAsync<PipeProtocolException>(() =>
      GroupChAItPipeClient.ConnectAsync(
        pipeName,
        CreateHandshake("wrong-token"),
        CancellationToken.None));

    stop.Cancel();
    await IgnoreCancellationAsync(hostTask);

    Assert.Equal(RoomErrorCodes.InvalidToken, error.ErrorCode);
  }

  [Fact]
  public async Task Protocol_mismatch_is_rejected_by_the_host()
  {
    var pipeName = $"groupchait-test-{Guid.NewGuid():N}";
    var host = new GroupChAItPipeHost(
      pipeName,
      new TestHandshakeValidator(expectedToken: "expected-token"),
      new DelegatePipeCommandHandler((_, _, _) =>
        throw new InvalidOperationException("A mismatched client reached the handler.")));
    using var stop = new CancellationTokenSource();
    var hostTask = host.RunAsync(stop.Token);

    var handshake = CreateHandshake("expected-token") with { ProtocolVersion = 999 };
    var error = await Assert.ThrowsAsync<PipeProtocolException>(() =>
      GroupChAItPipeClient.ConnectAsync(
        pipeName,
        handshake,
        CancellationToken.None));

    stop.Cancel();
    await IgnoreCancellationAsync(hostTask);

    Assert.Equal(RoomErrorCodes.IncompatibleVersion, error.ErrorCode);
  }

  [Fact]
  public async Task Frame_codec_rejects_an_oversized_length_before_allocation()
  {
    await using var stream = new MemoryStream();
    var prefix = new byte[sizeof(int)];
    BinaryPrimitives.WriteInt32LittleEndian(
      prefix,
      GroupChAItProtocol.MaximumFrameBytes + 1);
    await stream.WriteAsync(prefix);
    stream.Position = 0;

    var error = await Assert.ThrowsAsync<PipeProtocolException>(() =>
      PipeFrameCodec.ReadAsync<PipeCommand>(
        stream,
        CancellationToken.None));

    Assert.Equal(RoomErrorCodes.TooLarge, error.ErrorCode);
    Assert.Equal(sizeof(int), stream.Position);
  }

  [Fact]
  public async Task Frame_codec_round_trips_payloads_above_the_old_64_KiB_limit()
  {
    await using var stream = new MemoryStream();
    var payload = JsonSerializer.SerializeToElement(new { text = new string('x', 200 * 1024) });

    await PipeFrameCodec.WriteAsync(
      stream,
      new PipeCommand("req", "probe", payload),
      CancellationToken.None);
    Assert.Equal(1024 * 1024, GroupChAItProtocol.MaximumFrameBytes);
    stream.Position = 0;
    var command = await PipeFrameCodec.ReadAsync<PipeCommand>(
      stream,
      CancellationToken.None);

    Assert.Equal(200 * 1024, command.Payload.GetProperty("text").GetString()!.Length);

    var oversized = JsonSerializer.SerializeToElement(
      new { text = new string('x', GroupChAItProtocol.MaximumFrameBytes) });
    var error = await Assert.ThrowsAsync<PipeProtocolException>(() =>
      PipeFrameCodec.WriteAsync(
        new MemoryStream(),
        new PipeCommand("req", "probe", oversized),
        CancellationToken.None));
    Assert.Equal(RoomErrorCodes.TooLarge, error.ErrorCode);
  }

  [Fact]
  public async Task Host_reports_protocol_errors_without_closing_the_connection()
  {
    var pipeName = $"groupchait-test-{Guid.NewGuid():N}";
    var calls = 0;
    var host = new GroupChAItPipeHost(
      pipeName,
      new TestHandshakeValidator(expectedToken: "expected-token"),
      new DelegatePipeCommandHandler((_, command, _) =>
      {
        if (calls++ == 0)
        {
          throw new PipeProtocolException(RoomErrorCodes.TooLarge, "too big");
        }

        return new PipeCommandResult(command.RequestId, true, null, null, null);
      }));
    using var stop = new CancellationTokenSource();
    var hostTask = host.RunAsync(stop.Token);

    await using var client = await GroupChAItPipeClient.ConnectAsync(
      pipeName,
      CreateHandshake("expected-token"),
      CancellationToken.None);
    var failed = await client.SendAsync("probe", new { }, CancellationToken.None);
    var next = await client.SendAsync("probe", new { }, CancellationToken.None);

    stop.Cancel();
    await IgnoreCancellationAsync(hostTask);
    await host.StopAsync(CancellationToken.None);

    Assert.False(failed.Succeeded);
    Assert.Equal(RoomErrorCodes.TooLarge, failed.ErrorCode);
    Assert.True(next.Succeeded);
  }

  [Fact]
  public async Task Client_rejects_a_response_for_a_different_request()
  {
    var pipeName = $"groupchait-test-{Guid.NewGuid():N}";
    var host = new GroupChAItPipeHost(
      pipeName,
      new TestHandshakeValidator(expectedToken: "expected-token"),
      new DelegatePipeCommandHandler((_, _, _) =>
        new PipeCommandResult("stale-request", true, null, null, null)));
    using var stop = new CancellationTokenSource();
    var hostTask = host.RunAsync(stop.Token);

    await using var client = await GroupChAItPipeClient.ConnectAsync(
      pipeName,
      CreateHandshake("expected-token"),
      CancellationToken.None);
    var error = await Assert.ThrowsAsync<PipeProtocolException>(() =>
      client.SendAsync("probe", new { }, CancellationToken.None));

    stop.Cancel();
    await IgnoreCancellationAsync(hostTask);
    await host.StopAsync(CancellationToken.None);

    Assert.Equal(RoomErrorCodes.InvalidArgument, error.ErrorCode);
  }

  [Fact]
  public async Task Dead_client_cancels_a_waiting_handler_and_releases_the_connection()
  {
    var pipeName = $"groupchait-test-{Guid.NewGuid():N}";
    var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var handlerCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var observer = new DisconnectObserver();
    var host = new GroupChAItPipeHost(
      pipeName,
      new TestHandshakeValidator(expectedToken: "expected-token"),
      new WaitingPipeCommandHandler(started, handlerCancelled),
      connectionObserver: observer);
    using var stop = new CancellationTokenSource();
    var hostTask = host.RunAsync(stop.Token);

    var client = await GroupChAItPipeClient.ConnectAsync(
      pipeName,
      CreateHandshake("expected-token"),
      CancellationToken.None);
    var pending = client.SendAsync("probe", new { }, CancellationToken.None);
    await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

    await client.DisposeAsync();
    await handlerCancelled.Task.WaitAsync(TimeSpan.FromSeconds(3));
    await observer.Disconnected.Task.WaitAsync(TimeSpan.FromSeconds(3));
    await Assert.ThrowsAnyAsync<Exception>(() => pending);

    stop.Cancel();
    await IgnoreCancellationAsync(hostTask);
    await host.StopAsync(CancellationToken.None);
  }

  [Fact]
  public void Pipe_name_hides_the_user_sid_and_is_stable()
  {
    var first = PipeNameProvider.CreateForUserSid("S-1-5-21-111-222-333-1001");
    var second = PipeNameProvider.CreateForUserSid("S-1-5-21-111-222-333-1001");

    Assert.Equal(first, second);
    Assert.StartsWith("groupchait-v1-", first, StringComparison.Ordinal);
    Assert.DoesNotContain("1001", first, StringComparison.Ordinal);
  }

  [Fact]
  public void Current_user_pipe_name_is_stable_and_resolves_short_unix_endpoint()
  {
    var first = PipeNameProvider.GetCurrentUserName();
    var second = PipeNameProvider.GetCurrentUserName();

    Assert.Equal(first, second);
    Assert.StartsWith("groupchait-v1-", first, StringComparison.Ordinal);

    var resolved = PipeNameProvider.ResolveEndpoint(first);
    if (!OperatingSystem.IsWindows())
    {
      Assert.True(Path.IsPathRooted(resolved));
      Assert.True(System.Text.Encoding.UTF8.GetByteCount(resolved) < 100);
      var dir = Path.GetDirectoryName(resolved)!;
      Assert.Equal(
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
        File.GetUnixFileMode(dir));

      var longResolved = PipeNameProvider.ResolveEndpoint("groupchait-very-long-" + new string('a', 90));
      Assert.True(System.Text.Encoding.UTF8.GetByteCount(longResolved) < 100);
    }
  }

  [Fact]
  public async Task Pipe_host_recovers_from_stale_unix_socket_file()
  {
    if (OperatingSystem.IsWindows())
    {
      return;
    }

    var pipeName = $"groupchait-stale-{Guid.NewGuid():N}";
    var endpoint = PipeNameProvider.ResolveEndpoint(pipeName);
    // Simulate a dead socket left behind by a crashed host (close FD without unlinking).
    var listener = new System.Net.Sockets.Socket(
      System.Net.Sockets.AddressFamily.Unix,
      System.Net.Sockets.SocketType.Stream,
      System.Net.Sockets.ProtocolType.Unspecified);
    listener.Bind(new System.Net.Sockets.UnixDomainSocketEndPoint(endpoint));
    listener.Listen(1);
    _ = CloseFd((int)listener.SafeHandle.DangerousGetHandle());
    listener.SafeHandle.SetHandleAsInvalid();
    Assert.True(Path.Exists(endpoint));

    var host = new GroupChAItPipeHost(
      pipeName,
      new TestHandshakeValidator(expectedToken: "expected-token"),
      new DelegatePipeCommandHandler((_, command, _) =>
        new PipeCommandResult(command.RequestId, true, null, null, null)));
    using var stop = new CancellationTokenSource();
    var hostTask = host.RunAsync(stop.Token);

    await using var client = await GroupChAItPipeClient.ConnectAsync(
      pipeName,
      CreateHandshake("expected-token"),
      CancellationToken.None);
    var result = await client.SendAsync("probe", new { }, CancellationToken.None);

    stop.Cancel();
    await IgnoreCancellationAsync(hostTask);
    await host.StopAsync(CancellationToken.None);

    Assert.True(result.Succeeded);
  }

  [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "close")]
  private static extern int CloseFd(int fd);

  private static BridgeHandshake CreateHandshake(string token)
  {
    return new BridgeHandshake(
      GroupChAItProtocol.Version,
      CopilotCliBridgeAdapterClientKind,
      "1.0.0",
      "1.0.116",
      token);
  }

  private const string CopilotCliBridgeAdapterClientKind = "copilot-cli";

  private static async Task IgnoreCancellationAsync(Task task)
  {
    try
    {
      await task;
    }
    catch (OperationCanceledException)
    {
    }
  }

  private sealed class TestHandshakeValidator(string expectedToken)
    : IBridgeHandshakeValidator
  {
    public ValueTask<BridgeHandshakeResult> ValidateAsync(
      BridgeHandshake handshake,
      CancellationToken cancellationToken)
    {
      cancellationToken.ThrowIfCancellationRequested();

      var result = string.Equals(
        handshake.ProfileToken,
        expectedToken,
        StringComparison.Ordinal)
        ? new BridgeHandshakeResult(true, Guid.NewGuid().ToString("N"), null, null)
        : new BridgeHandshakeResult(
          false,
          null,
          RoomErrorCodes.InvalidToken,
          "Invalid profile token.");

      return ValueTask.FromResult(result);
    }
  }

  private sealed class DisconnectObserver : IPipeConnectionObserver
  {
    public TaskCompletionSource Disconnected { get; } =
      new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void OnConnected(PipeConnectionInfo connection)
    {
    }

    public void OnDisconnected(PipeConnectionInfo connection)
    {
      Disconnected.TrySetResult();
    }
  }

  private sealed class WaitingPipeCommandHandler(
    TaskCompletionSource started,
    TaskCompletionSource cancelled)
    : IPipeCommandHandler
  {
    public async ValueTask<PipeCommandResult> HandleAsync(
      PipeConnectionInfo connection,
      PipeCommand command,
      CancellationToken cancellationToken)
    {
      started.TrySetResult();
      try
      {
        await Task.Delay(TimeSpan.FromSeconds(25), cancellationToken);
      }
      catch (OperationCanceledException)
      {
        cancelled.TrySetResult();
        throw;
      }

      return new PipeCommandResult(command.RequestId, true, null, null, null);
    }
  }

  private sealed class DelegatePipeCommandHandler(
    Func<PipeConnectionInfo, PipeCommand, CancellationToken, PipeCommandResult> handle)
    : IPipeCommandHandler
  {
    public ValueTask<PipeCommandResult> HandleAsync(
      PipeConnectionInfo connection,
      PipeCommand command,
      CancellationToken cancellationToken)
    {
      return ValueTask.FromResult(handle(connection, command, cancellationToken));
    }
  }
}
