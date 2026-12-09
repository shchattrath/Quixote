using GroupChAIt.Core.Connections;

namespace GroupChAIt.Tests;

public sealed class CopilotDoorbellExtensionInstallerTests
{
  [Fact]
  public void Install_writes_doorbell_with_broadcast_jitter_pause_and_relevance_filter()
  {
    var copilotHome = Path.Combine(
      Path.GetTempPath(),
      "GroupChAIt.ExtensionTests",
      Guid.NewGuid().ToString("N"));

    try
    {
      var script = File.ReadAllText(CopilotDoorbellExtensionInstaller.Install(copilotHome));

      Assert.Contains("signal.roomPaused === true", script, StringComparison.Ordinal);
      Assert.Contains("pausedProfileIds.includes(profileId)", script, StringComparison.Ordinal);
      Assert.Contains("signal.isBroadcast === true", script, StringComparison.Ordinal);
      Assert.Contains("JITTER_MIN_MS = 1000", script, StringComparison.Ordinal);
      Assert.Contains("JITTER_MAX_MS = 4000", script, StringComparison.Ordinal);
      Assert.Contains("only reply if relevant to your role", script, StringComparison.Ordinal);
      Assert.Contains("Do not spawn subagents", script, StringComparison.Ordinal);
      Assert.DoesNotContain("action === \"send\"", script, StringComparison.Ordinal);
    }
    finally
    {
      if (Directory.Exists(copilotHome))
      {
        Directory.Delete(copilotHome, true);
      }
    }
  }

  [Fact]
  public void Install_writes_eager_copilot_extension_without_manifest()
  {
    var copilotHome = Path.Combine(
      Path.GetTempPath(),
      "GroupChAIt.ExtensionTests",
      Guid.NewGuid().ToString("N"));

    try
    {
      var installedPath = CopilotDoorbellExtensionInstaller.Install(copilotHome);
      var extensionDir = Path.GetDirectoryName(installedPath)!;
      var script = File.ReadAllText(installedPath);

      Assert.True(File.Exists(installedPath));
      Assert.False(File.Exists(Path.Combine(extensionDir, "extension.json")));
      Assert.Contains("@microsoft/copilot-sdk/extension", script, StringComparison.Ordinal);
      Assert.Contains("joinSession", script, StringComparison.Ordinal);
      Assert.Contains("session.send", script, StringComparison.Ordinal);
      Assert.Contains("GROUPCHAIT_SIGNAL_PATH", script, StringComparison.Ordinal);
      Assert.Contains("Library", script, StringComparison.Ordinal);
      Assert.Contains("Application Support", script, StringComparison.Ordinal);
      Assert.DoesNotContain("GROUPCHAIT_PROFILE_TOKEN", script, StringComparison.Ordinal);
    }
    finally
    {
      if (Directory.Exists(copilotHome))
      {
        Directory.Delete(copilotHome, true);
      }
    }
  }
}
