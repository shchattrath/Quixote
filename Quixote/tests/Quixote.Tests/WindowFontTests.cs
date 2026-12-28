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

    Assert.Contains("@layer quixote-fonts", html);
    // The lock must come before anything the window wrote, or its own layers would win.
    Assert.True(html.IndexOf("@layer quixote-fonts", StringComparison.Ordinal) < html.IndexOf("Comic Sans", StringComparison.Ordinal));
    Assert.DoesNotContain("url(http", html);
  }
}
