using System.Reflection;
using System.Text.Json;
using GroupChAIt.Core.Protocol;
using GroupChAIt.Core.Transport;
using GroupChAIt.McpBridge;
using GroupChAIt.McpBridge.Adapters;
using ModelContextProtocol.Server;

namespace GroupChAIt.Tests;

public sealed class McpBridgeTests
{
  [Fact]
  public void Bridge_exposes_one_unified_room_tool_with_no_subagent_rule()
  {
    var methods = typeof(GroupChAItRoomTools)
      .GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly)
      .Where(method => method.GetCustomAttribute<McpServerToolAttribute>() is not null)
      .ToArray();

    var execute = Assert.Single(methods);
    Assert.Equal(
      RoomToolNames.Command,
      execute.GetCustomAttribute<McpServerToolAttribute>()?.Name);
    Assert.Contains(
      "Do not spawn subagents",
      execute.GetCustomAttribute<System.ComponentModel.DescriptionAttribute>()?.Description ?? "",
      StringComparison.Ordinal);
  }

  [Fact]
  public void Unified_tool_has_no_model_visible_token_argument()
  {
    var execute = typeof(GroupChAItRoomTools).GetMethod(
      nameof(GroupChAItRoomTools.Execute));

    var parameters = execute!.GetParameters().Select(parameter => parameter.Name);

    Assert.DoesNotContain("token", parameters);
    Assert.DoesNotContain("profileToken", parameters);
  }

  [Fact]
  public async Task Copilot_join_uses_the_environment_token_and_room_pipe()
  {
    var pipeName = $"groupchait-test-{Guid.NewGuid():N}";
    var receivedToken = "";
    var receivedClientKind = "";
    var receivedCwd = "";
    var host = new GroupChAItPipeHost(
      pipeName,
      new DelegateHandshakeValidator((handshake, _) =>
      {
        receivedToken = handshake.ProfileToken;
        receivedClientKind = handshake.ClientKind;
        return new BridgeHandshakeResult(true, "connection-1", null, null);
      }),
      new DelegateCommandHandler((_, command, _) =>
      {
        receivedCwd = command.Payload.GetProperty("cwd").GetString() ?? "";
        return new PipeCommandResult(
          command.RequestId,
          true,
          JsonSerializer.SerializeToElement(
            new
            {
              profile = new { id = "profile-1", name = "Architect" },
              headCursor = 0
            }),
          null,
          null);
      }));
    using var stop = new CancellationTokenSource();
    var hostTask = host.RunAsync(stop.Token);
    var environment = new Dictionary<string, string?>
    {
      [GroupChAItProtocol.ProfileTokenEnvironmentVariable] = "bridge-secret",
      [GroupChAItProtocol.PipeNameEnvironmentVariable] = pipeName,
      ["COPILOT_CLI_VERSION"] = "1.0.116"
    };
    var session = new BridgeSession(
      CliBridgeAdapterRegistry.CreateDefault(),
      name => environment.GetValueOrDefault(name));
    var tools = new GroupChAItRoomTools(session);

    var result = await tools.Execute(
      "/join ready",
      @"C:\src\GroupChAIt",
      cancellationToken: CancellationToken.None);

    stop.Cancel();
    await IgnoreCancellationAsync(hostTask);
    await host.StopAsync(CancellationToken.None);
    await session.DisposeAsync();

    Assert.False(result.IsError);
    Assert.Equal("bridge-secret", receivedToken);
    Assert.Equal(CopilotCliBridgeAdapter.ClientKind, receivedClientKind);
    Assert.Equal(@"C:\src\GroupChAIt", receivedCwd);
  }

  [Fact]
  public async Task Missing_token_is_reported_as_a_tool_error()
  {
    await using var session = new BridgeSession(
      CliBridgeAdapterRegistry.CreateDefault(),
      _ => null);
    var tools = new GroupChAItRoomTools(session);

    var result = await tools.Execute(
      "/join",
      @"C:\src\GroupChAIt",
      cancellationToken: CancellationToken.None);

    Assert.True(result.IsError);
    Assert.Contains(
      RoomErrorCodes.InvalidToken,
      result.Content[0].ToString(),
      StringComparison.Ordinal);
  }

  [Fact]
  public async Task Reconnect_replays_the_last_join_before_the_next_room_call()
  {
    var pipeName = $"groupchait-test-{Guid.NewGuid():N}";
    var environment = new Dictionary<string, string?>
    {
      [GroupChAItProtocol.ProfileTokenEnvironmentVariable] = "bridge-secret",
      [GroupChAItProtocol.PipeNameEnvironmentVariable] = pipeName
    };
    var joinCount = 0;
    var readCount = 0;

    using var firstStop = new CancellationTokenSource();
    var firstHost = CreateHost(
      pipeName,
      () => Interlocked.Increment(ref joinCount),
      () => readCount++);
    var firstHostTask = firstHost.RunAsync(firstStop.Token);
    await using var session = new BridgeSession(
      CliBridgeAdapterRegistry.CreateDefault(),
      name => environment.GetValueOrDefault(name));
    var tools = new GroupChAItRoomTools(session);

    var join = await tools.Execute(
      "/join",
      @"C:\src\reconnect",
      cancellationToken: CancellationToken.None);
    Assert.False(join.IsError);

    firstStop.Cancel();
    await IgnoreCancellationAsync(firstHostTask);
    await firstHost.StopAsync(CancellationToken.None);

    using var secondStop = new CancellationTokenSource();
    var secondHost = CreateHost(
      pipeName,
      () => Interlocked.Increment(ref joinCount),
      () => Interlocked.Increment(ref readCount));
    var secondHostTask = secondHost.RunAsync(secondStop.Token);

    var read = await tools.Execute(
      "/read",
      cancellationToken: CancellationToken.None);

    secondStop.Cancel();
    await IgnoreCancellationAsync(secondHostTask);
    await secondHost.StopAsync(CancellationToken.None);

    Assert.False(read.IsError);
    Assert.Equal(2, joinCount);
    Assert.Equal(1, readCount);
  }

  [Fact]
  public async Task Cancelled_call_drops_the_pipe_so_the_next_call_gets_its_own_response()
  {
    var pipeName = $"groupchait-test-{Guid.NewGuid():N}";
    var environment = new Dictionary<string, string?>
    {
      [GroupChAItProtocol.ProfileTokenEnvironmentVariable] = "bridge-secret",
      [GroupChAItProtocol.PipeNameEnvironmentVariable] = pipeName
    };
    var handshakes = 0;
    var joins = 0;
    var reads = 0;
    var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var host = new GroupChAItPipeHost(
      pipeName,
      new DelegateHandshakeValidator((_, _) =>
      {
        Interlocked.Increment(ref handshakes);
        return new BridgeHandshakeResult(true, Guid.NewGuid().ToString("N"), null, null);
      }),
      new AsyncCommandHandler(async (_, command, cancellationToken) =>
      {
        var input = command.Payload.GetProperty("input").GetString() ?? "";
        if (input.StartsWith("/join", StringComparison.Ordinal))
        {
          Interlocked.Increment(ref joins);
        }
        else if (Interlocked.Increment(ref reads) == 1)
        {
          started.SetResult();
          await Task.Delay(Timeout.Infinite, cancellationToken);
        }

        return new PipeCommandResult(
          command.RequestId,
          true,
          JsonSerializer.SerializeToElement(new { ok = true }),
          null,
          null);
      }));
    using var stop = new CancellationTokenSource();
    var hostTask = host.RunAsync(stop.Token);
    await using var session = new BridgeSession(
      CliBridgeAdapterRegistry.CreateDefault(),
      name => environment.GetValueOrDefault(name));
    var tools = new GroupChAItRoomTools(session);

    Assert.False((await tools.Execute("/join", @"C:\src\cancel", cancellationToken: CancellationToken.None)).IsError);

    using var cancel = new CancellationTokenSource();
    var pending = tools.Execute("/read", cancellationToken: cancel.Token);
    await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
    await cancel.CancelAsync();
    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);

    var next = await tools.Execute("/read", cancellationToken: CancellationToken.None);

    stop.Cancel();
    await IgnoreCancellationAsync(hostTask);
    await host.StopAsync(CancellationToken.None);

    Assert.False(next.IsError);
    Assert.Equal(2, handshakes);
    Assert.Equal(2, joins);
  }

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

  private sealed class DelegateHandshakeValidator(
    Func<BridgeHandshake, CancellationToken, BridgeHandshakeResult> validate)
    : IBridgeHandshakeValidator
  {
    public ValueTask<BridgeHandshakeResult> ValidateAsync(
      BridgeHandshake handshake,
      CancellationToken cancellationToken)
    {
      return ValueTask.FromResult(validate(handshake, cancellationToken));
    }
  }

  private sealed class AsyncCommandHandler(
    Func<PipeConnectionInfo, PipeCommand, CancellationToken, Task<PipeCommandResult>> handle)
    : IPipeCommandHandler
  {
    public async ValueTask<PipeCommandResult> HandleAsync(
      PipeConnectionInfo connection,
      PipeCommand command,
      CancellationToken cancellationToken)
    {
      return await handle(connection, command, cancellationToken);
    }
  }

  private sealed class DelegateCommandHandler(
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

  private static GroupChAItPipeHost CreateHost(
    string pipeName,
    Action onJoin,
    Action onRead)
  {
    return new GroupChAItPipeHost(
      pipeName,
      new DelegateHandshakeValidator((_, _) =>
        new BridgeHandshakeResult(true, Guid.NewGuid().ToString("N"), null, null)),
      new DelegateCommandHandler((_, command, _) =>
      {
        var inputText = command.Name == RoomToolNames.Command &&
          command.Payload.TryGetProperty("input", out var inputEl)
          ? inputEl.GetString() ?? ""
          : "";
        if (command.Name == RoomToolNames.Join ||
            inputText.StartsWith("/join", StringComparison.OrdinalIgnoreCase))
        {
          onJoin();
        }

        if (command.Name == RoomToolNames.Read ||
            inputText.StartsWith("/read", StringComparison.OrdinalIgnoreCase))
        {
          onRead();
        }

        return new PipeCommandResult(
          command.RequestId,
          true,
          JsonSerializer.SerializeToElement(new { ok = true }),
          null,
          null);
      }));
  }
}
