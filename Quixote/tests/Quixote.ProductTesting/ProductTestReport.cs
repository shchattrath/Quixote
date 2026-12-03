using Quixote.Engine;

namespace Quixote.ProductTesting;

public enum ProductTestStatus
{
  Passed,
  Failed,
  Skipped,
}

public sealed record ProductTestReport(
  int SchemaVersion,
  string RunId,
  string? Build,
  DateTimeOffset StartedAt,
  DateTimeOffset CompletedAt,
  ScenarioReport Scenario,
  ProductTestStatus Status,
  long DurationMs,
  CapabilityReport Capabilities,
  IReadOnlyList<StepReport> Steps,
  IReadOnlyList<EventReport> Events,
  IReadOnlyList<ArtifactReport> Artifacts,
  IReadOnlyList<ErrorReport> Errors,
  TeardownReport Teardown);

public sealed record ScenarioReport(
  string Id,
  string Title,
  ScenarioTier Tier,
  ScenarioExecutionMode ExecutionMode);

public sealed record CapabilityReport(
  IReadOnlyList<string> Required,
  IReadOnlyList<string> Actual,
  IReadOnlyList<CapabilitySkipReport> Skipped);

public sealed record CapabilitySkipReport(string Capability, string Reason);

public sealed record StepReport(
  string Name,
  ProductTestStatus Status,
  DateTimeOffset StartedAt,
  long DurationMs,
  string? Detail = null);

public sealed record EventReport(
  long Sequence,
  string Source,
  string Kind,
  DateTimeOffset OccurredAt,
  string? Detail = null);

public sealed record ArtifactReport(string Kind, string RelativePath, string? ContentType = null);

public sealed record ErrorReport(
  string Phase,
  string Type,
  string Message,
  string? StackTrace = null);

public sealed record TeardownReport(
  bool Succeeded,
  bool LocalHostStopped,
  bool AgentEngineStopped,
  bool NamedPipeClosed,
  bool LockFileReleased,
  bool TempDirectoryRemoved,
  bool TempDirectoryPreserved,
  bool ChildProcessesStopped,
  int TerminatedChildProcessCount,
  IReadOnlyList<string> LeakedResources,
  IReadOnlyList<string> Errors);

public sealed class ProductTestReportBuilder
{
  private readonly ProductScenarioDefinition _definition;
  private readonly DateTimeOffset _startedAt;
  private readonly string? _build;
  private readonly List<StepReport> _steps = [];
  private readonly List<EventReport> _events = [];
  private readonly List<ArtifactReport> _artifacts = [];
  private readonly List<ErrorReport> _errors = [];
  private readonly List<CapabilitySkipReport> _skippedCapabilities = [];
  private TeardownReport? _teardown;
  private long _eventSequence;

  public ProductTestReportBuilder(
    ProductScenarioDefinition definition,
    string? build = null,
    DateTimeOffset? startedAt = null,
    string? runId = null)
  {
    ArgumentNullException.ThrowIfNull(definition);
    _definition = definition;
    _startedAt = startedAt ?? DateTimeOffset.UtcNow;
    _build = build;
    RunId = string.IsNullOrWhiteSpace(runId)
      ? Guid.NewGuid().ToString("N")
      : runId;
  }

  public string RunId { get; }
  public DateTimeOffset StartedAt => _startedAt;

  public void AddStep(
    string name,
    ProductTestStatus status,
    DateTimeOffset startedAt,
    TimeSpan duration,
    string? detail = null)
  {
    if (string.IsNullOrWhiteSpace(name))
    {
      throw new ArgumentException("Step name is required.", nameof(name));
    }
    if (duration < TimeSpan.Zero)
    {
      throw new ArgumentOutOfRangeException(nameof(duration));
    }

    _steps.Add(new StepReport(
      name,
      status,
      startedAt,
      checked((long)duration.TotalMilliseconds),
      detail));
  }

  public void AddEvent(
    string source,
    string kind,
    string? detail = null,
    DateTimeOffset? occurredAt = null)
  {
    if (string.IsNullOrWhiteSpace(source))
    {
      throw new ArgumentException("Event source is required.", nameof(source));
    }
    if (string.IsNullOrWhiteSpace(kind))
    {
      throw new ArgumentException("Event kind is required.", nameof(kind));
    }

    _events.Add(new EventReport(
      ++_eventSequence,
      source,
      kind,
      occurredAt ?? DateTimeOffset.UtcNow,
      detail));
  }

  public void AddArtifact(
    string kind,
    string relativePath,
    string? contentType = null)
  {
    if (string.IsNullOrWhiteSpace(kind))
    {
      throw new ArgumentException("Artifact kind is required.", nameof(kind));
    }
    if (string.IsNullOrWhiteSpace(relativePath))
    {
      throw new ArgumentException("Artifact path is required.", nameof(relativePath));
    }
    var pathSegments = relativePath.Split(
      [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
      StringSplitOptions.RemoveEmptyEntries);
    if (Path.IsPathRooted(relativePath) || pathSegments.Contains("..", StringComparer.Ordinal))
    {
      throw new ArgumentException(
        "Artifact path must stay relative to the report directory.",
        nameof(relativePath));
    }

    _artifacts.Add(new ArtifactReport(kind, relativePath, contentType));
  }

  public void AddError(
    string phase,
    Exception error,
    bool includeStackTrace = true)
  {
    ArgumentNullException.ThrowIfNull(error);
    _errors.Add(new ErrorReport(
      phase,
      error.GetType().FullName ?? error.GetType().Name,
      error.Message,
      includeStackTrace ? error.StackTrace : null));
  }

  public void SkipCapability(string capability, string reason)
  {
    if (string.IsNullOrWhiteSpace(capability))
    {
      throw new ArgumentException("Capability is required.", nameof(capability));
    }
    if (string.IsNullOrWhiteSpace(reason))
    {
      throw new ArgumentException("Skip reason is required.", nameof(reason));
    }
    _skippedCapabilities.Add(new CapabilitySkipReport(capability, reason));
  }

  public void SetTeardown(TeardownReport teardown)
  {
    ArgumentNullException.ThrowIfNull(teardown);
    _teardown = teardown;
  }

  public ProductTestReport Complete(
    ProductTestStatus status,
    EngineCapabilities actualCapabilities,
    DateTimeOffset? completedAt = null)
  {
    var completed = completedAt ?? DateTimeOffset.UtcNow;
    if (completed < _startedAt)
    {
      throw new ArgumentOutOfRangeException(
        nameof(completedAt),
        "Completion time cannot precede the start time.");
    }

    return new ProductTestReport(
      ProductTestReportJson.SchemaVersion,
      RunId,
      _build,
      _startedAt,
      completed,
      new ScenarioReport(
        _definition.Id,
        _definition.Title,
        _definition.Tier,
        _definition.ExecutionMode),
      status,
      checked((long)(completed - _startedAt).TotalMilliseconds),
      new CapabilityReport(
        CapabilityNames.Expand(_definition.RequiredCapabilities),
        CapabilityNames.Expand(actualCapabilities),
        [.. _skippedCapabilities]),
      [.. _steps],
      [.. _events],
      [.. _artifacts],
      [.. _errors],
      _teardown ?? new TeardownReport(
        Succeeded: false,
        LocalHostStopped: false,
        AgentEngineStopped: false,
        NamedPipeClosed: false,
        LockFileReleased: false,
        TempDirectoryRemoved: false,
        TempDirectoryPreserved: false,
        ChildProcessesStopped: false,
        TerminatedChildProcessCount: 0,
        LeakedResources: ["teardown report missing"],
        Errors: ["Teardown report was not supplied."]));
  }
}

public static class CapabilityNames
{
  public static IReadOnlyList<string> Expand(Quixote.Engine.EngineCapabilities capabilities)
  {
    if (capabilities == Quixote.Engine.EngineCapabilities.None)
    {
      return [];
    }

    return Enum.GetValues<Quixote.Engine.EngineCapabilities>()
      .Where(value =>
        value != Quixote.Engine.EngineCapabilities.None &&
        capabilities.HasFlag(value))
      .Select(value => value.ToString())
      .ToArray();
  }
}
