using System.Diagnostics;
using System.Text;
using GroupChAIt.Core.Connections;

namespace GroupChAIt.Core.Acp;

public sealed record AcpSessionLaunch(
  string ProfileId,
  string Cwd,
  string ConfigPath,
  AgentPermissionMode PermissionMode,
  Action<string> MessageChunk,
  Action<AcpToolCallUpdate> ToolCall,
  Action<string> SessionEvent,
  Func<AcpPermissionRequest, CancellationToken, Task<string?>> PermissionRequested,
  Action<Exception?> Closed,
  string? Model = null,
  string? ReasoningEffort = null);

public interface IAcpSessionRunnerFactory
{
  IAcpSessionRunner Create(AcpSessionLaunch launch);
}

public interface IAcpSessionRunner : IAsyncDisposable
{
  Task<string> StartAsync(CancellationToken cancellationToken);
  Task<string> PromptAsync(string text, CancellationToken cancellationToken);
  Task CancelAsync(CancellationToken cancellationToken);
}

public sealed class CopilotAcpSessionRunnerFactory(
  CopilotConnectionConfigWriter configWriter,
  string? copilotPath = null) : IAcpSessionRunnerFactory
{
  public IAcpSessionRunner Create(AcpSessionLaunch launch) =>
    new CopilotAcpSessionRunner(launch, configWriter, copilotPath);
}

internal sealed class CopilotAcpSessionRunner : IAcpSessionRunner
{
  private readonly AcpSessionLaunch _launch;
  private readonly CopilotConnectionConfigWriter _configWriter;
  private readonly string? _copilotPath;
  private readonly ChildProcessJob _job = new();
  private readonly StringBuilder _stderr = new();
  private Process? _process;
  private AcpClient? _client;
  private string? _sessionId;
  private int _disposed;

  public CopilotAcpSessionRunner(
    AcpSessionLaunch launch,
    CopilotConnectionConfigWriter configWriter,
    string? copilotPath)
  {
    _launch = launch;
    _configWriter = configWriter;
    _copilotPath = copilotPath;
  }

  public async Task<string> StartAsync(CancellationToken cancellationToken)
  {
    ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
    var executable = _copilotPath ?? ResolveCopilot() ??
      throw new AcpSessionException("The copilot CLI was not found on PATH.");
    var info = new ProcessStartInfo(executable)
    {
      RedirectStandardInput = true,
      RedirectStandardOutput = true,
      RedirectStandardError = true,
      UseShellExecute = false,
      CreateNoWindow = true,
      WorkingDirectory = _launch.Cwd,
      StandardInputEncoding = new UTF8Encoding(false),
      StandardOutputEncoding = Encoding.UTF8,
      StandardErrorEncoding = Encoding.UTF8
    };
    foreach (var arg in new[]
      {
        "--acp",
        "--stdio",
        "--additional-mcp-config",
        "@" + _launch.ConfigPath
      })
    {
      info.ArgumentList.Add(arg);
    }
    if (!string.IsNullOrWhiteSpace(_launch.Model))
    {
      info.ArgumentList.Add("--model");
      info.ArgumentList.Add(_launch.Model);
    }
    if (!string.IsNullOrWhiteSpace(_launch.ReasoningEffort))
    {
      info.ArgumentList.Add("--reasoning-effort");
      info.ArgumentList.Add(_launch.ReasoningEffort);
    }
    foreach (var arg in _configWriter.GetPermissionArgs(_launch.PermissionMode))
    {
      info.ArgumentList.Add(arg);
    }

    try
    {
      _process = Process.Start(info) ??
        throw new InvalidOperationException("The copilot process did not start.");
    }
    catch (System.ComponentModel.Win32Exception error)
    {
      throw new InvalidOperationException($"Could not launch copilot: {error.Message}", error);
    }

    _job.TryAssign(_process);
    _process.ErrorDataReceived += (_, args) =>
    {
      if (args.Data is null)
      {
        return;
      }
      lock (_stderr)
      {
        _stderr.AppendLine(args.Data);
        if (_stderr.Length > 2000)
        {
          _stderr.Remove(0, _stderr.Length - 2000);
        }
      }
    };
    _process.BeginErrorReadLine();
    _client = new AcpClient(_process.StandardOutput, _process.StandardInput)
    {
      MessageChunk = _launch.MessageChunk,
      ToolCall = _launch.ToolCall,
      SessionEvent = _launch.SessionEvent,
      PermissionRequested = _launch.PermissionRequested,
      Closed = _launch.Closed
    };
    _client.Start();
    try
    {
      await _client.InitializeAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
      _sessionId = await _client.NewSessionAsync(_launch.Cwd, cancellationToken)
        .ConfigureAwait(false);
    }
    catch (Exception error) when (error is not OutOfMemoryException)
    {
      string stderr;
      lock (_stderr)
      {
        stderr = _stderr.ToString().Trim();
      }
      throw new AcpSessionException(
        $"Failed to initialize Copilot ACP: {error.Message}" +
        (stderr.Length > 0 ? $" ({stderr})" : ""));
    }
    return _sessionId;
  }

  public Task<string> PromptAsync(string text, CancellationToken cancellationToken)
  {
    return RequireClient().PromptAsync(
      RequireSessionId(),
      text,
      cancellationToken);
  }

  public Task CancelAsync(CancellationToken cancellationToken) =>
    RequireClient().CancelAsync(RequireSessionId(), cancellationToken);

  public async ValueTask DisposeAsync()
  {
    if (Interlocked.Exchange(ref _disposed, 1) == 1)
    {
      return;
    }

    if (_client is not null)
    {
      await _client.DisposeAsync().ConfigureAwait(false);
    }

    var process = _process;
    if (process is not null)
    {
      try
      {
        if (!process.HasExited)
        {
          using var grace = new CancellationTokenSource(TimeSpan.FromSeconds(2));
          try
          {
            await process.WaitForExitAsync(grace.Token).ConfigureAwait(false);
          }
          catch (OperationCanceledException)
          {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync()
              .WaitAsync(TimeSpan.FromSeconds(2))
              .ConfigureAwait(false);
          }
        }
      }
      catch (Exception error) when (
        error is InvalidOperationException or TimeoutException or System.ComponentModel.Win32Exception)
      {
      }
      finally
      {
        process.Dispose();
        _process = null;
      }
    }
    _job.Dispose();
  }

  private AcpClient RequireClient() =>
    _client ?? throw new InvalidOperationException("The ACP runner is not started.");

  private string RequireSessionId() =>
    _sessionId ?? throw new InvalidOperationException("The ACP runner has no session.");

  private static string? ResolveCopilot()
  {
    var directories = (Environment.GetEnvironmentVariable("PATH") ?? "")
      .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    foreach (var name in new[] { "copilot.exe", "copilot.cmd", "copilot.bat", "copilot" })
    {
      foreach (var directory in directories)
      {
        try
        {
          var candidate = Path.Combine(directory, name);
          if (File.Exists(candidate))
          {
            return candidate;
          }
        }
        catch (ArgumentException)
        {
        }
      }
    }
    return null;
  }
}
