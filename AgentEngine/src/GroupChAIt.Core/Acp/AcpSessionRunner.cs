using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using GroupChAIt.Core.Connections;
using GroupChAIt.Core.Profiles;
using GroupChAIt.Core.Protocol;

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
  string? ReasoningEffort = null,
  string? PipeName = null,
  string? SignalPath = null,
  string Provider = AgentProviders.Copilot);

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
  string? copilotPath = null,
  string? antigravityPath = null) : IAcpSessionRunnerFactory
{
  private readonly IReadOnlyDictionary<string, Func<AcpSessionLaunch, IAcpSessionRunner>> _providers =
    new Dictionary<string, Func<AcpSessionLaunch, IAcpSessionRunner>>(StringComparer.OrdinalIgnoreCase)
    {
      [AgentProviders.Copilot] = launch => new CopilotAcpSessionRunner(launch, configWriter, copilotPath),
      [AgentProviders.Antigravity] = launch => new AntigravityAcpSessionRunner(launch, antigravityPath)
    };

  public IAcpSessionRunner Create(AcpSessionLaunch launch)
  {
    var provider = string.IsNullOrWhiteSpace(launch.Provider)
      ? AgentProviders.Copilot
      : launch.Provider.Trim();

    return _providers.TryGetValue(provider, out var create)
      ? create(launch)
      : throw new AcpSessionException($"Unsupported ACP provider '{provider}'.");
  }

  public static string? ResolveCopilot(
    string? pathEnvironment = null,
    IEnumerable<string>? fallbackDirectories = null) =>
    AcpSessionRunnerBase.ResolveExecutable(
      CopilotAcpSessionRunner.ExecutableNames,
      pathEnvironment,
      fallbackDirectories);

  public static string? ResolveAntigravity(
    string? pathEnvironment = null,
    IEnumerable<string>? fallbackDirectories = null) =>
    AcpSessionRunnerBase.ResolveExecutable(
      AntigravityAcpSessionRunner.ExecutableNames,
      pathEnvironment,
      fallbackDirectories);
}

public abstract class AcpSessionRunnerBase : IAcpSessionRunner
{
  private readonly ChildProcessJob _job = new();
  private readonly StringBuilder _stderr = new();
  private Process? _process;
  private AcpClient? _client;
  private string? _sessionId;
  private int _disposed;

  protected AcpSessionRunnerBase(AcpSessionLaunch launch, string? executablePath)
  {
    Launch = launch;
    ExecutablePath = executablePath;
  }

  protected AcpSessionLaunch Launch { get; }
  protected string? ExecutablePath { get; }
  protected abstract string DisplayName { get; }
  protected abstract string ClientKind { get; }
  protected abstract string[] CandidateExecutableNames { get; }
  protected abstract string MissingExecutableMessage();
  protected virtual string AuthenticationRequiredMessage(string message) =>
    $"Failed to initialize {DisplayName} ACP: {message}";
  protected abstract void ConfigureArguments(ProcessStartInfo info);

  public virtual JsonArray? BuildMcpServersForSession()
  {
    if (string.IsNullOrWhiteSpace(Launch.ConfigPath) || !File.Exists(Launch.ConfigPath))
    {
      return null;
    }

    var root = JsonNode.Parse(File.ReadAllText(Launch.ConfigPath))?.AsObject();
    if (root?["mcpServers"] is not JsonObject servers)
    {
      return null;
    }

    var result = new JsonArray();
    foreach (var (name, node) in servers)
    {
      if (node is not JsonObject entry)
      {
        continue;
      }

      var command = entry["command"]?.GetValue<string>();
      if (string.IsNullOrWhiteSpace(command))
      {
        continue;
      }

      var args = new JsonArray();
      if (entry["args"] is JsonArray sourceArgs)
      {
        foreach (var item in sourceArgs)
        {
          if (item is not null)
          {
            args.Add(item.GetValue<string>());
          }
        }
      }

      var env = new JsonArray();
      if (entry["env"] is JsonObject sourceEnv)
      {
        foreach (var (key, value) in sourceEnv)
        {
          if (value is null)
          {
            continue;
          }

          var resolvedValue =
            CopilotConnectionConfigWriter.IsBuiltInBridgeServer(name) &&
            string.Equals(key, GroupChAItProtocol.ClientKindEnvironmentVariable, StringComparison.Ordinal)
              ? ClientKind
              : value.GetValue<string>();
          env.Add(new JsonObject { ["name"] = key, ["value"] = resolvedValue });
        }
      }

      result.Add(new JsonObject
      {
        ["name"] = name,
        ["command"] = command,
        ["args"] = args,
        ["env"] = env
      });
    }

    return result;
  }

  protected virtual Task ApplySessionOptionsAsync(
    AcpClient client,
    string sessionId,
    CancellationToken cancellationToken) => Task.CompletedTask;

  public async Task<string> StartAsync(CancellationToken cancellationToken)
  {
    ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
    var executable = ExecutablePath ?? ResolveExecutable(CandidateExecutableNames) ??
      throw new AcpSessionException(MissingExecutableMessage());
    var info = new ProcessStartInfo(executable)
    {
      RedirectStandardInput = true,
      RedirectStandardOutput = true,
      RedirectStandardError = true,
      UseShellExecute = false,
      CreateNoWindow = true,
      WorkingDirectory = Launch.Cwd,
      StandardInputEncoding = new UTF8Encoding(false),
      StandardOutputEncoding = Encoding.UTF8,
      StandardErrorEncoding = Encoding.UTF8
    };
    if (!string.IsNullOrWhiteSpace(Launch.PipeName))
    {
      info.Environment[GroupChAItProtocol.PipeNameEnvironmentVariable] = Launch.PipeName;
    }
    if (!string.IsNullOrWhiteSpace(Launch.SignalPath))
    {
      info.Environment[GroupChAItProtocol.SignalPathEnvironmentVariable] = Launch.SignalPath;
    }
    if (!OperatingSystem.IsWindows())
    {
      EnsureUnixToolPath(info, Path.GetDirectoryName(executable));
    }

    ConfigureArguments(info);

    try
    {
      _process = Process.Start(info) ??
        throw new InvalidOperationException($"The {DisplayName} process did not start.");
    }
    catch (System.ComponentModel.Win32Exception error)
    {
      throw new InvalidOperationException($"Could not launch {DisplayName}: {error.Message}", error);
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
      MessageChunk = Launch.MessageChunk,
      ToolCall = Launch.ToolCall,
      SessionEvent = Launch.SessionEvent,
      PermissionRequested = Launch.PermissionRequested,
      Closed = Launch.Closed
    };
    _client.Start();
    try
    {
      await _client.InitializeAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
      var mcpServers = BuildMcpServersForSession();
      _sessionId = await _client.NewSessionAsync(Launch.Cwd, cancellationToken, mcpServers)
        .ConfigureAwait(false);
      await ApplySessionOptionsAsync(_client, _sessionId, cancellationToken)
        .ConfigureAwait(false);
    }
    catch (AcpRpcException error) when (error.Code == -32000)
    {
      throw new AcpSessionException(AuthenticationRequiredMessage(error.Message));
    }
    catch (Exception error) when (error is not OutOfMemoryException)
    {
      string stderr;
      lock (_stderr)
      {
        stderr = _stderr.ToString().Trim();
      }
      throw new AcpSessionException(
        $"Failed to initialize {DisplayName} ACP: {error.Message}" +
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

  internal static string? ResolveExecutable(
    IEnumerable<string> names,
    string? pathEnvironment = null,
    IEnumerable<string>? fallbackDirectories = null)
  {
    var rawPath = pathEnvironment ?? Environment.GetEnvironmentVariable("PATH") ?? "";
    var directories = rawPath
      .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
      .Concat(fallbackDirectories ?? DefaultFallbackDirectories())
      .Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    foreach (var name in names)
    {
      foreach (var directory in directories)
      {
        try
        {
          var candidate = Path.Combine(directory, name);
          if (File.Exists(candidate) && (OperatingSystem.IsWindows() || IsUnixExecutable(candidate)))
          {
            return candidate;
          }
        }
        catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException)
        {
        }
      }
    }
    return null;
  }

  private static IEnumerable<string> DefaultFallbackDirectories()
  {
    if (OperatingSystem.IsWindows())
    {
      return [];
    }

    var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    var dirs = new List<string> { "/opt/homebrew/bin", "/usr/local/bin", "/opt/local/bin" };
    if (!string.IsNullOrWhiteSpace(home))
    {
      dirs.Add(Path.Combine(home, ".local", "bin"));
      dirs.Add(Path.Combine(home, ".npm-global", "bin"));
      dirs.Add(Path.Combine(home, ".volta", "bin"));
      dirs.Add(Path.Combine(home, ".asdf", "shims"));
      dirs.Add(Path.Combine(home, ".nvm", "current", "bin"));
    }
    return dirs;
  }

  [UnsupportedOSPlatform("windows")]
  private static bool IsUnixExecutable(string path)
  {
    var mode = File.GetUnixFileMode(path);
    return (mode & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0;
  }

  private static void EnsureUnixToolPath(ProcessStartInfo info, string? executableDirectory)
  {
    var existing = (info.Environment.TryGetValue("PATH", out var value) ? value : Environment.GetEnvironmentVariable("PATH")) ?? "";
    var parts = existing
      .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
      .ToList();
    var seen = new HashSet<string>(parts, StringComparer.Ordinal);

    void AddIfPresent(string? dir)
    {
      if (!string.IsNullOrWhiteSpace(dir) && seen.Add(dir) && Directory.Exists(dir))
      {
        parts.Add(dir);
      }
    }

    AddIfPresent(executableDirectory);
    foreach (var dir in DefaultFallbackDirectories())
    {
      AddIfPresent(dir);
    }

    if (parts.Count > 0)
    {
      info.Environment["PATH"] = string.Join(Path.PathSeparator, parts);
    }
  }
}

public sealed class CopilotAcpSessionRunner(
  AcpSessionLaunch launch,
  CopilotConnectionConfigWriter configWriter,
  string? copilotPath) : AcpSessionRunnerBase(launch, copilotPath)
{
  internal static string[] ExecutableNames => OperatingSystem.IsWindows()
    ? ["copilot.exe", "copilot.cmd", "copilot.bat", "copilot"]
    : ["copilot"];

  protected override string DisplayName => "Copilot";
  protected override string ClientKind => CopilotConnectionConfigWriter.ClientKind;
  protected override string[] CandidateExecutableNames => ExecutableNames;

  protected override void ConfigureArguments(ProcessStartInfo info)
  {
    foreach (var arg in new[]
      {
        "--acp",
        "--stdio",
        "--additional-mcp-config",
        "@" + Launch.ConfigPath
      })
    {
      info.ArgumentList.Add(arg);
    }
    if (!string.IsNullOrWhiteSpace(Launch.Model))
    {
      info.ArgumentList.Add("--model");
      info.ArgumentList.Add(Launch.Model);
    }
    if (!string.IsNullOrWhiteSpace(Launch.ReasoningEffort))
    {
      info.ArgumentList.Add("--reasoning-effort");
      info.ArgumentList.Add(Launch.ReasoningEffort);
    }
    foreach (var arg in configWriter.GetPermissionArgs(Launch.PermissionMode))
    {
      info.ArgumentList.Add(arg);
    }
  }

  protected override string AuthenticationRequiredMessage(string message) =>
    "Antigravity CLI is not signed in. Run 'agy' or 'agy acp --login' in a terminal to sign in, then start the agent again.";

  protected override string MissingExecutableMessage() => OperatingSystem.IsWindows()
    ? "The copilot CLI was not found on PATH. Install GitHub Copilot CLI and sign in with 'copilot', then try again."
    : "The copilot CLI was not found on PATH or standard install directories (/opt/homebrew/bin, /usr/local/bin, ~/.local/bin). Install GitHub Copilot CLI and sign in with 'copilot', then try again.";
}

public sealed class AntigravityAcpSessionRunner(
  AcpSessionLaunch launch,
  string? antigravityPath) : AcpSessionRunnerBase(launch, antigravityPath)
{
  public const string AntigravityClientKind = "antigravity-cli";

  internal static string[] ExecutableNames => OperatingSystem.IsWindows()
    ? ["agy.exe", "agy.cmd", "agy.bat", "agy"]
    : ["agy"];

  protected override string DisplayName => "Antigravity";
  protected override string ClientKind => AntigravityClientKind;
  protected override string[] CandidateExecutableNames => ExecutableNames;

  protected override void ConfigureArguments(ProcessStartInfo info)
  {
    info.ArgumentList.Add("acp");
    if (Launch.PermissionMode == AgentPermissionMode.AllowAllActions)
    {
      info.ArgumentList.Add("--dangerously-skip-permissions");
    }
  }

  protected override async Task ApplySessionOptionsAsync(
    AcpClient client,
    string sessionId,
    CancellationToken cancellationToken)
  {
    // shortcut: best-effort ACP config options; agy acp ignores or rejects unknown IDs per account.
    if (!string.IsNullOrWhiteSpace(Launch.Model))
    {
      try
      {
        await client.SetSessionConfigOptionAsync(sessionId, "model", Launch.Model, cancellationToken)
          .ConfigureAwait(false);
      }
      catch (AcpRpcException)
      {
      }
    }

    if (!string.IsNullOrWhiteSpace(Launch.ReasoningEffort))
    {
      try
      {
        await client.SetSessionConfigOptionAsync(
          sessionId,
          "thinking_level",
          Launch.ReasoningEffort,
          cancellationToken).ConfigureAwait(false);
      }
      catch (AcpRpcException)
      {
      }
    }
  }

  protected override string AuthenticationRequiredMessage(string message) =>
    "Antigravity CLI is not signed in. Run 'agy' or 'agy acp --login' in a terminal to sign in, then start the agent again.";

  protected override string MissingExecutableMessage() => OperatingSystem.IsWindows()
    ? "The Antigravity CLI ('agy') was not found on PATH. Install Google Antigravity CLI and sign in with 'agy', then try again."
    : "The Antigravity CLI ('agy') was not found on PATH or standard install directories (/opt/homebrew/bin, /usr/local/bin, ~/.local/bin). Install Google Antigravity CLI and sign in with 'agy', then try again.";
}
