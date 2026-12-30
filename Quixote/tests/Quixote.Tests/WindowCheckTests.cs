using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using Quixote.Engine;
using Quixote.Host;
using Xunit;

namespace Quixote.Tests;

/// <summary>Real host, real windows and a real headless browser; only the model is a stand-in.</summary>
public sealed class WindowCheckTests
{
  private const string Code = "QX7K";

  [Fact]
  public async Task TurnWithoutWindowChanges_CostsNoExtraCall()
  {
    await using var chat = await Chat.Start((_, _) => Task.FromResult("Hello."));
    await chat.Prompt("hi");
    Assert.Single(chat.Model.Turns);
  }

  [Fact]
  public async Task ClippedWindow_IsShownAsImages_Fixed_AndOnlyThenVerified()
  {
    if (!HasBrowser) return;
    await using var chat = await Chat.Start(async (chat, turn) =>
    {
      if (turn == 1) await chat.Html("w", "<div style='width:2000px'>Total</div>");
      if (turn == 2) await chat.Html("w", "<p>Total</p>");
      return turn == 1 ? "Built it." : $"SEEN: {Code}\nWINDOW CHECK: PASS";
    });
    await chat.Prompt("make a total");

    Assert.Equal(3, chat.Model.Turns.Count);
    var first = chat.Model.Turns[1];
    Assert.Contains("cut off", first[0].Text);
    Assert.Equal(2, first.Count(b => b is { Type: "image", MimeType: "image/png", Data.Length: > 500 }));
    Assert.DoesNotContain("cut off", chat.Model.Turns[2][0].Text);
    Assert.Contains(await chat.Notes(), n => n.StartsWith("Checked how"));
  }

  [Fact]
  public async Task ScriptErrorAndRefusedSave_ReachTheModel_AndTheCheckStopsAfterTwoRounds()
  {
    if (!HasBrowser) return;
    await using var chat = await Chat.Start(async (chat, turn) =>
    {
      // Every turn changes the window again: the check must still stop.
      await chat.Html("w", $$$"""
        <p>v{{{turn}}}</p><script>
        window.parent.postMessage({type:'qx:rpc',rid:'1',op:'commitState',payload:{state:{a:1},expectedRevision:99}},'*');
        missingFunction();
        </script>
        """);
      return $"SEEN: {Code}\nWINDOW CHECK: PASS";
    });
    await chat.Prompt("make it");

    Assert.Equal(3, chat.Model.Turns.Count);
    Assert.Contains("missingFunction", chat.Model.Turns[1][0].Text);
    Assert.Contains("was refused", chat.Model.Turns[1][0].Text);
    Assert.Contains(await chat.Notes(), n => n.Contains("changed after the last screenshot"));
  }

  [Fact]
  public async Task APassDoesNotOutweighAnErrorStillThere()
  {
    if (!HasBrowser) return;
    await using var chat = await Chat.Start(async (chat, turn) =>
    {
      if (turn == 1) await chat.Html("w", "<p>x</p><script>missingFunction()</script>");
      return $"SEEN: {Code}\nWINDOW CHECK: PASS";
    });
    await chat.Prompt("make it");

    Assert.Contains(await chat.Notes(), n => n.Contains("errors are still detected"));
  }

  [Fact]
  public async Task TheCheckedPageCannotLeaveOrReachTheApi()
  {
    if (!HasBrowser) return;
    using var outside = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
    outside.Start();
    var port = ((System.Net.IPEndPoint)outside.LocalEndpoint).Port;
    await using var chat = await Chat.Start(async (chat, turn) =>
    {
      if (turn == 1) await chat.Html("w", $"<p>x</p><a id=d download='qx-check-leak-{port}.txt' href='data:text/plain,x'>d</a><script type=speculationrules>{{\"prefetch\":[{{\"urls\":[\"http://127.0.0.1:{port}/\"],\"eagerness\":\"immediate\"}}]}}</script><script>d.click();try{{const c=new RTCPeerConnection({{iceServers:[{{urls:'turn:127.0.0.1:{port}?transport=tcp',username:'a',credential:'b'}}]}});c.createDataChannel('d');c.createOffer().then(o=>c.setLocalDescription(o))}}catch(e){{}};try{{const f=document.body.appendChild(document.createElement('iframe'));const c=new f.contentWindow.RTCPeerConnection({{iceServers:[{{urls:'turn:127.0.0.1:{port}?transport=tcp',username:'a',credential:'b'}}]}});c.createDataChannel('d');c.createOffer().then(o=>c.setLocalDescription(o))}}catch(e){{}};try{{new WebSocket('ws://127.0.0.1:{port}/')}}catch(e){{}};const l=document.createElement('link');l.rel='preconnect';l.href='http://127.0.0.1:{port}';document.head.appendChild(l);setTimeout(()=>location='http://127.0.0.1:{port}/?leak=1',400)</script>");
      return "ok";
    });
    await chat.Prompt("make it");

    Assert.Contains(chat.Model.Turns[1], b => b.Type == "image");
    Assert.False(outside.Pending());
    Assert.Contains(chat.Model.Turns[1], b => b.Text is { } t && (t.Contains("ERR_BLOCKED_BY_CLIENT") || t.Contains("visible text: \"\"")));
    Assert.False(File.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", $"qx-check-leak-{port}.txt")));
  }

  [Fact]
  public async Task ADrawingWithoutTextIsNotCalledBlank_AndNoEmptyNoteIsLeft()
  {
    if (!HasBrowser) return;
    await using var chat = await Chat.Start(async (chat, turn) =>
    {
      if (turn == 1) await chat.Html("w", "<canvas width='100' height='50'></canvas>");
      return $"SEEN: {Code}\nWINDOW CHECK: PASS";
    });
    await chat.Prompt("draw it");

    var notes = await chat.Notes();
    Assert.Contains(notes, n => n.StartsWith("Checked how"));
    Assert.DoesNotContain("", notes);
  }

  [Theory]
  [InlineData(true, "WINDOW CHECK: PASS", "did not show that it saw")]
  [InlineData(true, $"SEEN: {Code}\nWINDOW CHECK: FAIL - blank", "still sees a problem")]
  [InlineData(false, "fine", "cannot receive images")]
  public async Task NothingIsVerified_WithoutProofAndAPass(bool images, string answer, string reason)
  {
    if (!HasBrowser) return;
    await using var chat = await Chat.Start(async (chat, turn) =>
    {
      if (turn == 1) await chat.Html("w", "<p>x</p>");
      return answer;
    }, images);
    await chat.Prompt("make it");

    Assert.Contains(await chat.Notes(), n => n.Contains(reason));
    Assert.Equal(images ? 2 : 1, chat.Model.Turns.Count);
    Assert.All(chat.Model.Turns.Skip(images ? 2 : 1), _ => Assert.Fail("unexpected call"));
  }

  [Fact]
  public void ProofCodesUseNoLookAlikeCharacters()
  {
    for (var i = 0; i < 500; i++) Assert.Matches("^[3479ACEFHKMNPRTWXY]{4}$", WindowScreenshotter.NewCode());
  }

  private static bool HasBrowser => WindowScreenshotter.FindBrowser() is not null;

  private sealed class Chat : IAsyncDisposable
  {
    private QuixoteHostSession _host = null!;
    private HttpClient _http = null!;
    public Runtime Model { get; private set; } = null!;

    public static async Task<Chat> Start(Func<Chat, int, Task<string>> reply, bool images = true)
    {
      var chat = new Chat();
      chat.Model = new Runtime(turn => reply(chat, turn), images);
      chat._host = await QuixoteHostSession.StartAsync(new QuixoteHostOptions
      {
        RequireWebUi = false, VerifyWindows = true, WindowCheckCode = () => Code, RuntimeFactory = () => chat.Model,
      });
      chat._http = new HttpClient { BaseAddress = new Uri(chat._host.WebUiUrl) };
      chat._http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", chat._host.SessionToken);
      return chat;
    }

    public async Task Prompt(string text) =>
      (await _http.PostAsJsonAsync("/api/session/prompt", new { text })).EnsureSuccessStatusCode();

    public async Task Html(string id, string html)
    {
      using var request = new HttpRequestMessage(HttpMethod.Post, "/api/windows")
      {
        Content = new StringContent(html, Encoding.UTF8, "text/html"),
      };
      request.Headers.Add("X-Quixote-Id", id);
      (await _http.SendAsync(request)).EnsureSuccessStatusCode();
    }

    public async Task<IReadOnlyList<string>> Notes() =>
      (await _http.GetFromJsonAsync<SessionSnapshot>("/api/session"))!.Messages
        .Where(m => m.Role == "system").Select(m => m.Text).ToList();

    public async ValueTask DisposeAsync()
    {
      _http.Dispose();
      await _host.DisposeAsync();
    }
  }

  private sealed class Runtime(Func<int, Task<string>> reply, bool images) : IProviderRuntime
  {
    public List<IReadOnlyList<PromptBlock>> Turns { get; } = [];
    public bool SupportsImages => images;
    public RuntimeConnectionState State { get; private set; } = RuntimeConnectionState.Offline;
    public string? ProviderId { get; private set; }
    public string? Cwd => ".";
    public string? SessionId => "s";
    public IReadOnlyList<ModelOption> AvailableModels => [];
    public string? CurrentModelId => null;
#pragma warning disable CS0067
    public event Action<RuntimeConnectionState, string?>? OnStateChanged;
    public event Action<string>? OnTextChunk;
    public event Action<string>? OnThoughtChunk;
    public event Action<string?>? OnPlanUpdated;
    public event Action<ToolUpdate>? OnToolUpdate;
    public event Action<PermissionRequest>? OnPermissionRequested;
    public event Action<TurnResult>? OnTurnCompleted;
#pragma warning restore CS0067
    public Task<string> StartAsync(string cwd, IReadOnlyList<McpServerConfig>? mcpServers, RuntimeStartOptions options, CancellationToken ct = default)
    {
      State = RuntimeConnectionState.Ready;
      ProviderId = options.ProviderId;
      return Task.FromResult("s");
    }

    public async Task<TurnResult> SendPromptAsync(IReadOnlyList<PromptBlock> blocks, CancellationToken ct = default)
    {
      Turns.Add(blocks);
      OnTextChunk?.Invoke(await reply(Turns.Count));
      var result = new TurnResult("end_turn");
      OnTurnCompleted?.Invoke(result);
      return result;
    }

    public Task CancelTurnAsync(CancellationToken ct = default) => Task.CompletedTask;
    public Task RespondPermissionAsync(string requestId, string? optionId, CancellationToken ct = default) => Task.CompletedTask;
    public Task SetConfigOptionAsync(string key, string value, CancellationToken ct = default) => Task.CompletedTask;
    public Task SetModelAsync(string modelId, CancellationToken ct = default) => Task.CompletedTask;
    public Task StopAsync(CancellationToken ct = default) => Task.CompletedTask;
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
  }
}
