using System.Net.Http.Json;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using GroupChAIt.Core.Acp;
using GroupChAIt.Core.Profiles;
using GroupChAIt.Core.Protocol;
using GroupChAIt.Core.Rooms;
using GroupChAIt.Core.Transport;
using Quixote.Host;
using Quixote.ProductTesting;
using Quixote.Engine;

namespace Quixote.Tests;

public sealed class GoldenMessageScenarioTests
{
  [Fact]
  public async Task HeadlessGoldenJourney_CompletesDeliveryAndWritesReport()
  {
    var scenario = new GoldenMessageScenario();
    var definition = scenario.Definition;
    var report = new ProductTestReportBuilder(
      definition,
      build: Environment.GetEnvironmentVariable("GITHUB_SHA") ?? "local-release");
    var fixture = ProductTestFixtures.GoldenMessage;
    GoldenMessageReplay? replay = null;

    var options = QuixoteHostOptions.CreateIsolated(requireWebUi: false);
    var root = options.AgentEngineDataDirectory;
    options = options with
    {
      AcpSessionRunnerFactory = replay = new GoldenMessageReplay(
        fixture,
        root,
        options.PipeName)
    };

    ProductTestReport? completedReport = null;
    QuixoteHostSession? session = null;
    var status = ProductTestStatus.Passed;
    var actualCapabilities = EngineCapabilities.None;
    Exception? scenarioError = null;
    var reportPath = GetReportPath(report.RunId);
    try
    {
      session = await QuixoteHostSession.StartAsync(options);
      using var http = new HttpClient
      {
        BaseAddress = new Uri(session.WebUiUrl),
        Timeout = definition.Timeout
      };

      var leadFraming = new
      {
        systemPrompt = "You are Quixote, the deterministic test lead.",
        role = "Lead",
        instructions = "Complete the replay exactly once."
      };
      var putFraming = await http.PutAsJsonAsync("/api/framing/lead", leadFraming);
      putFraming.EnsureSuccessStatusCode();
      var framingPrompt = string.Join(
        "\n",
        leadFraming.systemPrompt,
        $"Role: {leadFraming.role}",
        $"Instructions: {leadFraming.instructions}");
      replay.SetWakePrompt($"{framingPrompt}\n\n{RoomWakeCoordinator.WakePrompt}");

      using var created = await http.PostAsJsonAsync(
        "/api/agents",
        new
        {
          name = "ReplayWorker",
          workingDirectory = root,
          provider = (string?)null,
          model = (string?)null,
          framing = (object?)null,
        });
      Assert.True(created.IsSuccessStatusCode, await created.Content.ReadAsStringAsync());
      using var initialState = JsonDocument.Parse(
        await http.GetStringAsync("/api/state"));
      var agent = initialState.RootElement
        .GetProperty("agents")
        .EnumerateArray()
        .Single(item => item.GetProperty("role").GetString() == "worker");
      var agentId = agent.GetProperty("id").GetString()!;
      actualCapabilities = ParseCapabilities(
        initialState.RootElement.GetProperty("capabilityNames"));
      var run = new ProductScenarioRun(definition, actualCapabilities, report);
      Assert.True(run.CanRun);
      report.AddEvent(
        "quixote",
        "host-ready",
        $"agent={agentId};engine=groupchait");

      using var sse = await http.GetStreamAsync("/api/events");
      using var reader = new StreamReader(sse);

      var startAt = DateTimeOffset.UtcNow;
      var sent = await http.PostAsJsonAsync(
        "/api/room/messages",
        new
        {
          agentIds = new[] { agentId },
          text = fixture.Prompt
        });
      sent.EnsureSuccessStatusCode();
      using var message = JsonDocument.Parse(
        await sent.Content.ReadAsStringAsync());
      var deliveryId = message.RootElement
        .GetProperty("deliveries")[0]
        .GetProperty("id")
        .GetString()!;
      report.AddEvent(
        "quixote",
        "message-sent",
        $"delivery={deliveryId}");
      Assert.Equal(
        1,
        message.RootElement.GetProperty("deliveries").GetArrayLength());

      await replay.WaitForJoinAsync(definition.Timeout);
      report.AddStep(
        "cold-start-agent",
        ProductTestStatus.Passed,
        startAt,
        DateTimeOffset.UtcNow - startAt);

      var sseTrace = await ReadUntilAcpAsync(
        reader,
        definition.Timeout);
      Assert.Contains("\"kind\":\"PendingUpdated\"", sseTrace, StringComparison.Ordinal);
      report.AddEvent("sse", "acp", sseTrace.Trim());

      await scenario.ExecuteAsync(replay, run, CancellationToken.None);
      var delivery = await http.GetFromJsonAsync<JsonElement>(
        $"/api/deliveries/{Uri.EscapeDataString(agentId)}/{Uri.EscapeDataString(deliveryId)}");
      Assert.Equal("Completed", delivery.GetProperty("status").GetString());
      Assert.Equal(
        fixture.ExpectedAnswer,
        delivery.GetProperty("answer").GetString());
      foreach (var item in replay.Trace)
      {
        report.AddEvent("acp-replay", item.Kind, item.Detail);
      }
      report.AddStep(
        "send-and-complete",
        ProductTestStatus.Passed,
        startAt,
        DateTimeOffset.UtcNow - startAt);
    }
    catch (Exception error)
    {
      status = ProductTestStatus.Failed;
      scenarioError = error;
      report.AddError("golden-scenario", error);
      session?.PreserveEvidence();
      if (session is null && error is QuixoteHostStartupException startupError)
      {
        report.SetTeardown(MapTeardown(startupError.TeardownReport));
      }
    }
    finally
    {
      if (session is not null)
      {
        var teardown = await session.StopAsync();
        report.SetTeardown(MapTeardown(teardown));
      }
      if (replay is not null)
      {
        await replay.DisposeAsync();
      }
      completedReport = report.Complete(
        status,
        actualCapabilities);
      ProductTestReportJson.Validate(completedReport);
      await ProductTestReportJson.WriteAsync(reportPath, completedReport);
    }

    if (scenarioError is not null)
    {
      ExceptionDispatchInfo.Capture(scenarioError).Throw();
    }
    Assert.NotNull(completedReport);
    Assert.True(File.Exists(reportPath));
    Assert.Equal(
      completedReport.Scenario.Id,
      ProductTestReportJson.Deserialize(
        await File.ReadAllTextAsync(reportPath)).Scenario.Id);
    Assert.Empty(completedReport.Errors);
  }

  private static EngineCapabilities ParseCapabilities(JsonElement names)
  {
    var result = EngineCapabilities.None;
    foreach (var name in names.EnumerateArray())
    {
      if (Enum.TryParse<EngineCapabilities>(name.GetString(), out var capability))
      {
        result |= capability;
      }
    }
    return result;
  }

  private static TeardownReport MapTeardown(
    QuixoteHostTeardownReport teardown) => new(
      teardown.Succeeded,
      teardown.LocalHostStopped,
      teardown.AgentEngineStopped,
      teardown.LeakedResources.All(item =>
        !item.Contains("pipe", StringComparison.OrdinalIgnoreCase)),
      teardown.LockFileReleased,
      teardown.TempDirectoryRemoved,
      teardown.TempDirectoryPreserved,
      teardown.LeakedResources.All(item =>
        !item.StartsWith("process:", StringComparison.OrdinalIgnoreCase)),
      teardown.TerminatedChildProcessCount,
      teardown.LeakedResources,
      teardown.Errors);

  private static async Task<string> ReadUntilAcpAsync(
    StreamReader reader,
    TimeSpan timeout)
  {
    var text = new StringBuilder();
    while (true)
    {
      var line = await reader.ReadLineAsync().WaitAsync(timeout);
      if (line is null)
      {
        throw new InvalidOperationException("SSE stream ended before an ACP event.");
      }
      text.AppendLine(line);
      if (text.ToString().Contains("\"kind\":\"PendingUpdated\"", StringComparison.Ordinal))
      {
        return text.ToString();
      }
    }
  }

  private static string GetReportPath(string runId)
  {
    var root = Environment.GetEnvironmentVariable("QUIXOTE_TEST_REPORT_DIR")
      ?? Path.Combine(
        Directory.GetCurrentDirectory(),
        "TestResults",
        "product-testing");
    return Path.Combine(root, runId, "test-report.json");
  }
}

internal sealed class GoldenMessageScenario :
  IProductScenario<GoldenMessageReplay>
{
  public ProductScenarioDefinition Definition { get; } =
    ProductScenarioDefinition.Create(
      "golden-send-message-and-reply",
      "Send a message and verify the reply",
      ScenarioTier.Headless,
      ScenarioExecutionMode.Deterministic,
      EngineCapabilities.Messaging |
        EngineCapabilities.DeliveryTracking |
        EngineCapabilities.RoomControl |
        EngineCapabilities.LiveEvents |
        EngineCapabilities.AgentLifecycle,
      EngineCapabilities.None,
      TimeSpan.FromSeconds(30));

  public async Task ExecuteAsync(
    GoldenMessageReplay driver,
    ProductScenarioRun run,
    CancellationToken cancellationToken)
  {
    var startedAt = DateTimeOffset.UtcNow;
    await driver.WaitForCompletionAsync(Definition.Timeout, cancellationToken);
    driver.AssertComplete();
    run.Report.AddStep(
      "replay-complete",
      ProductTestStatus.Passed,
      startedAt,
      DateTimeOffset.UtcNow - startedAt);
  }
}

internal sealed class GoldenMessageReplay :
  IAcpSessionRunnerFactory,
  IAsyncDisposable
{
  private readonly SyntheticProductFixture _fixture;
  private readonly string _databasePath;
  private readonly string _pipeName;
  private readonly string _cwd;
  private AcpReplaySessionRunnerFactory? _factory;
  private GroupChAItPipeClient? _pipe;
  private readonly TaskCompletionSource _joined =
    new(TaskCreationOptions.RunContinuationsAsynchronously);
  private readonly TaskCompletionSource _completed =
    new(TaskCreationOptions.RunContinuationsAsynchronously);
  private string _wakePrompt = RoomWakeCoordinator.WakePrompt;

  public GoldenMessageReplay(
    SyntheticProductFixture fixture,
    string dataDirectory,
    string pipeName)
  {
    _fixture = fixture;
    _databasePath = Path.Combine(dataDirectory, "room.db");
    _pipeName = pipeName;
    _cwd = dataDirectory;
  }

  public IReadOnlyList<AcpReplayTraceEntry> Trace =>
    _factory?.Runners.SelectMany(runner => runner.Trace).ToArray() ?? [];

  public void SetWakePrompt(string prompt) => _wakePrompt = prompt;

  public IAcpSessionRunner Create(AcpSessionLaunch launch)
  {
    _factory = new AcpReplaySessionRunnerFactory(
      _ => CreateTranscript(launch),
      ExecuteToolAsync);
    return _factory.Create(launch);
  }

  public Task WaitForJoinAsync(
    TimeSpan timeout,
    CancellationToken cancellationToken = default) =>
    _joined.Task.WaitAsync(timeout, cancellationToken);

  public Task WaitForCompletionAsync(
    TimeSpan timeout,
    CancellationToken cancellationToken = default) =>
    _completed.Task.WaitAsync(timeout, cancellationToken);

  public void AssertComplete() => _factory?.AssertComplete();

  public async ValueTask DisposeAsync()
  {
    if (_pipe is not null)
    {
      await _pipe.DisposeAsync();
      _pipe = null;
    }
  }

  private AcpReplayTranscript CreateTranscript(AcpSessionLaunch launch) => new(
    launch.ProfileId,
    _fixture.SessionId,
    [.. _fixture.ReplayTurns.Select(turn => new AcpReplayTurn(
      turn.PromptKind == ReplayPromptKind.Join
        ? turn.ExpectedPrompt.Replace("{cwd}", launch.Cwd, StringComparison.Ordinal)
        : _wakePrompt,
      [.. turn.Events.Select(MapEvent)]))]);

  private static AcpReplayEvent MapEvent(ReplayEventFixture item) =>
    item.Kind switch
    {
      ReplayEventKind.Session => new AcpReplaySessionEvent(item.Detail),
      ReplayEventKind.MessageChunk => new AcpReplayMessageChunk(item.Detail),
      ReplayEventKind.ToolUpdate => new AcpReplayToolUpdate(
        item.ToolCallId ?? throw new InvalidOperationException("Tool call ID is required."),
        item.Detail,
        item.Status ?? throw new InvalidOperationException("Tool status is required.")),
      ReplayEventKind.ToolInvocation => new AcpReplayToolInvocation(
        item.ToolCallId ?? throw new InvalidOperationException("Tool call ID is required."),
        item.Detail),
      _ => throw new ArgumentOutOfRangeException(nameof(item))
    };

  private async Task ExecuteToolAsync(
    string profileId,
    AcpReplayToolInvocation invocation,
    CancellationToken cancellationToken)
  {
    try
    {
      await EnsurePipeAsync(profileId, cancellationToken);
      if (invocation.Operation == "join")
      {
        var joined = await _pipe!.SendAsync(
          RoomToolNames.Command,
          new { input = "/join", cwd = _cwd },
          cancellationToken);
        if (!joined.Succeeded)
        {
          throw new InvalidOperationException("Replay could not join the room.");
        }
        _joined.TrySetResult();
        return;
      }

      if (invocation.Operation != "complete-delivery")
      {
        throw new InvalidOperationException(
          $"Unexpected replay tool '{invocation.Operation}'.");
      }

      var read = await _pipe!.SendAsync(
        RoomToolNames.Command,
        new { input = "/read" },
        cancellationToken);
      var eventId = read.Payload!.Value.GetProperty("events").EnumerateArray()
        .Concat(read.Payload.Value.GetProperty("pending").EnumerateArray())
        .Where(item =>
          item.GetProperty("kind").GetString() == RoomEventKinds.Message &&
          item.GetProperty("authorProfileId").ValueKind != JsonValueKind.String)
        .Select(item => item.GetProperty("eventId").GetString())
        .LastOrDefault()
        ?? throw new InvalidOperationException("Replay did not receive a room event.");
      var ack = await _pipe.SendAsync(
        RoomToolNames.Command,
        new { input = $"/ack {eventId}" },
        cancellationToken);
      if (!ack.Succeeded)
      {
        throw new InvalidOperationException("Replay could not acknowledge the event.");
      }
      var reply = await _pipe.SendAsync(
        RoomToolNames.Command,
        new
        {
          input = _fixture.ExpectedAnswer,
          replyToEventId = eventId,
          clientMessageId = "replay-answer"
        },
        cancellationToken);
      if (!reply.Succeeded)
      {
        throw new InvalidOperationException("Replay could not post the answer.");
      }
      _completed.TrySetResult();
    }
    catch (Exception error)
    {
      if (invocation.Operation == "join")
      {
        _joined.TrySetException(error);
      }
      else
      {
        _completed.TrySetException(error);
      }
      throw;
    }
  }

  private async Task EnsurePipeAsync(
    string profileId,
    CancellationToken cancellationToken)
  {
    if (_pipe is not null)
    {
      return;
    }

    var profiles = new SqliteProfileRepository(_databasePath);
    await profiles.InitializeAsync(cancellationToken);
    var token = await profiles.RegenerateTokenAsync(profileId, cancellationToken)
      ?? throw new InvalidOperationException("Replay profile was not found.");
    _pipe = await GroupChAItPipeClient.ConnectAsync(
      _pipeName,
      new BridgeHandshake(
        GroupChAItProtocol.Version,
        "copilot-cli",
        "1.0.0",
        null,
        token),
      cancellationToken);
  }

}
