using System.Collections.Concurrent;
using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Quixote.Engine.Acp;

namespace Quixote.Engine.Runtimes;

/// <summary>State is "missing", "installing", "signedOut", "signingIn" or "ready".</summary>
public sealed record ProviderSetup(string State, int Percent = 0, string? Error = null, string? Url = null, bool External = false);

/// <summary>One pinned download. <paramref name="Hash"/> is "sha512-base64" from npm, or a sha256 in hex.</summary>
public sealed record RuntimeFile(string Url, string Hash, string Folder);

public sealed record RuntimeLaunch(string File, IReadOnlyList<string> Args, IReadOnlyDictionary<string, string> Env);

/// <summary>
/// Downloads the agents Quixote can set up itself, and runs their own sign-in commands.
/// Quixote never reads or stores the credentials; each agent keeps them where it always does.
/// </summary>
public sealed partial class AgentRuntimes : IDisposable
{
  public static AgentRuntimes Shared { get; } = new();

  private static readonly TimeSpan SignInTimeout = TimeSpan.FromMinutes(10);
  private static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(30);
  internal TimeSpan StallTimeout { get; set; } = TimeSpan.FromSeconds(60);

  private readonly string _root;
  private readonly HttpClient _http;
  private readonly Func<string, IReadOnlyList<RuntimeFile>> _files;
  private readonly ConcurrentDictionary<string, Agent> _agents = new(StringComparer.Ordinal);
  private readonly CancellationTokenSource _stop = new();

  private sealed class Agent
  {
    public readonly SemaphoreSlim Checking = new(1, 1);
    public Task? Install;
    public int Percent;
    public Process? Login;
    public string? Url;
    public string? Error;
    public bool? SignedIn;
    public DateTime CheckedAt;
  }

  public AgentRuntimes(string? root = null, HttpClient? http = null, Func<string, IReadOnlyList<RuntimeFile>>? files = null)
  {
    _root = root ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Quixote", "runtimes");
    _http = http ?? new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
    _files = files ?? PinnedFiles;
  }

  public static bool Manages(string id) => id is "claude" or "codex" or "antigravity";

  // Change a version together with its lock file or hashes: the folder name is how an update is noticed.
  private static string Version(string id) => id switch { "claude" => "0.120.1", "codex" => "2.18.0", _ => "1.6.5" };

  private string Home(string id) => Path.Combine(_root, id, Version(id));

  // A folder that lost its program (antivirus, a manual delete) counts as missing, so it can be downloaded again.
  private bool Installed(string id)
  {
    if (!Directory.Exists(Home(id)))
    {
      return false;
    }
    if (id == "antigravity")
    {
      return File.Exists(Cli(id));
    }
    try
    {
      return File.Exists(Entry(id)) && File.Exists(Cli(id));
    }
    catch (Exception error) when (error is IOException or InvalidOperationException)
    {
      return false;
    }
  }

  private string Entry(string id) => Path.Combine(Home(id), "node_modules", "@agentclientprotocol",
    id == "claude" ? "claude-agent-acp" : "codex-acp", "dist", "index.js");

  private static string Os => OperatingSystem.IsWindows() ? "win32" : OperatingSystem.IsMacOS() ? "darwin" : "linux";
  private static string Cpu => RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "arm64" : "x64";

  /// <summary>How to start the downloaded agent, or null when Quixote has not downloaded it.</summary>
  public RuntimeLaunch? Launch(string id)
  {
    if (!Manages(id) || !Installed(id))
    {
      return null;
    }
    if (id == "antigravity")
    {
      return new RuntimeLaunch(Path.Combine(Home(id), OperatingSystem.IsWindows() ? "antigravity.exe" : "antigravity"), [], new Dictionary<string, string>());
    }

    // The desktop app lends its own Node. The preload drops the switch again, so that an
    // Electron app started by the agent still starts as an app.
    var node = Environment.GetEnvironmentVariable("QUIXOTE_NODE");
    var env = new Dictionary<string, string>();
    if (!string.IsNullOrWhiteSpace(node) && File.Exists(node))
    {
      env["ELECTRON_RUN_AS_NODE"] = "1";
    }
    else
    {
      node = ProcessAcpTransportFactory.ResolveExecutable(OperatingSystem.IsWindows() ? ["node.exe"] : ["node"])
        ?? throw new InvalidOperationException("Node.js was not found. Start Quixote from the desktop app, or install Node.js.");
    }
    // Codex's adapter would otherwise start Codex through process.execPath, which is the desktop app.
    if (id == "codex")
    {
      env["CODEX_PATH"] = Cli(id);
    }
    return new RuntimeLaunch(node, ["--require", Path.Combine(Home(id), "preload.cjs"), Entry(id)], env);
  }

  /// <summary>The agent's own command line tool, which signs in and out.</summary>
  private string Cli(string id)
  {
    var exe = OperatingSystem.IsWindows() ? ".exe" : "";
    if (id == "antigravity")
    {
      return Path.Combine(Home(id), "antigravity" + exe);
    }
    var scope = Path.Combine(Home(id), "node_modules", id == "claude" ? "@anthropic-ai" : "@openai");
    var name = (id == "claude" ? "claude" : "codex") + exe;
    var package = (id == "claude" ? "claude-agent-sdk-" : "codex-") + $"{Os}-{Cpu}";
    return Directory.EnumerateFiles(Path.Combine(scope, package), name, SearchOption.AllDirectories).First();
  }

  public async Task<ProviderSetup> GetAsync(string id, CancellationToken ct = default)
  {
    if (!Manages(id))
    {
      return new ProviderSetup("ready");
    }
    var agent = _agents.GetOrAdd(id, _ => new Agent());
    if (agent.Install is { IsCompleted: false })
    {
      return new ProviderSetup("installing", agent.Percent);
    }
    if (!Installed(id))
    {
      // An agent the user installed themselves keeps working as before.
      return ProcessAcpTransportFactory.ResolveExecutable(ProviderCatalog.BuiltIn[id].ExecutableNames) is not null
        ? new ProviderSetup("ready", External: true)
        : new ProviderSetup("missing", Error: agent.Error);
    }
    if (agent.Login is not null)
    {
      return new ProviderSetup("signingIn", Url: agent.Url);
    }

    await agent.Checking.WaitAsync(ct).ConfigureAwait(false);
    try
    {
      // Kept briefly, so that several windows asking do not each start a process.
      if (agent.SignedIn is null || DateTime.UtcNow - agent.CheckedAt > TimeSpan.FromSeconds(15))
      {
        agent.SignedIn = await CheckSignedInAsync(id, ct).ConfigureAwait(false);
        agent.CheckedAt = DateTime.UtcNow;
      }
    }
    catch (Exception error) when (error is not OperationCanceledException || !ct.IsCancellationRequested)
    {
      return new ProviderSetup("signedOut", Error: $"Could not check the sign-in: {error.Message}");
    }
    finally
    {
      agent.Checking.Release();
    }
    return agent.SignedIn == true ? new ProviderSetup("ready") : new ProviderSetup("signedOut", Error: agent.Error);
  }

  private async Task<bool> CheckSignedInAsync(string id, CancellationToken ct)
  {
    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, _stop.Token);
    timeout.CancelAfter(CheckTimeout);
    if (id == "antigravity")
    {
      // It has no status command. A new session is refused when nobody is signed in.
      await using var runtime = new AcpProviderRuntime(new ProcessAcpTransportFactory(this), CheckTimeout);
      try
      {
        await runtime.StartAsync(_root, null, new RuntimeStartOptions(id, Environment: LinkOnly), timeout.Token).ConfigureAwait(false);
        return true;
      }
      catch (InvalidOperationException) when (runtime.State == RuntimeConnectionState.AuthRequired)
      {
        return false;
      }
    }

    using var process = Run(id, id == "claude" ? ["auth", "status"] : ["login", "status"]);
    try
    {
      var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
      var errors = process.StandardError.ReadToEndAsync(timeout.Token);
      await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
      await Task.WhenAll(output, errors).ConfigureAwait(false);
      return process.ExitCode == 0;
    }
    finally
    {
      Kill(process);
    }
  }

  // Makes Google's tool print its link and take a pasted code instead of opening a browser itself.
  private static readonly Dictionary<string, string> LinkOnly = new() { ["SSH_CONNECTION"] = "127.0.0.1 0 127.0.0.1 0" };

  /// <summary>Tests stand in their own program for the vendor's.</summary>
  internal Func<string, (string File, string[] Args)>? Command { get; set; }

  private Process Run(string id, string[] args, IReadOnlyDictionary<string, string>? env = null)
  {
    var (file, first) = Command?.Invoke(id) ?? (Cli(id), []);
    return Start(file, [.. first, .. args], env);
  }

  private static Process Start(string file, IEnumerable<string> args, IReadOnlyDictionary<string, string>? env = null)
  {
    var info = new ProcessStartInfo(file)
    {
      RedirectStandardInput = true,
      RedirectStandardOutput = true,
      RedirectStandardError = true,
      UseShellExecute = false,
      CreateNoWindow = true,
      StandardOutputEncoding = Encoding.UTF8,
      StandardErrorEncoding = Encoding.UTF8
    };
    foreach (var arg in args)
    {
      info.ArgumentList.Add(arg);
    }
    foreach (var (key, value) in env ?? new Dictionary<string, string>())
    {
      info.Environment[key] = value;
    }
    return Process.Start(info) ?? throw new InvalidOperationException($"Could not start {Path.GetFileName(file)}.");
  }

  private static void Kill(Process process)
  {
    try
    {
      if (!process.HasExited)
      {
        process.Kill(entireProcessTree: true);
      }
    }
    catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception)
    {
    }
  }

  // ---- Sign in ----

  public void SignIn(string id)
  {
    if (!Manages(id) || !Installed(id))
    {
      throw new InvalidOperationException("Download this provider first.");
    }
    var agent = _agents.GetOrAdd(id, _ => new Agent());
    lock (agent)
    {
      if (agent.Login is not null)
      {
        return;
      }
      agent.Error = null;
      agent.Url = null;
      agent.SignedIn = null;
      var process = id switch
      {
        "claude" => Run(id, ["auth", "login", "--claudeai"]),
        "codex" => Run(id, ["login"]),
        _ => Run(id, ["acp", "--login"], LinkOnly)
      };
      agent.Login = process;
      _ = WatchSignInAsync(id, agent, process);
    }
  }

  private async Task WatchSignInAsync(string id, Agent agent, Process process)
  {
    async Task Read(StreamReader reader)
    {
      while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
      {
        if (SignInUrl(id, line) is { } url)
        {
          agent.Url = url;
        }
      }
    }

    var failed = false;
    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
    timeout.CancelAfter(SignInTimeout);
    try
    {
      var reading = Task.WhenAll(Read(process.StandardOutput), Read(process.StandardError));
      await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
      failed = process.ExitCode != 0;
      await reading.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
    }
    catch (Exception)
    {
      failed = true;
    }
    Kill(process);
    lock (agent)
    {
      // A cancelled sign-in was already replaced; its ending says nothing.
      if (ReferenceEquals(agent.Login, process))
      {
        agent.Login = null;
        agent.Url = null;
        agent.SignedIn = null;
        agent.Error = failed ? "Sign-in did not finish. Try again." : null;
      }
    }
    process.Dispose();
  }

  /// <summary>The vendor's sign-in page in a line of output; any other address is ignored.</summary>
  public static string? SignInUrl(string id, string line)
  {
    var match = HttpsUrl().Match(line);
    if (!match.Success || !Uri.TryCreate(match.Value, UriKind.Absolute, out var url) || url.UserInfo.Length > 0)
    {
      return null;
    }
    string[] hosts = id switch
    {
      "claude" => ["claude.ai", "claude.com", "platform.claude.com", "console.anthropic.com"],
      "codex" => ["auth.openai.com"],
      _ => ["accounts.google.com"]
    };
    return hosts.Contains(url.Host, StringComparer.OrdinalIgnoreCase) ? match.Value : null;
  }

  [GeneratedRegex(@"https://[^\s""'<>\x1b]+")]
  private static partial Regex HttpsUrl();

  public async Task SubmitCodeAsync(string id, string code, CancellationToken ct = default)
  {
    code = code.Trim();
    if (code.Length is 0 or > 4096 || code.Any(char.IsControl))
    {
      throw new ArgumentException("Paste the code from the sign-in page.");
    }
    var login = _agents.TryGetValue(id, out var agent) ? agent.Login : null;
    if (login is null)
    {
      throw new InvalidOperationException("This sign-in has ended. Start it again.");
    }
    await login.StandardInput.WriteLineAsync(code.AsMemory(), ct).ConfigureAwait(false);
    await login.StandardInput.FlushAsync(ct).ConfigureAwait(false);
  }

  public void Cancel(string id)
  {
    if (!_agents.TryGetValue(id, out var agent))
    {
      return;
    }
    lock (agent)
    {
      var login = agent.Login;
      agent.Login = null;
      agent.Url = null;
      agent.Error = null;
      if (login is not null)
      {
        // Answer at once: nobody signed in, and a fresh check could take half a minute.
        agent.SignedIn = false;
        agent.CheckedAt = DateTime.UtcNow;
        Kill(login);
      }
    }
  }

  // ---- Download ----

  /// <summary>Starts a download; asking again while one runs does nothing.</summary>
  public Task Install(string id)
  {
    if (!Manages(id))
    {
      throw new ArgumentException($"Quixote cannot download '{id}'.");
    }
    var agent = _agents.GetOrAdd(id, _ => new Agent());
    lock (agent)
    {
      if (Installed(id))
      {
        return Task.CompletedTask;
      }
      if (agent.Install is { IsCompleted: false } running)
      {
        return running;
      }
      agent.Error = null;
      agent.Percent = 0;
      return agent.Install = Task.Run(async () =>
      {
        var staging = Path.Combine(_root, id, ".download");
        try
        {
          await DownloadAsync(id, agent, staging).ConfigureAwait(false);
          if (Directory.Exists(Home(id)))
          {
            Directory.Delete(Home(id), recursive: true);
          }
          Directory.Move(staging, Home(id));
        }
        catch (Exception error)
        {
          agent.Error = $"Download failed: {error.Message}";
        }
        finally
        {
          try
          {
            if (Directory.Exists(staging))
            {
              Directory.Delete(staging, recursive: true);
            }
          }
          catch (Exception error) when (error is IOException or UnauthorizedAccessException)
          {
            // The next attempt clears it first.
          }
        }
      });
    }
  }

  private async Task DownloadAsync(string id, Agent agent, string staging)
  {
    if (Directory.Exists(staging))
    {
      Directory.Delete(staging, recursive: true);
    }
    Directory.CreateDirectory(staging);

    var files = _files(id);
    // A connection that goes quiet fails, so that the user can try again.
    using var stalled = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
    stalled.CancelAfter(StallTimeout);
    var sizes = await Task.WhenAll(files.Select(async file =>
    {
      using var request = new HttpRequestMessage(HttpMethod.Head, file.Url);
      using var response = await _http.SendAsync(request, stalled.Token).ConfigureAwait(false);
      response.EnsureSuccessStatusCode();
      return response.Content.Headers.ContentLength ?? 0;
    })).ConfigureAwait(false);
    var total = Math.Max(1, sizes.Sum());

    long done = 0;
    var buffer = new byte[1 << 17];
    var archive = Path.Combine(staging, ".archive");
    foreach (var file in files)
    {
      var sha512 = file.Hash.StartsWith("sha512-", StringComparison.Ordinal);
      using var hash = IncrementalHash.CreateHash(sha512 ? HashAlgorithmName.SHA512 : HashAlgorithmName.SHA256);
      stalled.CancelAfter(StallTimeout);
      using (var response = await _http.GetAsync(file.Url, HttpCompletionOption.ResponseHeadersRead, stalled.Token).ConfigureAwait(false))
      {
        response.EnsureSuccessStatusCode();
        await using var source = await response.Content.ReadAsStreamAsync(stalled.Token).ConfigureAwait(false);
        await using var target = File.Create(archive);
        int read;
        while ((read = await source.ReadAsync(buffer, stalled.Token).ConfigureAwait(false)) > 0)
        {
          stalled.CancelAfter(StallTimeout);
          hash.AppendData(buffer, 0, read);
          await target.WriteAsync(buffer.AsMemory(0, read), stalled.Token).ConfigureAwait(false);
          done += read;
          agent.Percent = (int)Math.Min(99, done * 100 / total);
        }
      }

      var digest = hash.GetHashAndReset();
      var actual = sha512 ? "sha512-" + Convert.ToBase64String(digest) : Convert.ToHexStringLower(digest);
      if (actual != file.Hash)
      {
        throw new InvalidDataException("a file did not match its expected checksum.");
      }
      Extract(archive, Path.Combine(staging, file.Folder), file.Url);
      File.Delete(archive);
    }

    if (id != "antigravity")
    {
      File.WriteAllText(Path.Combine(staging, "preload.cjs"), "delete process.env.ELECTRON_RUN_AS_NODE;\n");
    }
  }

  private static void Extract(string archive, string folder, string url)
  {
    Directory.CreateDirectory(folder);
    var root = Path.GetFullPath(folder) + Path.DirectorySeparatorChar;
    if (url.EndsWith(".zip", StringComparison.Ordinal))
    {
      ZipFile.ExtractToDirectory(archive, folder);
      return;
    }

    // npm tarballs hold everything under one top folder, which is dropped.
    var strip = url.EndsWith(".tgz", StringComparison.Ordinal) ? 1 : 0;
    using var reader = new TarReader(new GZipStream(File.OpenRead(archive), CompressionMode.Decompress));
    while (reader.GetNextEntry() is { } entry)
    {
      if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile))
      {
        continue;
      }
      var parts = entry.Name.Split('/', StringSplitOptions.RemoveEmptyEntries).Where(part => part != ".").Skip(strip).ToArray();
      if (parts.Length == 0)
      {
        continue;
      }
      var path = Path.GetFullPath(Path.Combine([folder, .. parts]));
      if (!path.StartsWith(root, StringComparison.Ordinal))
      {
        throw new InvalidDataException("a file pointed outside its folder.");
      }
      Directory.CreateDirectory(Path.GetDirectoryName(path)!);
      entry.ExtractToFile(path, overwrite: true);
    }
  }

  private static IReadOnlyList<RuntimeFile> PinnedFiles(string id)
  {
    if (id == "antigravity")
    {
      const string release = "https://github.com/google-antigravity/antigravity-cli/releases/download/1.6.5/agy_cli_";
      var (asset, hash) = (Os, Cpu) switch
      {
        ("win32", "x64") => ("windows_x64.zip", "cb95a7a933cc0ca5dcef2e97012edd7521148a6fd0e50fa2e2d0438ab1b7f52f"),
        ("win32", "arm64") => ("windows_arm64.zip", "639e5b11c6a733bae5f89b4da231d3707fcd8238d8031d8eedf63888cc83bb6d"),
        ("darwin", "arm64") => ("mac_arm64.tar.gz", "f90ba4354af22903ceb09fa1ff134eda3ec96613510a7fdd65391550d71c531e"),
        ("darwin", "x64") => ("mac_x64.tar.gz", "012984681c8126407a1ee3aa1499b25fbe18e564aa7aa8e750544e932e588a45"),
        ("linux", "x64") => ("linux_x64.tar.gz", "308f1921e3148e6bd0a3414c033b2e131eca530016c633bb3a0283c7c2d5130b"),
        ("linux", "arm64") => ("linux_arm64.tar.gz", "d6e8f61839a3a4a6fa9e81c2c2621dca02949173f1fa6bc5676f89b8b65abd77"),
        _ => throw new PlatformNotSupportedException("Gemini has no download for this computer.")
      };
      return [new RuntimeFile(release + asset, hash, "")];
    }

    using var stream = typeof(AgentRuntimes).Assembly.GetManifestResourceStream($"{id}.lock.json")!;
    return LockedFiles(stream, Os, Cpu);
  }

  /// <summary>The packages an npm lock file holds for one computer, as `npm ci` would lay them out.</summary>
  public static IReadOnlyList<RuntimeFile> LockedFiles(Stream lockFile, string os, string cpu)
  {
    static bool Allows(JsonElement package, string key, string value) =>
      !package.TryGetProperty(key, out var list) || list.EnumerateArray().Any(item => item.GetString() == value);

    using var document = JsonDocument.Parse(lockFile);
    return [.. document.RootElement.GetProperty("packages").EnumerateObject()
      .Where(p => p.Name.Length > 0 && !p.Name.EndsWith("-musl", StringComparison.Ordinal) && Allows(p.Value, "os", os) && Allows(p.Value, "cpu", cpu))
      .Select(p => new RuntimeFile(p.Value.GetProperty("resolved").GetString()!, p.Value.GetProperty("integrity").GetString()!, p.Name))];
  }

  public void CancelSignIns()
  {
    foreach (var id in _agents.Keys)
    {
      Cancel(id);
    }
  }

  public void Dispose()
  {
    _stop.Cancel();
    CancelSignIns();
  }
}
