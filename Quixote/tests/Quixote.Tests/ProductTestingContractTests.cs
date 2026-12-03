using Quixote.Engine;
using Quixote.ProductTesting;

namespace Quixote.Tests;

public sealed class ProductTestingContractTests
{
  [Fact]
  public void ScenarioDefinition_RejectsInvalidRequiredFields()
  {
    Assert.Throws<ArgumentException>(() => ProductScenarioDefinition.Create(
      "",
      "Scenario",
      ScenarioTier.Headless,
      ScenarioExecutionMode.Deterministic,
      EngineCapabilities.Messaging,
      EngineCapabilities.None,
      TimeSpan.FromSeconds(1)));
    Assert.Throws<ArgumentOutOfRangeException>(() => ProductScenarioDefinition.Create(
      "scenario",
      "Scenario",
      ScenarioTier.Headless,
      ScenarioExecutionMode.Deterministic,
      EngineCapabilities.Messaging,
      EngineCapabilities.None,
      TimeSpan.Zero));
  }

  [Fact]
  public void Report_SerializesDeserializesAndRedactsSensitiveValues()
  {
    var definition = CreateDefinition();
    var startedAt = DateTimeOffset.Parse("2026-01-01T00:00:00Z");
    var builder = new ProductTestReportBuilder(
      definition,
      build: "commit-sha",
      startedAt,
      runId: "run-123");
    builder.AddStep(
      "send-message",
      ProductTestStatus.Passed,
      startedAt,
      TimeSpan.FromMilliseconds(25));
    builder.AddEvent("http", "send.accepted", "secret-token");
    builder.AddArtifact("trace", "artifacts/trace.zip", "application/zip");
    builder.SetTeardown(CreateTeardown());

    var report = builder.Complete(
      ProductTestStatus.Passed,
      EngineCapabilities.Messaging |
        EngineCapabilities.DeliveryTracking |
        EngineCapabilities.LiveEvents,
      startedAt.AddSeconds(2));
    var json = ProductTestReportJson.Serialize(report, ["secret-token"]);
    var roundTrip = ProductTestReportJson.Deserialize(json);

    Assert.DoesNotContain("secret-token", json, StringComparison.Ordinal);
    Assert.Contains("[REDACTED]", json, StringComparison.Ordinal);
    Assert.Equal(ProductTestReportJson.SchemaVersion, roundTrip.SchemaVersion);
    Assert.Equal(report.RunId, roundTrip.RunId);
    Assert.Equal(report.Status, roundTrip.Status);
    Assert.Equal("[REDACTED]", roundTrip.Events.Single().Detail);
    Assert.True(roundTrip.Teardown.Succeeded);
  }

  [Fact]
  public void ReportExample_UsesSupportedSchemaAndRequiredEvidence()
  {
    var path = Path.Combine(
      AppContext.BaseDirectory,
      "TestData",
      "test-report.v1.json");
    var report = ProductTestReportJson.Deserialize(File.ReadAllText(path));

    Assert.Equal(ProductTestReportJson.SchemaVersion, report.SchemaVersion);
    Assert.Equal(ProductTestStatus.Passed, report.Status);
    Assert.True(report.Teardown.Succeeded);
    Assert.Equal(
      ["Messaging", "DeliveryTracking", "LiveEvents"],
      report.Capabilities.Actual);
  }

  [Fact]
  public void ReportBuilder_RecordsMissingCapabilityAsExplicitSkipCandidate()
  {
    var definition = CreateDefinition();
    var builder = new ProductTestReportBuilder(definition, runId: "run-skip");
    var run = new ProductScenarioRun(
      definition,
      EngineCapabilities.Messaging,
      builder);

    Assert.False(run.CanRun);
    Assert.Equal(
      EngineCapabilities.DeliveryTracking | EngineCapabilities.LiveEvents,
      run.MissingCapabilities);

    foreach (var capability in CapabilityNames.Expand(run.MissingCapabilities))
    {
      builder.SkipCapability(capability, "not advertised by the test host");
    }
    builder.SetTeardown(CreateTeardown());
    var report = builder.Complete(
      ProductTestStatus.Skipped,
      run.ActualCapabilities);

    Assert.Equal(2, report.Capabilities.Skipped.Count);
  }

  [Fact]
  public void GoldenFixture_UsesStableSyntheticIdsAndStrictReplaySequence()
  {
    var fixture = ProductTestFixtures.GoldenMessage;

    Assert.Same(fixture, ProductTestFixtures.GoldenMessage);
    Assert.Equal("1", fixture.Version);
    Assert.Equal("00000000-0000-4000-8000-000000000001", fixture.AgentId);
    Assert.Equal(
      [ReplayPromptKind.Join, ReplayPromptKind.Wake],
      fixture.ReplayTurns.Select(turn => turn.PromptKind));
    Assert.All(
      fixture.ReplayTurns.SelectMany(turn => turn.Events),
      replayEvent => Assert.False(string.IsNullOrWhiteSpace(replayEvent.Detail)));
    Assert.Equal(
      ["join", "complete-delivery"],
      fixture.ReplayTurns
        .SelectMany(turn => turn.Events)
        .Where(item => item.Kind == ReplayEventKind.ToolInvocation)
        .Select(item => item.Detail));
  }

  [Fact]
  public void ReportBuilder_RejectsPathsOutsideArtifactDirectory()
  {
    var builder = new ProductTestReportBuilder(CreateDefinition());

    Assert.Throws<ArgumentException>(() => builder.AddArtifact(
      "trace",
      Path.Combine("..", "trace.zip")));
  }

  private static ProductScenarioDefinition CreateDefinition() =>
    ProductScenarioDefinition.Create(
      "send-message-and-verify-reply",
      "Send message and verify reply",
      ScenarioTier.Headless,
      ScenarioExecutionMode.Deterministic,
      EngineCapabilities.Messaging |
        EngineCapabilities.DeliveryTracking |
        EngineCapabilities.LiveEvents,
      EngineCapabilities.None,
      TimeSpan.FromSeconds(10));

  private static TeardownReport CreateTeardown() =>
    new(
      Succeeded: true,
      LocalHostStopped: true,
      AgentEngineStopped: true,
      NamedPipeClosed: true,
      LockFileReleased: true,
      TempDirectoryRemoved: true,
      TempDirectoryPreserved: false,
      ChildProcessesStopped: true,
      TerminatedChildProcessCount: 0,
      LeakedResources: [],
      Errors: []);
}
