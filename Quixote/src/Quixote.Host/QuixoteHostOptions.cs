using Quixote.Engine;

namespace Quixote.Host;

public sealed record QuixoteHostOptions
{
  public string? WwwRootPath { get; init; }
  public string? McpBridgePath { get; init; }
  public string QuixoteDataDirectory { get; init; } = GetDefaultDataDirectory();
  /// <summary>Off by default so tests and embedders never read or write the user's saved windows.</summary>
  public bool PersistWindows { get; init; }
  public string? AgentEngineDataDirectory { get; init; }
  public string? PipeName { get; init; }
  public bool RequireWebUi { get; init; } = true;
  public bool InstallExternalIntegrations { get; init; } = true;
  /// <summary>Show agents screenshots of the windows they changed. Costs a model turn, so the app opts in.</summary>
  public bool VerifyWindows { get; init; }
  /// <summary>Agents run every action without asking. Off only for tests of the permission cards.</summary>
  public bool AllowAll { get; init; } = true;

  // Tests use a fixed screenshot code, because their stand-in model cannot read pixels.
  internal Func<string>? WindowCheckCode { get; init; }
  public TimeSpan? InactivityTimeout { get; init; }
  public Func<IProviderRuntime>? RuntimeFactory { get; init; }
  /// <summary>Downloads and signs in agents. Tests pass their own, so nothing real is fetched.</summary>
  public Quixote.Engine.Runtimes.AgentRuntimes? Runtimes { get; init; }
  public string? SessionFraming { get; init; } = QuixoteHostSession.DefaultAgentFraming;

  public static QuixoteHostOptions CreateDefault() => new();

  private static string GetDefaultDataDirectory()
  {
    var appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    return string.IsNullOrWhiteSpace(appData)
      ? Path.Combine(Path.GetTempPath(), "Quixote")
      : Path.Combine(appData, "Quixote");
  }
}

public sealed record QuixoteTeardownResult(
  bool Succeeded,
  IReadOnlyList<string> Errors,
  IReadOnlyList<string> LeakedResources);
