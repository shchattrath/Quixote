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

    foreach (var family in new[] { "Inter", "Source Serif 4", "JetBrains Mono" })
    {
      Assert.Contains($"@font-face{{font-family:\"{family}\"", html);
    }

    // Defaults come first and carry no !important, so the window's own fonts win.
    Assert.True(html.IndexOf(":where(h1", StringComparison.Ordinal) < html.IndexOf("Comic Sans", StringComparison.Ordinal));
    Assert.DoesNotContain("!important", html[..html.IndexOf("Comic Sans", StringComparison.Ordinal)]);
    Assert.DoesNotContain("url(http", html);
  }
}
