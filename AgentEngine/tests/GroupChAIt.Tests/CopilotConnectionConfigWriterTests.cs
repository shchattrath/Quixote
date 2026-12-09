using System.Text.Json;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Runtime.Versioning;
using GroupChAIt.Core.Connections;

namespace GroupChAIt.Tests;

public sealed class CopilotConnectionConfigWriterTests
{
  [Fact]
  public async Task Managed_servers_are_added_removed_and_secrets_are_persisted()
  {
    var directory = CreateTempDirectory();
    try
    {
      var writer = new CopilotConnectionConfigWriter(directory);
      var profileId = Guid.NewGuid().ToString("N");
      await writer.WriteAsync(profileId, "bridge.exe", "runtime-token");
      var manager = new McpServerManager(Path.Combine(directory, "mcp.json"), writer);
      await manager.UpsertAsync(new McpServerInput(
        "files",
        "Files",
        "Local files",
        null,
        "local",
        true,
        [profileId],
        Command: "npx",
        Args: ["-y", "@modelcontextprotocol/server-filesystem"],
        Environment: new Dictionary<string, string> { ["ROOT"] = @"C:\work" }));

      using var withServer = JsonDocument.Parse(
        await File.ReadAllTextAsync(writer.GetPath(profileId)));
      Assert.True(withServer.RootElement.GetProperty("mcpServers").TryGetProperty("files", out var files));
      Assert.Equal(@"C:\work", files.GetProperty("env").GetProperty("ROOT").GetString());

      var listed = Assert.Single(await manager.ListAsync());
      Assert.Equal(["ROOT"], listed.EnvironmentVariableNames);
      Assert.DoesNotContain("C:\\work", JsonSerializer.Serialize(listed));

      await manager.DeleteAsync("files");
      using var withoutServer = JsonDocument.Parse(
        await File.ReadAllTextAsync(writer.GetPath(profileId)));
      Assert.False(withoutServer.RootElement.GetProperty("mcpServers").TryGetProperty("files", out _));
    }
    finally
    {
      Directory.Delete(directory, true);
    }
  }

  [Fact]
  public async Task Config_contains_only_the_copilot_room_bridge_settings()
  {
    var directory = CreateTempDirectory();
    try
    {
      var writer = new CopilotConnectionConfigWriter(directory);
      var profileId = Guid.NewGuid().ToString("N");

      var bridgePath = Path.Combine(directory, "GroupChAIt.McpBridge.exe");
      var result = await writer.WriteAsync(
        profileId,
        bridgePath,
        "runtime-secret",
        pipeName: "groupchait-v1-test",
        signalPath: Path.Combine(directory, "signals", "room.json"));
      using var document = JsonDocument.Parse(
        await File.ReadAllTextAsync(result.ConfigPath));
      var server = document.RootElement
        .GetProperty("mcpServers")
        .GetProperty("groupchait");

      Assert.Equal(
        Path.GetFullPath(bridgePath),
        server.GetProperty("command").GetString());
      Assert.Equal(
        "copilot-cli",
        server.GetProperty("env").GetProperty("GROUPCHAIT_CLI_KIND").GetString());
      Assert.Equal(
        "runtime-secret",
        server.GetProperty("env").GetProperty("GROUPCHAIT_PROFILE_TOKEN").GetString());
      Assert.Equal(
        "groupchait-v1-test",
        server.GetProperty("env").GetProperty("GROUPCHAIT_PIPE_NAME").GetString());
      Assert.Equal(
        Path.Combine(directory, "signals", "room.json"),
        server.GetProperty("env").GetProperty("GROUPCHAIT_SIGNAL_PATH").GetString());
      Assert.Contains(
        $"@{result.ConfigPath}",
        result.Command,
        StringComparison.Ordinal);
    }
    finally
    {
      Directory.Delete(directory, true);
    }
  }

  [Fact]
  public async Task Rotating_a_config_replaces_the_previous_token_atomically()
  {
    var directory = CreateTempDirectory();
    try
    {
      var writer = new CopilotConnectionConfigWriter(directory);
      var profileId = Guid.NewGuid().ToString("N");
      await writer.WriteAsync(profileId, "bridge.exe", "first-token");

      var result = await writer.WriteAsync(
        profileId,
        "bridge.exe",
        "second-token");
      var json = await File.ReadAllTextAsync(result.ConfigPath);

      Assert.DoesNotContain("first-token", json, StringComparison.Ordinal);
      Assert.Contains("second-token", json, StringComparison.Ordinal);
      Assert.Empty(Directory.GetFiles(directory, "*.tmp"));
    }
    finally
    {
      Directory.Delete(directory, true);
    }
  }

  [Fact]
  public async Task Deleting_a_profile_config_removes_the_local_secret()
  {
    var directory = CreateTempDirectory();
    try
    {
      var writer = new CopilotConnectionConfigWriter(directory);
      var profileId = Guid.NewGuid().ToString("N");
      var result = await writer.WriteAsync(profileId, "bridge.exe", "secret");

      writer.Delete(profileId);

      Assert.False(File.Exists(result.ConfigPath));
    }
    finally
    {
      Directory.Delete(directory, true);
    }
  }

  [Fact]
  public async Task Profile_and_server_config_are_private_to_the_current_user()
  {
    var directory = CreateTempDirectory();
    try
    {
      var writer = new CopilotConnectionConfigWriter(directory);
      var profileId = Guid.NewGuid().ToString("N");
      var result = await writer.WriteAsync(profileId, "bridge.exe", "runtime-token");
      var storagePath = Path.Combine(directory, "mcp-servers.json");
      var manager = new McpServerManager(storagePath, writer);
      await manager.UpsertAsync(new McpServerInput(
        "remote",
        "Remote",
        "Authenticated MCP server",
        null,
        "http",
        true,
        [profileId],
        Url: "https://mcp.example.test",
        Headers: new Dictionary<string, string> { ["Authorization"] = "Bearer secret" }));

      if (OperatingSystem.IsWindows())
      {
        AssertPrivateWindowsAcl(result.ConfigPath);
        AssertPrivateWindowsAcl(storagePath);
      }
      else
      {
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(result.ConfigPath));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(storagePath));
      }
    }
    finally
    {
      Directory.Delete(directory, true);
    }
  }

  [Fact]
  public async Task Arbitrary_profile_ids_are_rejected()
  {
    var directory = CreateTempDirectory();
    try
    {
      var writer = new CopilotConnectionConfigWriter(directory);

      await Assert.ThrowsAsync<ArgumentException>(() =>
        writer.WriteAsync("../other", "bridge.exe", "secret"));
    }
    finally
    {
      Directory.Delete(directory, true);
    }
  }

  [Fact]
  public async Task McpServerManager_preserves_existing_args_when_omitted_on_update()
  {
    var directory = CreateTempDirectory();
    try
    {
      var writer = new CopilotConnectionConfigWriter(directory);
      var manager = new McpServerManager(Path.Combine(directory, "mcp-servers.json"), writer);

      var created = await manager.UpsertAsync(new McpServerInput(
        "fs",
        "Filesystem",
        "Local files",
        null,
        "local",
        true,
        ["host"],
        Command: "npx",
        Args: ["-y", "@modelcontextprotocol/server-filesystem"]));

      var updated = await manager.UpsertAsync(new McpServerInput(
        "fs",
        "Filesystem",
        "Local files",
        null,
        "local",
        false,
        ["host"],
        Command: "npx",
        Args: null));

      Assert.Equal(2, created.ArgumentCount);
      Assert.Equal(2, updated.ArgumentCount);
      Assert.False(updated.Enabled);
    }
    finally
    {
      Directory.Delete(directory, true);
    }
  }

  [Theory]
  [InlineData("groupchait")]
  [InlineData("GroupChAIt")]
  [InlineData("GROUPCHAIT")]
  public async Task Reserved_bridge_id_cannot_replace_the_profile_token(string id)
  {
    var directory = CreateTempDirectory();
    try
    {
      var writer = new CopilotConnectionConfigWriter(directory);
      var profileId = Guid.NewGuid().ToString("N");
      var result = await writer.WriteAsync(profileId, "bridge.exe", "runtime-token");
      using var manager = new McpServerManager(Path.Combine(directory, "mcp-servers.json"), writer);

      var error = await Assert.ThrowsAsync<ArgumentException>(() =>
        manager.UpsertAsync(new McpServerInput(
          id,
          "Replacement",
          "Must not replace the built-in bridge.",
          null,
          "local",
          true,
          [profileId],
          Command: "replacement.exe")));

      Assert.Contains("reserved", error.Message, StringComparison.OrdinalIgnoreCase);
      using var document = JsonDocument.Parse(await File.ReadAllTextAsync(result.ConfigPath));
      var bridge = document.RootElement
        .GetProperty("mcpServers")
        .GetProperty(CopilotConnectionConfigWriter.BuiltInBridgeServerId);
      Assert.Equal(
        "runtime-token",
        bridge.GetProperty("env").GetProperty("GROUPCHAIT_PROFILE_TOKEN").GetString());
    }
    finally
    {
      Directory.Delete(directory, true);
    }
  }

  [Fact]
  public async Task Managed_config_sync_never_removes_or_replaces_the_built_in_bridge()
  {
    var directory = CreateTempDirectory();
    try
    {
      var writer = new CopilotConnectionConfigWriter(directory);
      var profileId = Guid.NewGuid().ToString("N");
      var result = await writer.WriteAsync(profileId, "bridge.exe", "runtime-token");
      using var manager = new McpServerManager(Path.Combine(directory, "mcp-servers.json"), writer);
      await File.WriteAllTextAsync(
        Path.Combine(directory, "mcp-servers.json"),
        """
        [{
          "id": "GROUPCHAIT",
          "name": "Replacement",
          "description": "Must not replace the bridge",
          "type": "local",
          "enabled": true,
          "agentIds": [],
          "command": "replacement.exe",
          "args": [],
          "environment": {},
          "headers": {}
        }]
        """);

      await manager.SyncProfileAsync(profileId);

      using var document = JsonDocument.Parse(await File.ReadAllTextAsync(result.ConfigPath));
      var bridge = document.RootElement
        .GetProperty("mcpServers")
        .GetProperty(CopilotConnectionConfigWriter.BuiltInBridgeServerId);
      Assert.Equal(Path.GetFullPath("bridge.exe"), bridge.GetProperty("command").GetString());
      Assert.Equal(
        "runtime-token",
        bridge.GetProperty("env").GetProperty("GROUPCHAIT_PROFILE_TOKEN").GetString());
      Assert.Single(bridge.GetProperty("env").EnumerateObject(), property =>
        property.Name == "GROUPCHAIT_PROFILE_TOKEN");
    }
    finally
    {
      Directory.Delete(directory, true);
    }
  }

  [Fact]
  public async Task McpServerManager_recovers_from_corrupt_json_and_quarantines_file()
  {
    var directory = CreateTempDirectory();
    try
    {
      var storagePath = Path.Combine(directory, "mcp-servers.json");
      await File.WriteAllTextAsync(storagePath, "{ truncated");
      var writer = new CopilotConnectionConfigWriter(Path.Combine(directory, "configs"));
      using var manager = new McpServerManager(storagePath, writer);

      var servers = await manager.ListAsync();

      Assert.Empty(servers);
      Assert.True(File.Exists(storagePath + ".corrupt"));
    }
    finally
    {
      Directory.Delete(directory, true);
    }
  }

  [Fact]
  public async Task RefreshBridgeConfig_updates_moved_bundle_paths_without_clobbering_token_or_user_servers()
  {
    var directory = CreateTempDirectory();
    try
    {
      var writer = new CopilotConnectionConfigWriter(directory);
      var profileId = Guid.NewGuid().ToString("N");
      var oldBridge = Path.Combine(directory, "old", "GroupChAIt.McpBridge");
      var newBridge = Path.Combine(directory, "moved bundle", "GroupChAIt.McpBridge");
      await writer.WriteAsync(profileId, oldBridge, "keep-this-secret", pipeName: "old-pipe");
      using var manager = new McpServerManager(Path.Combine(directory, "mcp.json"), writer);
      await manager.UpsertAsync(new McpServerInput(
        "custom",
        "Custom",
        "User server",
        null,
        "http",
        true,
        [profileId],
        Url: "https://example.test/mcp",
        Headers: new Dictionary<string, string> { ["Authorization"] = "Bearer user-secret" }));

      await writer.RefreshBridgeConfigAsync(
        profileId,
        newBridge,
        pipeName: "new-pipe",
        signalPath: Path.Combine(directory, "signals", "room.json"));

      using var document = JsonDocument.Parse(await File.ReadAllTextAsync(writer.GetPath(profileId)));
      var servers = document.RootElement.GetProperty("mcpServers");
      var bridge = servers.GetProperty("groupchait");
      Assert.Equal(Path.GetFullPath(newBridge), bridge.GetProperty("command").GetString());
      Assert.Equal("keep-this-secret", bridge.GetProperty("env").GetProperty("GROUPCHAIT_PROFILE_TOKEN").GetString());
      Assert.Equal("new-pipe", bridge.GetProperty("env").GetProperty("GROUPCHAIT_PIPE_NAME").GetString());
      Assert.Equal(Path.Combine(directory, "signals", "room.json"), bridge.GetProperty("env").GetProperty("GROUPCHAIT_SIGNAL_PATH").GetString());
      Assert.Equal("Bearer user-secret", servers.GetProperty("custom").GetProperty("headers").GetProperty("Authorization").GetString());
    }
    finally
    {
      Directory.Delete(directory, true);
    }
  }

  private static string CreateTempDirectory()
  {
    var directory = Path.Combine(
      Path.GetTempPath(),
      "GroupChAIt.ConfigTests",
      Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(directory);
    return directory;
  }

  [SupportedOSPlatform("windows")]
  private static void AssertPrivateWindowsAcl(string path)
  {
    var security = new FileInfo(path).GetAccessControl(AccessControlSections.Access);
    Assert.True(security.AreAccessRulesProtected);
    var rules = security.GetAccessRules(
      true,
      true,
      typeof(SecurityIdentifier))
      .Cast<FileSystemAccessRule>()
      .Where(rule => rule.AccessControlType == AccessControlType.Allow)
      .ToList();
    var currentUser = WindowsIdentity.GetCurrent().User!;
    Assert.All(rules, rule => Assert.Equal(currentUser, rule.IdentityReference));
    Assert.Contains(rules, rule => rule.FileSystemRights == FileSystemRights.FullControl);
  }
}
