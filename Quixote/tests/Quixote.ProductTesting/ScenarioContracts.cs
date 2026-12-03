using Quixote.Engine;

namespace Quixote.ProductTesting;

public enum ScenarioTier
{
  Headless,
  Playwright,
  Desktop,
  Exploratory,
}

public enum ScenarioExecutionMode
{
  Deterministic,
  Live,
  Exploratory,
}

public sealed record ProductScenarioDefinition
{
  private ProductScenarioDefinition(
    string id,
    string title,
    ScenarioTier tier,
    ScenarioExecutionMode executionMode,
    EngineCapabilities requiredCapabilities,
    EngineCapabilities optionalCapabilities,
    TimeSpan timeout)
  {
    Id = id;
    Title = title;
    Tier = tier;
    ExecutionMode = executionMode;
    RequiredCapabilities = requiredCapabilities;
    OptionalCapabilities = optionalCapabilities;
    Timeout = timeout;
  }

  public string Id { get; }
  public string Title { get; }
  public ScenarioTier Tier { get; }
  public ScenarioExecutionMode ExecutionMode { get; }
  public EngineCapabilities RequiredCapabilities { get; }
  public EngineCapabilities OptionalCapabilities { get; }
  public TimeSpan Timeout { get; }

  public static ProductScenarioDefinition Create(
    string id,
    string title,
    ScenarioTier tier,
    ScenarioExecutionMode executionMode,
    EngineCapabilities requiredCapabilities,
    EngineCapabilities optionalCapabilities,
    TimeSpan timeout)
  {
    if (string.IsNullOrWhiteSpace(id))
    {
      throw new ArgumentException("Scenario id is required.", nameof(id));
    }
    if (string.IsNullOrWhiteSpace(title))
    {
      throw new ArgumentException("Scenario title is required.", nameof(title));
    }
    if (timeout <= TimeSpan.Zero)
    {
      throw new ArgumentOutOfRangeException(
        nameof(timeout),
        "Scenario timeout must be positive.");
    }

    return new ProductScenarioDefinition(
      id,
      title,
      tier,
      executionMode,
      requiredCapabilities,
      optionalCapabilities,
      timeout);
  }
}

public interface IProductScenario
{
  ProductScenarioDefinition Definition { get; }
}

public interface IProductScenario<in TDriver> : IProductScenario
  where TDriver : class
{
  Task ExecuteAsync(
    TDriver driver,
    ProductScenarioRun run,
    CancellationToken cancellationToken);
}

public sealed class ProductScenarioRun
{
  public ProductScenarioRun(
    ProductScenarioDefinition definition,
    EngineCapabilities actualCapabilities,
    ProductTestReportBuilder report)
  {
    ArgumentNullException.ThrowIfNull(definition);
    ArgumentNullException.ThrowIfNull(report);

    Definition = definition;
    ActualCapabilities = actualCapabilities;
    Report = report;
  }

  public ProductScenarioDefinition Definition { get; }
  public EngineCapabilities ActualCapabilities { get; }
  public ProductTestReportBuilder Report { get; }

  public EngineCapabilities MissingCapabilities =>
    Definition.RequiredCapabilities & ~ActualCapabilities;

  public bool CanRun => MissingCapabilities == EngineCapabilities.None;
}
