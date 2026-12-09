using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Quixote.Host;
using Xunit.Sdk;

namespace Quixote.Tests;

public sealed class QuixoteHostSessionTests
{
  [Fact]
  public async Task HeadlessSession_ServesConfiguredWwwRoot_ApiRoutes_AndCleansUpOnSuccess()
  {
    var wwwRoot = CreateTempWwwRoot("<html><body><h1>Quixote Test UI</h1></body></html>");
    try
    {
      var options = QuixoteHostOptions.CreateIsolated(wwwRootPath: wwwRoot, requireWebUi: true);
      var tempRoot = options.OwnedTempRoot!;

      await using var session = await QuixoteHostSession.StartAsync(options);
      Assert.True(Directory.Exists(tempRoot));
      Assert.True(Directory.Exists(session.QuixoteDataDirectory));
      Assert.True(Directory.Exists(session.AgentEngineDataDirectory));
      Assert.NotEqual(
        new Uri(session.WebUiUrl).Port,
        new Uri(session.AgentEngineBaseUrl).Port);

      using var http = new HttpClient { BaseAddress = new Uri(session.WebUiUrl) };

      var html = await http.GetStringAsync("/");
      Assert.Contains("Quixote Test UI", html, StringComparison.Ordinal);

      var stateResponse = await http.GetAsync("/api/state");
      Assert.Equal(HttpStatusCode.OK, stateResponse.StatusCode);
      using var stateDoc = JsonDocument.Parse(await stateResponse.Content.ReadAsStringAsync());
      Assert.Equal(
        session.AgentEngineBaseUrl,
        stateDoc.RootElement.GetProperty("groupChAItBaseUrl").GetString());
      Assert.True(stateDoc.RootElement.GetProperty("isAvailable").GetBoolean());

      var postNote = await http.PostAsJsonAsync("/api/notes", new
      {
        key = "room-1",
        content = "Isolated room notes"
      });
      Assert.Equal(HttpStatusCode.OK, postNote.StatusCode);

      var putFraming = await http.PutAsJsonAsync("/api/framing/lead", new
      {
        systemPrompt = "Custom isolated lead framing",
        role = "Lead",
        instructions = "Keep answers concise."
      });
      Assert.Equal(HttpStatusCode.OK, putFraming.StatusCode);

      using var updatedStateDoc = JsonDocument.Parse(await http.GetStringAsync("/api/state"));
      var notes = updatedStateDoc.RootElement.GetProperty("notes");
      Assert.Contains(
        notes.EnumerateArray(),
        note => note.GetProperty("key").GetString() == "room-1"
          && note.GetProperty("content").GetString() == "Isolated room notes");
      Assert.Equal(
        "Custom isolated lead framing",
        updatedStateDoc.RootElement.GetProperty("lead").GetProperty("framing").GetProperty("systemPrompt").GetString());
      Assert.True(File.Exists(Path.Combine(session.QuixoteDataDirectory, "framing.json")));

      var report = await session.StopAsync();
      AssertCleanTeardown(report, tempRoot);
      Assert.Empty(session.LifecycleErrors);
    }
    finally
    {
      DeleteDirectoryIfExists(wwwRoot);
    }
  }

  [Fact]
  public async Task ConcurrentIsolatedSessions_DoNotCollide_OnPortsPipesOrState()
  {
    var optionsA = QuixoteHostOptions.CreateIsolated(requireWebUi: false);
    var optionsB = QuixoteHostOptions.CreateIsolated(requireWebUi: false);
    var tempRootA = optionsA.OwnedTempRoot!;
    var tempRootB = optionsB.OwnedTempRoot!;

    var sessions = await Task.WhenAll(
      QuixoteHostSession.StartAsync(optionsA),
      QuixoteHostSession.StartAsync(optionsB));

    await using var sessionA = sessions[0];
    await using var sessionB = sessions[1];

    Assert.NotEqual(sessionA.WebUiUrl, sessionB.WebUiUrl);
    Assert.NotEqual(sessionA.AgentEngineBaseUrl, sessionB.AgentEngineBaseUrl);
    Assert.NotEqual(sessionA.PipeName, sessionB.PipeName);
    Assert.NotEqual(sessionA.QuixoteDataDirectory, sessionB.QuixoteDataDirectory);
    Assert.NotEqual(sessionA.AgentEngineDataDirectory, sessionB.AgentEngineDataDirectory);

    using var httpA = new HttpClient { BaseAddress = new Uri(sessionA.WebUiUrl) };
    using var httpB = new HttpClient { BaseAddress = new Uri(sessionB.WebUiUrl) };

    var postA = await httpA.PostAsJsonAsync("/api/notes", new { key = "shared-key", content = "Host A secret" });
    var postB = await httpB.PostAsJsonAsync("/api/notes", new { key = "shared-key", content = "Host B secret" });
    Assert.Equal(HttpStatusCode.OK, postA.StatusCode);
    Assert.Equal(HttpStatusCode.OK, postB.StatusCode);

    using var stateA = JsonDocument.Parse(await httpA.GetStringAsync("/api/state"));
    using var stateB = JsonDocument.Parse(await httpB.GetStringAsync("/api/state"));

    Assert.Contains(
      stateA.RootElement.GetProperty("notes").EnumerateArray(),
      note => note.GetProperty("key").GetString() == "shared-key"
        && note.GetProperty("content").GetString() == "Host A secret");
    Assert.DoesNotContain(
      stateA.RootElement.GetProperty("notes").EnumerateArray(),
      note => note.GetProperty("content").GetString() == "Host B secret");

    Assert.Contains(
      stateB.RootElement.GetProperty("notes").EnumerateArray(),
      note => note.GetProperty("key").GetString() == "shared-key"
        && note.GetProperty("content").GetString() == "Host B secret");
    Assert.DoesNotContain(
      stateB.RootElement.GetProperty("notes").EnumerateArray(),
      note => note.GetProperty("content").GetString() == "Host A secret");

    var reports = await Task.WhenAll(sessionA.StopAsync(), sessionB.StopAsync());
    AssertCleanTeardown(reports[0], tempRootA);
    AssertCleanTeardown(reports[1], tempRootB);
  }

  [Fact]
  public async Task IsolatedSession_DoesNotWriteToUserStateDirectories()
  {
    var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    var watchedDirectories = new[]
    {
      Path.Combine(localAppData, "Quixote"),
      Path.Combine(localAppData, "GroupChAIt"),
      Path.Combine(userProfile, ".copilot", "extensions")
    };

    var before = watchedDirectories.ToDictionary(dir => dir, CaptureDirectoryFingerprint);

    var options = QuixoteHostOptions.CreateIsolated(requireWebUi: false);
    Assert.False(options.InstallExternalIntegrations);
    var tempRoot = options.OwnedTempRoot!;

    await using (var session = await QuixoteHostSession.StartAsync(options))
    {
      using var http = new HttpClient { BaseAddress = new Uri(session.WebUiUrl) };
      var state = await http.GetAsync("/api/state");
      Assert.Equal(HttpStatusCode.OK, state.StatusCode);

      var postNote = await http.PostAsJsonAsync("/api/notes", new { key = "user-state-check", content = "Should stay isolated" });
      postNote.EnsureSuccessStatusCode();
      var putFraming = await http.PutAsJsonAsync("/api/framing/lead", new { systemPrompt = "Should stay isolated", role = "Lead", instructions = "Isolated" });
      putFraming.EnsureSuccessStatusCode();
    }

    Assert.False(Directory.Exists(tempRoot));

    foreach (var dir in watchedDirectories)
    {
      var after = CaptureDirectoryFingerprint(dir);
      Assert.Equal(before[dir], after);
    }
  }

  [Fact]
  public async Task LocalHost_RejectsUntrustedRequestsAndBoundsChunkedBodies()
  {
    var options = QuixoteHostOptions.CreateIsolated(requireWebUi: false);
    await using var session = await QuixoteHostSession.StartAsync(options);
    using var http = new HttpClient { BaseAddress = new Uri(session.WebUiUrl) };

    using (var request = new HttpRequestMessage(HttpMethod.Get, "/api/state"))
    {
      request.Headers.Host = "evil.example";
      using var response = await http.SendAsync(request);
      if (OperatingSystem.IsWindows())
      {
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
      }
      else
      {
        // Managed HttpListener on Unix rejects non-matching Host headers before routing to HandleAsync.
        Assert.Contains(response.StatusCode, new[] { HttpStatusCode.Forbidden, HttpStatusCode.NotFound });
      }
    }

    using (var request = new HttpRequestMessage(HttpMethod.Get, "/api/state"))
    {
      request.Headers.Add("Origin", "http://evil.example");
      using var response = await http.SendAsync(request);
      Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    var body = JsonSerializer.SerializeToUtf8Bytes(new
    {
      key = "too-large",
      content = new string('x', 40 * 1024)
    });
    using var chunked = new UnknownLengthJsonContent(body);
    using var chunkedResponse = await http.PostAsync("/api/notes", chunked);
    Assert.Equal(HttpStatusCode.BadRequest, chunkedResponse.StatusCode);
  }

  [Fact]
  public async Task LocalHost_ServesCommonStaticMimeTypes()
  {
    var wwwRoot = CreateTempWwwRoot("<html><body>mime test</body></html>");
    File.WriteAllBytes(Path.Combine(wwwRoot, "icon.png"), [1, 2, 3]);
    File.WriteAllText(Path.Combine(wwwRoot, "app.mjs"), "export default 1;");
    File.WriteAllText(Path.Combine(wwwRoot, "font.woff2"), "font");
    try
    {
      var options = QuixoteHostOptions.CreateIsolated(wwwRootPath: wwwRoot, requireWebUi: true);
      await using var session = await QuixoteHostSession.StartAsync(options);
      using var http = new HttpClient { BaseAddress = new Uri(session.WebUiUrl) };

      Assert.Equal("image/png", (await http.GetAsync("/icon.png")).Content.Headers.ContentType!.MediaType);
      Assert.Equal("text/javascript", (await http.GetAsync("/app.mjs")).Content.Headers.ContentType!.MediaType);
      Assert.Equal("font/woff2", (await http.GetAsync("/font.woff2")).Content.Headers.ContentType!.MediaType);
    }
    finally
    {
      DeleteDirectoryIfExists(wwwRoot);
    }
  }

  [Fact]
  public async Task LocalHost_CleansUpAfterEventStreamClientDisconnect()
  {
    var options = QuixoteHostOptions.CreateIsolated(requireWebUi: false);
    await using var session = await QuixoteHostSession.StartAsync(options);
    using var http = new HttpClient { BaseAddress = new Uri(session.WebUiUrl) };
    using var request = new HttpRequestMessage(HttpMethod.Get, "/api/events");
    var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
    response.Dispose();

    var report = await session.StopAsync();
    Assert.True(report.Succeeded, FormatReport(report));
    Assert.Empty(session.LifecycleErrors);
  }

  [Fact]
  public async Task StartupFailure_MissingRequiredWwwRoot_TearsDownCleanly()
  {
    var missingWwwRoot = Path.Combine(Path.GetTempPath(), $"quixote-missing-wwwroot-{Guid.NewGuid():N}");
    var options = QuixoteHostOptions.CreateIsolated(wwwRootPath: missingWwwRoot, requireWebUi: true);
    var tempRoot = options.OwnedTempRoot!;

    var ex = await Assert.ThrowsAsync<QuixoteHostStartupException>(
      () => QuixoteHostSession.StartAsync(options));

    Assert.False(ex.TimedOut);
    Assert.True(ex.TeardownReport.Succeeded, FormatReport(ex.TeardownReport));
    Assert.True(ex.TeardownReport.AgentEngineStopped);
    Assert.True(ex.TeardownReport.LockFileReleased);
    Assert.True(ex.TeardownReport.TempDirectoryRemoved);
    Assert.Empty(ex.TeardownReport.LeakedResources);
    Assert.False(Directory.Exists(tempRoot));
  }

  [Fact]
  public async Task StartupFailure_AfterLocalHostStart_TearsDownBothHostsAndTempDir()
  {
    var options = QuixoteHostOptions.CreateIsolated(requireWebUi: false) with
    {
      FaultInjector = (stage, _) =>
      {
        if (stage == QuixoteHostStartupStage.AfterLocalHostStart)
        {
          throw new InvalidOperationException("Injected post-start failure.");
        }
        return Task.CompletedTask;
      }
    };
    var tempRoot = options.OwnedTempRoot!;

    var ex = await Assert.ThrowsAsync<QuixoteHostStartupException>(
      () => QuixoteHostSession.StartAsync(options));

    Assert.False(ex.TimedOut);
    AssertCleanTeardown(ex.TeardownReport, tempRoot);
  }

  [Fact]
  public async Task StartupTimeout_TearsDownCleanly_AndReportsTimedOut()
  {
    var options = QuixoteHostOptions.CreateIsolated(
      requireWebUi: false,
      startupTimeout: TimeSpan.FromMilliseconds(250)) with
    {
      FaultInjector = async (stage, ct) =>
      {
        if (stage == QuixoteHostStartupStage.AfterAgentEngineStart)
        {
          await Task.Delay(TimeSpan.FromSeconds(10), ct);
        }
      }
    };
    var tempRoot = options.OwnedTempRoot!;

    var ex = await Assert.ThrowsAsync<QuixoteHostStartupException>(
      () => QuixoteHostSession.StartAsync(options));

    Assert.True(ex.TimedOut);
    Assert.True(ex.TeardownReport.Succeeded, FormatReport(ex.TeardownReport));
    Assert.True(ex.TeardownReport.AgentEngineStopped);
    Assert.True(ex.TeardownReport.LockFileReleased);
    Assert.True(ex.TeardownReport.TempDirectoryRemoved);
    Assert.Empty(ex.TeardownReport.LeakedResources);
    Assert.False(Directory.Exists(tempRoot));
  }

  [Fact]
  public async Task AssertionFailureInsideAwaitUsing_StillTearsDownCleanly()
  {
    var options = QuixoteHostOptions.CreateIsolated(requireWebUi: false);
    var tempRoot = options.OwnedTempRoot!;
    QuixoteHostSession? capturedSession = null;

    var ex = await Assert.ThrowsAnyAsync<XunitException>(async () =>
    {
      await using var session = await QuixoteHostSession.StartAsync(options);
      capturedSession = session;
      Assert.Fail("Simulated test assertion failure.");
    });

    Assert.Contains("Simulated test assertion failure.", ex.Message, StringComparison.Ordinal);
    Assert.NotNull(capturedSession?.LastTeardownReport);
    AssertCleanTeardown(capturedSession!.LastTeardownReport!, tempRoot);
  }

  [Fact]
  public async Task PreserveEvidence_RetainsTempDirectoryWhileReleasingHostsAndLocks()
  {
    var options = QuixoteHostOptions.CreateIsolated(requireWebUi: false);
    var tempRoot = options.OwnedTempRoot!;

    try
    {
      await using var session = await QuixoteHostSession.StartAsync(options);
      session.PreserveEvidence();
      var report = await session.StopAsync();

      Assert.True(report.Succeeded, FormatReport(report));
      Assert.True(report.LocalHostStopped);
      Assert.True(report.AgentEngineStopped);
      Assert.True(report.LockFileReleased);
      Assert.True(report.TempDirectoryPreserved);
      Assert.False(report.TempDirectoryRemoved);
      Assert.Empty(report.LeakedResources);
      Assert.True(Directory.Exists(tempRoot));
    }
    finally
    {
      DeleteDirectoryIfExists(tempRoot);
    }
  }

  [Fact]
  public async Task RegisterOwnedProcess_TerminatesProcessTreeOnTeardown()
  {
    var options = QuixoteHostOptions.CreateIsolated(requireWebUi: false);
    var tempRoot = options.OwnedTempRoot!;

    using var child = StartSleeperProcess();
    var childPid = child.Id;
    Assert.False(child.HasExited);

    await using var session = await QuixoteHostSession.StartAsync(options);
    session.RegisterOwnedProcess(child);

    var report = await session.StopAsync();
    AssertCleanTeardown(report, tempRoot);
    Assert.True(report.TerminatedChildProcessCount >= 1);
    Assert.False(IsProcessRunning(childPid));
  }

  [Fact]
  public void HostOptions_McpBridgePath_TargetsIsolatedMcpBridgeSubfolder()
  {
    var baseDir = Path.Combine(Path.GetTempPath(), "quixote-app-base");
    var expectedDefault = Path.Combine(baseDir, "mcp-bridge", QuixoteHostOptions.McpBridgeFileName);
    var expectedAppBase = Path.Combine(AppContext.BaseDirectory, "mcp-bridge", QuixoteHostOptions.McpBridgeFileName);

    var defaultOptions = QuixoteHostOptions.CreateDefault(baseDir);
    Assert.Equal(expectedDefault, defaultOptions.McpBridgePath);
    if (OperatingSystem.IsMacOS())
    {
      Assert.Contains(Path.Combine("Library", "Application Support", "Quixote"), defaultOptions.QuixoteDataDirectory);
      Assert.Contains(Path.Combine("Library", "Application Support", "GroupChAIt"), defaultOptions.AgentEngineDataDirectory);
    }

    var isolatedOptions = QuixoteHostOptions.CreateIsolated(requireWebUi: false);
    try
    {
      Assert.Equal(expectedAppBase, isolatedOptions.McpBridgePath);
    }
    finally
    {
      DeleteDirectoryIfExists(isolatedOptions.OwnedTempRoot!);
    }
  }

  [Fact]
  public async Task SingleHostLock_RejectsSecondSessionOnSameDataDirectory()
  {
    var options = QuixoteHostOptions.CreateIsolated(requireWebUi: false);
    await using var first = await QuixoteHostSession.StartAsync(options);

    var secondOptions = options with
    {
      PipeName = options.PipeName + "-2",
      OwnedTempRoot = null,
      DeleteOwnedTempRootOnDispose = false
    };
    var error = await Assert.ThrowsAsync<QuixoteHostStartupException>(
      () => QuixoteHostSession.StartAsync(secondOptions));
    Assert.Contains("Another process already owns", error.Message, StringComparison.OrdinalIgnoreCase);
  }

  private static bool IsProcessRunning(int pid)
  {
    try
    {
      using var process = Process.GetProcessById(pid);
      return !process.HasExited;
    }
    catch (ArgumentException)
    {
      return false;
    }
  }

  private static void AssertCleanTeardown(QuixoteHostTeardownReport report, string tempRoot)
  {
    Assert.True(report.Succeeded, FormatReport(report));
    Assert.True(report.LocalHostStopped);
    Assert.True(report.AgentEngineStopped);
    Assert.True(report.LockFileReleased);
    Assert.True(report.TempDirectoryRemoved);
    Assert.False(report.TempDirectoryPreserved);
    Assert.Empty(report.LeakedResources);
    Assert.Empty(report.Errors);
    Assert.False(Directory.Exists(tempRoot));
  }

  private static string FormatReport(QuixoteHostTeardownReport report) =>
    $"Succeeded={report.Succeeded}, LocalHostStopped={report.LocalHostStopped}, " +
    $"AgentEngineStopped={report.AgentEngineStopped}, LockFileReleased={report.LockFileReleased}, " +
    $"TempDirectoryRemoved={report.TempDirectoryRemoved}, TempDirectoryPreserved={report.TempDirectoryPreserved}, " +
    $"Leaked=[{string.Join("; ", report.LeakedResources)}], Errors=[{string.Join("; ", report.Errors)}]";

  private static string CreateTempWwwRoot(string indexHtml)
  {
    var dir = Path.Combine(Path.GetTempPath(), $"quixote-wwwroot-{Guid.NewGuid():N}");
    Directory.CreateDirectory(dir);
    File.WriteAllText(Path.Combine(dir, "index.html"), indexHtml);
    return dir;
  }

  private static void DeleteDirectoryIfExists(string path)
  {
    if (Directory.Exists(path))
    {
      Directory.Delete(path, recursive: true);
    }
  }

  private static string CaptureDirectoryFingerprint(string directory)
  {
    if (!Directory.Exists(directory))
    {
      return "<missing>";
    }

    var entries = Directory.EnumerateFileSystemEntries(directory, "*", SearchOption.AllDirectories)
      .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
      .Select(path =>
      {
        var relative = Path.GetRelativePath(directory, path);
        if (File.Exists(path))
        {
          var info = new FileInfo(path);
          return $"F:{relative}:{info.Length}:{info.LastWriteTimeUtc.Ticks}";
        }
        return $"D:{relative}";
      });
    return string.Join("|", entries);
  }

  private static Process StartSleeperProcess()
  {
    var psi = OperatingSystem.IsWindows()
      ? new ProcessStartInfo("cmd.exe", "/c ping -n 30 127.0.0.1 >nul")
      : new ProcessStartInfo("/bin/sleep", "30");
    psi.CreateNoWindow = true;
    psi.UseShellExecute = false;
    return Process.Start(psi) ?? throw new InvalidOperationException("Failed to start sleeper process.");
  }

  private sealed class UnknownLengthJsonContent(byte[] bytes) : HttpContent
  {
    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
    {
      Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
      return stream.WriteAsync(bytes).AsTask();
    }

    protected override bool TryComputeLength(out long length)
    {
      length = 0;
      return false;
    }
  }
}
