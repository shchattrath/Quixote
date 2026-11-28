namespace Quixote.Engines.OpenBot;

/// <summary>Where to find the files OpenBot writes while its Local scripts API is listening.</summary>
public sealed class OpenBotEngineOptions
{
  public const string AutomationDirectoryEnvironmentVariable = "OPENBOT_AUTOMATION_DIR";

  /// <summary>
  /// Overrides the automation folder. When null, <c>OPENBOT_AUTOMATION_DIR</c> is used, then
  /// <c>%APPDATA%\OpenBot\automation</c>.
  /// </summary>
  public string? AutomationDirectory { get; init; }

  public string ResolveAutomationDirectory()
  {
    if (!string.IsNullOrWhiteSpace(AutomationDirectory))
    {
      return AutomationDirectory;
    }

    var fromEnvironment = Environment.GetEnvironmentVariable(AutomationDirectoryEnvironmentVariable);
    if (!string.IsNullOrWhiteSpace(fromEnvironment))
    {
      return fromEnvironment;
    }

    return Path.Combine(
      Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
      "OpenBot",
      "automation");
  }
}
