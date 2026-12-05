using Quixote.Engine;
using Quixote.Host;

namespace Quixote.Tests;

public sealed class PersistentStateSafetyTests
{
  [Fact]
  public async Task Framing_corrupt_storage_is_reported_and_preserved()
  {
    var directory = CreateDirectory();
    try
    {
      var path = Path.Combine(directory, "framing.json");
      const string corrupt = "null";
      await File.WriteAllTextAsync(path, corrupt);
      var service = new AgentFramingService(CreateRegistry(), directory);

      var error = await Assert.ThrowsAsync<InvalidDataException>(
        () => service.LoadAsync(CancellationToken.None));

      Assert.Contains(path, error.Message, StringComparison.Ordinal);
      Assert.Equal(corrupt, await File.ReadAllTextAsync(path));
    }
    finally
    {
      Directory.Delete(directory, true);
    }
  }

  [Fact]
  public async Task Framing_cancelled_write_preserves_complete_file()
  {
    var directory = CreateDirectory();
    try
    {
      var service = new AgentFramingService(CreateRegistry(), directory);
      await service.SetLeadAsync(
        new AgentFraming("original", "Lead"),
        CancellationToken.None);
      var path = Path.Combine(directory, "framing.json");
      var before = await File.ReadAllTextAsync(path);

      await Assert.ThrowsAnyAsync<OperationCanceledException>(
        () => service.SetLeadAsync(
          new AgentFraming("replacement", "Lead"),
          new CancellationToken(canceled: true)));

      Assert.Equal(before, await File.ReadAllTextAsync(path));
      Assert.Equal("original", service.Lead.SystemPrompt);
      Assert.Empty(Directory.GetFiles(directory, "*.tmp"));
    }
    finally
    {
      Directory.Delete(directory, true);
    }
  }

  [Fact]
  public async Task Notes_corrupt_storage_is_reported_and_preserved()
  {
    var directory = CreateDirectory();
    try
    {
      var path = Path.Combine(directory, "notes.json");
      const string corrupt = "null";
      await File.WriteAllTextAsync(path, corrupt);
      var service = new RoomNotesService(directory);

      var error = await Assert.ThrowsAsync<InvalidDataException>(
        () => service.LoadAsync(CancellationToken.None));

      Assert.Contains(path, error.Message, StringComparison.Ordinal);
      Assert.Equal(corrupt, await File.ReadAllTextAsync(path));
    }
    finally
    {
      Directory.Delete(directory, true);
    }
  }

  [Fact]
  public async Task Notes_cancelled_write_preserves_complete_file()
  {
    var directory = CreateDirectory();
    try
    {
      var service = new RoomNotesService(directory);
      await service.SetAsync("room", "original", CancellationToken.None);
      var path = Path.Combine(directory, "notes.json");
      var before = await File.ReadAllTextAsync(path);

      await Assert.ThrowsAnyAsync<OperationCanceledException>(
        () => service.SetAsync(
          "room",
          "replacement",
          new CancellationToken(canceled: true)));

      Assert.Equal(before, await File.ReadAllTextAsync(path));
      Assert.Equal("original", Assert.Single(service.List()).Content);
      Assert.Empty(Directory.GetFiles(directory, "*.tmp"));
    }
    finally
    {
      Directory.Delete(directory, true);
    }
  }

  private static EngineRegistry CreateRegistry() =>
    new(new HttpClient(), "http://127.0.0.1/");

  private static string CreateDirectory()
  {
    var path = Path.Combine(
      Path.GetTempPath(),
      "Quixote.PersistentStateTests",
      Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(path);
    return path;
  }
}
