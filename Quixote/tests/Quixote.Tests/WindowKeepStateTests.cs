using System.Text.Json;
using System.Text.Json.Nodes;
using Quixote.Host;
using Xunit;

namespace Quixote.Tests;

public class WindowKeepStateTests
{
  private static JsonObject Data(string label) => new() { ["label"] = label };

  private static ChatWindowStore Seed(bool keepState)
  {
    var store = new ChatWindowStore();
    store.UpsertHtml("<main></main>", "w", data: Data("a"), template: "agent-tracker", keepState: keepState);
    var commit = store.CommitState("w", JsonSerializer.SerializeToElement(new { ops = new[] { 1 } }), 0);
    Assert.True(commit.Ok);
    return store;
  }

  [Fact]
  public void DataUpdates_KeepState_OnlyForKeepStateTemplates()
  {
    var kept = Seed(true);
    var replaced = kept.UpsertHtml("<main></main>", "w", data: Data("b"), template: "agent-tracker", keepState: true).Window;
    Assert.NotNull(replaced.State);
    var patched = kept.Patch("w", JsonNode.Parse("""{"payload":{"data":{"label":"c"}}}""")!.AsObject());
    Assert.NotNull(patched.State);

    var dropped = Seed(false);
    Assert.Null(dropped.Patch("w", JsonNode.Parse("""{"payload":{"data":{"label":"c"}}}""")!.AsObject()).State);
  }

  [Theory]
  [InlineData("ledger", false)]
  [InlineData(null, false)]
  public void AnotherPageInTheSameWindow_StartsClean(string? template, bool keepState)
  {
    var store = Seed(true);
    var window = store.UpsertHtml("<p>other</p>", "w", data: template is null ? null : Data("a"), template: template, keepState: keepState).Window;
    Assert.Null(window.State);
    Assert.False(window.KeepState);
  }

  [Theory]
  [InlineData("""{"id":"w","type":"html","payload":{"html":"<p>other</p>"}}""")]
  [InlineData("""{"id":"w","type":"html","payload":{"html":"<main></main>"}}""")]
  public void AJsonUpsertOfAnotherPage_StartsClean_AndTheTrackerCanReturn(string body)
  {
    var store = Seed(true);
    var window = store.CreateOrUpsert(JsonNode.Parse(body)!.AsObject()).Window;
    Assert.Null(window.State);
    Assert.False(window.KeepState);
    Assert.True(store.UpsertHtml("<main></main>", "w", data: Data("b"), template: "agent-tracker", keepState: true).Window.KeepState);
  }

  [Fact]
  public void PatchingTheHtml_DropsKeptState()
  {
    var window = Seed(true).Patch("w", JsonNode.Parse("""{"payload":{"html":"<p>other</p>"}}""")!.AsObject());
    Assert.Null(window.State);
  }
}
