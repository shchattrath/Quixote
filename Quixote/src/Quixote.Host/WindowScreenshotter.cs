using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Quixote.Host;

/// <summary>One fresh load of a window, as a reload would show it.</summary>
public sealed record WindowShot(
  string Size,
  int Width,
  int Height,
  string Png,
  string Code,
  string Text,
  int ContentWidth,
  int ContentHeight,
  bool Drawn,
  IReadOnlyList<string> Problems);

/// <summary>
/// Loads a window's frame in a throwaway headless Chromium over the DevTools protocol. Nothing the page
/// does there reaches Quixote: saves stay in this object and sends are refused.
/// </summary>
internal sealed class WindowScreenshotter : IAsyncDisposable
{
  // Frame sizes of the shipped layout at the default desktop window: the inline card and the expanded dialog.
  public const int InlineWidth = 694;
  public const int ExpandedWidth = 1094;
  public const int ExpandedHeight = 648;
  private const int MinInlineHeight = 120, MaxInlineHeight = 680, DefaultInlineHeight = 280;
  private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(10);
  private static readonly TimeSpan Settle = TimeSpan.FromMilliseconds(900);

  private static readonly HttpClient Frames = new(new SocketsHttpHandler { UseProxy = false }) { Timeout = CallTimeout };

  private readonly Process _process;
  private readonly string _profile;
  private readonly ClientWebSocket _socket = new();
  private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonNode>> _calls = new();
  private readonly SemaphoreSlim _send = new(1, 1);
  private int _nextId;
  // The one address each page may load: its own frame. Not its API, and nowhere to navigate to.
  private readonly ConcurrentDictionary<string, string> _allowed = new(StringComparer.Ordinal);
  private Func<string> _newCode = NewCode;

  // Models read these off a picture, so no look-alikes (0/O/D, 8/B, 5/S, 2/Z, 1/I, 6/G, U/V).
  internal static string NewCode() => string.Concat(System.Security.Cryptography.RandomNumberGenerator.GetItems<char>("3479ACEFHKMNPRTWXY", 4));

  private WindowScreenshotter(Process process, string profile)
  {
    _process = process;
    _profile = profile;
  }

  /// <summary>A Chromium-based browser already on this computer, or null.</summary>
  public static string? FindBrowser()
  {
    var chosen = Environment.GetEnvironmentVariable("QUIXOTE_BROWSER");
    if (!string.IsNullOrWhiteSpace(chosen))
    {
      return File.Exists(chosen) ? chosen : null;
    }

    var programs = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
    var programsX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
    string[] candidates = OperatingSystem.IsMacOS()
      ? [
          "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome",
          "/Applications/Microsoft Edge.app/Contents/MacOS/Microsoft Edge",
          "/Applications/Chromium.app/Contents/MacOS/Chromium",
        ]
      : OperatingSystem.IsWindows()
        ? [
            Path.Combine(programs, "Google", "Chrome", "Application", "chrome.exe"),
            Path.Combine(programsX86, "Microsoft", "Edge", "Application", "msedge.exe"),
            Path.Combine(programs, "Microsoft", "Edge", "Application", "msedge.exe"),
          ]
        : ["/usr/bin/google-chrome", "/usr/bin/chromium", "/usr/bin/chromium-browser", "/usr/bin/microsoft-edge"];
    return candidates.FirstOrDefault(File.Exists);
  }

  public static async Task<WindowScreenshotter> StartAsync(string browser, CancellationToken ct, Func<string>? newCode = null)
  {
    var profile = Directory.CreateTempSubdirectory("qx-check-").FullName;
    var start = new ProcessStartInfo(browser) { RedirectStandardError = true, UseShellExecute = false };
    foreach (var arg in new[]
    {
      "--headless=new", "--remote-debugging-port=0", $"--user-data-dir={profile}", "--no-first-run",
      "--no-default-browser-check", "--disable-extensions",
      // The browser reaches nothing, not even this computer: all of it goes to a proxy nobody listens on,
      // and no name resolves. The frame itself is fetched here and handed to the page.
      "--proxy-server=http://127.0.0.1:9", "--proxy-bypass-list=<-loopback>", "--host-resolver-rules=MAP * ~NOTFOUND",
      "--force-webrtc-ip-handling-policy=disable_non_proxied_udp", "--hide-scrollbars", "--mute-audio", "about:blank",
    })
    {
      start.ArgumentList.Add(arg);
    }

    var process = Process.Start(start) ?? throw new InvalidOperationException("The browser did not start.");
    var shots = new WindowScreenshotter(process, profile);
    shots._newCode = newCode ?? shots._newCode;
    try
    {
      using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
      timeout.CancelAfter(CallTimeout);
      const string marker = "DevTools listening on ";
      string? line;
      do
      {
        // WaitAsync as well: a redirected pipe on Windows does not notice the token mid-read.
        line = await process.StandardError.ReadLineAsync(timeout.Token).AsTask().WaitAsync(timeout.Token).ConfigureAwait(false)
          ?? throw new InvalidOperationException("The browser closed while starting.");
      }
      while (!line.StartsWith(marker, StringComparison.Ordinal));

      _ = process.StandardError.ReadToEndAsync(CancellationToken.None);
      await shots._socket.ConnectAsync(new Uri(line[marker.Length..].Trim()), timeout.Token).ConfigureAwait(false);
      _ = shots.ReadAsync();
      await shots.CallAsync("Browser.setDownloadBehavior", new JsonObject { ["behavior"] = "deny" }, null, ct).ConfigureAwait(false);
      return shots;
    }
    catch
    {
      await shots.DisposeAsync().ConfigureAwait(false);
      throw;
    }
  }

  /// <summary>
  /// Loads the frame inline and then expanded. The second load starts from what the first one saved,
  /// which is what the user gets on reload.
  /// </summary>
  public async Task<IReadOnlyList<WindowShot>> CaptureAsync(
    string frameUrl,
    JsonElement state,
    int revision,
    string? dataJson,
    int? requestedHeight,
    CancellationToken ct)
  {
    var saved = new JsonObject { ["state"] = JsonNode.Parse(state.GetRawText()), ["revision"] = revision };
    var height = Math.Clamp(requestedHeight ?? DefaultInlineHeight, MinInlineHeight, MaxInlineHeight);
    var inline = await LoadAsync("inline", frameUrl, saved, dataJson, InlineWidth, height, followResize: true, ct).ConfigureAwait(false);
    var expanded = await LoadAsync("expanded", frameUrl, saved, dataJson, ExpandedWidth, ExpandedHeight, followResize: false, ct).ConfigureAwait(false);
    return [inline, expanded];
  }

  private async Task<WindowShot> LoadAsync(
    string size, string url, JsonObject saved, string? dataJson, int width, int height, bool followResize, CancellationToken ct)
  {
    var target = (await CallAsync("Target.createTarget", new JsonObject { ["url"] = "about:blank" }, null, ct).ConfigureAwait(false))["targetId"]!.GetValue<string>();
    var session = (await CallAsync("Target.attachToTarget", new JsonObject { ["targetId"] = target, ["flatten"] = true }, null, ct).ConfigureAwait(false))["sessionId"]!.GetValue<string>();
    try
    {
      Task<JsonNode> Page(string method, JsonObject? args = null) => CallAsync(method, args ?? [], session, ct);
      Task Resize(int h) => Page("Emulation.setDeviceMetricsOverride", new JsonObject
      {
        ["width"] = width, ["height"] = h, ["deviceScaleFactor"] = 1, ["mobile"] = false,
      });
      async Task<JsonNode?> Evaluate(string script) => (await Page("Runtime.evaluate", new JsonObject
      {
        ["expression"] = script, ["returnByValue"] = true,
      }).ConfigureAwait(false))["result"]?["value"];

      await Page("Page.enable").ConfigureAwait(false);
      _allowed[session] = url;
      await Page("Fetch.enable").ConfigureAwait(false);
      await Resize(height).ConfigureAwait(false);
      await Page("Page.addScriptToEvaluateOnNewDocument", new JsonObject { ["source"] = Stub(saved) }).ConfigureAwait(false);
      await Page("Page.navigate", new JsonObject { ["url"] = url }).ConfigureAwait(false);
      await Task.Delay(Settle, ct).ConfigureAwait(false);
      // The app pushes the data once more when the frame has loaded.
      if (dataJson is not null)
      {
        await Evaluate($"window.postMessage({{type:'qx:data',data:{dataJson}}},'*')").ConfigureAwait(false);
        await Task.Delay(Settle / 2, ct).ConfigureAwait(false);
      }

      if (followResize && (await Evaluate("window.__qxCheck.height").ConfigureAwait(false))?.GetValue<int>() is > 0 and var asked)
      {
        height = Math.Clamp(asked, MinInlineHeight, MaxInlineHeight);
        await Resize(height).ConfigureAwait(false);
        await Task.Delay(Settle / 3, ct).ConfigureAwait(false);
      }

      var code = _newCode();
      var seen = await Evaluate($$"""
        (function(){
          var root=document.documentElement,body=document.body;
          var out={text:(body&&body.innerText||"").trim().slice(0,1200),w:root.scrollWidth,h:root.scrollHeight,
            problems:window.__qxCheck.problems.slice(0,8),saved:window.__qxCheck.saved,
            drawn:!!document.querySelector("canvas,svg,img,video,input,select,textarea,button")};
          var tag=document.createElement("div");tag.textContent="{{code}}";
          tag.style.cssText="position:fixed;right:2px;bottom:2px;z-index:2147483647;font:bold 16px monospace;background:#fff;color:#000;padding:0 3px;border:1px solid #000";
          root.appendChild(tag);return out;
        })()
        """).ConfigureAwait(false) ?? throw new InvalidOperationException("The window page did not answer.");

      var png = (await Page("Page.captureScreenshot", new JsonObject { ["format"] = "png" }).ConfigureAwait(false))["data"]!.GetValue<string>();
      if (seen["saved"] is JsonObject after)
      {
        saved["state"] = after["state"]?.DeepClone();
        saved["revision"] = after["revision"]?.DeepClone();
      }

      return new WindowShot(size, width, height, png, code,
        seen["text"]!.GetValue<string>(), seen["w"]!.GetValue<int>(), seen["h"]!.GetValue<int>(), seen["drawn"]!.GetValue<bool>(),
        [.. seen["problems"]!.AsArray().Select(p => p!.GetValue<string>())]);
    }
    finally
    {
      await CallAsync("Target.closeTarget", new JsonObject { ["targetId"] = target }, null, CancellationToken.None).ConfigureAwait(false);
    }
  }

  // Stands in for the app: the page is its own parent here, so the bridge's messages arrive back at it.
  private static string Stub(JsonObject saved) => $$$"""
    (function(){
      var store={{{saved.ToJsonString()}}};
      var check=window.__qxCheck={height:0,problems:[],saved:null};
      var problem=function(t){t=String(t).slice(0,200);if(check.problems.indexOf(t)<0)check.problems.push(t)};
      window.alert=function(){};window.confirm=function(){return false};window.prompt=function(){return null};
      document.addEventListener("securitypolicyviolation",function(e){problem("Blocked by the window sandbox: "+e.violatedDirective+" "+e.blockedURI)});
      window.addEventListener("message",function(e){
        var m=e.data;if(!m||typeof m!=="object")return;
        if(m.type==="qx:resize")check.height=Math.round(m.height);
        else if(m.type==="qx:error")problem("Script error: "+m.message);
        else if(m.type==="qx:rpc"){
          var p=m.payload||{},res={type:"qx:rpc_res",rid:m.rid,ok:true,result:{}};
          if(m.op==="getState")res.result={state:store.state,revision:store.revision,stateSchemaVersion:1};
          else if(m.op==="commitState"){
            if(p.expectedRevision!==store.revision){
              problem("A save on load was refused: it expected revision "+p.expectedRevision+", the window is at "+store.revision);
              res={type:"qx:rpc_res",rid:m.rid,ok:false,error:{code:"STALE_REVISION",message:"Stale revision",currentRevision:store.revision}};
            }else{store={state:p.state,revision:store.revision+1};check.saved=store;res.result={revision:store.revision}}
          }
          else if(m.op==="registerTools")res.result={registrationGeneration:1};
          else res={type:"qx:rpc_res",rid:m.rid,ok:false,error:{code:"BUSY",message:"Not available during the check"}};
          window.postMessage(res,"*");
        }
      });
    })();
    """;

  private async Task<JsonNode> CallAsync(string method, JsonObject args, string? session, CancellationToken ct)
  {
    var id = Interlocked.Increment(ref _nextId);
    var done = new TaskCompletionSource<JsonNode>(TaskCreationOptions.RunContinuationsAsynchronously);
    _calls[id] = done;
    var message = new JsonObject { ["id"] = id, ["method"] = method, ["params"] = args };
    if (session is not null)
    {
      message["sessionId"] = session;
    }

    await _send.WaitAsync(ct).ConfigureAwait(false);
    try
    {
      await _socket.SendAsync(Encoding.UTF8.GetBytes(message.ToJsonString()), WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
    }
    finally
    {
      _send.Release();
    }

    return await done.Task.WaitAsync(CallTimeout, ct).ConfigureAwait(false);
  }

  private async Task ReadAsync()
  {
    var buffer = new byte[64 * 1024];
    var message = new MemoryStream();
    try
    {
      while (true)
      {
        var part = await _socket.ReceiveAsync(buffer, CancellationToken.None).ConfigureAwait(false);
        if (part.MessageType == WebSocketMessageType.Close)
        {
          break;
        }

        message.Write(buffer, 0, part.Count);
        if (!part.EndOfMessage)
        {
          continue;
        }

        var node = JsonNode.Parse(message.ToArray())!;
        message.SetLength(0);
        if (node["method"]?.GetValue<string>() == "Fetch.requestPaused")
        {
          Answer(node["sessionId"]!.GetValue<string>(), node["params"]!);
          continue;
        }

        if (node["id"]?.GetValue<int>() is { } id && _calls.TryRemove(id, out var call))
        {
          if (node["error"] is { } error)
          {
            call.TrySetException(new InvalidOperationException($"Browser error: {error["message"]}"));
          }
          else
          {
            call.TrySetResult(node["result"]!);
          }
        }
      }
    }
    catch (Exception error) when (error is WebSocketException or ObjectDisposedException or JsonException)
    {
    }

    foreach (var call in _calls.Values)
    {
      call.TrySetException(new InvalidOperationException("The browser closed."));
    }
  }

  // Not awaited: the reader must keep reading for the reply to arrive.
  private void Answer(string session, JsonNode paused)
  {
    var allowed = _allowed.TryGetValue(session, out var url) && paused["request"]!["url"]!.GetValue<string>() == url &&
      paused["request"]!["method"]!.GetValue<string>() == "GET";
    _ = ReplyAsync(session, paused["requestId"]!.GetValue<string>(), allowed ? url : null);
  }

  private async Task ReplyAsync(string session, string requestId, string? frameUrl)
  {
    var args = new JsonObject { ["requestId"] = requestId };
    var method = "Fetch.failRequest";
    try
    {
      if (frameUrl is not null)
      {
        using var response = await Frames.GetAsync(frameUrl).ConfigureAwait(false);
        args["responseCode"] = (int)response.StatusCode;
        args["responseHeaders"] = new JsonArray([.. response.Headers.Concat(response.Content.Headers)
          .SelectMany(h => h.Value.Select(v => (JsonNode)new JsonObject { ["name"] = h.Key, ["value"] = v }))]);
        args["body"] = Convert.ToBase64String(await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false));
        method = "Fetch.fulfillRequest";
      }
    }
    catch (Exception error) when (error is HttpRequestException or TaskCanceledException)
    {
    }

    if (method == "Fetch.failRequest")
    {
      args["errorReason"] = "BlockedByClient";
    }

    await CallAsync(method, args, session, CancellationToken.None).ConfigureAwait(false);
  }

  public async ValueTask DisposeAsync()
  {
    _socket.Dispose();
    try
    {
      _process.Kill(entireProcessTree: true);
      await _process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
    }
    catch (Exception error) when (error is InvalidOperationException or TimeoutException or System.ComponentModel.Win32Exception)
    {
    }

    _process.Dispose();
    try
    {
      Directory.Delete(_profile, recursive: true);
    }
    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
    {
    }
  }
}
