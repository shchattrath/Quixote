using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using Quixote.Engine;

namespace Quixote.App;

internal sealed class LocalAppHost : IAsyncDisposable
{
  private const int MaxRequestBodyBytes = 32 * 1024;
  private static readonly JsonSerializerOptions JsonOptions = CreateJsonOptions();
  private readonly HttpClient _httpClient = new() { Timeout = TimeSpan.FromSeconds(30) };
  private readonly QuixoteUiService _ui;
  private readonly AgentFramingService _framing;
  private readonly GitHubIdentityService _githubIdentity;
  private readonly RoomNotesService _notes;
  private HttpListener? _listener;
  private CancellationTokenSource? _stop;
  private Task? _listenerTask;
  private string _wwwroot = "";

  public LocalAppHost()
  {
    var engines = new EngineRegistry(_httpClient);
    _githubIdentity = new GitHubIdentityService();
    _framing = new AgentFramingService(engines, _githubIdentity);
    _notes = new RoomNotesService();
    _ui = new QuixoteUiService(engines, _framing, _githubIdentity, _notes);
  }

  public string? WebUiUrl { get; private set; }

  public async Task StartAsync(CancellationToken cancellationToken = default)
  {
    await _githubIdentity.LoadAsync(cancellationToken);
    await _framing.LoadAsync(cancellationToken);
    await _notes.LoadAsync(cancellationToken);
    _wwwroot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "wwwroot"));
    if (!File.Exists(Path.Combine(_wwwroot, "index.html")))
    {
      throw new InvalidOperationException("The Quixote Web build is missing. Run npm run build in Quixote.Web first.");
    }

    var port = GetAvailablePort();
    var prefix = $"http://127.0.0.1:{port}/";
    _listener = new HttpListener();
    _listener.Prefixes.Add(prefix);
    _listener.Start();
    _stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
    _listenerTask = RunAsync(_stop.Token);
    WebUiUrl = prefix;
  }

  public async ValueTask DisposeAsync()
  {
    _stop?.Cancel();
    _listener?.Stop();
    if (_listenerTask is not null)
    {
      try
      {
        await _listenerTask;
      }
      catch (OperationCanceledException)
      {
      }
      catch (HttpListenerException)
      {
      }
    }
    _listener?.Close();
    _stop?.Dispose();
    _httpClient.Dispose();
  }

  private async Task RunAsync(CancellationToken cancellationToken)
  {
    while (!cancellationToken.IsCancellationRequested)
    {
      HttpListenerContext context;
      try
      {
        context = await _listener!.GetContextAsync().WaitAsync(cancellationToken);
      }
      catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
      {
        break;
      }
      _ = HandleAsync(context, cancellationToken);
    }
  }

  private async Task HandleAsync(HttpListenerContext context, CancellationToken cancellationToken)
  {
    try
    {
      var path = Uri.UnescapeDataString(context.Request.Url!.AbsolutePath);
      if (path.StartsWith("/api/", StringComparison.Ordinal))
      {
        await HandleApiAsync(context, cancellationToken);
        return;
      }
      await ServeFileAsync(context, path, cancellationToken);
    }
    catch (ArgumentException error)
    {
      await WriteJsonAsync(context.Response, error.Message, HttpStatusCode.BadRequest, cancellationToken);
    }
    catch (ConflictException error)
    {
      await WriteJsonAsync(context.Response, error.Message, HttpStatusCode.Conflict, cancellationToken);
    }
    catch (UnsupportedCapabilityException error)
    {
      await WriteJsonAsync(context.Response, error.Message, HttpStatusCode.NotImplemented, cancellationToken);
    }
    catch (EngineException error)
    {
      await WriteJsonAsync(context.Response, error.Message, HttpStatusCode.BadGateway, cancellationToken);
    }
    catch (Exception error)
    {
      Console.Error.WriteLine(error);
      await WriteJsonAsync(context.Response, "The local request failed.", HttpStatusCode.InternalServerError, cancellationToken);
    }
    finally
    {
      context.Response.OutputStream.Close();
    }
  }

  private async Task HandleApiAsync(HttpListenerContext context, CancellationToken token)
  {
    var path = context.Request.Url!.AbsolutePath;
    var method = context.Request.HttpMethod;
    object? result;

    if (method == "GET" && path == "/api/events")
    {
      await StreamEventsAsync(context, token);
      return;
    }
    else if (method == "GET" && path == "/api/github-identity")
    {
      result = _ui.GetGitHubIdentity();
    }
    else if (method == "PUT" && path == "/api/github-identity")
    {
      result = await _ui.SetGitHubIdentityAsync(
        await ReadJsonAsync<GitHubAgentIdentity>(context.Request, token),
        token);
    }
    else if (method == "GET" && path == "/api/mcp/servers")
    {
      result = await _ui.ListMcpServersAsync(token);
    }
    else if (method == "POST" && path == "/api/mcp/servers")
    {
      result = await _ui.CreateMcpServerAsync(await ReadJsonAsync<McpServerInputDto>(context.Request, token), token);
    }
    else if (method == "PUT" && TryParseSegments(path, "/api/mcp/servers/", 1, out var mcpPut))
    {
      result = await _ui.UpdateMcpServerAsync(
        mcpPut[0],
        await ReadJsonAsync<McpServerInputDto>(context.Request, token),
        token);
    }
    else if (method == "DELETE" && TryParseSegments(path, "/api/mcp/servers/", 1, out var mcpDelete))
    {
      result = await _ui.DeleteMcpServerAsync(mcpDelete[0], token);
    }
    else if (method == "POST" && TryParseSegments(path, "/api/mcp/servers/", 2, out var mcpTest) && mcpTest[1] == "test")
    {
      // shortcut: GroupChAIt does not expose an MCP connection test endpoint yet; wire here once added upstream.
      await WriteJsonAsync(
        context.Response,
        "GroupChAIt does not support testing MCP server connections yet.",
        HttpStatusCode.NotImplemented,
        token);
      return;
    }
    else if (method == "GET" && path == "/api/marketplace/catalog")
    {
      result = await _ui.GetMarketplaceCatalogAsync(context.Request.QueryString["query"], token);
    }
    else if (method == "GET" && path == "/api/marketplace/servers")
    {
      result = await _ui.GetMarketplaceServersAsync(token);
    }
    else if (path.StartsWith("/api/marketplace/", StringComparison.Ordinal))
    {
      // shortcut: OpenBot local bridge only exposes GET v1/marketplace today; wire write routes when bridge adds them.
      await WriteJsonAsync(
        context.Response,
        "OpenBot marketplace is currently read-only over the local bridge; install or manage servers in OpenBot.",
        HttpStatusCode.NotImplemented,
        token);
      return;
    }
    else if (method == "GET" && path == "/api/state")
    {
      result = await _ui.GetStateAsync(token);
    }
    else if (method == "POST" && path == "/api/engine")
    {
      var request = await ReadJsonAsync<EngineRequest>(context.Request, token);
      await _ui.SwitchEngineAsync(request.EngineId, request.GroupChAItBaseUrl, token);
      result = await _ui.GetStateAsync(token);
    }
    else if (method == "POST" && path == "/api/messages")
    {
      var request = await ReadJsonAsync<SendMessageRequest>(context.Request, token);
      result = await _ui.SendAsync(request.AgentId, request.Text, token);
    }
    else if (method == "GET" && path == "/api/room-control")
    {
      result = await _ui.GetRoomControlStateAsync(token);
    }
    else if (method == "PUT" && path == "/api/room-control")
    {
      var request = await ReadJsonAsync<RoomControlRequest>(context.Request, token);
      result = await _ui.SetRoomPausedAsync(request.Paused, token);
    }
    else if (method == "POST" && TryParseSegments(path, "/api/turns/", 2, out var turnPath)
      && turnPath[1] == "cancel")
    {
      var request = context.Request.ContentLength64 == 0
        ? new CancelTurnRequest(null)
        : await ReadJsonAsync<CancelTurnRequest>(context.Request, token);
      await _ui.CancelTurnAsync(turnPath[0], request.DeliveryId, token);
      result = new { ok = true };
    }
    else if (method == "GET" && path == "/api/agents/details")
    {
      result = await _ui.ListAgentDetailsAsync(token);
    }
    else if (method == "POST" && path == "/api/agents")
    {
      result = await _ui.CreateAgentAsync(
        await ReadJsonAsync<LifecycleAgentRequest>(context.Request, token),
        token);
    }
    else if (method == "PUT" && TryParseSegments(path, "/api/agents/", 1, out var updateAgentPath))
    {
      result = await _ui.UpdateAgentAsync(
        updateAgentPath[0],
        await ReadJsonAsync<LifecycleAgentRequest>(context.Request, token),
        token);
    }
    else if (method == "DELETE" && TryParseSegments(path, "/api/agents/", 1, out var deleteAgentPath))
    {
      await _ui.DeleteAgentAsync(deleteAgentPath[0], token);
      result = new { ok = true };
    }
    else if (method == "POST" && TryParseSegments(path, "/api/agents/", 2, out var startAgentPath)
      && startAgentPath[1] == "start")
    {
      var request = context.Request.ContentLength64 == 0
        ? new StartAgentRequest(null)
        : await ReadJsonAsync<StartAgentRequest>(context.Request, token);
      result = await _ui.StartAgentAsync(startAgentPath[0], request.WorkingDirectory, token);
    }
    else if (method == "POST" && TryParseSegments(path, "/api/agents/", 2, out var stopAgentPath)
      && stopAgentPath[1] == "stop")
    {
      result = await _ui.StopAgentAsync(stopAgentPath[0], token);
    }
    else if (method == "POST" && path == "/api/notes")
    {
      var request = await ReadJsonAsync<NoteRequest>(context.Request, token);
      await _ui.SetNoteAsync(request.Key, request.Content, token);
      result = new { ok = true };
    }
    else if (method == "DELETE" && TryParseSegments(path, "/api/notes/", 1, out var notePath))
    {
      await _ui.DeleteNoteAsync(notePath[0], token);
      result = new { ok = true };
    }
    else if (method == "GET" && TryParseSegments(path, "/api/deliveries/", 2, out var delivery))
    {
      result = await _ui.GetDeliveryAsync(delivery[0], delivery[1], token);
    }
    else if (method == "PUT" && path == "/api/framing/lead")
    {
      result = await _ui.SetLeadFramingAsync(
        await ReadJsonAsync<FramingDto>(context.Request, token),
        token);
    }
    else if (method == "PUT" && TryParseSegments(path, "/api/framing/", 1, out var framingPath))
    {
      result = await _ui.SetFramingAsync(
        framingPath[0],
        await ReadJsonAsync<FramingDto>(context.Request, token),
        token);
    }
    else if (method == "PUT" && TryParseSegments(path, "/api/settings/", 1, out var updateSettingsPath))
    {
      result = await _ui.UpdateModelSettingsAsync(
        updateSettingsPath[0],
        await ReadJsonAsync<AgentSettingsUpdate>(context.Request, token),
        token);
    }
    else if (method == "POST" && TryParseSegments(path, "/api/prompts/", 2, out var prompt))
    {
      var request = await ReadJsonAsync<AnswersRequest>(context.Request, token);
      await _ui.AnswerPromptAsync(prompt[0], prompt[1], request.Answers, token);
      result = new { ok = true };
    }
    else if (method == "POST" && TryParseSegments(path, "/api/approvals/", 2, out var approval))
    {
      var request = await ReadJsonAsync<ApprovalRequest>(context.Request, token);
      await _ui.RespondToApprovalAsync(
        approval[0],
        approval[1],
        request.Accept ? ApprovalDecision.Accept : ApprovalDecision.Decline,
        token);
      result = new { ok = true };
    }
    else if (method == "POST" && TryParseSegments(path, "/api/context/", 1, out var contextPath))
    {
      await _ui.ClearContextAsync(contextPath[0], token);
      result = new { ok = true };
    }
    else
    {
      await WriteJsonAsync(context.Response, "Not found.", HttpStatusCode.NotFound, token);
      return;
    }

    await WriteJsonAsync(context.Response, result, HttpStatusCode.OK, token);
  }

  private async Task StreamEventsAsync(HttpListenerContext context, CancellationToken token)
  {
    var resumeAfter = 0L;
    _ = long.TryParse(context.Request.Headers["Last-Event-ID"], out resumeAfter);
    var (status, events) = await _ui.OpenEventStreamAsync(resumeAfter, token);
    if (!status.IsAvailable || events is null)
    {
      await WriteJsonAsync(
        context.Response,
        status.Detail ?? "The active engine event stream is unavailable.",
        HttpStatusCode.ServiceUnavailable,
        token);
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
      await WriteSseAsync(response, "retry: 3000\n\n", token);
      await foreach (var engineEvent in events)
      {
        var json = JsonSerializer.Serialize(
          engineEvent,
          JsonOptions);
        var id = engineEvent.Sequence is null
          ? ""
          : $"id: {engineEvent.Sequence}\n";
        await WriteSseAsync(response, $"{id}data: {json}\n\n", token);
      }
    }
    catch (OperationCanceledException) when (token.IsCancellationRequested)
    {
    }
    catch (Exception error) when (
      (error is IOException or HttpListenerException or EngineException) &&
      !token.IsCancellationRequested)
    {
    }
  }

  private static async Task WriteSseAsync(
    HttpListenerResponse response,
    string value,
    CancellationToken token)
  {
    var bytes = System.Text.Encoding.UTF8.GetBytes(value);
    await response.OutputStream.WriteAsync(bytes, token);
    await response.OutputStream.FlushAsync(token);
  }

  private async Task ServeFileAsync(HttpListenerContext context, string path, CancellationToken token)
  {
    var relative = path == "/" ? "index.html" : path.TrimStart('/').Replace('/', Path.DirectorySeparatorChar);
    var file = Path.GetFullPath(Path.Combine(_wwwroot, relative));
    if (!file.StartsWith(_wwwroot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
        !File.Exists(file))
    {
      file = Path.Combine(_wwwroot, "index.html");
    }

    context.Response.ContentType = Path.GetExtension(file).ToLowerInvariant() switch
    {
      ".html" => "text/html; charset=utf-8",
      ".js" => "text/javascript; charset=utf-8",
      ".css" => "text/css; charset=utf-8",
      ".svg" => "image/svg+xml",
      ".json" => "application/json; charset=utf-8",
      _ => "application/octet-stream",
    };
    await context.Response.OutputStream.WriteAsync(await File.ReadAllBytesAsync(file, token), token);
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
    var value = await JsonSerializer.DeserializeAsync<T>(
      stream,
      JsonOptions,
      token);
    return value ?? throw new ArgumentException("Request body is required.");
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
    await response.OutputStream.WriteAsync(json, token);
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
internal sealed record AnswersRequest(IReadOnlyDictionary<string, IReadOnlyList<string>> Answers);
internal sealed record ApprovalRequest(bool Accept);
internal sealed record EngineRequest(string EngineId, string? GroupChAItBaseUrl);
internal sealed record NoteRequest(string Key, string Content);
internal sealed record RoomControlRequest(bool Paused);
internal sealed record CancelTurnRequest(string? DeliveryId);
internal sealed record StartAgentRequest(string? WorkingDirectory);
