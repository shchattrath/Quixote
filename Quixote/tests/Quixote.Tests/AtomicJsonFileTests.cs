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
