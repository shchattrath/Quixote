using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using Quixote.Engine;
using Quixote.Engines.GroupChAIt;

namespace Quixote.Host;

internal sealed record LocalAppHostOptions(
  string AgentEngineBaseUrl,
  string DataDirectory,
  string? WwwRootPath,
  bool RequireWebUi = true,
  Action<Exception>? OnUnhandledError = null);

internal sealed class LocalAppHost : IAsyncDisposable
{
  private const int MaxRequestBodyBytes = 32 * 1024;
  private const int MaxPortBindAttempts = 5;
  private static readonly IReadOnlyDictionary<string, string> MimeTypes =
    new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
      [".html"] = "text/html; charset=utf-8",
      [".js"] = "text/javascript; charset=utf-8",
      [".mjs"] = "text/javascript; charset=utf-8",
      [".css"] = "text/css; charset=utf-8",
      [".svg"] = "image/svg+xml",
      [".png"] = "image/png",
      [".jpg"] = "image/jpeg",
      [".jpeg"] = "image/jpeg",
      [".webp"] = "image/webp",
      [".ico"] = "image/x-icon",
      [".json"] = "application/json; charset=utf-8",
      [".map"] = "application/json; charset=utf-8",
      [".woff"] = "font/woff",
      [".woff2"] = "font/woff2",
    };
  private static readonly JsonSerializerOptions JsonOptions = CreateJsonOptions();
  private readonly LocalAppHostOptions _options;
  private readonly HttpClient _httpClient = new() { Timeout = TimeSpan.FromSeconds(30) };
  private readonly QuixoteUiService _ui;
  private readonly AgentFramingService _framing;
  private readonly RoomNotesService _notes;
  private readonly ConcurrentDictionary<long, Task> _inFlightRequests = new();
  private long _nextRequestId;
  private int _disposed;
  private HttpListener? _listener;
  private CancellationTokenSource? _stop;
  private Task? _listenerTask;
  private string? _wwwroot;

  public LocalAppHost(LocalAppHostOptions options)
  {
    ArgumentNullException.ThrowIfNull(options);
    ArgumentException.ThrowIfNullOrWhiteSpace(options.AgentEngineBaseUrl);
    ArgumentException.ThrowIfNullOrWhiteSpace(options.DataDirectory);

    _options = options;
    IAgentEngine engine = new GroupChAItEngine(
      _httpClient,
      new GroupChAItEngineOptions { BaseUrl = options.AgentEngineBaseUrl });
    _framing = new AgentFramingService(engine, options.DataDirectory);
    _notes = new RoomNotesService(options.DataDirectory);
    _ui = new QuixoteUiService(engine, options.AgentEngineBaseUrl, _framing, _notes);
  }

  public string? WebUiUrl { get; private set; }
  public Exception? LastError { get; private set; }

  public async Task StartAsync(CancellationToken cancellationToken = default)
  {
    await _framing.LoadAsync(cancellationToken).ConfigureAwait(false);
    await _notes.LoadAsync(cancellationToken).ConfigureAwait(false);

    if (!string.IsNullOrWhiteSpace(_options.WwwRootPath))
    {
      _wwwroot = Path.GetFullPath(_options.WwwRootPath);
    }

    if (_options.RequireWebUi &&
        (string.IsNullOrWhiteSpace(_wwwroot) || !File.Exists(Path.Combine(_wwwroot, "index.html"))))
    {
      throw new InvalidOperationException(
        "The Quixote Web build is missing. Run npm run build in Quixote.Web first.");
    }

    var (listener, prefix) = StartLoopbackListener();
    _listener = listener;
    _stop = new CancellationTokenSource();
    WebUiUrl = prefix;
    _listenerTask = Task.Run(() => RunAsync(_stop.Token), CancellationToken.None);
  }

  public async ValueTask DisposeAsync()
  {
    await DisposeAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
  }

  public async Task<IReadOnlyList<Exception>> DisposeAsync(TimeSpan shutdownTimeout)
  {
    if (Interlocked.Exchange(ref _disposed, 1) != 0)
    {
      return [];
    }

    var errors = new List<Exception>();
    WebUiUrl = null;

    try
    {
      _stop?.Cancel();
    }
    catch (Exception error)
    {
      errors.Add(error);
    }

    try
    {
      _listener?.Stop();
    }
    catch (Exception error)
    {
      errors.Add(error);
    }

    if (_listenerTask is not null)
    {
      try
      {
        await _listenerTask.WaitAsync(shutdownTimeout).ConfigureAwait(false);
      }
      catch (OperationCanceledException)
      {
      }
      catch (HttpListenerException)
      {
      }
      catch (ObjectDisposedException)
      {
      }
      catch (Exception error)
      {
        errors.Add(error);
      }
    }

    var pendingRequests = _inFlightRequests.Values.ToArray();
    if (pendingRequests.Length > 0)
    {
      try
      {
        await Task.WhenAll(pendingRequests).WaitAsync(shutdownTimeout).ConfigureAwait(false);
      }
      catch (OperationCanceledException)
      {
      }
      catch (Exception error)
      {
        errors.Add(error);
      }
    }

    try
    {
      _listener?.Close();
    }
    catch (Exception error)
    {
      errors.Add(error);
    }

    try
    {
      _stop?.Dispose();
    }
    catch (Exception error)
    {
      errors.Add(error);
    }

    try
    {
      _framing.Dispose();
    }
    catch (Exception error)
    {
      errors.Add(error);
    }

    try
    {
      _notes.Dispose();
    }
    catch (Exception error)
    {
      errors.Add(error);
    }

    _httpClient.Dispose();
    return errors;
  }

  private static (HttpListener Listener, string Prefix) StartLoopbackListener()
  {
    HttpListenerException? lastError = null;
    for (var attempt = 0; attempt < MaxPortBindAttempts; attempt++)
    {
      var port = GetAvailablePort();
      var prefix = $"http://127.0.0.1:{port}/";
      var listener = new HttpListener();
      listener.Prefixes.Add(prefix);
      try
      {
        listener.Start();
        return (listener, prefix);
      }
      catch (HttpListenerException error)
      {
        lastError = error;
        listener.Close();
      }
    }

    throw new InvalidOperationException(
      "Could not bind a loopback HTTP port for Quixote.",
      lastError);
  }

  private async Task RunAsync(CancellationToken cancellationToken)
  {
    while (!cancellationToken.IsCancellationRequested)
    {
      HttpListenerContext context;
      try
      {
        context = await _listener!.GetContextAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
      }
      catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
      {
        break;
      }
      catch (Exception error) when (
        cancellationToken.IsCancellationRequested &&
        error is HttpListenerException or ObjectDisposedException)
      {
        break;
      }
      catch (Exception error)
      {
        LastError ??= error;
        _options.OnUnhandledError?.Invoke(error);
        break;
      }

      var requestId = Interlocked.Increment(ref _nextRequestId);
      var task = HandleTrackedAsync(requestId, context, cancellationToken);
      _inFlightRequests[requestId] = task;
    }
  }

  private async Task HandleTrackedAsync(
    long requestId,
    HttpListenerContext context,
    CancellationToken cancellationToken)
  {
    try
    {
      await HandleAsync(context, cancellationToken).ConfigureAwait(false);
    }
    finally
    {
      _inFlightRequests.TryRemove(requestId, out _);
    }
  }

  private async Task HandleAsync(HttpListenerContext context, CancellationToken cancellationToken)
  {
    try
    {
      if (!IsTrustedRequest(context.Request))
      {
        await WriteJsonAsync(
          context.Response,
          "Forbidden.",
          HttpStatusCode.Forbidden,
          cancellationToken).ConfigureAwait(false);
        return;
      }

      var path = Uri.UnescapeDataString(context.Request.Url!.AbsolutePath);
      if (path.StartsWith("/api/", StringComparison.Ordinal))
      {
        await HandleApiAsync(context, cancellationToken).ConfigureAwait(false);
        return;
      }
      await ServeFileAsync(context, path, cancellationToken).ConfigureAwait(false);
    }
    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
    {
    }
    catch (ArgumentException error)
    {
      await TryWriteJsonAsync(context.Response, error.Message, HttpStatusCode.BadRequest, cancellationToken)
        .ConfigureAwait(false);
    }
    catch (ConflictException error)
    {
      await TryWriteJsonAsync(context.Response, error.Message, HttpStatusCode.Conflict, cancellationToken)
        .ConfigureAwait(false);
    }
    catch (UnsupportedCapabilityException error)
    {
      await TryWriteJsonAsync(context.Response, error.Message, HttpStatusCode.NotImplemented, cancellationToken)
        .ConfigureAwait(false);
    }
    catch (EngineException error)
    {
      await TryWriteJsonAsync(context.Response, error.Message, HttpStatusCode.BadGateway, cancellationToken)
        .ConfigureAwait(false);
    }
    catch (Exception error)
    {
      Console.Error.WriteLine(error);
      await TryWriteJsonAsync(
        context.Response,
        "The local request failed.",
        HttpStatusCode.InternalServerError,
        cancellationToken).ConfigureAwait(false);
    }
    finally
    {
      try
      {
        context.Response.OutputStream.Close();
      }
      catch (Exception)
      {
      }
    }
  }

  private async Task HandleApiAsync(HttpListenerContext context, CancellationToken token)
  {
    var path = context.Request.Url!.AbsolutePath;
    var method = context.Request.HttpMethod;
    object? result;

    if (method == "GET" && path == "/api/events")
    {
      await StreamEventsAsync(context, token).ConfigureAwait(false);
      return;
    }
    else if (method == "GET" && path == "/api/mcp/servers")
    {
      result = await _ui.ListMcpServersAsync(token).ConfigureAwait(false);
    }
    else if (method == "POST" && path == "/api/mcp/servers")
    {
      result = await _ui.CreateMcpServerAsync(
        await ReadJsonAsync<McpServerInputDto>(context.Request, token).ConfigureAwait(false),
        token).ConfigureAwait(false);
    }
    else if (method == "PUT" && TryParseSegments(path, "/api/mcp/servers/", 1, out var mcpPut))
    {
      result = await _ui.UpdateMcpServerAsync(
        mcpPut[0],
        await ReadJsonAsync<McpServerInputDto>(context.Request, token).ConfigureAwait(false),
        token).ConfigureAwait(false);
    }
    else if (method == "DELETE" && TryParseSegments(path, "/api/mcp/servers/", 1, out var mcpDelete))
    {
      result = await _ui.DeleteMcpServerAsync(mcpDelete[0], token).ConfigureAwait(false);
    }
    else if (method == "POST" && TryParseSegments(path, "/api/mcp/servers/", 2, out var mcpTest) && mcpTest[1] == "test")
    {
      await WriteJsonAsync(
        context.Response,
        "GroupChAIt does not support testing MCP server connections yet.",
        HttpStatusCode.NotImplemented,
        token).ConfigureAwait(false);
      return;
    }
    else if (method == "GET" && path == "/api/state")
    {
      result = await _ui.GetStateAsync(token).ConfigureAwait(false);
    }
    else if (method == "POST" && path == "/api/messages")
    {
      var request = await ReadJsonAsync<SendMessageRequest>(context.Request, token).ConfigureAwait(false);
      result = await _ui.SendAsync(request.AgentId, request.Text, token).ConfigureAwait(false);
    }
    else if (method == "POST" && path == "/api/room/messages")
    {
      var request = await ReadJsonAsync<SendRoomMessageRequest>(context.Request, token).ConfigureAwait(false);
      result = await _ui.SendRoomAsync(request.AgentIds, request.Text, token).ConfigureAwait(false);
    }
    else if (method == "GET" && path == "/api/room-control")
    {
      result = await _ui.GetRoomControlStateAsync(token).ConfigureAwait(false);
    }
    else if (method == "PUT" && path == "/api/room-control")
    {
      var request = await ReadJsonAsync<RoomControlRequest>(context.Request, token).ConfigureAwait(false);
      result = await _ui.SetRoomPausedAsync(request.Paused, token).ConfigureAwait(false);
    }
    else if (method == "POST" && TryParseSegments(path, "/api/turns/", 2, out var turnPath)
      && turnPath[1] == "cancel")
    {
      var request = context.Request.ContentLength64 == 0
        ? new CancelTurnRequest(null)
        : await ReadJsonAsync<CancelTurnRequest>(context.Request, token).ConfigureAwait(false);
      await _ui.CancelTurnAsync(turnPath[0], request.DeliveryId, token).ConfigureAwait(false);
      result = new { ok = true };
    }
    else if (method == "GET" && path == "/api/agents/details")
    {
      result = await _ui.ListAgentDetailsAsync(token).ConfigureAwait(false);
    }
    else if (method == "POST" && path == "/api/agents")
    {
      result = await _ui.CreateAgentAsync(
        await ReadJsonAsync<LifecycleAgentRequest>(context.Request, token).ConfigureAwait(false),
        token).ConfigureAwait(false);
    }
    else if (method == "PUT" && TryParseSegments(path, "/api/agents/", 1, out var updateAgentPath))
    {
      result = await _ui.UpdateAgentAsync(
        updateAgentPath[0],
        await ReadJsonAsync<LifecycleAgentRequest>(context.Request, token).ConfigureAwait(false),
        token).ConfigureAwait(false);
    }
    else if (method == "DELETE" && TryParseSegments(path, "/api/agents/", 1, out var deleteAgentPath))
    {
      await _ui.DeleteAgentAsync(deleteAgentPath[0], token).ConfigureAwait(false);
      result = new { ok = true };
    }
    else if (method == "POST" && TryParseSegments(path, "/api/agents/", 2, out var startAgentPath)
      && startAgentPath[1] == "start")
    {
      var request = context.Request.ContentLength64 == 0
        ? new StartAgentRequest(null)
        : await ReadJsonAsync<StartAgentRequest>(context.Request, token).ConfigureAwait(false);
      result = await _ui.StartAgentAsync(startAgentPath[0], request.WorkingDirectory, token).ConfigureAwait(false);
    }
    else if (method == "POST" && TryParseSegments(path, "/api/agents/", 2, out var stopAgentPath)
      && stopAgentPath[1] == "stop")
    {
      result = await _ui.StopAgentAsync(stopAgentPath[0], token).ConfigureAwait(false);
    }
    else if (method == "POST" && path == "/api/notes")
    {
      var request = await ReadJsonAsync<NoteRequest>(context.Request, token).ConfigureAwait(false);
      await _ui.SetNoteAsync(request.Key, request.Content, token).ConfigureAwait(false);
      result = new { ok = true };
    }
    else if (method == "DELETE" && TryParseSegments(path, "/api/notes/", 1, out var notePath))
    {
      await _ui.DeleteNoteAsync(notePath[0], token).ConfigureAwait(false);
      result = new { ok = true };
    }
    else if (method == "GET" && TryParseSegments(path, "/api/deliveries/", 2, out var delivery))
    {
      result = await _ui.GetDeliveryAsync(delivery[0], delivery[1], token).ConfigureAwait(false);
    }
    else if (method == "PUT" && path == "/api/framing/lead")
    {
      result = await _ui.SetLeadFramingAsync(
        await ReadJsonAsync<FramingDto>(context.Request, token).ConfigureAwait(false),
        token).ConfigureAwait(false);
    }
    else if (method == "PUT" && TryParseSegments(path, "/api/framing/", 1, out var framingPath))
    {
      result = await _ui.SetFramingAsync(
        framingPath[0],
        await ReadJsonAsync<FramingDto>(context.Request, token).ConfigureAwait(false),
        token).ConfigureAwait(false);
    }
    else if (method == "PUT" && TryParseSegments(path, "/api/settings/", 1, out var updateSettingsPath))
    {
      result = await _ui.UpdateModelSettingsAsync(
        updateSettingsPath[0],
        await ReadJsonAsync<AgentSettingsUpdate>(context.Request, token).ConfigureAwait(false),
        token).ConfigureAwait(false);
    }
    else if (method == "POST" && TryParseSegments(path, "/api/prompts/", 2, out var prompt))
    {
      var request = await ReadJsonAsync<AnswersRequest>(context.Request, token).ConfigureAwait(false);
      await _ui.AnswerPromptAsync(prompt[0], prompt[1], request.Answers, token).ConfigureAwait(false);
      result = new { ok = true };
    }
    else if (method == "POST" && TryParseSegments(path, "/api/approvals/", 2, out var approval))
    {
      var request = await ReadJsonAsync<ApprovalRequest>(context.Request, token).ConfigureAwait(false);
      await _ui.RespondToApprovalAsync(
        approval[0],
        approval[1],
        request.Accept ? ApprovalDecision.Accept : ApprovalDecision.Decline,
        token).ConfigureAwait(false);
      result = new { ok = true };
    }
    else if (method == "POST" && TryParseSegments(path, "/api/context/", 1, out var contextPath))
    {
      await _ui.ClearContextAsync(contextPath[0], token).ConfigureAwait(false);
      result = new { ok = true };
    }
    else
    {
      await WriteJsonAsync(context.Response, "Not found.", HttpStatusCode.NotFound, token).ConfigureAwait(false);
      return;
    }

    await WriteJsonAsync(context.Response, result, HttpStatusCode.OK, token).ConfigureAwait(false);
  }

  private async Task StreamEventsAsync(HttpListenerContext context, CancellationToken token)
  {
    using var streamCts = CancellationTokenSource.CreateLinkedTokenSource(token);
    var streamToken = streamCts.Token;
    var resumeAfter = 0L;
    _ = long.TryParse(context.Request.Headers["Last-Event-ID"], out resumeAfter);
    var (status, events) = await _ui.OpenEventStreamAsync(resumeAfter, streamToken).ConfigureAwait(false);
    if (!status.IsAvailable || events is null)
    {
      await WriteJsonAsync(
        context.Response,
        status.Detail ?? "The active engine event stream is unavailable.",
        HttpStatusCode.ServiceUnavailable,
        token).ConfigureAwait(false);
      return;
    }

    var response = context.Response;
    response.StatusCode = (int)HttpStatusCode.OK;
    response.ContentType = "text/event-stream; charset=utf-8";
    response.Headers["Cache-Control"] = "no-cache";
    response.Headers["Connection"] = "keep-alive";
    response.SendChunked = true;

    try
    {
      await WriteSseAsync(response, "retry: 3000\n\n", streamToken).ConfigureAwait(false);
      await foreach (var engineEvent in events.WithCancellation(streamToken))
      {
        var json = JsonSerializer.Serialize(
          engineEvent,
          JsonOptions);
        var id = engineEvent.Sequence is null
          ? ""
          : $"id: {engineEvent.Sequence}\n";
        await WriteSseAsync(response, $"{id}data: {json}\n\n", streamToken).ConfigureAwait(false);
      }
    }
    catch (OperationCanceledException) when (streamToken.IsCancellationRequested)
    {
    }
    catch (Exception error) when (IsExpectedStreamEnd(error) && !streamToken.IsCancellationRequested)
    {
      streamCts.Cancel();
    }
  }

  private static async Task WriteSseAsync(
    HttpListenerResponse response,
    string value,
    CancellationToken token)
  {
    var bytes = System.Text.Encoding.UTF8.GetBytes(value);
    await response.OutputStream.WriteAsync(bytes, token).ConfigureAwait(false);
    await response.OutputStream.FlushAsync(token).ConfigureAwait(false);
  }

  private async Task ServeFileAsync(HttpListenerContext context, string path, CancellationToken token)
  {
    if (string.IsNullOrWhiteSpace(_wwwroot) || !Directory.Exists(_wwwroot))
    {
      await WriteJsonAsync(context.Response, "Web UI assets are not configured.", HttpStatusCode.NotFound, token)
        .ConfigureAwait(false);
      return;
    }

    var relative = path == "/" ? "index.html" : path.TrimStart('/').Replace('/', Path.DirectorySeparatorChar);
    var file = Path.GetFullPath(Path.Combine(_wwwroot, relative));
    if (!file.StartsWith(_wwwroot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
        !File.Exists(file))
    {
      file = Path.Combine(_wwwroot, "index.html");
      if (!File.Exists(file))
      {
        await WriteJsonAsync(context.Response, "Not found.", HttpStatusCode.NotFound, token)
          .ConfigureAwait(false);
        return;
      }
    }

    context.Response.ContentType = MimeTypes.GetValueOrDefault(
      Path.GetExtension(file),
      "application/octet-stream");
    await context.Response.OutputStream.WriteAsync(
      await File.ReadAllBytesAsync(file, token).ConfigureAwait(false),
      token).ConfigureAwait(false);
  }

  private static bool TryParseSegments(string path, string prefix, int expectedCount, out string[] segments)
  {
    if (!path.StartsWith(prefix, StringComparison.Ordinal))
    {
      segments = [];
      return false;
    }
    segments = path[prefix.Length..].Split('/', StringSplitOptions.RemoveEmptyEntries)
      .Select(Uri.UnescapeDataString).ToArray();
    return segments.Length == expectedCount;
  }

  private static async Task<T> ReadJsonAsync<T>(HttpListenerRequest request, CancellationToken token)
  {
    if (request.ContentLength64 > MaxRequestBodyBytes)
    {
      throw new ArgumentException("Request body is too large.");
    }
    await using var stream = request.InputStream;
    using var buffer = new MemoryStream();
    var chunk = new byte[4096];
    while (true)
    {
      var read = await stream.ReadAsync(chunk, token).ConfigureAwait(false);
      if (read == 0)
      {
        break;
      }
      if (buffer.Length + read > MaxRequestBodyBytes)
      {
        throw new ArgumentException("Request body is too large.");
      }
      await buffer.WriteAsync(chunk.AsMemory(0, read), token).ConfigureAwait(false);
    }
    var value = JsonSerializer.Deserialize<T>(buffer.ToArray(), JsonOptions);
    return value ?? throw new ArgumentException("Request body is required.");
  }

  private bool IsTrustedRequest(HttpListenerRequest request)
  {
    var expectedHost = new Uri(WebUiUrl!).Authority;
    if (!string.Equals(request.Headers["Host"], expectedHost, StringComparison.OrdinalIgnoreCase))
    {
      return false;
    }

    var origin = request.Headers["Origin"];
    return string.IsNullOrEmpty(origin) ||
      string.Equals(origin, $"http://{expectedHost}", StringComparison.OrdinalIgnoreCase);
  }

  private static bool IsExpectedStreamEnd(Exception error) =>
    error is EngineException or IOException or HttpListenerException or ObjectDisposedException;

  private static async Task TryWriteJsonAsync(
    HttpListenerResponse response,
    object? value,
    HttpStatusCode status,
    CancellationToken token)
  {
    try
    {
      await WriteJsonAsync(response, value, status, token).ConfigureAwait(false);
    }
    catch (Exception)
    {
    }
  }

  private static async Task WriteJsonAsync(
    HttpListenerResponse response,
    object? value,
    HttpStatusCode status,
    CancellationToken token)
  {
    var json = JsonSerializer.SerializeToUtf8Bytes(
      value,
      value?.GetType() ?? typeof(object),
      JsonOptions);
    response.StatusCode = (int)status;
    response.ContentType = "application/json; charset=utf-8";
    response.ContentLength64 = json.Length;
    await response.OutputStream.WriteAsync(json, token).ConfigureAwait(false);
  }

  private static int GetAvailablePort()
  {
    var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    var port = ((IPEndPoint)listener.LocalEndpoint).Port;
    listener.Stop();
    return port;
  }

  private static JsonSerializerOptions CreateJsonOptions()
  {
    var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
    options.Converters.Add(new JsonStringEnumConverter());
    return options;
  }
}

internal sealed record SendMessageRequest(string AgentId, string Text);
internal sealed record SendRoomMessageRequest(IReadOnlyList<string> AgentIds, string Text);
internal sealed record AnswersRequest(IReadOnlyDictionary<string, IReadOnlyList<string>> Answers);
internal sealed record ApprovalRequest(bool Accept);
internal sealed record NoteRequest(string Key, string Content);
internal sealed record RoomControlRequest(bool Paused);
internal sealed record CancelTurnRequest(string? DeliveryId);
internal sealed record StartAgentRequest(string? WorkingDirectory);
