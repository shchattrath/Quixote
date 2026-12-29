using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Quixote.Host;

Console.OutputEncoding = new UTF8Encoding(false);
Console.InputEncoding = new UTF8Encoding(false);

using var shutdown = new CancellationTokenSource();

void RequestShutdown()
{
  try
  {
    shutdown.Cancel();
  }
  catch (ObjectDisposedException)
  {
  }
}

Console.CancelKeyPress += (_, e) =>
{
  e.Cancel = true;
  RequestShutdown();
};

using var sigTerm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, context =>
{
  context.Cancel = true;
  RequestShutdown();
});
using var sigInt = PosixSignalRegistration.Create(PosixSignal.SIGINT, context =>
{
  context.Cancel = true;
  RequestShutdown();
});

QuixoteHostOptions options;
try
{
  options = BuildOptions(args);
}
catch (Exception error)
{
  Console.Error.WriteLine($"Invalid runner options: {error.Message}");
  return 2;
}

QuixoteHostSession session;
try
{
  session = await QuixoteHostSession.StartAsync(options, shutdown.Token).ConfigureAwait(false);
}
catch (Exception error)
{
  Console.Error.WriteLine(error.Message);
  return 1;
}

// Reserve stdout exclusively for the single machine-readable readiness line (never emit secrets/tokens).
var readyPayload = JsonSerializer.Serialize(new
{
  type = "ready",
  url = session.WebUiUrl
});
await Console.Out.WriteLineAsync(readyPayload).ConfigureAwait(false);
await Console.Out.FlushAsync().ConfigureAwait(false);

var stdinTask = Task.Run(() => WatchStdinForControlMessages(session, RequestShutdown), CancellationToken.None);

try
{
  await Task.Delay(Timeout.Infinite, shutdown.Token).ConfigureAwait(false);
}
catch (OperationCanceledException)
{
}

var teardown = await session.StopAsync().ConfigureAwait(false);
if (!teardown.Succeeded)
{
  foreach (var error in teardown.Errors)
  {
    Console.Error.WriteLine($"Teardown error: {error}");
  }
  foreach (var leaked in teardown.LeakedResources)
  {
    Console.Error.WriteLine($"Leaked resource: {leaked}");
  }
  return 1;
}

return 0;

static void WatchStdinForControlMessages(QuixoteHostSession session, Action requestShutdown)
{
  try
  {
    while (true)
    {
      var line = Console.In.ReadLine();
      if (line is null)
      {
        // Parent closed stdin or exited.
        requestShutdown();
        return;
      }

      if (TryReadUiTokenCommand(line, out var uiToken))
      {
        session.SetUiApprovalToken(uiToken);
        continue;
      }

      if (IsShutdownCommand(line))
      {
        requestShutdown();
        return;
      }
    }
  }
  catch (Exception)
  {
    requestShutdown();
  }
}

static bool TryReadUiTokenCommand(string line, out string token)
{
  token = string.Empty;
  var trimmed = line.Trim();
  if (!trimmed.StartsWith('{'))
  {
    return false;
  }

  try
  {
    using var doc = JsonDocument.Parse(trimmed);
    if (doc.RootElement.ValueKind == JsonValueKind.Object &&
        doc.RootElement.TryGetProperty("type", out var typeProp) &&
        string.Equals(typeProp.GetString(), "ui_token", StringComparison.OrdinalIgnoreCase) &&
        doc.RootElement.TryGetProperty("token", out var tokenProp) &&
        tokenProp.ValueKind == JsonValueKind.String)
    {
      var value = tokenProp.GetString();
      if (!string.IsNullOrWhiteSpace(value))
      {
        token = value.Trim();
        return true;
      }
    }
  }
  catch (JsonException)
  {
  }

  return false;
}

static bool IsShutdownCommand(string line)
{
  var trimmed = line.Trim();
  if (string.Equals(trimmed, "shutdown", StringComparison.OrdinalIgnoreCase))
  {
    return true;
  }

  if (trimmed.StartsWith('{'))
  {
    try
    {
      using var doc = JsonDocument.Parse(trimmed);
      if (doc.RootElement.ValueKind == JsonValueKind.Object &&
          doc.RootElement.TryGetProperty("type", out var typeProp) &&
          string.Equals(typeProp.GetString(), "shutdown", StringComparison.OrdinalIgnoreCase))
      {
        return true;
      }
    }
    catch (JsonException)
    {
    }
  }

  return false;
}

static QuixoteHostOptions BuildOptions(string[] args)
{
  var defaults = QuixoteHostOptions.CreateDefault();
  var wwwRoot = defaults.WwwRootPath;
  var mcpBridge = defaults.McpBridgePath;
  var quixoteDataDir = Environment.GetEnvironmentVariable("QUIXOTE_DATA_DIR") is { Length: > 0 } envDataDir
    ? envDataDir
    : defaults.QuixoteDataDirectory;
  var agentEngineDataDir = defaults.AgentEngineDataDirectory;
  var pipeName = defaults.PipeName;
  var requireWebUi = defaults.RequireWebUi;
  var installExternal = defaults.InstallExternalIntegrations;

  if (string.Equals(
        Environment.GetEnvironmentVariable("QUIXOTE_INSTALL_EXTERNAL_INTEGRATIONS"),
        "false",
        StringComparison.OrdinalIgnoreCase))
  {
    installExternal = false;
  }

  for (var i = 0; i < args.Length; i++)
  {
    var arg = args[i];
    string NextValue() => i + 1 < args.Length
      ? args[++i]
      : throw new ArgumentException($"Missing value for '{arg}'.");

    switch (arg)
    {
      case "--wwwroot":
        wwwRoot = NextValue();
        break;
      case "--mcp-bridge":
        mcpBridge = NextValue();
        break;
      case "--quixote-data-dir":
        quixoteDataDir = NextValue();
        break;
      case "--agent-engine-data-dir":
        agentEngineDataDir = NextValue();
        break;
      case "--pipe-name":
        pipeName = NextValue();
        break;
      case "--no-require-web-ui":
        requireWebUi = false;
        break;
      case "--no-external-integrations":
        installExternal = false;
        break;
      default:
        throw new ArgumentException($"Unknown argument '{arg}'.");
    }
  }

  return defaults with
  {
    WwwRootPath = wwwRoot,
    McpBridgePath = mcpBridge,
    QuixoteDataDirectory = quixoteDataDir,
    PersistWindows = true,
    VerifyWindows = Environment.GetEnvironmentVariable("QUIXOTE_WINDOW_CHECK") != "0",
    AgentEngineDataDirectory = agentEngineDataDir,
    PipeName = pipeName,
    RequireWebUi = requireWebUi,
    InstallExternalIntegrations = installExternal
  };
}
