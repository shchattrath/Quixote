using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Quixote.Host;

namespace Quixote.Tests;

public sealed class QuixoteRunnerTests
{
  private static string RunnerPath => Path.Combine(
    AppContext.BaseDirectory,
    "runner",
    OperatingSystem.IsWindows() ? "Quixote.Runner.exe" : "Quixote.Runner");

  [Fact]
  public async Task Runner_EmitsReadyJson_ServesState_AndShutsDownOnShutdownMessage()
  {
    var tempRoot = CreateTempDir();
    try
    {
      var wwwRoot = CreateWebRoot(tempRoot);
      var quixoteData = Path.Combine(tempRoot, "quixote-data");
      var engineData = Path.Combine(tempRoot, "engine-data");
      var pipeName = $"qx-run-{Guid.NewGuid():N}"[..18];

      using var process = StartRunner(wwwRoot, quixoteData, engineData, pipeName);
      var readyLine = await process.StandardOutput.ReadLineAsync()
        .WaitAsync(TimeSpan.FromSeconds(15));

      Assert.False(string.IsNullOrWhiteSpace(readyLine));
      using var doc = JsonDocument.Parse(readyLine!);
      Assert.Equal("ready", doc.RootElement.GetProperty("type").GetString());
      var url = doc.RootElement.GetProperty("url").GetString();
      Assert.True(Uri.TryCreate(url, UriKind.Absolute, out var uri));
      Assert.Equal("http", uri!.Scheme);
      Assert.Equal("127.0.0.1", uri.Host);
      Assert.DoesNotContain("token", readyLine!, StringComparison.OrdinalIgnoreCase);

      using (var http = new HttpClient { BaseAddress = uri })
      {
        var state = await http.GetAsync("/api/state");
        Assert.Equal(HttpStatusCode.OK, state.StatusCode);
        var html = await http.GetStringAsync("/");
        Assert.Contains("Quixote Runner Smoke", html, StringComparison.Ordinal);
      }

      await process.StandardInput.WriteLineAsync("""{"type":"shutdown"}""");
      await process.StandardInput.FlushAsync();

      await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
      Assert.Equal(0, process.ExitCode);
      Assert.Null(await process.StandardOutput.ReadLineAsync());
      AssertLockReleased(Path.Combine(engineData, "host.lock"));
    }
    finally
    {
      DeleteDirQuietly(tempRoot);
    }
  }

  [Fact]
  public async Task Runner_ShutsDownCleanlyOnStdinEof_AndReleasesListenerAndLock()
  {
    var tempRoot = CreateTempDir();
    try
    {
      var wwwRoot = CreateWebRoot(tempRoot);
      var quixoteData = Path.Combine(tempRoot, "quixote-data");
      var engineData = Path.Combine(tempRoot, "engine-data");
      var pipeName = $"qx-eof-{Guid.NewGuid():N}"[..18];

      using var process = StartRunner(wwwRoot, quixoteData, engineData, pipeName);
      var readyLine = await process.StandardOutput.ReadLineAsync()
        .WaitAsync(TimeSpan.FromSeconds(15));
      var url = JsonDocument.Parse(readyLine!).RootElement.GetProperty("url").GetString()!;

      // Simulate parent Electron exiting unexpectedly (stdin EOF).
      process.StandardInput.Close();
      await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));

      Assert.Equal(0, process.ExitCode);
      AssertLockReleased(Path.Combine(engineData, "host.lock"));

      // Reclaim the endpoint directly. Windows can retry a refused HTTP connection.
      var endpoint = new Uri(url);
      using var listener = new TcpListener(IPAddress.Parse(endpoint.Host), endpoint.Port);
      listener.Start();
    }
    finally
    {
      DeleteDirQuietly(tempRoot);
    }
  }

  [Fact]
  public async Task Runner_ExitsNonZeroWithoutReadyMessage_WhenWebAssetsMissing()
  {
    var tempRoot = CreateTempDir();
    try
    {
      var missingWwwRoot = Path.Combine(tempRoot, "missing-wwwroot");
      var quixoteData = Path.Combine(tempRoot, "quixote-data");
      var engineData = Path.Combine(tempRoot, "engine-data");
      var pipeName = $"qx-mis-{Guid.NewGuid():N}"[..18];

      using var process = StartRunner(missingWwwRoot, quixoteData, engineData, pipeName);
      await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));

      var stdout = await process.StandardOutput.ReadToEndAsync();
      var stderr = await process.StandardError.ReadToEndAsync();
      Assert.NotEqual(0, process.ExitCode);
      Assert.Equal(string.Empty, stdout.Trim());
      Assert.Contains("Quixote Web build is missing", stderr, StringComparison.OrdinalIgnoreCase);
      AssertLockReleased(Path.Combine(engineData, "host.lock"));
    }
    finally
    {
      DeleteDirQuietly(tempRoot);
    }
  }

  [Fact]
  public async Task Runner_ExitsNonZero_WhenHostLockIsAlreadyHeld()
  {
    var tempRoot = CreateTempDir();
    try
    {
      var wwwRoot = CreateWebRoot(tempRoot);
      var quixoteData = Path.Combine(tempRoot, "quixote-data");
      var engineData = Path.Combine(tempRoot, "engine-data");
      var pipeName = $"qx-lck-{Guid.NewGuid():N}"[..18];

      using var first = StartRunner(wwwRoot, quixoteData, engineData, pipeName);
      var readyLine = await first.StandardOutput.ReadLineAsync()
        .WaitAsync(TimeSpan.FromSeconds(15));
      Assert.False(string.IsNullOrWhiteSpace(readyLine));

      using var second = StartRunner(wwwRoot, quixoteData, engineData, pipeName + "2");
      await second.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
      var secondStdout = await second.StandardOutput.ReadToEndAsync();
      var secondStderr = await second.StandardError.ReadToEndAsync();

      Assert.NotEqual(0, second.ExitCode);
      Assert.Equal(string.Empty, secondStdout.Trim());
      Assert.Contains("Another process already owns", secondStderr, StringComparison.OrdinalIgnoreCase);

      first.StandardInput.Close();
      await first.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
      Assert.Equal(0, first.ExitCode);
    }
    finally
    {
      DeleteDirQuietly(tempRoot);
    }
  }

  private static Process StartRunner(string wwwRoot, string quixoteData, string engineData, string pipeName)
  {
    Assert.True(File.Exists(RunnerPath), $"Missing Quixote.Runner executable at '{RunnerPath}'.");
    var psi = new ProcessStartInfo(RunnerPath)
    {
      RedirectStandardInput = true,
      RedirectStandardOutput = true,
      RedirectStandardError = true,
      UseShellExecute = false,
      CreateNoWindow = true
    };
    psi.ArgumentList.Add("--wwwroot");
    psi.ArgumentList.Add(wwwRoot);
    psi.ArgumentList.Add("--quixote-data-dir");
    psi.ArgumentList.Add(quixoteData);
    psi.ArgumentList.Add("--agent-engine-data-dir");
    psi.ArgumentList.Add(engineData);
    psi.ArgumentList.Add("--pipe-name");
    psi.ArgumentList.Add(pipeName);
    psi.ArgumentList.Add("--no-external-integrations");
    return Process.Start(psi) ?? throw new InvalidOperationException("Failed to start Quixote.Runner.");
  }

  private static string CreateTempDir()
  {
    var dir = Path.Combine(Path.GetTempPath(), $"quixote-runner-test-{Guid.NewGuid():N}");
    Directory.CreateDirectory(dir);
    return dir;
  }

  private static string CreateWebRoot(string tempRoot)
  {
    var wwwRoot = Path.Combine(tempRoot, "wwwroot");
    Directory.CreateDirectory(wwwRoot);
    File.WriteAllText(Path.Combine(wwwRoot, "index.html"), "<html><body>Quixote Runner Smoke</body></html>");
    return wwwRoot;
  }

  private static void AssertLockReleased(string lockFilePath)
  {
    if (!File.Exists(lockFilePath))
    {
      return;
    }

    using var stream = new FileStream(lockFilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
  }

  private static void DeleteDirQuietly(string path)
  {
    try
    {
      if (Directory.Exists(path))
      {
        Directory.Delete(path, recursive: true);
      }
    }
    catch (IOException)
    {
    }
  }
}
