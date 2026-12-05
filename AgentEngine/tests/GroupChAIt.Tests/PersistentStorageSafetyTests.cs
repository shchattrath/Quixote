using GroupChAIt.Core.Connections;
using GroupChAIt.Core.Rooms;

namespace GroupChAIt.Tests;

public sealed class PersistentStorageSafetyTests
{
  [Fact]
  public void Room_signal_corrupt_storage_is_reported_and_preserved()
  {
    var directory = CreateDirectory();
    try
    {
      var writer = new RoomSignalWriter(directory);
      const string corrupt = "null";
      File.WriteAllText(writer.SignalPath, corrupt);

      var error = Assert.Throws<InvalidDataException>(
        () => writer.Write(new RoomSignal(
          2, "author", RoomEventKinds.Message, ["profile"], DateTimeOffset.UtcNow)));

      Assert.Contains(writer.SignalPath, error.Message, StringComparison.Ordinal);
      Assert.Equal(corrupt, File.ReadAllText(writer.SignalPath));
      Assert.Null(writer.Current);
      Assert.Empty(Directory.GetFiles(directory, "*.tmp"));
    }
    finally
    {
      Directory.Delete(directory, true);
    }
  }

  [Fact]
  public void Room_signal_failed_write_preserves_file_and_memory()
  {
    var directory = CreateDirectory();
    try
    {
      var writer = new RoomSignalWriter(directory);
      writer.Write(new RoomSignal(
        1, "author", RoomEventKinds.Message, ["first"], DateTimeOffset.UtcNow));
      var before = File.ReadAllText(writer.SignalPath);

      using var lockHandle = LockForReplacement(writer.SignalPath);
      var error = Assert.ThrowsAny<Exception>(
        () => writer.Write(new RoomSignal(
          2, "author", RoomEventKinds.Message, ["second"], DateTimeOffset.UtcNow)));
      Assert.True(error is IOException or UnauthorizedAccessException);

      Assert.Equal(before, File.ReadAllText(writer.SignalPath));
      Assert.Equal(1, writer.Current!.Seq);
      Assert.False(writer.Current.LastTargetedSeq!.ContainsKey("second"));
      Assert.Empty(Directory.GetFiles(directory, "*.tmp"));
    }
    finally
    {
      Directory.Delete(directory, true);
    }
  }

  [Fact]
  public async Task Mcp_storage_corrupt_file_is_reported_and_preserved()
  {
    var directory = CreateDirectory();
    try
    {
      var path = Path.Combine(directory, "mcp-servers.json");
      const string corrupt = "null";
      await File.WriteAllTextAsync(path, corrupt);
      var manager = new McpServerManager(
        path,
        new CopilotConnectionConfigWriter(directory));

      var error = await Assert.ThrowsAsync<InvalidDataException>(
        () => manager.ListAsync());

      Assert.Contains(path, error.Message, StringComparison.Ordinal);
      Assert.Equal(corrupt, await File.ReadAllTextAsync(path));
      Assert.Empty(Directory.GetFiles(directory, "*.tmp"));
    }
    finally
    {
      Directory.Delete(directory, true);
    }
  }

  [Fact]
  public async Task Mcp_failed_write_preserves_file_and_cached_state()
  {
    var directory = CreateDirectory();
    try
    {
      var path = Path.Combine(directory, "mcp-servers.json");
      var manager = new McpServerManager(
        path,
        new CopilotConnectionConfigWriter(directory));
      await manager.UpsertAsync(LocalServer("original"));
      var before = await File.ReadAllTextAsync(path);

      using var lockHandle = LockForReplacement(path);
      var error = await Assert.ThrowsAnyAsync<Exception>(
        () => manager.UpsertAsync(LocalServer("replacement")));
      Assert.True(error is IOException or UnauthorizedAccessException);

      Assert.Equal(before, await File.ReadAllTextAsync(path));
      Assert.Equal("original", (await manager.ListAsync()).Single().Name);
      Assert.Empty(Directory.GetFiles(directory, "*.tmp"));
    }
    finally
    {
      Directory.Delete(directory, true);
    }
  }

  [Fact]
  public async Task Profile_config_corrupt_storage_is_reported_and_preserved()
  {
    var directory = CreateDirectory();
    try
    {
      var writer = new CopilotConnectionConfigWriter(directory);
      var profileId = Guid.NewGuid().ToString("N");
      await writer.WriteAsync(profileId, "bridge.exe", "secret");
      var path = writer.GetPath(profileId);
      const string corrupt = "{\"mcpServers\":";
      await File.WriteAllTextAsync(path, corrupt);
      var manager = new McpServerManager(
        Path.Combine(directory, "mcp-servers.json"),
        writer);

      var error = await Assert.ThrowsAsync<InvalidDataException>(
        () => manager.UpsertAsync(LocalServer("server", profileId)));

      Assert.Contains(path, error.Message, StringComparison.Ordinal);
      Assert.Equal(corrupt, await File.ReadAllTextAsync(path));
      Assert.Empty(Directory.GetFiles(directory, "*.tmp"));
    }
    finally
    {
      Directory.Delete(directory, true);
    }
  }

  [Fact]
  public async Task Profile_config_cancelled_write_preserves_complete_file()
  {
    var directory = CreateDirectory();
    try
    {
      var writer = new CopilotConnectionConfigWriter(directory);
      var profileId = Guid.NewGuid().ToString("N");
      await writer.WriteAsync(profileId, "bridge.exe", "original");
      var path = writer.GetPath(profileId);
      var before = await File.ReadAllTextAsync(path);

      await Assert.ThrowsAnyAsync<OperationCanceledException>(
        () => writer.WriteAsync(
          profileId,
          "bridge.exe",
          "replacement",
          new CancellationToken(canceled: true)));

      Assert.Equal(before, await File.ReadAllTextAsync(path));
      Assert.Empty(Directory.GetFiles(directory, "*.tmp"));
    }
    finally
    {
      Directory.Delete(directory, true);
    }
  }

  private static McpServerInput LocalServer(string name, string? profileId = null) =>
    new(
      "server",
      name,
      "description",
      null,
      "local",
      true,
      profileId is null ? [] : [profileId],
      Command: "command");

  private static FileStream LockForReplacement(string path) =>
    new(path, FileMode.Open, FileAccess.Read, FileShare.Read);

  private static string CreateDirectory()
  {
    var directory = Path.Combine(
      Path.GetTempPath(),
      "GroupChAIt.PersistentStorageTests",
      Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(directory);
    return directory;
  }
}
