using System.Text.Json;
using Quixote.Host;

namespace Quixote.Tests;

public sealed class ThreadStoreTests : IDisposable
{
  private readonly string _tempDir = Path.Combine(
    Path.GetTempPath(),
    $"quixote-threadstore-{Guid.NewGuid():N}");

  public void Dispose()
  {
    if (Directory.Exists(_tempDir))
    {
      Directory.Delete(_tempDir, recursive: true);
    }
  }

  [Fact]
  public void SaveListLoadRenameDelete_WorksAndSortsByUpdatedAtDesc()
  {
    var store = new ThreadStore(_tempDir);
    Assert.Empty(store.List());

    var t1Time = new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero);
    var t2Time = t1Time.AddMinutes(10);

    var t1 = new PersistedThread(
      "thr_one",
      "First thread",
      "copilot",
      "claude-sonnet-5.5",
      "/tmp/one",
      "acp-1",
      t1Time,
      t1Time,
      "Hello",
      1,
      [new ThreadMessage("m1", "user", "Hello", t1Time)],
      new Dictionary<string, ChatWindow>());

    var t2 = new PersistedThread(
      "thr_two",
      "Second thread",
      "gemini",
      "gemini-2.5-pro",
      "/tmp/two",
      "acp-2",
      t2Time,
      t2Time,
      "World",
      1,
      [new ThreadMessage("m2", "user", "World", t2Time)],
      new Dictionary<string, ChatWindow>());

    store.Save(t1);
    store.Save(t2);

    var list = store.List();
    Assert.Equal(2, list.Count);
    Assert.Equal("thr_two", list[0].Id);
    Assert.Equal("thr_one", list[1].Id);

    var loaded = store.Load("thr_one");
    Assert.NotNull(loaded);
    Assert.Equal("First thread", loaded.Title);
    Assert.Single(loaded.Messages);

    var renamed = store.Rename("thr_one", "  Renamed   title  ");
    Assert.Equal("Renamed title", renamed.Title);
    Assert.True(renamed.IsCustomTitle);
    Assert.Equal("thr_one", store.List()[0].Id);

    Assert.True(store.Delete("thr_one"));
    Assert.False(store.Delete("thr_one"));
    Assert.Null(store.Load("thr_one"));
    Assert.Single(store.List());

    // No stray .tmp files left behind
    var threadsDir = Path.Combine(_tempDir, "threads");
    Assert.Empty(Directory.EnumerateFiles(threadsDir, "*.tmp"));
  }

  [Theory]
  [InlineData("")]
  [InlineData("   ")]
  [InlineData("../escape")]
  [InlineData("dir/file")]
  [InlineData("dir\\file")]
  [InlineData("has space")]
  [InlineData("has.dot")]
  public void ValidateId_RejectsInvalidAndPathTraversalIds(string badId)
  {
    Assert.Throws<ArgumentException>(() => ThreadStore.ValidateId(badId));
  }

  [Fact]
  public void CorruptIndexAndCorruptThreadFiles_RecoverGracefully()
  {
    var store = new ThreadStore(_tempDir);
    var now = DateTimeOffset.UtcNow;
    store.Save(new PersistedThread(
      "thr_valid",
      "Valid",
      "copilot",
      null,
      "/tmp",
      null,
      now,
      now,
      "Hi",
      1,
      [new ThreadMessage("m1", "user", "Hi", now)],
      new Dictionary<string, ChatWindow>()));

    var threadsDir = Path.Combine(_tempDir, "threads");
    File.WriteAllText(Path.Combine(threadsDir, "threads.index.json"), "{corrupt json");
    File.WriteAllText(Path.Combine(threadsDir, "thr_broken.json"), "{not valid");

    var freshStore = new ThreadStore(_tempDir);
    var recovered = freshStore.List();
    Assert.Single(recovered);
    Assert.Equal("thr_valid", recovered[0].Id);
    Assert.Null(freshStore.Load("thr_broken"));

    // Structurally corrupt JSON ("{}" and "[null]") also recovers gracefully
    File.WriteAllText(Path.Combine(threadsDir, "thr_empty_obj.json"), "{}");
    File.WriteAllText(Path.Combine(threadsDir, "threads.index.json"), "[null, {\"id\":\"../escape\"}]");
    var recovered2 = new ThreadStore(_tempDir).List();
    Assert.Single(recovered2);
    Assert.Equal("thr_valid", recovered2[0].Id);
    Assert.Null(new ThreadStore(_tempDir).Load("thr_empty_obj"));
  }

  [Fact]
  public void ValidateId_Enforces64CharLimit_AndNormalizeTitle_AndBuildPreview_Work()
  {
    ThreadStore.ValidateId(new string('a', 64));
    Assert.Throws<ArgumentException>(() => ThreadStore.ValidateId(new string('a', 65)));
    Assert.Throws<ArgumentException>(() => ThreadStore.NormalizeTitle("   "));
    Assert.Equal(120, ThreadStore.NormalizeTitle(new string('x', 150)).Length);

    var store = new ThreadStore(_tempDir);
    Assert.Throws<KeyNotFoundException>(() => store.Rename("thr_missing", "Title"));

    var now = DateTimeOffset.UtcNow;
    var preview = ThreadStore.BuildPreview([
      new ThreadMessage("m1", "user", "First question", now),
      new ThreadMessage("m2", "tool", "ls -la", now),
      new ThreadMessage("m3", "assistant", "  Final   answer \n here ", now)
    ]);
    Assert.Equal("Final answer here", preview);
  }

  [Fact]
  public void ChatWindowStore_Restore_HandlesClosedNonHtmlAndMalformedWindows()
  {
    var store = new ChatWindowStore();
    var now = DateTimeOffset.UtcNow;
    var validPayload = JsonDocument.Parse("{\"html\":\"<p>ok</p>\"}").RootElement.Clone();

    store.Restore(new Dictionary<string, ChatWindow>
    {
      ["../bad"] = new("../bad", "html", "Bad", "ready", validPayload, 1, now),
      ["win_closed_html"] = new("win_closed_html", "html", "Closed", "closed", validPayload, 1, now, FrameToken: "old-token"),
      ["win_mermaid"] = new("win_mermaid", "mermaid", "Diagram", "streaming", default, 1, now, FrameToken: "bogus"),
      ["win_active_html"] = new("win_active_html", "html", "", "streaming", validPayload, 1, now, FrameToken: null)
    });

    var snap = store.Snapshot();
    Assert.False(snap.ContainsKey("../bad"));
    Assert.Null(snap["win_closed_html"].FrameToken);
    Assert.Equal("ready", snap["win_mermaid"].Status);
    Assert.Null(snap["win_mermaid"].FrameToken);
    Assert.Equal(JsonValueKind.Object, snap["win_mermaid"].Payload.ValueKind);
    Assert.Equal("ready", snap["win_active_html"].Status);
    Assert.Equal("html", snap["win_active_html"].Title);
    Assert.False(string.IsNullOrWhiteSpace(snap["win_active_html"].FrameToken));
  }

  [Fact]
  public void BuildAutoTitle_NormalizesWhitespaceAndTruncatesSafely()
  {
    Assert.Equal("Hello world from Quixote", ThreadStore.BuildAutoTitle("  Hello \n\t world   from Quixote  "));

    var longInput = new string('a', 59) + "😀extra";
    var truncated = ThreadStore.BuildAutoTitle(longInput);
    Assert.True(truncated.Length <= 60);
    Assert.False(char.IsHighSurrogate(truncated[^1]));
  }
}
