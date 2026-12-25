using System.Text.Json;
using System.Text.RegularExpressions;

namespace Quixote.Host;

/// <summary>
/// Pure, transport-agnostic renderer for `type: "html"` ChatWindow iframe documents.
/// </summary>
public static partial class HtmlWindowFrameRenderer
{
  public const string ContentType = "text/html; charset=utf-8";

  public const string ContentSecurityPolicy =
    "default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; " +
    "img-src data: blob:; font-src data:; connect-src 'none'; object-src 'none'; " +
    "base-uri 'none'; form-action 'none'; frame-ancestors 'self'";

  private const string ThemeStyles = """
    <style data-quixote-tokens>
    :root, :root[data-theme="light"] {
      --canvas: #f3efe6;
      --surface: #f8f5ee;
      --ink: #2d2a25;
      --muted: #797165;
      --code-bg: #efefe9;
      --code-border: #d2d1c9;
      --syn-keyword: #4d647a;
      --syn-type: #4c6b5b;
      --syn-string: #9d6350;
      --syn-function: #6c5a74;
      --syn-number: #8e7040;
      --syn-comment: #6f7574;
      --sans: "Inter", system-ui, sans-serif;
      --serif: "Source Serif 4", Georgia, serif;
      --mono: "JetBrains Mono", Consolas, monospace;
      color-scheme: light;
    }
    :root[data-theme="dark"] {
      --canvas: #1c1714;
      --surface: #251f1b;
      --ink: #eee6dc;
      --muted: #a99c8d;
      --code-bg: #201d1b;
      --code-border: #3c3632;
      --syn-keyword: #8ea8c2;
      --syn-type: #8eae99;
      --syn-string: #cc907a;
      --syn-function: #b29dba;
      --syn-number: #cca970;
      --syn-comment: #8a908f;
      --sans: "Inter", system-ui, sans-serif;
      --serif: "Source Serif 4", Georgia, serif;
      --mono: "JetBrains Mono", Consolas, monospace;
      color-scheme: dark;
    }
    html, body {
      margin: 0;
      background: var(--canvas);
      color: var(--ink);
      font-family: var(--sans);
    }
    </style>
    """;

  public static string Render(ChatWindow window, string? themeQuery = null)
  {
    if (!string.Equals(window.Type, "html", StringComparison.Ordinal))
    {
      throw new InvalidOperationException($"Window '{window.Id}' is not of type 'html'.");
    }

    var theme = NormalizeTheme(themeQuery);
    var html = ExtractHtml(window.Payload);
    var initialDataJson = ExtractDataJson(window.Payload);
    var idJson = JsonSerializer.Serialize(window.Id);
    var themeJson = JsonSerializer.Serialize(theme);

    var headInject = $"{ThemeStyles}\n{BuildBridgeScript(idJson, themeJson, initialDataJson)}";

    // If the agent authored a full HTML document, inject tokens + bridge into <head>
    // and stamp data-theme on <html> so we never produce nested <html> documents.
    if (HtmlOpenTagPattern().IsMatch(html))
    {
      var withTheme = HtmlOpenTagPattern().Replace(html, m =>
      {
        var tag = m.Value;
        return tag.Contains("data-theme=", StringComparison.OrdinalIgnoreCase)
          ? tag
          : tag[..^1] + $" data-theme=\"{theme}\">";
      }, 1);

      if (HeadOpenTagPattern().IsMatch(withTheme))
      {
        return HeadOpenTagPattern().Replace(withTheme, m => $"{m.Value}\n{headInject}\n", 1);
      }

      return HtmlOpenTagPattern().Replace(withTheme, m => $"{m.Value}\n<head>\n{headInject}\n</head>\n", 1);
    }

    return $"""
      <!doctype html>
      <html data-theme="{theme}">
      <head>
      <meta charset="utf-8">
      <meta name="viewport" content="width=device-width, initial-scale=1">
      {headInject}
      </head>
      <body>
      {html}
      </body>
      </html>
      """;
  }

  private static string NormalizeTheme(string? theme) =>
    string.Equals(theme, "dark", StringComparison.OrdinalIgnoreCase) ? "dark" : "light";

  private static string ExtractHtml(JsonElement payload)
  {
    if (payload.ValueKind == JsonValueKind.Object &&
        payload.TryGetProperty("html", out var htmlProp) &&
        htmlProp.ValueKind == JsonValueKind.String)
    {
      return htmlProp.GetString() ?? string.Empty;
    }
    return string.Empty;
  }

  private static string ExtractDataJson(JsonElement payload)
  {
    if (payload.ValueKind == JsonValueKind.Object &&
        payload.TryGetProperty("data", out var dataProp) &&
        dataProp.ValueKind != JsonValueKind.Undefined &&
        dataProp.ValueKind != JsonValueKind.Null)
    {
      // Default JsonSerializer escapes <, >, & as \u003c etc., preventing </script> breakout.
      return JsonSerializer.Serialize(dataProp);
    }
    return "{}";
  }

  private static string BuildBridgeScript(string idJson, string themeJson, string initialDataJson) => $$$"""
    <script data-quixote-bridge>
    (function(){
      var id={{{idJson}}},theme={{{themeJson}}},data={{{initialDataJson}}},dCbs=[],tCbs=[];
      var post=function(m){try{parent.postMessage(m,"*")}catch(_){}};
      window.quixote={
        id:id,
        get data(){return data},
        get theme(){return theme},
        onData:function(fn){if(typeof fn==="function"){dCbs.push(fn);fn(data)}},
        onTheme:function(fn){if(typeof fn==="function"){tCbs.push(fn);fn(theme)}}
      };
      window.addEventListener("message",function(e){
        var m=e&&e.data;if(!m||typeof m!=="object")return;
        if(m.type==="qx:data"){data=m.data;dCbs.forEach(function(fn){fn(data)})}
        else if(m.type==="qx:theme"){
          if(m.theme==="dark"||m.theme==="light"){theme=m.theme;document.documentElement.dataset.theme=theme}
          if(m.tokens&&typeof m.tokens==="object"){Object.keys(m.tokens).forEach(function(k){if(k.indexOf("--")===0)document.documentElement.style.setProperty(k,m.tokens[k])})}
          tCbs.forEach(function(fn){fn(theme,m.tokens)})
        }
      });
      var lastH=0,emitH=function(){var h=Math.ceil(Math.max(document.documentElement.scrollHeight,document.body?document.body.scrollHeight:0));if(h>0&&h!==lastH){lastH=h;post({type:"qx:resize",id:id,height:h})}};
      if(typeof ResizeObserver!=="undefined"){var ro=new ResizeObserver(emitH);window.addEventListener("DOMContentLoaded",function(){ro.observe(document.documentElement);if(document.body)ro.observe(document.body);emitH()})}
      window.addEventListener("load",emitH);
      window.addEventListener("error",function(e){post({type:"qx:error",id:id,message:String(e.message||"Script error"),stack:e.error&&e.error.stack?String(e.error.stack):""})});
      window.addEventListener("unhandledrejection",function(e){var r=e&&e.reason;post({type:"qx:error",id:id,message:String(r&&r.message||r||"Unhandled rejection"),stack:r&&r.stack?String(r.stack):""})});
    })();
    </script>
    """;

  [GeneratedRegex(@"<html\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
  private static partial Regex HtmlOpenTagPattern();

  [GeneratedRegex(@"<head\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
  private static partial Regex HeadOpenTagPattern();
}
