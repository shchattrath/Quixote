using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Quixote.Engine;
using Quixote.Engine.Acp;

namespace Quixote.Host;

/// <summary>
/// Minimal loopback HTTP + SSE host for Quixote's single-agent overlay UX.
/// </summary>
public sealed class QuixoteHostSession : IAsyncDisposable
{
  public const int MaxWindowBodyBytes = 512 * 1024;
  public const string DefaultAgentFraming = """
    [Quixote UI Windows] You can render interactive HTML/CSS/JS windows directly in chat using `qx win`:
    1. Write a self-contained HTML file (inline CSS/JS; use CSS vars `--canvas`, `--surface`, `--ink`, `--muted`, `--sans`, `--mono`).
    2. Render or update it: `qx win html --id <short-id> --title "<Title>" --file <path.html>` (optional: `--height <px>`, `--bump` to move an updated window to the bottom).
    3. Push live data without reloading HTML: `qx win data <short-id> --json '{"key":"value"}'` (optional: `--bump`; consumed via `window.quixote.onData(fn)`).
    4. Ask inline multiple-choice questions during planning: `qx win create --json '{"type":"question","title":"Choose","payload":{"prompt":"...","options":["Option A","Option B"],"allowOther":true}}'`.
    5. Close when done: `qx win close <short-id>`.
    """;
  private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

  private readonly HttpListener _listener;
  private readonly AgentThreadService _thread;
  private readonly string? _wwwRoot;
  private readonly string? _scriptsDirectory;
  private readonly byte[] _sessionTokenBytes;
  private readonly CancellationTokenSource _stop = new();
  private readonly Task _acceptLoop;
  private int _stopped;

  private QuixoteHostSession(
    HttpListener listener,
    string baseUrl,
    AgentThreadService thread,
    string? wwwRoot,
    string? scriptsDirectory,
    string sessionToken)
  {
    _listener = listener;
    WebUiUrl = baseUrl;
    _thread = thread;
    _wwwRoot = wwwRoot;
    _scriptsDirectory = scriptsDirectory;
    SessionToken = sessionToken;
    _sessionTokenBytes = Encoding.UTF8.GetBytes(sessionToken);
    _acceptLoop = Task.Run(AcceptLoopAsync);
  }

  public string WebUiUrl { get; }
  internal string SessionToken { get; }

  public static Task<QuixoteHostSession> StartAsync(
    QuixoteHostOptions options,
    CancellationToken ct = default)
  {
    var wwwRoot = string.IsNullOrWhiteSpace(options.WwwRootPath)
      ? null
      : Path.GetFullPath(options.WwwRootPath);
    if (options.RequireWebUi && (wwwRoot is null || !Directory.Exists(wwwRoot)))
    {
      throw new DirectoryNotFoundException(
        $"Web UI directory not found: '{options.WwwRootPath ?? "(null)"}'.");
    }

    var port = AllocateLoopbackPort();
    var baseUrl = $"http://127.0.0.1:{port}/";
    var listener = new HttpListener();
    listener.Prefixes.Add(baseUrl);
    listener.Start();

    Func<IProviderRuntime> runtimeFactory = options.RuntimeFactory is not null
      ? options.RuntimeFactory
      : () => new AcpProviderRuntime(
          defaultInactivityTimeout: options.InactivityTimeout,
          autoApprovePermission: QxWinPermissionPolicy.TryAutoApprove);
    var threadStore = options.PersistThreads
      ? new ThreadStore(options.QuixoteDataDirectory)
      : null;
    var thread = new AgentThreadService(runtimeFactory, options.SessionFraming, threadStore);
    var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
    var scriptsDir = ResolveScriptsDirectory();

    return Task.FromResult(new QuixoteHostSession(listener, baseUrl.TrimEnd('/'), thread, wwwRoot, scriptsDir, token));
  }

  public async Task<QuixoteTeardownResult> StopAsync()
  {
    if (Interlocked.Exchange(ref _stopped, 1) != 0)
    {
      return new QuixoteTeardownResult(true, [], []);
    }

    var errors = new List<string>();
    try
    {
      _stop.Cancel();
      _listener.Stop();
      _listener.Close();
    }
    catch (Exception error)
    {
      errors.Add(error.Message);
    }

    try
    {
      await _acceptLoop.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
    }
    catch (Exception)
    {
    }

    try
    {
      await _thread.DisposeAsync().ConfigureAwait(false);
    }
    catch (Exception error)
    {
      errors.Add(error.Message);
    }

    _stop.Dispose();
    return new QuixoteTeardownResult(errors.Count == 0, errors, []);
  }

  public async ValueTask DisposeAsync()
  {
    await StopAsync().ConfigureAwait(false);
  }

  private async Task AcceptLoopAsync()
  {
    while (!_stop.IsCancellationRequested)
    {
      HttpListenerContext context;
      try
      {
        context = await _listener.GetContextAsync().ConfigureAwait(false);
      }
      catch (Exception error) when (error is HttpListenerException or ObjectDisposedException)
      {
        break;
      }

      _ = Task.Run(() => HandleRequestAsync(context));
    }
  }

  private async Task HandleRequestAsync(HttpListenerContext context)
  {
    var req = context.Request;
    var res = context.Response;
    res.Headers["Access-Control-Allow-Origin"] = WebUiUrl;
    res.Headers["Access-Control-Allow-Methods"] = "GET, POST, PATCH, DELETE, OPTIONS";
    res.Headers["Access-Control-Allow-Headers"] =
      "Content-Type, Authorization, X-Quixote-Id, X-Quixote-Title, X-Quixote-Placement, X-Quixote-Height, X-Quixote-Status, X-Quixote-Bump, X-Quixote-Thread";

    if (req.HttpMethod == "OPTIONS")
    {
      res.StatusCode = 204;
      res.Close();
      return;
    }

    var path = req.Url?.AbsolutePath ?? "/";
    try
    {
      if (path == "/api/health" && req.HttpMethod == "GET")
      {
        await WriteJsonAsync(res, 200, new
        {
          status = "ok",
          providers = ProviderCatalog.BuiltIn.Values.Select(p => new
          {
            id = p.Id,
            displayName = p.DisplayName,
            supportsConfigOptions = p.SupportsConfigOptions
          })
        }).ConfigureAwait(false);
        return;
      }

      if (path == "/api/session" && req.HttpMethod == "GET")
      {
        var threadId = RequestedThreadId(req);
        var snapshot = threadId is null ? _thread.GetSnapshot() : _thread.GetSnapshot(threadId);
        await WriteJsonAsync(res, 200, snapshot).ConfigureAwait(false);
        return;
      }

      if (path == "/api/session/start" && req.HttpMethod == "POST")
      {
        var body = await ReadJsonAsync<StartSessionRequest>(req).ConfigureAwait(false);
        var targetThreadId = body.ThreadId ?? RequestedThreadId(req);
        var resolvedThreadId = _thread.PrepareThreadForStart(targetThreadId);
        var env = new Dictionary<string, string>(StringComparer.Ordinal)
        {
          ["QUIXOTE_HOST_URL"] = WebUiUrl,
          ["QUIXOTE_SESSION_TOKEN"] = SessionToken
        };
        if (!string.IsNullOrWhiteSpace(resolvedThreadId))
        {
          env["QUIXOTE_THREAD_ID"] = resolvedThreadId;
        }
        var startOptions = new RuntimeStartOptions(
          body.ProviderId,
          body.Model,
          body.ReasoningEffort,
          body.AllowAllActions,
          Environment: env,
          PrependPathDirectory: _scriptsDirectory);
        var snapshot = resolvedThreadId is null
          ? await _thread.StartAsync(body.Cwd, body.McpServers, startOptions, _stop.Token).ConfigureAwait(false)
          : await _thread.StartAsync(resolvedThreadId, body.Cwd, body.McpServers, startOptions, _stop.Token).ConfigureAwait(false);
        await WriteJsonAsync(res, 200, snapshot).ConfigureAwait(false);
        return;
      }

      if (path == "/api/session/stop" && req.HttpMethod == "POST")
      {
        var threadId = RequestedThreadId(req);
        var snapshot = threadId is null
          ? await _thread.StopAsync(_stop.Token).ConfigureAwait(false)
          : await _thread.StopAsync(threadId, _stop.Token).ConfigureAwait(false);
        await WriteJsonAsync(res, 200, snapshot).ConfigureAwait(false);
        return;
      }

      if (path == "/api/session/prompt" && req.HttpMethod == "POST")
      {
        var body = await ReadJsonAsync<PromptRequest>(req).ConfigureAwait(false);
        var threadId = body.ThreadId ?? RequestedThreadId(req);
        var blocks = body.Blocks is { Count: > 0 }
          ? body.Blocks
          : string.IsNullOrWhiteSpace(body.Text)
            ? throw new ArgumentException("Prompt text or blocks is required.")
            : [new PromptBlock("text", body.Text)];
        var result = threadId is null
          ? await _thread.SendPromptAsync(blocks, _stop.Token).ConfigureAwait(false)
          : await _thread.SendPromptAsync(threadId, blocks, _stop.Token).ConfigureAwait(false);
        await WriteJsonAsync(res, 200, result).ConfigureAwait(false);
        return;
      }

      if (path == "/api/session/cancel" && req.HttpMethod == "POST")
      {
        var threadId = RequestedThreadId(req);
        if (threadId is null)
        {
          await _thread.CancelTurnAsync(_stop.Token).ConfigureAwait(false);
        }
        else
        {
          await _thread.CancelTurnAsync(threadId, _stop.Token).ConfigureAwait(false);
        }
        await WriteJsonAsync(res, 200, new { cancelled = true }).ConfigureAwait(false);
        return;
      }

      if (path == "/api/session/config" && req.HttpMethod == "POST")
      {
        var body = await ReadJsonAsync<ConfigOptionRequest>(req).ConfigureAwait(false);
        var threadId = body.ThreadId ?? RequestedThreadId(req);
        if (threadId is null)
        {
          await _thread.SetConfigOptionAsync(body.Key, body.Value, _stop.Token).ConfigureAwait(false);
        }
        else
        {
          await _thread.SetConfigOptionAsync(threadId, body.Key, body.Value, _stop.Token).ConfigureAwait(false);
        }
        await WriteJsonAsync(res, 200, new { updated = true }).ConfigureAwait(false);
        return;
      }

      if (path == "/api/session/model" && req.HttpMethod == "POST")
      {
        var body = await ReadJsonAsync<SetModelRequest>(req).ConfigureAwait(false);
        var threadId = body.ThreadId ?? RequestedThreadId(req);
        var modelId = threadId is null
          ? await _thread.SetModelAsync(body.ModelId, _stop.Token).ConfigureAwait(false)
          : await _thread.SetModelAsync(threadId, body.ModelId, _stop.Token).ConfigureAwait(false);
        var snapshot = threadId is null ? _thread.GetSnapshot() : _thread.GetSnapshot(threadId);
        await WriteJsonAsync(res, 200, new
        {
          modelId,
          availableModels = snapshot.AvailableModels
        }).ConfigureAwait(false);
        return;
      }

      const string permPrefix = "/api/session/permissions/";
      if (path.StartsWith(permPrefix, StringComparison.Ordinal) && req.HttpMethod == "POST")
      {
        var requestId = Uri.UnescapeDataString(path[permPrefix.Length..]);
        var body = await ReadJsonAsync<PermissionResponseRequest>(req).ConfigureAwait(false);
        var threadId = body.ThreadId ?? RequestedThreadId(req);
        if (threadId is null)
        {
          await _thread.RespondPermissionAsync(requestId, body.OptionId, body.AllowAllForSession, _stop.Token).ConfigureAwait(false);
        }
        else
        {
          await _thread.RespondPermissionAsync(threadId, requestId, body.OptionId, body.AllowAllForSession, _stop.Token).ConfigureAwait(false);
        }
        await WriteJsonAsync(res, 200, new { resolved = true }).ConfigureAwait(false);
        return;
      }

      if (path == "/api/events" && req.HttpMethod == "GET")
      {
        await HandleSseAsync(res).ConfigureAwait(false);
        return;
      }

      if (path == "/api/threads" || path.StartsWith("/api/threads/", StringComparison.Ordinal))
      {
        await HandleThreadRouteAsync(req, res, path).ConfigureAwait(false);
        return;
      }

      if (path == "/api/windows" || path.StartsWith("/api/windows/", StringComparison.Ordinal))
      {
        await HandleWindowRouteAsync(req, res, path).ConfigureAwait(false);
        return;
      }

      if (req.HttpMethod == "GET" && _wwwRoot is not null)
      {
        await ServeStaticAsync(res, path).ConfigureAwait(false);
        return;
      }

      await WriteJsonAsync(res, 404, new { error = "Not found." }).ConfigureAwait(false);
    }
    catch (PayloadTooLargeException error)
    {
      await WriteJsonAsync(res, 413, new { error = error.Message }).ConfigureAwait(false);
    }
    catch (Exception error) when (error is ArgumentException or JsonException)
    {
      await WriteJsonAsync(res, 400, new { error = error.Message }).ConfigureAwait(false);
    }
    catch (KeyNotFoundException error)
    {
      await WriteJsonAsync(res, 404, new { error = error.Message }).ConfigureAwait(false);
    }
    catch (InvalidOperationException error)
    {
      await WriteJsonAsync(res, 409, new { error = error.Message }).ConfigureAwait(false);
    }
    catch (AcpRpcException error)
    {
      await WriteJsonAsync(res, 502, new { error = error.Message, code = error.Code }).ConfigureAwait(false);
    }
    catch (Exception error) when (error is not OutOfMemoryException)
    {
      await WriteJsonAsync(res, 500, new { error = error.Message }).ConfigureAwait(false);
    }
  }

  private async Task HandleSseAsync(HttpListenerResponse res)
  {
    res.StatusCode = 200;
    res.ContentType = "text/event-stream; charset=utf-8";
    res.Headers["Cache-Control"] = "no-cache";
    res.Headers["Connection"] = "keep-alive";

    var (id, reader) = _thread.Subscribe();
    try
    {
      await using var writer = new StreamWriter(res.OutputStream, new UTF8Encoding(false), leaveOpen: true);
      var snapshot = _thread.GetSnapshot();
      await writer.WriteAsync($"event: state\ndata: {JsonSerializer.Serialize(new
      {
        state = snapshot.State.ToString(),
        reason = snapshot.Reason,
        threadId = snapshot.ActiveThreadId,
        seq = snapshot.EventSeq
      }, JsonOptions)}\n\n").ConfigureAwait(false);
      await writer.FlushAsync().ConfigureAwait(false);

      await foreach (var evt in reader.ReadAllAsync(_stop.Token).ConfigureAwait(false))
      {
        await writer.WriteAsync($"event: {evt.Type}\ndata: {evt.JsonData}\n\n").ConfigureAwait(false);
        await writer.FlushAsync().ConfigureAwait(false);
      }
    }
    catch (Exception error) when (error is IOException or HttpListenerException or OperationCanceledException)
    {
    }
    finally
    {
      _thread.Unsubscribe(id);
      try { res.Close(); } catch { }
    }
  }

  private async Task ServeStaticAsync(HttpListenerResponse res, string path)
  {
    var relative = path.TrimStart('/');
    if (string.IsNullOrEmpty(relative))
    {
      relative = "index.html";
    }

    var rootPrefix = Path.TrimEndingDirectorySeparator(_wwwRoot!) + Path.DirectorySeparatorChar;
    var candidate = Path.GetFullPath(Path.Combine(_wwwRoot!, relative));
    if (!candidate.StartsWith(rootPrefix, StringComparison.Ordinal) || !File.Exists(candidate))
    {
      candidate = Path.Combine(_wwwRoot!, "index.html");
      if (!File.Exists(candidate))
      {
        await WriteJsonAsync(res, 404, new { error = "Not found." }).ConfigureAwait(false);
        return;
      }
    }

    res.StatusCode = 200;
    res.ContentType = GetContentType(candidate);
    var bytes = await File.ReadAllBytesAsync(candidate, _stop.Token).ConfigureAwait(false);
    res.ContentLength64 = bytes.Length;
    await res.OutputStream.WriteAsync(bytes, _stop.Token).ConfigureAwait(false);
    res.Close();
  }

  private static string GetContentType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
  {
    ".html" => "text/html; charset=utf-8",
    ".js" or ".mjs" => "application/javascript; charset=utf-8",
    ".css" => "text/css; charset=utf-8",
    ".json" => "application/json; charset=utf-8",
    ".svg" => "image/svg+xml",
    ".png" => "image/png",
    ".ico" => "image/x-icon",
    _ => "application/octet-stream"
  };

  private async Task HandleWindowRouteAsync(HttpListenerRequest req, HttpListenerResponse res, string path)
  {
    const string prefix = "/api/windows/";
    if (path.StartsWith(prefix, StringComparison.Ordinal))
    {
      var segments = path[prefix.Length..].Split('/', StringSplitOptions.RemoveEmptyEntries);
      if (segments.Length == 2 &&
          string.Equals(segments[1], "frame", StringComparison.Ordinal) &&
          req.HttpMethod == "GET")
      {
        var frameId = Uri.UnescapeDataString(segments[0]);
        var window = _thread.GetWindowForFrame(frameId, RequestedThreadId(req), req.QueryString["token"]);
        if (window is null ||
            !string.Equals(window.Type, "html", StringComparison.Ordinal) ||
            string.Equals(window.Status, "closed", StringComparison.Ordinal) ||
            string.IsNullOrEmpty(window.FrameToken))
        {
          await WriteJsonAsync(res, 404, new { error = $"HTML window '{frameId}' not found." }).ConfigureAwait(false);
          return;
        }

        if (!IsValidFrameToken(req.QueryString["token"], window.FrameToken))
        {
          await WriteJsonAsync(res, 401, new { error = "Unauthorized frame access." }).ConfigureAwait(false);
          return;
        }

        var html = HtmlWindowFrameRenderer.Render(window, req.QueryString["theme"]);
        await WriteHtmlAsync(res, 200, html, HtmlWindowFrameRenderer.ContentSecurityPolicy).ConfigureAwait(false);
        return;
      }

      if (segments.Length == 2 &&
          string.Equals(segments[1], "answer", StringComparison.Ordinal) &&
          req.HttpMethod == "POST")
      {
        var windowId = Uri.UnescapeDataString(segments[0]);
        var body = await ReadJsonObjectAsync(req, MaxWindowBodyBytes).ConfigureAwait(false);
        var answerThreadId = body["threadId"]?.GetValue<string>() ?? RequestedThreadId(req);
        var existing = _thread.GetWindow(windowId, answerThreadId);
        if (existing is null)
        {
          await WriteJsonAsync(res, 404, new { error = $"Window '{windowId}' not found." }).ConfigureAwait(false);
          return;
        }
        if (!string.Equals(existing.Type, "question", StringComparison.Ordinal))
        {
          await WriteJsonAsync(res, 400, new { error = "Only 'question' windows accept answers." }).ConfigureAwait(false);
          return;
        }
        var answerNode = body["answer"]?.DeepClone()
          ?? throw new ArgumentException("Answer is required.");
        if ((answerNode is JsonValue val && string.IsNullOrWhiteSpace(val.ToString())) ||
            (answerNode is JsonArray arr && arr.Count == 0))
        {
          await WriteJsonAsync(res, 400, new { error = "Answer must not be empty." }).ConfigureAwait(false);
          return;
        }
        var patch = new JsonObject
        {
          ["payload"] = new JsonObject { ["answer"] = answerNode }
        };
        var updated = _thread.PatchWindow(windowId, patch, bump: false, threadId: answerThreadId);
        await WriteJsonAsync(res, 200, updated).ConfigureAwait(false);
        return;
      }
    }

    if (!IsAuthorized(req))
    {
      await WriteJsonAsync(res, 401, new { error = "Unauthorized." }).ConfigureAwait(false);
      return;
    }

    var threadId = WindowThreadId(req);

    if (path == "/api/windows")
    {
      if (req.HttpMethod == "GET")
      {
        var includeClosed = string.Equals(req.QueryString["includeClosed"], "true", StringComparison.OrdinalIgnoreCase);
        await WriteJsonAsync(res, 200, _thread.ListWindows(includeClosed, threadId)).ConfigureAwait(false);
        return;
      }

      if (req.HttpMethod == "POST")
      {
        var bump = ParseOptionalBool(GetWindowMeta(req, "bump", "X-Quixote-Bump"), "bump");
        if (IsHtmlContentType(req.ContentType))
        {
          var html = await ReadBodyAsync(req, MaxWindowBodyBytes).ConfigureAwait(false);
          var id = GetWindowMeta(req, "id", "X-Quixote-Id");
          var title = GetWindowMeta(req, "title", "X-Quixote-Title");
          var placement = GetWindowMeta(req, "placement", "X-Quixote-Placement");
          var status = GetWindowMeta(req, "status", "X-Quixote-Status");
          var heightRaw = GetWindowMeta(req, "height", "X-Quixote-Height");
          int? height = null;
          if (!string.IsNullOrWhiteSpace(heightRaw))
          {
            if (!int.TryParse(heightRaw, out var parsedHeight))
            {
              throw new ArgumentException("Window 'height' must be an integer.");
            }
            height = parsedHeight;
          }

          var htmlWindow = _thread.UpsertHtmlWindow(html, id, title, placement, height, status, bump, threadId);
          await WriteJsonAsync(res, 200, htmlWindow).ConfigureAwait(false);
          return;
        }

        var body = await ReadJsonObjectAsync(req, MaxWindowBodyBytes).ConfigureAwait(false);
        var window = _thread.CreateOrUpsertWindow(body, bump, threadId);
        await WriteJsonAsync(res, 200, window).ConfigureAwait(false);
        return;
      }
    }

    if (path.StartsWith(prefix, StringComparison.Ordinal))
    {
      var segments = path[prefix.Length..].Split('/', StringSplitOptions.RemoveEmptyEntries);
      if (segments.Length == 1)
      {
        var id = Uri.UnescapeDataString(segments[0]);
        if (req.HttpMethod == "GET")
        {
          var window = _thread.GetWindow(id, threadId) ?? throw new KeyNotFoundException($"Window '{id}' not found.");
          await WriteJsonAsync(res, 200, window).ConfigureAwait(false);
          return;
        }

        if (req.HttpMethod == "PATCH")
        {
          var bump = ParseOptionalBool(GetWindowMeta(req, "bump", "X-Quixote-Bump"), "bump");
          var patch = await ReadJsonObjectAsync(req, MaxWindowBodyBytes).ConfigureAwait(false);
          var updated = _thread.PatchWindow(id, patch, bump, threadId);
          await WriteJsonAsync(res, 200, updated).ConfigureAwait(false);
          return;
        }

        if (req.HttpMethod == "DELETE")
        {
          var closed = _thread.CloseWindow(id, threadId);
          await WriteJsonAsync(res, 200, closed).ConfigureAwait(false);
          return;
        }
      }
    }

    await WriteJsonAsync(res, 404, new { error = "Not found." }).ConfigureAwait(false);
  }

  private async Task HandleThreadRouteAsync(HttpListenerRequest req, HttpListenerResponse res, string path)
  {
    if (path == "/api/threads")
    {
      if (req.HttpMethod == "GET")
      {
        var snapshot = _thread.GetSnapshot();
        await WriteJsonAsync(res, 200, new
        {
          activeThreadId = snapshot.ActiveThreadId,
          threads = _thread.ListThreads(),
          threadStates = _thread.GetThreadStates()
        }).ConfigureAwait(false);
        return;
      }

      if (req.HttpMethod == "POST")
      {
        var body = await ReadJsonAsync<CreateThreadRequest>(req, allowEmpty: true).ConfigureAwait(false)
          ?? new CreateThreadRequest();
        var (thread, snapshot) = await _thread.CreateNewThreadAsync(
          body.Title,
          body.ProviderId,
          body.Cwd,
          _stop.Token).ConfigureAwait(false);
        await WriteJsonAsync(res, 200, new
        {
          activeThreadId = thread.Id,
          thread,
          snapshot
        }).ConfigureAwait(false);
        return;
      }
    }

    const string prefix = "/api/threads/";
    if (path.StartsWith(prefix, StringComparison.Ordinal))
    {
      var segments = path[prefix.Length..].Split('/');
      if (segments.Length == 2 &&
          string.Equals(segments[1], "select", StringComparison.Ordinal) &&
          req.HttpMethod == "POST")
      {
        var id = Uri.UnescapeDataString(segments[0]);
        var snapshot = await _thread.SelectThreadAsync(id, _stop.Token).ConfigureAwait(false);
        await WriteJsonAsync(res, 200, new
        {
          activeThreadId = snapshot.ActiveThreadId,
          snapshot
        }).ConfigureAwait(false);
        return;
      }

      if (segments.Length == 1)
      {
        var id = Uri.UnescapeDataString(segments[0]);
        if (req.HttpMethod == "PATCH")
        {
          var body = await ReadJsonAsync<RenameThreadRequest>(req).ConfigureAwait(false);
          var updated = _thread.RenameThread(id, body.Title ?? "");
          await WriteJsonAsync(res, 200, updated).ConfigureAwait(false);
          return;
        }

        if (req.HttpMethod == "DELETE")
        {
          var (deletedId, snapshot) = await _thread.DeleteThreadAsync(id, _stop.Token).ConfigureAwait(false);
          await WriteJsonAsync(res, 200, new
          {
            deletedId,
            activeThreadId = snapshot.ActiveThreadId,
            snapshot
          }).ConfigureAwait(false);
          return;
        }
      }
    }

    await WriteJsonAsync(res, 404, new { error = "Not found." }).ConfigureAwait(false);
  }

  private static bool IsHtmlContentType(string? contentType)
  {
    if (string.IsNullOrWhiteSpace(contentType))
    {
      return false;
    }

    var mediaType = contentType.Split(';', 2)[0].Trim();
    return string.Equals(mediaType, "text/html", StringComparison.OrdinalIgnoreCase);
  }

  private static bool ParseOptionalBool(string? raw, string fieldName)
  {
    if (string.IsNullOrWhiteSpace(raw))
    {
      return false;
    }

    if (bool.TryParse(raw.Trim(), out var parsed))
    {
      return parsed;
    }

    throw new ArgumentException($"Window '{fieldName}' must be 'true' or 'false'.");
  }

  private static string? RequestedThreadId(HttpListenerRequest req)
  {
    var value = req.QueryString["threadId"];
    return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
  }

  private static string? WindowThreadId(HttpListenerRequest req)
  {
    var header = req.Headers["X-Quixote-Thread"];
    if (!string.IsNullOrWhiteSpace(header))
    {
      return header.Trim();
    }
    return RequestedThreadId(req);
  }

  private static string? GetWindowMeta(HttpListenerRequest req, string queryKey, string headerName)
  {
    var queryVal = req.QueryString[queryKey];
    if (!string.IsNullOrWhiteSpace(queryVal))
    {
      return queryVal;
    }

    var headerVal = req.Headers[headerName];
    return string.IsNullOrWhiteSpace(headerVal) ? null : headerVal;
  }

  private static bool IsValidFrameToken(string? providedToken, string expectedToken)
  {
    if (string.IsNullOrWhiteSpace(providedToken))
    {
      return false;
    }

    var provided = Encoding.UTF8.GetBytes(providedToken.Trim());
    var expected = Encoding.UTF8.GetBytes(expectedToken);
    return provided.Length == expected.Length &&
      CryptographicOperations.FixedTimeEquals(provided, expected);
  }

  private bool IsAuthorized(HttpListenerRequest req)
  {
    var header = req.Headers["Authorization"];
    if (string.IsNullOrWhiteSpace(header) || !header.StartsWith("Bearer ", StringComparison.Ordinal))
    {
      return false;
    }

    var provided = Encoding.UTF8.GetBytes(header["Bearer ".Length..].Trim());
    return provided.Length == _sessionTokenBytes.Length &&
      CryptographicOperations.FixedTimeEquals(provided, _sessionTokenBytes);
  }

  private static string? ResolveScriptsDirectory()
  {
    var candidate = Path.Combine(AppContext.BaseDirectory, "scripts");
    if (!Directory.Exists(candidate))
    {
      return null;
    }

    if (!OperatingSystem.IsWindows())
    {
      var qxPath = Path.Combine(candidate, "qx");
      if (File.Exists(qxPath))
      {
        try
        {
          var mode = File.GetUnixFileMode(qxPath);
          if ((mode & UnixFileMode.UserExecute) == 0)
          {
            File.SetUnixFileMode(qxPath, mode | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
          }
        }
        catch (Exception)
        {
        }
      }
    }

    return candidate;
  }

  private static async Task<string> ReadBodyAsync(HttpListenerRequest req, int maxBytes)
  {
    if (req.ContentLength64 > maxBytes)
    {
      throw new PayloadTooLargeException($"Request body exceeds {maxBytes} byte limit.");
    }

    using var ms = new MemoryStream();
    var buffer = new byte[8192];
    int read;
    while ((read = await req.InputStream.ReadAsync(buffer).ConfigureAwait(false)) > 0)
    {
      if (ms.Length + read > maxBytes)
      {
        throw new PayloadTooLargeException($"Request body exceeds {maxBytes} byte limit.");
      }
      ms.Write(buffer, 0, read);
    }
    return Encoding.UTF8.GetString(ms.ToArray());
  }

  private static async Task<JsonObject> ReadJsonObjectAsync(HttpListenerRequest req, int maxBytes)
  {
    var raw = await ReadBodyAsync(req, maxBytes).ConfigureAwait(false);
    return JsonNode.Parse(raw) is JsonObject obj
      ? obj
      : throw new ArgumentException("Request body must be a JSON object.");
  }

  private static async Task<T> ReadJsonAsync<T>(HttpListenerRequest req, bool allowEmpty = false)
  {
    var raw = await ReadBodyAsync(req, MaxWindowBodyBytes).ConfigureAwait(false);
    if (allowEmpty && string.IsNullOrWhiteSpace(raw))
    {
      return default!;
    }

    return JsonSerializer.Deserialize<T>(raw, JsonOptions) ??
      throw new ArgumentException("Invalid JSON request body.");
  }

  private sealed class PayloadTooLargeException(string message) : Exception(message);

  private static async Task WriteHtmlAsync(HttpListenerResponse res, int statusCode, string html, string csp)
  {
    var bytes = Encoding.UTF8.GetBytes(html);
    res.StatusCode = statusCode;
    res.ContentType = HtmlWindowFrameRenderer.ContentType;
    res.Headers["Content-Security-Policy"] = csp;
    res.Headers["Cache-Control"] = "no-store";
    res.ContentLength64 = bytes.Length;
    try
    {
      await res.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
    }
    catch (Exception error) when (error is IOException or HttpListenerException)
    {
    }
    finally
    {
      try { res.Close(); } catch { }
    }
  }

  private static async Task WriteJsonAsync(HttpListenerResponse res, int statusCode, object payload)
  {
    var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload, JsonOptions));
    res.StatusCode = statusCode;
    res.ContentType = "application/json; charset=utf-8";
    res.ContentLength64 = bytes.Length;
    try
    {
      await res.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
    }
    catch (Exception error) when (error is IOException or HttpListenerException)
    {
    }
    finally
    {
      try { res.Close(); } catch { }
    }
  }

  private static int AllocateLoopbackPort()
  {
    using var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    return ((IPEndPoint)listener.LocalEndpoint).Port;
  }

  private sealed record StartSessionRequest(
    string ProviderId,
    string Cwd,
    string? Model = null,
    string? ReasoningEffort = null,
    bool AllowAllActions = false,
    IReadOnlyList<McpServerConfig>? McpServers = null,
    string? ThreadId = null);

  private sealed record PromptRequest(
    string? Text = null,
    IReadOnlyList<PromptBlock>? Blocks = null,
    string? ThreadId = null);

  private sealed record ConfigOptionRequest(string Key, string Value, string? ThreadId = null);
  private sealed record SetModelRequest(string ModelId, string? ThreadId = null);
  private sealed record CreateThreadRequest(string? Title = null, string? ProviderId = null, string? Cwd = null);
  private sealed record RenameThreadRequest(string? Title = null);
  private sealed record PermissionResponseRequest(string? OptionId, bool AllowAllForSession = false, string? ThreadId = null);
}
