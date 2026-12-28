using System.Text;

namespace Quixote.Host;

/// <summary>
/// Quixote's own fonts for windows. Windows cannot load files from the app, so they are inlined as data URLs.
/// </summary>
internal static class WindowFonts
{
  // Important rules in the first cascade layer beat a window's stylesheets, even their !important (only an inline
  // !important still wins). Private family names stop a window's own @font-face from replacing the glyphs. Literal stacks, so
  // redefining --sans/--serif/--mono changes nothing. The :where defaults match the app and stay overridable.
  private const string Lock = """
    @layer quixote-fonts {
      *, ::before, ::after, ::placeholder { font-family: inherit !important; }
      html, body { font-family: "QX Sans", system-ui, sans-serif !important; }
      h1, h2, h3, .serif { font-family: "QX Serif", Georgia, serif !important; }
      code, pre, kbd, samp, .mono { font-family: "QX Mono", Consolas, monospace !important; }
    }
    :where(body) { font-size: 14px; line-height: 1.5; }
    :where(h1, h2, h3) { font-weight: 500; }
    """;

  private static readonly Lazy<string> Css = new(Build);

  public static string Style => Css.Value;

  private static string Build()
  {
    const string latin = "U+0000-00FF,U+0131,U+0152-0153,U+02BB-02BC,U+02C6,U+02DA,U+02DC,U+0304,U+0308,U+0329,U+2000-206F,U+20AC,U+2122,U+2191,U+2193,U+2212,U+2215,U+FEFF,U+FFFD";
    const string latinExt = "U+0100-02BA,U+02BD-02C5,U+02C7-02CC,U+02CE-02D7,U+02DD-02FF,U+1D00-1DBF,U+1E00-1E9F,U+1EF2-1EFF,U+2020,U+20A0-20AB,U+20AD-20C0,U+2113,U+2C60-2C7F,U+A720-A7FF";
    var assembly = typeof(WindowFonts).Assembly;
    var css = new StringBuilder("<style data-quixote-fonts>\n");
    foreach (var (file, family, weights) in new[]
    {
      ("inter", "QX Sans", new[] { 400, 500, 600 }),
      ("source-serif-4", "QX Serif", new[] { 400, 500, 600 }),
      ("jetbrains-mono", "QX Mono", new[] { 400, 500 })
    })
    {
      foreach (var weight in weights)
      {
        foreach (var (subset, range) in new[] { ("latin", latin), ("latin-ext", latinExt) })
        {
          using var stream = assembly.GetManifestResourceStream($"fonts/{file}-{subset}-{weight}-normal.woff2")!;
          using var bytes = new MemoryStream();
          stream.CopyTo(bytes);
          css.Append($"@font-face{{font-family:\"{family}\";font-weight:{weight};font-display:block;unicode-range:{range};")
            .Append($"src:url(data:font/woff2;base64,{Convert.ToBase64String(bytes.ToArray())}) format(\"woff2\")}}\n");
        }
      }
    }

    return css.Append(Lock).Append("\n</style>").ToString();
  }
}
