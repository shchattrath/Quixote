using Quixote.Host;
using Xunit;

namespace Quixote.Tests;

public sealed class AtomicJsonFileTests
{
  [Fact]
  public async Task UpdateAndLoad_RoundTripsAtomicallyWithoutTempArtifacts()
  {
    var dir = Path.Combine(Path.GetTempPath(), "quixote-atomic-test-" + Guid.NewGuid().ToString("N"));
    try
    {
      var path = Path.Combine(dir, "sample.json");
      var store = new AtomicJsonFile<SamplePayload>(path);

      Assert.Null(await store.LoadAsync(CancellationToken.None));

      SamplePayload? committed = null;
      await store.UpdateAsync(
        () => new SamplePayload("hello", 42),
        next => committed = next,
        CancellationToken.None);

      Assert.Equal(new SamplePayload("hello", 42), committed);
      Assert.Equal(new SamplePayload("hello", 42), await store.LoadAsync(CancellationToken.None));
      Assert.Empty(Directory.GetFiles(dir, "*.tmp"));
      store.Dispose();
    }
    finally
    {
      if (Directory.Exists(dir))
      {
        Directory.Delete(dir, recursive: true);
      }
    }
  }

  [Fact]
  public async Task RoomNotesService_RecoversCorruptNotesJsonAndQuarantinesFile()
  {
    var dir = Path.Combine(Path.GetTempPath(), "quixote-notes-corrupt-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    try
    {
      var notesPath = Path.Combine(dir, "notes.json");
      await File.WriteAllTextAsync(notesPath, "{ corrupt json");

      using var notes = new RoomNotesService(dir);
      await notes.LoadAsync(CancellationToken.None);

      Assert.Empty(notes.List());
      Assert.True(File.Exists(notesPath + ".corrupt"));

      await notes.SetAsync("k", "recovered", CancellationToken.None);
      Assert.Single(notes.List());
    }
    finally
    {
      if (Directory.Exists(dir))
      {
        Directory.Delete(dir, recursive: true);
      }
    }
  }

  private sealed record SamplePayload(string Name, int Count);
}
