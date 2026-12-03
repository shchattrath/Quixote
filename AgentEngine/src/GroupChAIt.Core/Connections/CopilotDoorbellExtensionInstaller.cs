using System.Reflection;

namespace GroupChAIt.Core.Connections;

public static class CopilotDoorbellExtensionInstaller
{
  public const string ExtensionName = "groupchait-doorbell";
  private const string ResourceName =
    "GroupChAIt.Core.Connections.copilot-doorbell.mjs";

  public static string GetExtensionPath(string? copilotHome = null)
  {
    var home = string.IsNullOrWhiteSpace(copilotHome)
      ? Environment.GetEnvironmentVariable("COPILOT_HOME")
      : copilotHome;

    if (string.IsNullOrWhiteSpace(home))
    {
      home = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        ".copilot");
    }

    return Path.Combine(home, "extensions", ExtensionName, "extension.mjs");
  }

  public static string Install(string? copilotHome = null)
  {
    var targetPath = GetExtensionPath(copilotHome);
    var directory = Path.GetDirectoryName(targetPath)!;
    Directory.CreateDirectory(directory);

    var content = ReadEmbeddedScript();
    if (File.Exists(targetPath) &&
        string.Equals(
          File.ReadAllText(targetPath),
          content,
          StringComparison.Ordinal))
    {
      return targetPath;
    }

    var tempPath = $"{targetPath}.{Guid.NewGuid():N}.tmp";
    try
    {
      File.WriteAllText(tempPath, content);
      File.Move(tempPath, targetPath, overwrite: true);
    }
    finally
    {
      if (File.Exists(tempPath))
      {
        File.Delete(tempPath);
      }
    }

    return targetPath;
  }

  private static string ReadEmbeddedScript()
  {
    using var stream = Assembly.GetExecutingAssembly()
      .GetManifestResourceStream(ResourceName)
      ?? throw new InvalidOperationException(
        $"Missing embedded resource '{ResourceName}'.");
    using var reader = new StreamReader(stream);
    return reader.ReadToEnd();
  }
}
