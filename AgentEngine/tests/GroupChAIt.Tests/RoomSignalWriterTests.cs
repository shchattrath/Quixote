using System.Text.Json;
using GroupChAIt.Core.Rooms;

namespace GroupChAIt.Tests;

public sealed class RoomSignalWriterTests
{
  [Fact]
  public void UpdatePauseState_keeps_seq_and_message_writes_preserve_pause()
  {
    var directory = Path.Combine(
      Path.GetTempPath(),
      "GroupChAIt.SignalTests",
      Guid.NewGuid().ToString("N"));

    try
    {
      var writer = new RoomSignalWriter(directory);
      writer.Write(new RoomSignal(
        9, "a", RoomEventKinds.Message, [], DateTimeOffset.UtcNow, IsBroadcast: true));

      using (var defaults = JsonDocument.Parse(File.ReadAllText(writer.SignalPath)))
      {
        Assert.False(defaults.RootElement.GetProperty("roomPaused").GetBoolean());
        Assert.True(defaults.RootElement.GetProperty("isBroadcast").GetBoolean());
      }

      writer.UpdatePauseState(true, ["p1", "p2"]);
      using (var paused = JsonDocument.Parse(File.ReadAllText(writer.SignalPath)))
      {
        Assert.Equal(9L, paused.RootElement.GetProperty("seq").GetInt64());
        Assert.True(paused.RootElement.GetProperty("roomPaused").GetBoolean());
        Assert.Equal(2, paused.RootElement.GetProperty("pausedProfileIds").GetArrayLength());
      }

      writer.Write(new RoomSignal(10, "a", RoomEventKinds.Message, ["t"], DateTimeOffset.UtcNow));
      using (var next = JsonDocument.Parse(File.ReadAllText(writer.SignalPath)))
      {
        Assert.Equal(10L, next.RootElement.GetProperty("seq").GetInt64());
        Assert.True(next.RootElement.GetProperty("roomPaused").GetBoolean());
        Assert.Equal("p1", next.RootElement.GetProperty("pausedProfileIds")[0].GetString());
      }

      writer.UpdatePauseState(false);
      using var resumed = JsonDocument.Parse(File.ReadAllText(writer.SignalPath));
      Assert.Equal(10L, resumed.RootElement.GetProperty("seq").GetInt64());
      Assert.False(resumed.RootElement.GetProperty("roomPaused").GetBoolean());
      Assert.Equal(0, resumed.RootElement.GetProperty("pausedProfileIds").GetArrayLength());
    }
    finally
    {
      if (Directory.Exists(directory))
      {
        Directory.Delete(directory, true);
      }
    }
  }

  [Fact]
  public void Write_preserves_last_targeted_seq_per_profile_and_raises_Written()
  {
    var directory = Path.Combine(
      Path.GetTempPath(),
      "GroupChAIt.SignalTests",
      Guid.NewGuid().ToString("N"));

    try
    {
      var writer = new RoomSignalWriter(directory);
      var raised = new List<long>();
      writer.Written += signal => raised.Add(signal.Seq);

      writer.Write(new RoomSignal(5, "x", RoomEventKinds.Message, ["a"], DateTimeOffset.UtcNow));
      writer.Write(new RoomSignal(6, "x", RoomEventKinds.Message, ["b"], DateTimeOffset.UtcNow));
      writer.UpdatePauseState(true, ["b"]);

      using var doc = JsonDocument.Parse(File.ReadAllText(writer.SignalPath));
      var targeted = doc.RootElement.GetProperty("lastTargetedSeq");
      Assert.Equal(6L, doc.RootElement.GetProperty("seq").GetInt64());
      Assert.Equal(5L, targeted.GetProperty("a").GetInt64());
      Assert.Equal(6L, targeted.GetProperty("b").GetInt64());
      Assert.Equal([5L, 6L, 6L], raised);
      Assert.Equal(6L, writer.Current!.Seq);
      Assert.True(writer.IsRoomPaused);
      Assert.Equal(["b"], writer.PausedProfileIds);

      // A fresh writer (app restart) resumes the high-water marks from disk.
      var restarted = new RoomSignalWriter(directory);
      restarted.Write(new RoomSignal(7, "x", RoomEventKinds.Message, ["b"], DateTimeOffset.UtcNow));
      Assert.Equal(5L, restarted.Current!.LastTargetedSeq!["a"]);
      Assert.Equal(7L, restarted.Current.LastTargetedSeq["b"]);
    }
    finally
    {
      if (Directory.Exists(directory))
      {
        Directory.Delete(directory, true);
      }
    }
  }

  [Fact]
  public void ReconcileWithHead_resets_signal_that_is_ahead_of_the_database()
  {
    var directory = Path.Combine(
      Path.GetTempPath(),
      "GroupChAIt.SignalTests",
      Guid.NewGuid().ToString("N"));

    try
    {
      new RoomSignalWriter(directory).Write(
        new RoomSignal(50, "x", RoomEventKinds.Message, ["a"], DateTimeOffset.UtcNow));

      var writer = new RoomSignalWriter(directory);
      writer.ReconcileWithHead(50);
      Assert.Equal(50L, writer.Current!.Seq);
      Assert.Equal(50L, writer.Current.LastTargetedSeq!["a"]);

      writer.ReconcileWithHead(3);
      using (var doc = JsonDocument.Parse(File.ReadAllText(writer.SignalPath)))
      {
        Assert.Equal(3L, doc.RootElement.GetProperty("seq").GetInt64());
        Assert.Equal(0, doc.RootElement.GetProperty("targetProfileIds").GetArrayLength());
        Assert.Empty(doc.RootElement.GetProperty("lastTargetedSeq").EnumerateObject());
      }

      writer.Write(new RoomSignal(4, "x", RoomEventKinds.Message, ["a"], DateTimeOffset.UtcNow));
      Assert.Equal(4L, writer.Current!.LastTargetedSeq!["a"]);
    }
    finally
    {
      if (Directory.Exists(directory))
      {
        Directory.Delete(directory, true);
      }
    }
  }

  [Fact]
  public void Write_atomically_persists_bodyless_signal_without_temp_files()
  {
    var directory = Path.Combine(
      Path.GetTempPath(),
      "GroupChAIt.SignalTests",
      Guid.NewGuid().ToString("N"));

    try
    {
      var writer = new RoomSignalWriter(directory);
      var timestamp = DateTimeOffset.UtcNow;

      writer.Write(new RoomSignal(
        7,
        "author-1",
        RoomEventKinds.Ping,
        ["target-a", "target-b"],
        timestamp));

      Assert.True(File.Exists(writer.SignalPath));
      Assert.Empty(Directory.GetFiles(directory, "*.tmp"));

      using var doc = JsonDocument.Parse(File.ReadAllText(writer.SignalPath));
      var root = doc.RootElement;
      Assert.Equal(7L, root.GetProperty("seq").GetInt64());
      Assert.Equal("author-1", root.GetProperty("authorProfileId").GetString());
      Assert.Equal("ping", root.GetProperty("kind").GetString());
      Assert.Equal(2, root.GetProperty("targetProfileIds").GetArrayLength());
      Assert.False(root.TryGetProperty("body", out _));
      Assert.False(root.TryGetProperty("token", out _));
    }
    finally
    {
      if (Directory.Exists(directory))
      {
        Directory.Delete(directory, true);
      }
    }
  }
}
