using Quixote.Host;
using Xunit;

namespace Quixote.Tests;

public sealed class WindowFontTests
{
  [Fact]
  public void EveryWindow_GetsQuixotesFonts_WithoutLoadingAnything()
  {
    var window = new ChatWindowStore().UpsertHtml("<html><body><h1 style=\"font-family:Comic Sans MS\">Hi</h1></body></html>", "w").Window;
    var html = HtmlWindowFrameRenderer.Render(window);

    foreach (var family in new[] { "Bitter", "JetBrains Mono" })
    {
      Assert.Contains($"@font-face{{font-family:\"{family}\"", html);
    }

    // Defaults come first and carry no !important, so the window's own fonts win.
    Assert.True(html.IndexOf(":where(h1", StringComparison.Ordinal) < html.IndexOf("Comic Sans", StringComparison.Ordinal));
    Assert.DoesNotContain("!important", html[..html.IndexOf("Comic Sans", StringComparison.Ordinal)]);
    Assert.DoesNotContain("url(http", html);
  }

  [Fact]
  public void OnlyACenteredWindow_GetsTheSmallCardDefaults()
  {
    var store = new ChatWindowStore();
    var plain = HtmlWindowFrameRenderer.Render(store.UpsertHtml("<p>Hi</p>", "plain").Window);
    var small = HtmlWindowFrameRenderer.Render(store.UpsertHtml(
      "<script type=\"application/json\" data-quixote-options>{\"layout\":\"centered\"}</script><p>Hi</p>", "small").Window);

    Assert.DoesNotContain("<style data-quixote-centered>", plain);
    Assert.Contains("<style data-quixote-centered>", small);
  }

  [Theory]
  [InlineData("{\"note\":\"a < b\",\"layout\":\"centered\"}", true)]
  [InlineData("{\"data\":{\"layout\":\"centered\"}}", false)]
  [InlineData("{\"layout\":\"centered\"", false)]
  [InlineData("[]", false)]
  public void TheSmallCard_IsReadFromTheOptions_LikeQuixoteItselfReadsThem(string options, bool centered)
  {
    var html = HtmlWindowFrameRenderer.Render(new ChatWindowStore().UpsertHtml(
      $"<script type=\"application/json\" data-quixote-options>{options}</script><p>Hi</p>", "w").Window);

    Assert.Equal(centered, html.Contains("<style data-quixote-centered>", StringComparison.Ordinal));
  }

  [Fact]
  public void AgentFraming_ExplainsTheSmallCardAndStatus()
  {
    Assert.Contains("data-quixote-options", QuixoteHostSession.DefaultAgentFraming);
    Assert.Contains("quixote.setStatus(", QuixoteHostSession.DefaultAgentFraming);
  }
}
