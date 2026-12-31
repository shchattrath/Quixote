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
      --canvas: #fbf9f4;
      --surface: #fbf9f4;
      --button: #ece6da;
      --accent: #87523d;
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
      --sans: "Bitter", Georgia, serif;
      --serif: "Bitter", Georgia, serif;
      --mono: "JetBrains Mono", Consolas, monospace;
      color-scheme: light;
    }
    :root[data-theme="dark"] {
      --canvas: #2e2621;
      --surface: #2e2621;
      --button: #3a312b;
      --accent: #aa745f;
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
      --sans: "Bitter", Georgia, serif;
      --serif: "Bitter", Georgia, serif;
      --mono: "JetBrains Mono", Consolas, monospace;
      color-scheme: dark;
    }
    html, body {
      margin: 0;
      background: var(--canvas);
      color: var(--ink);
      font-family: var(--sans);
    }
    /* One long line in a header or footer must not widen the page and push the rest out of view. A group of only buttons, and everything outside them, keeps its size; any rule of the page wins. */
    :where(header, footer, :is(header, footer) > :is(div, form, p, section):not(:has(> :is(button, a, input, select)):not(:has(> :not(button, a, input, select))))) { min-width: 0; }
    </style>
    """;

  /// <summary>Plain defaults for a small window that is only as tall as its content; any rule of the page wins.</summary>
  private const string CenteredStyles = """
    <style data-quixote-centered>
    :where(*) { box-sizing: border-box; }
    body { display: flow-root; font: 500 14px/1.5 var(--sans); overflow: hidden; -webkit-user-select: none; user-select: none; }
    :where(html[data-quixote-tall]) { overflow-y: auto; }
    :where(button) { font: inherit; color: inherit; border: 0; border-radius: 9px; background: var(--button); padding: 5px 11px; cursor: pointer; transition: transform .2s cubic-bezier(.22,1,.36,1), background .2s cubic-bezier(.6,0,.2,1); }
    :where(button:active) { transform: scale(.96); }
    :where(input[type="checkbox"]) { color-scheme: light; }
    :where(.row) { display: flex; justify-content: space-between; align-items: center; padding: 6px 2px; animation: qx-row .4s cubic-bezier(.22,1,.36,1) both; }
    :where(.done) { text-decoration: line-through; color: var(--muted); }
    :where(.big) { font-size: 38px; font-weight: 700; }
    :where(.bar) { height: 8px; border-radius: 5px; background: var(--button); overflow: hidden; }
    :where(.bar > i) { display: block; height: 100%; background: var(--accent); transition: width .5s cubic-bezier(.22,1,.36,1); }
    :where(.cols) { display: flex; gap: 8px; align-items: flex-end; height: 120px; }
    :where(.cols > *) { flex: 1; text-align: center; font-size: 12px; color: var(--muted); }
    :where(.cols i) { display: block; max-height: 102px; background: var(--accent); border-radius: 6px 6px 0 0; transition: height .6s cubic-bezier(.22,1,.36,1); }
    @keyframes qx-row { from { opacity: 0; transform: translateY(26px); } }
    @media (prefers-reduced-motion: reduce) { *, *::before, *::after { animation: none !important; transition: none !important; } }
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
    var centered = IsCentered(html) ? CenteredStyles : string.Empty;
    var headInject = $"{ThemeStyles}\n{centered}{WindowFonts.Style}\n{shelfBlock}{BuildBridgeScript(idJson, themeJson, initialDataJson, window.InternetApproved)}";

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

  /// <summary>Read the same way as in Quixote.Web's windowOptions.ts, so the page and the card around it agree.</summary>
  private static bool IsCentered(string html)
  {
    var block = OptionsPattern().Match(html);
    if (!block.Success)
    {
      return false;
    }

    try
    {
      using var options = JsonDocument.Parse(block.Groups[1].Value);
      return options.RootElement.ValueKind == JsonValueKind.Object &&
        options.RootElement.TryGetProperty("layout", out var layout) &&
        layout.ValueKind == JsonValueKind.String &&
        layout.ValueEquals("centered");
    }
    catch (JsonException)
    {
      return false;
    }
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
      var id={{{idJson}}},theme={{{themeJson}}},data={{{initialDataJson}}},hasInternet={{{(internetApproved ? "true" : "false")}}},dCbs=[],tCbs=[],iCbs=[],toolHandler=null,aCbs=[],agent=null,rpcSeq=0,pending={},gen=0,ownFrom=0,ownTo=-1;
      var sendToHost=function(m){try{parent.postMessage(m,"*")}catch(_){}};
      var rpc=function(op,payload){
        return new Promise(function(resolve,reject){
          var rid="rpc_"+(++rpcSeq);
          pending[rid]={resolve:resolve,reject:reject};
          sendToHost({type:"qx:rpc",id:id,rid:rid,op:op,payload:payload||{}});
        });
      };
      // The last revision this window has seen, for saves that do not name one. A STALE error never updates it.
      var rev=null,saves=Promise.resolve(null);
      function seen(r){if(r&&typeof r.revision==="number")rev=Math.max(rev,r.revision);return r}
      // A page that keeps sending the revision it loaded must not conflict with its own saves.
      // ownFrom..ownTo were all written by this page, so anyone else's write still makes it stale.
      function commit(opts){
        var e=opts.expectedRevision;
        if(typeof e==="number"&&e>=ownFrom&&e<ownTo){opts=Object.assign({},opts,{expectedRevision:ownTo});e=ownTo}
        return rpc("commitState",opts).then(function(r){if(r&&typeof r.revision==="number"){if(e!==ownTo)ownFrom=e;ownTo=r.revision}return seen(r)});
      }
      function commitState(a,b){
        var keys=a&&typeof a==="object"?Object.keys(a):[];
        var wrapped=b===undefined&&keys.indexOf("state")>=0&&(keys.indexOf("expectedRevision")>=0||(a.state&&typeof a.state==="object"&&keys.every(function(k){return k==="state"||k==="stateSchemaVersion"})));
        var opts=wrapped?a:{state:a,expectedRevision:b};
        // Saves go one at a time, so two quick edits do not collide. A save without a revision uses what the window had read when it saved.
        var named=opts.expectedRevision!=null,base=rev,copy=JSON.parse(JSON.stringify(opts));
        var run=saves.then(function(own){
          if(!named&&base!==null)copy.expectedRevision=Math.max(base,own);
          return commit(copy);
        });
        saves=Promise.all([saves,run.catch(function(){return null})]).then(function(v){return v[1]?v[1].revision:v[0]});
        return run;
      }
      window.quixote={
        id:id,
        get data(){return data},
        get theme(){return theme},
        get hasInternet(){return hasInternet},
        onData:function(fn){if(typeof fn==="function"){dCbs.push(fn);fn(data)}},
        onTheme:function(fn){if(typeof fn==="function"){tCbs.push(fn);fn(theme)}},
        onAgent:function(fn){if(typeof fn!=="function")return;aCbs.push(fn);if(agent)fn(agent);else sendToHost({type:"qx:agent_subscribe",id:id})},
        setStatus:function(text){sendToHost({type:"qx:status",id:id,text:String(text)})},
        showSketches:function(){sendToHost({type:"qx:sketches",id:id})},
        fold:function(){sendToHost({type:"qx:fold",id:id})},
        openChat:function(){sendToHost({type:"qx:open_chat",id:id})},
        requestInternet:function(reason){
          if(hasInternet)return Promise.resolve(true);
          return new Promise(function(resolve){
            iCbs.push(resolve);
            sendToHost({type:"qx:request_internet",id:id,reason:typeof reason==="string"?reason.slice(0,240):""});
          });
        },
        getState:function(){return rpc("getState").then(seen)},
        commitState:commitState,
        registerTools:function(tools){return rpc("registerTools",{tools:Array.isArray(tools)?tools:[]}).then(function(r){var g=r&&(typeof r.registrationGeneration==="number"?r.registrationGeneration:r.generation);if(typeof g==="number")gen=g;return r})},
        onToolCall:function(fn){toolHandler=typeof fn==="function"?fn:null},
        openLink:function(url){return rpc("openLink",{url:url})},
        send:function(a,b,c){var opts=(typeof a==="string")?{action:a,input:b,summary:c}:(a||{});return rpc("send",opts)}
      };
      window.addEventListener("message",function(e){
        var m=e&&e.data;if(!m||typeof m!=="object")return;
        if(m.type==="qx:revision"){if(rev!==null)seen(m)}
        else if(m.type==="qx:data"){data=m.data;dCbs.forEach(function(fn){fn(data)})}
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
      // A small card shows no scrollbar while it grows. If its window stays shorter than it, it has to scroll.
      if(document.querySelector("style[data-quixote-centered]")){
        var tallT=0,tall=function(){clearTimeout(tallT);tallT=setTimeout(function(){if(document.body)document.documentElement.toggleAttribute("data-quixote-tall",document.body.getBoundingClientRect().height>window.innerHeight+1)},300)};
        window.addEventListener("DOMContentLoaded",function(){new ResizeObserver(tall).observe(document.body)});
        window.addEventListener("resize",tall);
      }
      // Quixote skips the height while the window fills a pane, so tell it again when the frame changes size.
      window.addEventListener("resize",function(){lastH=0;emitH()});
      window.addEventListener("keydown",function(e){
        if(e.key!=="Escape"||e.isComposing||e.repeat||document.querySelector("dialog:modal"))return;
        // Checked after the window's own handlers have had their turn.
        setTimeout(function(){if(!e.defaultPrevented)sendToHost({type:"qx:escape",id:id})},0);
      });
      // What the user typed or picked is reported to Quixote, so it survives the window moving to a tab and back.
      var touched={},sent="{}";
      var fields=function(fn){Array.prototype.forEach.call(document.querySelectorAll("input,textarea,select"),function(el,i){
        if(!/^(password|file|hidden|submit|button|reset|image)$/.test(el.type))fn(el,i+":"+el.type+":"+(el.id||el.name));
      })};
      var report=function(){
        var out={};fields(function(el,k){if(!touched[k])return;out[k]=el.type==="checkbox"||el.type==="radio"?el.checked:el.multiple?Array.prototype.map.call(el.selectedOptions,function(o){return o.value}):el.value});
        var next=JSON.stringify(out);if(next!==sent){sent=next;sendToHost({type:"qx:form",id:id,fields:out})}
      };
      var onEdit=function(e){fields(function(el,k){if(el===e.target)touched[k]=true});report()};
      window.addEventListener("input",onEdit,true);
      window.addEventListener("change",onEdit,true);
      // Catches fields that the window's own script clears or changes.
      var later=function(){if(sent!=="{}")setTimeout(report,0)};
      window.addEventListener("keyup",later,true);
      window.addEventListener("click",later,true);
      setInterval(function(){if(sent!=="{}")report()},500);
      var restore=function(saved){fields(function(el,k){
        if(touched[k]||!Object.prototype.hasOwnProperty.call(saved,k))return;
        var v=saved[k];
        touched[k]=true;
        // A real click, so React notices; it fires input and change itself.
        if(el.type==="checkbox"||el.type==="radio"){if(el.checked!==(v===true)&&(v===true||el.type==="checkbox"))el.click();return}
        if(el.multiple)Array.prototype.forEach.call(el.options,function(o){o.selected=Array.isArray(v)&&v.indexOf(o.value)>=0});
        else Object.getOwnPropertyDescriptor(Object.getPrototypeOf(el),"value").set.call(el,v); // the native setter, so React notices
        el.dispatchEvent(new Event("input",{bubbles:true}));el.dispatchEvent(new Event("change",{bubbles:true}));
      })};
      window.addEventListener("message",function(e){
        // Other windows are sandboxed (origin "null"); only Quixote may fill fields. From a pop-out it is not `parent`.
        var m=e&&e.data;if(e.origin==="null"||!m||m.type!=="qx:form_restore"||!m.fields)return;
        // Some windows build their fields a moment after loading.
        [0,100,600].forEach(function(ms){setTimeout(function(){restore(m.fields)},ms)});
      });
      // A centered window can be pulled by any part that is not a control; Quixote does the moving.
      if(document.querySelector("style[data-quixote-centered]"))window.addEventListener("pointerdown",function(e){
        if(e.defaultPrevented||e.button!==0||e.pointerType==="touch"||e.target.closest("button,a,input,select,textarea,label,summary,canvas,video,audio,[contenteditable],[draggable],[tabindex],[role],[onclick]")||getComputedStyle(e.target).userSelect==="text")return;
        var tell=function(phase,at){sendToHost({type:"qx:drag",id:id,phase:phase,pointer:e.pointerId,x:at.clientX,y:at.clientY,screenX:at.screenX,screenY:at.screenY})};
        var move=function(at){tell("move",at)};
        var end=function(at){tell(at.type==="pointerup"?"up":"cancel",at);window.removeEventListener("pointermove",move);window.removeEventListener("pointerup",end);window.removeEventListener("pointercancel",end)};
        window.addEventListener("pointermove",move);window.addEventListener("pointerup",end);window.addEventListener("pointercancel",end);
        tell("down",e);
      });
      window.addEventListener("error",function(e){sendToHost({type:"qx:error",id:id,message:String(e.message||"Script error"),stack:e.error&&e.error.stack?String(e.error.stack):""})});
      window.addEventListener("unhandledrejection",function(e){var r=e&&e.reason;sendToHost({type:"qx:error",id:id,message:String(r&&r.message||r||"Unhandled rejection"),stack:r&&r.stack?String(r.stack):""})});
    })();
    </script>
    """;

  [GeneratedRegex(@"<script\b[^>]*\bdata-quixote-options\b[^>]*>([\s\S]*?)</script>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
  private static partial Regex OptionsPattern();

  [GeneratedRegex(@"<html\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
  private static partial Regex HtmlOpenTagPattern();

  [GeneratedRegex(@"<head\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
  private static partial Regex HeadOpenTagPattern();
}
