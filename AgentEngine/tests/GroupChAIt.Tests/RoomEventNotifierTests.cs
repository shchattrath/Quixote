using GroupChAIt.Core.Rooms;

namespace GroupChAIt.Tests;

public sealed class RoomEventNotifierTests
{
  [Fact]
  public async Task Every_waiter_observes_one_broadcast()
  {
    var notifier = new RoomEventNotifier();
    var version = notifier.Version;
    var first = notifier.WaitForChangeAsync(
      version,
      TimeSpan.FromSeconds(2),
      CancellationToken.None);
    var second = notifier.WaitForChangeAsync(
      version,
      TimeSpan.FromSeconds(2),
      CancellationToken.None);

    notifier.Pulse();

    Assert.True(await first);
    Assert.True(await second);
  }

  [Fact]
  public async Task Waiting_does_not_miss_a_change_that_arrived_between_reads()
  {
    var notifier = new RoomEventNotifier();
    var version = notifier.Version;

    notifier.Pulse();

    Assert.True(await notifier.WaitForChangeAsync(
      version,
      TimeSpan.FromMilliseconds(10),
      CancellationToken.None));
  }

  [Fact]
  public async Task No_change_times_out_without_error()
  {
    var notifier = new RoomEventNotifier();

    Assert.False(await notifier.WaitForChangeAsync(
      notifier.Version,
      TimeSpan.FromMilliseconds(10),
      CancellationToken.None));
  }
}
