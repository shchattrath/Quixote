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

  public const string InternetApprovedContentSecurityPolicy =
    "default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; " +
    "img-src https: data: blob:; media-src https: data: blob:; font-src https: data:; " +
    "connect-src https:; object-src 'none'; base-uri 'none'; form-action 'none'; frame-ancestors 'self'";

  public static string GetContentSecurityPolicy(ChatWindow window) =>
    window.InternetApproved ? InternetApprovedContentSecurityPolicy : ContentSecurityPolicy;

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

  public static string Render(ChatWindow window, string? themeQuery = null, string? extraHeadHtml = null)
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

    var shelfBlock = string.IsNullOrWhiteSpace(extraHeadHtml) ? string.Empty : $"{extraHeadHtml}\n";
    var headInject = $"{ThemeStyles}\n{WindowFonts.Style}\n{shelfBlock}{BuildBridgeScript(idJson, themeJson, initialDataJson, window.InternetApproved)}";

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

  private static string BuildBridgeScript(string idJson, string themeJson, string initialDataJson, bool internetApproved) => $$$"""
    <script data-quixote-bridge>
    (function(){
      var id={{{idJson}}},theme={{{themeJson}}},data={{{initialDataJson}}},hasInternet={{{(internetApproved ? "true" : "false")}}},dCbs=[],tCbs=[],iCbs=[],toolHandler=null,aCbs=[],agent=null,rpcSeq=0,pending={},gen=0;
      var sendToHost=function(m){try{parent.postMessage(m,"*")}catch(_){}};
      var rpc=function(op,payload){
        return new Promise(function(resolve,reject){
          var rid="rpc_"+(++rpcSeq);
          pending[rid]={resolve:resolve,reject:reject};
          sendToHost({type:"qx:rpc",id:id,rid:rid,op:op,payload:payload||{}});
        });
      };
      window.quixote={
        id:id,
        get data(){return data},
        get theme(){return theme},
        get hasInternet(){return hasInternet},
        onData:function(fn){if(typeof fn==="function"){dCbs.push(fn);fn(data)}},
        onTheme:function(fn){if(typeof fn==="function"){tCbs.push(fn);fn(theme)}},
        onAgent:function(fn){if(typeof fn!=="function")return;aCbs.push(fn);if(agent)fn(agent);else sendToHost({type:"qx:agent_subscribe",id:id})},
        openChat:function(){sendToHost({type:"qx:open_chat",id:id})},
        requestInternet:function(reason){
          if(hasInternet)return Promise.resolve(true);
          return new Promise(function(resolve){
            iCbs.push(resolve);
            sendToHost({type:"qx:request_internet",id:id,reason:typeof reason==="string"?reason.slice(0,240):""});
          });
        },
        getState:function(){return rpc("getState")},
        commitState:function(a,b){var opts=(b!==undefined||!a||typeof a!=="object"||!Object.prototype.hasOwnProperty.call(a,"expectedRevision"))?{state:a,expectedRevision:b}:a;return rpc("commitState",opts)},
        registerTools:function(tools){return rpc("registerTools",{tools:Array.isArray(tools)?tools:[]}).then(function(r){var g=r&&(typeof r.registrationGeneration==="number"?r.registrationGeneration:r.generation);if(typeof g==="number")gen=g;return r})},
        onToolCall:function(fn){toolHandler=typeof fn==="function"?fn:null},
        openLink:function(url){return rpc("openLink",{url:url})},
        askAgent:function(text){return rpc("askAgent",{text:text})},
        send:function(a,b,c){var opts=(typeof a==="string")?{action:a,input:b,summary:c}:(a||{});return rpc("send",opts)}
      };
      window.addEventListener("message",function(e){
        var m=e&&e.data;if(!m||typeof m!=="object")return;
        if(m.type==="qx:data"){data=m.data;dCbs.forEach(function(fn){fn(data)})}
        else if(m.type==="qx:agent"){agent=m.agent;aCbs.forEach(function(fn){fn(agent)})}
        else if(m.type==="qx:internet_result"){
          var approved=Boolean(m.approved);if(approved)hasInternet=true;
          var list=iCbs.splice(0,iCbs.length);list.forEach(function(fn){fn(approved)});
        }
        else if(m.type==="qx:theme"){
          if(m.theme==="dark"||m.theme==="light"){theme=m.theme;document.documentElement.dataset.theme=theme}
          if(m.tokens&&typeof m.tokens==="object"){Object.keys(m.tokens).forEach(function(k){if(k.indexOf("--")===0)document.documentElement.style.setProperty(k,m.tokens[k])})}
          tCbs.forEach(function(fn){fn(theme,m.tokens)})
        }
        else if(m.type==="qx:rpc_res"&&m.rid&&pending[m.rid]){
          var p=pending[m.rid];delete pending[m.rid];
          if(m.ok){p.resolve(m.result)}else{var err=new Error(m.error&&m.error.message||"Bridge error");err.code=m.error&&m.error.code||"BRIDGE_ERROR";if(m.error&&typeof m.error.currentRevision==="number")err.currentRevision=m.error.currentRevision;p.reject(err)}
        }
        else if(m.type==="qx:tool_call"&&m.requestId){
          if(!toolHandler){sendToHost({type:"qx:tool_result",id:id,requestId:m.requestId,generation:gen,ok:false,errorCode:"WINDOW_NOT_READY",errorMessage:"No tool handler registered."});return}
          Promise.resolve().then(function(){return toolHandler({requestId:m.requestId,name:m.tool,tool:m.tool,args:m.args||{},expectedRevision:m.expectedRevision})}).then(function(out){
            var hasNext=out&&typeof out==="object"&&Object.prototype.hasOwnProperty.call(out,"nextState");
            sendToHost({type:"qx:tool_result",id:id,requestId:m.requestId,generation:gen,ok:true,result:hasNext?out.result:out,nextState:hasNext?out.nextState:undefined,expectedRevision:m.expectedRevision});
          },function(err){
            sendToHost({type:"qx:tool_result",id:id,requestId:m.requestId,generation:gen,ok:false,errorCode:err&&err.code||"TOOL_ERROR",errorMessage:String(err&&err.message||err||"Tool error")});
          });
        }
      });
      var lastH=0,emitH=function(){if(!document.body)return;var h=Math.ceil(document.body.getBoundingClientRect().height);if(h>0&&h!==lastH){lastH=h;sendToHost({type:"qx:resize",id:id,height:h})}};
      if(typeof ResizeObserver!=="undefined"){var ro=new ResizeObserver(emitH);window.addEventListener("DOMContentLoaded",function(){if(document.body)ro.observe(document.body);emitH()})}
      window.addEventListener("load",emitH);
      window.addEventListener("keydown",function(e){
        if(e.key!=="Escape"||e.isComposing||e.repeat||document.querySelector("dialog:modal"))return;
        // Checked after the window's own handlers have had their turn.
        setTimeout(function(){if(!e.defaultPrevented)sendToHost({type:"qx:escape",id:id})},0);
      });
      window.addEventListener("error",function(e){sendToHost({type:"qx:error",id:id,message:String(e.message||"Script error"),stack:e.error&&e.error.stack?String(e.error.stack):""})});
      window.addEventListener("unhandledrejection",function(e){var r=e&&e.reason;sendToHost({type:"qx:error",id:id,message:String(r&&r.message||r||"Unhandled rejection"),stack:r&&r.stack?String(r.stack):""})});
    })();
    </script>
    """;

  [GeneratedRegex(@"<html\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
  private static partial Regex HtmlOpenTagPattern();

  [GeneratedRegex(@"<head\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
  private static partial Regex HeadOpenTagPattern();
}
