using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Quixote.Engine.Runtimes;
using Quixote.Host;

namespace Quixote.Tests;

public sealed class AgentRuntimesTests : IDisposable
{
  private readonly string _root = Directory.CreateTempSubdirectory("qx-runtimes-").FullName;
  private readonly byte[] _package = Package(Layout());
  private int _downloads;

  public void Dispose()
  {
    try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
  }

  [Fact]
  public async Task Install_DownloadsOnceThenAsksForSignIn()
  {
    using var runtimes = Runtimes(Hash(_package));
    FakeCli(runtimes);

    await Task.WhenAll(runtimes.Install("claude"), runtimes.Install("claude"));

    Assert.Equal(1, _downloads);
    Assert.True(File.Exists(Path.Combine(_root, "claude", "0.120.1", "node_modules", "@agentclientprotocol", "claude-agent-acp", "dist", "index.js")));
    Assert.Equal("signedOut", (await runtimes.GetAsync("claude")).State);
  }

  [Fact]
  public async Task Install_WrongChecksumLeavesNothingAndSaysSo()
  {
    using var runtimes = Runtimes("sha512-" + Convert.ToBase64String(new byte[64]));

    await runtimes.Install("codex");

    Assert.False(Directory.Exists(Path.Combine(_root, "codex", "2.18.0")));
    Assert.False(Directory.Exists(Path.Combine(_root, "codex", ".download")));
    var setup = await runtimes.GetAsync("codex");
    // A codex-acp on PATH would still count as ready.
    if (setup.State != "ready") Assert.Contains("checksum", setup.Error);
  }

  [Fact]
  public async Task SignIn_ShowsTheVendorLink_TakesTheCode_AndBecomesReady()
  {
    using var runtimes = Runtimes(Hash(_package));
    var signedIn = FakeCli(runtimes);
    await runtimes.Install("claude");

    runtimes.SignIn("claude");
    var waiting = await Until(runtimes, "claude", s => s.Url is not null);
    Assert.Equal("signingIn", waiting.State);
    Assert.Equal("https://claude.ai/oauth/authorize?x=1", waiting.Url);

    await runtimes.SubmitCodeAsync("claude", "  the-code ");
    await Until(runtimes, "claude", s => s.State == "ready");
    Assert.Equal("the-code", File.ReadAllText(signedIn));
  }

  [Fact]
  public async Task Install_ADamagedDownloadCanBeDownloadedAgain()
  {
    using var runtimes = Runtimes(Hash(_package));
    FakeCli(runtimes);
    await runtimes.Install("claude");
    var entry = Path.Combine(_root, "claude", "0.120.1", "node_modules", "@agentclientprotocol", "claude-agent-acp", "dist", "index.js");
    File.Delete(entry);

    Assert.Null(runtimes.Launch("claude"));
    await runtimes.Install("claude");

    Assert.Equal(2, _downloads);
    Assert.True(File.Exists(entry));
  }

  [Fact]
  public async Task Install_AQuietConnectionFailsSoItCanBeRetried()
  {
    using var runtimes = new AgentRuntimes(_root, new HttpClient(new Silent()),
      _ => [new RuntimeFile("https://registry.npmjs.org/pkg/-/pkg-1.0.0.tgz", "sha512-", "")]);
    runtimes.StallTimeout = TimeSpan.FromMilliseconds(200);

    await runtimes.Install("claude").WaitAsync(TimeSpan.FromSeconds(10));

    Assert.NotEqual("installing", (await runtimes.GetAsync("claude")).State);
  }

  private sealed class Silent : HttpMessageHandler
  {
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
      await Task.Delay(Timeout.Infinite, ct);
      throw new InvalidOperationException();
    }
  }

  [Fact]
  public async Task Cancel_EndsTheSignInWithoutAnError()
  {
    using var runtimes = Runtimes(Hash(_package));
    FakeCli(runtimes);
    await runtimes.Install("claude");
    runtimes.SignIn("claude");

    runtimes.Cancel("claude");

    var setup = await runtimes.GetAsync("claude");
    Assert.Equal(("signedOut", null), (setup.State, setup.Error));
    await Assert.ThrowsAsync<InvalidOperationException>(() => runtimes.SubmitCodeAsync("claude", "late"));
  }

  [Theory]
  [InlineData("codex", "  https://auth.openai.com/oauth/authorize?a=1", true)]
  [InlineData("antigravity", "  https://accounts.google.com/o/oauth2/auth?a=1", true)]
  [InlineData("claude", "visit: https://claude.com/cai/oauth/authorize?a=1", true)]
  [InlineData("codex", "see https://auth.openai.com.evil.example/x", false)]
  [InlineData("codex", "see https://auth.openai.com@evil.example/x", false)]
  [InlineData("claude", "http://claude.ai/oauth", false)]
  [InlineData("antigravity", "https://claude.ai/oauth", false)]
  public void SignInUrl_OnlyTheVendorsOwnPage(string id, string line, bool accepted) =>
    Assert.Equal(accepted, AgentRuntimes.SignInUrl(id, line) is not null);

  [Theory]
  [InlineData("claude", "win32", "x64", "claude-agent-sdk-win32-x64")]
  [InlineData("codex", "darwin", "arm64", "codex-darwin-arm64")]
  public void ShippedLockFiles_PickThisComputersPackages(string id, string os, string cpu, string native)
  {
    using var stream = typeof(AgentRuntimes).Assembly.GetManifestResourceStream($"{id}.lock.json")!;
    var files = AgentRuntimes.LockedFiles(stream, os, cpu);

    Assert.Contains(files, f => f.Folder.EndsWith(native));
    Assert.DoesNotContain(files, f => f.Folder.Contains("linux") || f.Folder.EndsWith("-musl"));
    Assert.All(files, f => Assert.StartsWith("sha512-", f.Hash));
    Assert.All(files, f => Assert.StartsWith("https://registry.npmjs.org/", f.Url));
  }

  [Fact]
  public async Task ProviderRoutes_UnderTheDesktopAppOnlyItsWindowMayReadOrAct()
  {
    using var runtimes = Runtimes(Hash(_package));
    await using var host = await QuixoteHostSession.StartAsync(new QuixoteHostOptions { RequireWebUi = false, Runtimes = runtimes });
    using var client = new HttpClient { BaseAddress = new Uri(host.WebUiUrl) };
    async Task<HttpStatusCode> Send(HttpMethod method, string path, string? token)
    {
      using var request = new HttpRequestMessage(method, path);
      if (method == HttpMethod.Post) request.Content = new StringContent("{}", Encoding.UTF8, "application/json");
      if (token is not null) request.Headers.Add("X-Quixote-Ui-Token", token);
      return (await client.SendAsync(request)).StatusCode;
    }

    host.SetUiApprovalToken("desktop");

    foreach (var action in new[] { "install", "signin", "code", "cancel" })
    {
      Assert.Equal(HttpStatusCode.Forbidden, await Send(HttpMethod.Post, $"/api/providers/claude/{action}", null));
    }
    Assert.Equal(HttpStatusCode.Forbidden, await Send(HttpMethod.Get, "/api/providers/claude", null));
    Assert.Equal(HttpStatusCode.OK, await Send(HttpMethod.Get, "/api/providers/claude", "desktop"));
    Assert.Equal(HttpStatusCode.OK, await Send(HttpMethod.Get, "/api/providers/copilot", "desktop"));
    Assert.Equal(HttpStatusCode.NotFound, await Send(HttpMethod.Get, "/api/providers/nope", "desktop"));
    Assert.Equal(HttpStatusCode.Conflict, await Send(HttpMethod.Post, "/api/providers/claude/signin", "desktop"));
    Assert.Equal(0, _downloads);
  }

  private AgentRuntimes Runtimes(string hash) => new(_root, new HttpClient(new Served(this)),
    _ => [new RuntimeFile("https://registry.npmjs.org/pkg/-/pkg-1.0.0.tgz", hash, "")]);

  /// <summary>A Node script in place of the vendor's tool: signed in once a code has been written.</summary>
  private string FakeCli(AgentRuntimes runtimes)
  {
    var marker = Path.Combine(_root, "signed-in");
    var script = Path.Combine(_root, "cli.js");
    File.WriteAllText(script, """
      const fs = require('fs'), path = require('path');
      const marker = path.join(__dirname, 'signed-in');
      if (process.argv.includes('status')) process.exit(fs.existsSync(marker) ? 0 : 1);
      console.log("If the browser didn't open, visit: https://claude.ai/oauth/authorize?x=1");
      process.stdin.once('data', d => { fs.writeFileSync(marker, String(d).trim()); process.exit(0); });
      """);
    runtimes.Command = _ => ("node", [script]);
    return marker;
  }

  private static async Task<ProviderSetup> Until(AgentRuntimes runtimes, string id, Func<ProviderSetup, bool> done)
  {
    for (var i = 0; i < 200; i++)
    {
      var setup = await runtimes.GetAsync(id);
      if (done(setup)) return setup;
      await Task.Delay(50);
    }
    throw new TimeoutException();
  }

  private static string Hash(byte[] bytes) => "sha512-" + Convert.ToBase64String(SHA512.HashData(bytes));

  /// <summary>The files a downloaded Claude or Codex must have to count as installed.</summary>
  private static (string, string)[] Layout()
  {
    var os = OperatingSystem.IsWindows() ? "win32" : OperatingSystem.IsMacOS() ? "darwin" : "linux";
    var cpu = System.Runtime.InteropServices.RuntimeInformation.OSArchitecture == System.Runtime.InteropServices.Architecture.Arm64 ? "arm64" : "x64";
    var exe = OperatingSystem.IsWindows() ? ".exe" : "";
    return
    [
      ("package/node_modules/@agentclientprotocol/claude-agent-acp/dist/index.js", "// adapter"),
      ("package/node_modules/@agentclientprotocol/codex-acp/dist/index.js", "// adapter"),
      ($"package/node_modules/@anthropic-ai/claude-agent-sdk-{os}-{cpu}/claude{exe}", "cli"),
      ($"package/node_modules/@openai/codex-{os}-{cpu}/codex{exe}", "cli")
    ];
  }

  private static byte[] Package(params (string Name, string Text)[] files)
  {
    var bytes = new MemoryStream();
    using (var tar = new TarWriter(new GZipStream(bytes, CompressionMode.Compress)))
    {
      foreach (var (name, text) in files)
      {
        tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, name) { DataStream = new MemoryStream(Encoding.UTF8.GetBytes(text)) });
      }
    }
    return bytes.ToArray();
  }

  private sealed class Served(AgentRuntimesTests test) : HttpMessageHandler
  {
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
      if (request.Method == HttpMethod.Get) Interlocked.Increment(ref test._downloads);
      return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(test._package) });
    }
  }
}
