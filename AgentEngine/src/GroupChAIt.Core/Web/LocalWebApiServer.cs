using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using GroupChAIt.Core.Acp;
using GroupChAIt.Core.Connections;
using GroupChAIt.Core.Media;
using GroupChAIt.Core.Profiles;
using GroupChAIt.Core.Rooms;

namespace GroupChAIt.Core.Web;

public sealed record LocalWebApiOptions(
  string WwwRoot,
  IProfileRepository Profiles,
  IRoomRepository Rooms,
  ProfileConnectionRegistry Connections,
  RoomEventNotifier RoomChanged,
  RoomSignalWriter Signals,
  CopilotConnectionConfigWriter ConfigWriter,
  string BridgePath,
  string PipeName,
  string DbPath,
  string DoorbellPath,
  bool HostReady = true,
  string? HostError = null,
  Func<string, Task>? OpenFolder = null,
  AcpSessionManager? Acp = null,
  MediaSearchRegistry? MediaSearch = null,
  McpServerManager? McpServers = null);

// Loopback-only HTTP + SSE API and static file host for the WebView2 UI.
public sealed class LocalWebApiServer : IAsyncDisposable
{
  private const int MaxBodyBytes = 64 * 1024;
  private const string TokenEnvName = "GROUPCHAIT_PROFILE_TOKEN";
  private static readonly TimeSpan GitTimeout = TimeSpan.FromSeconds(3);
  private static readonly TimeSpan KeepAlive = TimeSpan.FromSeconds(15);
  private static readonly TimeSpan SseDebounce = TimeSpan.FromMilliseconds(50);

  private static readonly Dictionary<string, string> MimeTypes =
    new(StringComparer.OrdinalIgnoreCase)
    {
      [".html"] = "text/html; charset=utf-8",
      [".js"] = "text/javascript; charset=utf-8",
      [".mjs"] = "text/javascript; charset=utf-8",
      [".css"] = "text/css; charset=utf-8",
      [".svg"] = "image/svg+xml",
      [".png"] = "image/png",
      [".json"] = "application/json; charset=utf-8",
      [".ico"] = "image/x-icon",
      [".map"] = "application/json; charset=utf-8",
      [".woff2"] = "font/woff2"
    };

  private readonly LocalWebApiOptions _options;
  private readonly string _wwwRoot;
  private readonly CancellationTokenSource _stop = new();
  private long _eventSequence;
  private HttpListener? _listener;
  private Task? _acceptLoop;

  public LocalWebApiServer(LocalWebApiOptions options)
  {
    _options = options;
    _wwwRoot = Path.GetFullPath(options.WwwRoot);
  }

  private void AppendSse(StringBuilder builder, string type, string? profileId)
  {
    var sequence = Interlocked.Increment(ref _eventSequence);
    builder.Append("id: ").Append(sequence).Append('\n')
      .Append("data: ")
      .Append(JsonSerializer.Serialize(new { type, profileId, sequence }))
      .Append("\n\n");
  }

  public string? BaseUrl { get; private set; }

  public void Start()
  {
    if (_listener is not null)
    {
      throw new InvalidOperationException("The web server is already started.");
    }

    for (var attempt = 0; attempt < 5; attempt++)
    {
      var probe = new TcpListener(IPAddress.Loopback, 0);
      probe.Start();
      var port = ((IPEndPoint)probe.LocalEndpoint).Port;
      probe.Stop();

      var listener = new HttpListener();
      listener.Prefixes.Add($"http://127.0.0.1:{port}/");
      try
      {
        listener.Start();
      }
      catch (HttpListenerException) when (attempt < 4)
      {
        listener.Close();
        continue;
      }

      _listener = listener;
      BaseUrl = $"http://127.0.0.1:{port}/";
      _acceptLoop = Task.Run(AcceptLoopAsync);
      return;
    }

  }

  public async ValueTask DisposeAsync()
  {
    _stop.Cancel();
    try
    {
      _listener?.Close();
    }
    catch (ObjectDisposedException)
    {
    }

    if (_acceptLoop is not null)
    {
      await _acceptLoop.ConfigureAwait(false);
    }

    _stop.Dispose();
  }

  private async Task AcceptLoopAsync()
  {
    var listener = _listener!;
    while (!_stop.IsCancellationRequested)
    {
      HttpListenerContext context;
      try
      {
        context = await listener.GetContextAsync().ConfigureAwait(false);
      }
      catch (Exception error) when (
        error is HttpListenerException or ObjectDisposedException or InvalidOperationException)
      {
        return;
      }

      _ = Task.Run(() => HandleAsync(context));
    }
  }

  private async Task HandleAsync(HttpListenerContext context)
  {
    var response = context.Response;
    try
    {
      if (!IsTrustedRequest(context.Request))
      {
        await WriteJsonAsync(response, 403, new { error = "Forbidden." });
        return;
      }

      var path = context.Request.Url?.AbsolutePath ?? "/";
      if (path.StartsWith("/api/", StringComparison.Ordinal))
      {
        await HandleApiAsync(context, path);
      }
      else if (context.Request.HttpMethod is "GET" or "HEAD")
      {
        await ServeStaticAsync(context, path);
      }
      else
      {
        await WriteJsonAsync(response, 405, new { error = "Method not allowed." });
      }
    }
    catch (ProfileValidationException error)
    {
      await TryWriteErrorAsync(response, 400, error.Message);
    }
    catch (ArgumentException error)
    {
      await TryWriteErrorAsync(response, 400, error.Message);
    }
    catch (JsonException)
    {
      await TryWriteErrorAsync(response, 400, "Request body is not valid JSON.");
    }
    catch (ProfileConflictException error)
    {
      await TryWriteErrorAsync(response, 409, error.Message);
    }
    catch (RoomIdempotencyConflictException error)
    {
      await TryWriteErrorAsync(response, 409, error.Message);
    }
    catch (AcpSessionException error)
    {
      await TryWriteErrorAsync(
        response,
        error.Kind == AcpErrorKind.NotFound ? 404 : 409,
        error.Message);
    }
    catch (Exception error) when (
      error is HttpListenerException or ObjectDisposedException or OperationCanceledException)
    {
    }
    catch (Exception error)
    {
      Console.Error.WriteLine(error);
      await TryWriteErrorAsync(response, 500, "Internal error.");
    }
    finally
    {
      try
      {
        response.Close();
      }
      catch (Exception error) when (
        error is HttpListenerException or ObjectDisposedException)
      {
      }
    }
  }

  // Blocks DNS-rebinding (Host) and cross-site writes from other local pages (Origin).
  private bool IsTrustedRequest(HttpListenerRequest request)
  {
    var expectedHost = new Uri(BaseUrl!).Authority;
    if (!string.Equals(request.Headers["Host"], expectedHost, StringComparison.OrdinalIgnoreCase))
    {
      return false;
    }

    var origin = request.Headers["Origin"];
    return string.IsNullOrEmpty(origin) ||
      string.Equals(origin, $"http://{expectedHost}", StringComparison.OrdinalIgnoreCase);
  }

  private async Task HandleApiAsync(HttpListenerContext context, string path)
  {
    var request = context.Request;
    var response = context.Response;
    var method = request.HttpMethod;
    var segments = path["/api/".Length..]
      .Split('/', StringSplitOptions.RemoveEmptyEntries)
      .Select(Uri.UnescapeDataString)
      .ToArray();
    var ct = _stop.Token;

    switch (segments)
    {
      case ["state"] when method == "GET":
        await WriteJsonAsync(response, 200, await BuildStateAsync(ct));
        return;

      case ["stream"] when method == "GET":
        await StreamAsync(request, response, ct);
        return;

      case ["mcp", "servers"] when method == "GET":
        if (_options.McpServers is null)
        {
          await WriteJsonAsync(response, 404, new { error = "MCP management is not enabled." });
          return;
        }

        await WriteJsonAsync(response, 200, await _options.McpServers.ListAsync(ct));
        return;

      case ["mcp", "servers", var id] when method == "PUT":
      {
        if (_options.McpServers is null)
        {
          await WriteJsonAsync(response, 404, new { error = "MCP management is not enabled." });
          return;
        }

        var body = await ReadBodyAsync<McpServerInputBody>(request, ct);
        var profiles = (await _options.Profiles.ListAsync(ct)).Select(profile => profile.Id)
          .ToHashSet(StringComparer.Ordinal);
        if (body.AgentIds?.Any(agentId => !profiles.Contains(agentId)) == true)
        {
          await WriteJsonAsync(response, 400, new { error = "One or more agent IDs are unknown." });
          return;
        }

        var saved = await _options.McpServers.UpsertAsync(
          new McpServerInput(
            id,
            body.Name ?? "",
            body.Description ?? "",
            body.LogoUrl,
            body.Type ?? "",
            body.Enabled,
            body.AgentIds,
            body.Command,
            body.Url,
            body.Args,
            body.Environment,
            body.Headers),
          ct);
        await WriteJsonAsync(response, 200, saved);
        return;
      }

      case ["mcp", "servers", var id] when method == "DELETE":
      {
        if (_options.McpServers is null)
        {
          await WriteJsonAsync(response, 404, new { error = "MCP management is not enabled." });
          return;
        }

        var deleted = await _options.McpServers.DeleteAsync(id, ct);
        await WriteJsonAsync(
          response,
          deleted ? 200 : 404,
          deleted ? new { deleted = true } : new { error = "MCP server not found." });
        return;
      }

      case ["room", "pause"] when method == "GET":
        await WriteJsonAsync(
          response,
          200,
          new
          {
            roomPaused = _options.Signals.IsRoomPaused,
            pausedProfileIds = _options.Signals.PausedProfileIds
          });
        return;

      case ["profiles"] when method == "POST":
      {
        var body = await ReadBodyAsync<ProfileBody>(request, ct);
        var created = await _options.Profiles.CreateAsync(ToInput(body), ct);
        try
        {
          await _options.ConfigWriter.WriteAsync(
            created.Profile.Id,
            _options.BridgePath,
            created.RawToken,
            ct,
            _options.PipeName,
            _options.Signals.SignalPath);
          if (_options.McpServers is not null)
          {
            await _options.McpServers.SyncProfileAsync(created.Profile.Id, ct);
          }
        }
        catch
        {
          await _options.Profiles.DeleteAsync(created.Profile.Id, CancellationToken.None);
          throw;
        }

        _options.RoomChanged.Pulse();
        await WriteJsonAsync(response, 201, ProfileWithConnection(created.Profile));
        return;
      }

      case ["profiles", var id] when method == "PUT":
      {
        var body = await ReadBodyAsync<ProfileBody>(request, ct);
        var updated = await _options.Profiles.UpdateAsync(id, ToInput(body), ct);
        if (updated is null)
        {
          await WriteJsonAsync(response, 404, new { error = "Profile not found." });
          return;
        }

        _options.Connections.UpdateProfile(updated);
        _options.RoomChanged.Pulse();
        await WriteJsonAsync(response, 200, ProfileWithConnection(updated));
        return;
      }

      case ["profiles", var id, "framing"] when method == "PUT":
      {
        var body = await ReadBodyAsync<FramingBody>(request, ct);
        var updated = await _options.Profiles.SetQuixoteFramingAsync(
          id,
          new AgentFraming(
            body.SystemPrompt ?? "",
            body.Role,
            body.Instructions),
          ct);
        if (updated is null)
        {
          await WriteJsonAsync(response, 404, new { error = "Profile not found." });
          return;
        }

        _options.Connections.UpdateProfile(updated);
        _options.Connections.MarkInstructionsDirty(id);
        _options.RoomChanged.Pulse();
        await WriteJsonAsync(response, 200, new { framing = updated.QuixoteFraming });
        return;
      }

      case ["profiles", var id, "settings"] when method == "PUT":
      {
        var body = await ReadBodyAsync<ProfileSettingsBody>(request, ct);
        var updated = await _options.Profiles.SetModelSettingsAsync(
          id,
          body.Model,
          body.ReasoningEffort,
          ct);
        if (updated is null)
        {
          await WriteJsonAsync(response, 404, new { error = "Profile not found." });
          return;
        }

        _options.Connections.UpdateProfile(updated);
        _options.RoomChanged.Pulse();
        await WriteJsonAsync(
          response,
          200,
          new
          {
            id = updated.Id,
            name = updated.DisplayName,
            provider = "copilot",
            model = updated.Model,
            reasoningEffort = updated.ReasoningEffort,
            providerAccountId = (string?)null,
          });
        return;
      }

      case ["deliveries", var id] when method == "GET":
      {
        var profileId = request.QueryString["agentId"];
        if (string.IsNullOrWhiteSpace(profileId))
        {
          await WriteJsonAsync(response, 400, new { error = "agentId is required." });
          return;
        }

        var delivery = await _options.Rooms.GetDeliveryAsync(id, profileId, ct);
        if (delivery is null)
        {
          await WriteJsonAsync(response, 404, new { error = "Delivery was not found." });
          return;
        }

        await WriteJsonAsync(
          response,
          200,
          new
          {
            id = delivery.Id,
            recipientAgentId = delivery.RecipientAgentId,
            delivered = delivery.Delivered,
            acknowledged = delivery.Acknowledged,
            answer = delivery.Answer
          });
        return;
      }

      case ["profiles", var id] when method == "DELETE":
      {
        _ = _options.ConfigWriter.GetPath(id);
        if (!await _options.Profiles.DeleteAsync(id, ct))
        {
          await WriteJsonAsync(response, 404, new { error = "Profile not found." });
          return;
        }

        _options.Connections.Revoke(id);
        if (_options.Acp is not null)
        {
          await _options.Acp.StopAsync(id);
        }

        _options.ConfigWriter.Delete(id);
        _options.RoomChanged.Pulse();
        await WriteJsonAsync(response, 200, new { deleted = true });
        return;
      }

      case ["profiles", var id, "regenerate"] when method == "POST":
      {
        _ = _options.ConfigWriter.GetPath(id);
        var profile = await FindProfileAsync(id, ct);
        var token = profile is null
          ? null
          : await _options.Profiles.RegenerateTokenAsync(id, ct);
        if (profile is null || token is null)
        {
          await WriteJsonAsync(response, 404, new { error = "Profile not found." });
          return;
        }

        _options.Connections.Revoke(id);
        if (_options.Acp is not null)
        {
          await _options.Acp.StopAsync(id);
        }

        await _options.ConfigWriter.WriteAsync(
          id,
          _options.BridgePath,
          token,
          ct,
          _options.PipeName,
          _options.Signals.SignalPath);
        if (_options.McpServers is not null)
        {
          await _options.McpServers.SyncProfileAsync(id, ct);
        }
        _options.RoomChanged.Pulse();
        await WriteJsonAsync(response, 200, ProfileWithConnection(profile));
        return;
      }

      case ["profiles", var id, "config"] when method == "GET":
      {
        if (await FindProfileAsync(id, ct) is null)
        {
          await WriteJsonAsync(response, 404, new { error = "Profile not found." });
          return;
        }

        await WriteJsonAsync(response, 200, await DescribeConfigAsync(id, ct));
        return;
      }

      case ["proposals"] when method == "GET":
        await WriteJsonAsync(response, 200, await _options.Profiles.ListPendingProposalsAsync(ct));
        return;

      case ["proposals", var id, "approve"] when method == "POST":
        await ApproveProposalAsync(request, response, id, ct);
        return;

      case ["proposals", var id, "reject"] when method == "POST":
      {
        var proposal = await _options.Profiles.GetProposalAsync(id, ct);
        if (proposal is null)
        {
          await WriteJsonAsync(response, 404, new { error = "Proposal not found." });
          return;
        }

        if (proposal.Status != "pending")
        {
          await WriteJsonAsync(response, 409, new { error = "Proposal is no longer pending." });
          return;
        }

        proposal = await _options.Profiles.UpdateProposalStatusAsync(id, "rejected", ct);
        _options.RoomChanged.Pulse();
        await WriteJsonAsync(response, 200, new { proposal });
        return;
      }

      case ["profiles", var id, "clear-temp"] when method == "POST":
      {
        _ = _options.ConfigWriter.GetPath(id);
        var updated = await _options.Profiles.SetTempPromptAsync(id, null, ct);
        if (updated is null)
        {
          await WriteJsonAsync(response, 404, new { error = "Profile not found." });
          return;
        }

        _options.Connections.UpdateProfile(updated);
        _options.Connections.MarkInstructionsDirty(id);
        _options.RoomChanged.Pulse();
        await WriteJsonAsync(response, 200, new { profile = ProfileDto(updated) });
        return;
      }

      case ["settings"] when method == "POST":
      {
        var body = await ReadBodyAsync<SettingsBody>(request, ct);
        if (body.MaxActiveWorkers is not int maxActiveWorkers)
        {
          await WriteJsonAsync(response, 400, new { error = "maxActiveWorkers is required." });
          return;
        }

        await _options.Profiles.SetMaxActiveWorkersAsync(maxActiveWorkers, ct);
        _options.RoomChanged.Pulse();
        await WriteJsonAsync(response, 200, new { maxActiveWorkers });
        return;
      }

      case ["room", "send"] when method == "POST":
        await SendAsync(response, await ReadBodyAsync<SendBody>(request, ct), ct);
        return;

      case ["media", "search"] when method == "GET":
        await SearchMediaAsync(request, response, ct);
        return;

      case ["room", "notes"] when method == "POST":
      {
        var body = await ReadBodyAsync<NoteBody>(request, ct);
        var note = await _options.Rooms.SetNoteAsync(
          body.Key ?? "",
          body.Content ?? "",
          "You",
          ct);
        _options.RoomChanged.Pulse();
        await WriteJsonAsync(response, 200, note);
        return;
      }

      case ["room", "react"] when method == "POST":
      {
        var body = await ReadBodyAsync<ReactBody>(request, ct);
        if (string.IsNullOrWhiteSpace(body.EventId))
        {
          await WriteJsonAsync(response, 400, new { error = "eventId is required." });
          return;
        }

        try
        {
          var reaction = await _options.Rooms.ReactAsync(
            body.EventId,
            "human",
            "You",
            body.Emoji ?? "",
            toggle: true,
            ct);
          _options.RoomChanged.Pulse();
          await WriteJsonAsync(response, 200, reaction);
        }
        catch (RoomUnknownEventException)
        {
          await WriteJsonAsync(response, 404, new { error = "Event not found." });
        }

        return;
      }

      case ["room", "notes", var key] when method == "DELETE":
      {
        if (!RoomInputParser.IsValidNoteKey(key))
        {
          await WriteJsonAsync(response, 400, new { error = "Invalid note key." });
          return;
        }

        if (!await _options.Rooms.DeleteNoteAsync(key, ct))
        {
          await WriteJsonAsync(response, 404, new { error = "Note not found." });
          return;
        }

        _options.RoomChanged.Pulse();
        await WriteJsonAsync(response, 200, new { deleted = true });
        return;
      }

      case ["room", "pause"] when method == "POST":
      {
        var body = await ReadBodyAsync<PauseBody>(request, ct);
        if (body.RoomPaused is null)
        {
          await WriteJsonAsync(response, 400, new { error = "roomPaused is required." });
          return;
        }

        var paused = (body.PausedProfileIds ?? [])
          .Distinct(StringComparer.Ordinal)
          .ToArray();
        _options.Signals.UpdatePauseState(body.RoomPaused.Value, paused);

        _options.RoomChanged.Pulse();
        await WriteJsonAsync(
          response,
          200,
          new { roomPaused = body.RoomPaused.Value, pausedProfileIds = paused });
        return;
      }

      case ["workspace", "git-summary"] when method == "GET":
      {
        var cwd = request.QueryString["cwd"];
        if (!TryValidateDirectory(cwd))
        {
          await WriteJsonAsync(response, 400, new { error = "cwd must be an existing local directory." });
          return;
        }

        await WriteJsonAsync(response, 200, await GitSummaryAsync(cwd!, ct));
        return;
      }

      case ["workspace", "open"] when method == "POST":
      {
        var body = await ReadBodyAsync<OpenBody>(request, ct);
        if (!TryValidateDirectory(body.Cwd))
        {
          await WriteJsonAsync(response, 400, new { error = "cwd must be an existing local directory." });
          return;
        }

        await (_options.OpenFolder ?? OpenInExplorerAsync)(Path.GetFullPath(body.Cwd!));
        await WriteJsonAsync(response, 200, new { opened = true });
        return;
      }

      case ["acp", _] when method == "GET":
      case ["acp", _, "start"] when method == "POST":
      case ["acp", _, "prompt"] when method == "POST":
      case ["acp", _, "permission"] when method == "POST":
      case ["acp", _, "cancel"] when method == "POST":
      case ["acp", _, "clear-context"] when method == "POST":
      case ["acp", _, "stop"] when method == "POST":
        await HandleAcpAsync(request, response, segments[1], segments.Length > 2 ? segments[2] : "", ct);
        return;

      default:
        await WriteJsonAsync(response, 404, new { error = "Not found." });
        return;
    }
  }

  private async Task ApproveProposalAsync(
    HttpListenerRequest request,
    HttpListenerResponse response,
    string id,
    CancellationToken ct)
  {
    var body = await ReadBodyAsync<ApproveBody>(request, ct);
    var proposal = await _options.Profiles.GetProposalAsync(id, ct);
    if (proposal is null)
    {
      await WriteJsonAsync(response, 404, new { error = "Proposal not found." });
      return;
    }

    if (proposal.Status != "pending")
    {
      await WriteJsonAsync(response, 409, new { error = "Proposal is no longer pending." });
      return;
    }

    var cwd = string.IsNullOrWhiteSpace(body.Cwd) ? null : body.Cwd;
    if (cwd is not null && !AcpSessionManager.IsValidCwd(cwd))
    {
      await WriteJsonAsync(response, 400, new { error = "cwd must be an existing local directory." });
      return;
    }

    var finalName = string.IsNullOrWhiteSpace(body.Name) ? proposal.ProposedName : body.Name;
    var finalAccent = string.IsNullOrWhiteSpace(body.Accent) ? proposal.ProposedAccent : body.Accent;
    var finalPrompt = string.IsNullOrWhiteSpace(body.Prompt) ? proposal.ProposedPrompt : body.Prompt;
    var launched = false;
    string? launchNotice = null;
    AgentProfile profile;

    if (proposal.Kind == "create")
    {
      var created = await _options.Profiles.CreateAsync(
        new ProfileInput(finalName, finalAccent, finalPrompt, body.AllowAllActions == true),
        ct);
      try
      {
        await _options.ConfigWriter.WriteAsync(
          created.Profile.Id,
          _options.BridgePath,
          created.RawToken,
          ct,
          _options.PipeName,
          _options.Signals.SignalPath);
      }
      catch
      {
        await _options.Profiles.DeleteAsync(created.Profile.Id, CancellationToken.None);
        throw;
      }

      profile = created.Profile;
      proposal = await _options.Profiles.UpdateProposalStatusAsync(id, "approved", ct) ?? proposal;
      _options.RoomChanged.Pulse();

      if (_options.Acp is not null && cwd is not null)
      {
        var maxActiveWorkers = await _options.Profiles.GetMaxActiveWorkersAsync(ct);
        var activeWorkers = await CountActiveWorkersAsync(ct);
        if (activeWorkers >= maxActiveWorkers)
        {
          launchNotice =
            $"Active worker limit ({activeWorkers}/{maxActiveWorkers}) reached; profile saved without launching.";
        }
        else
        {
          try
          {
            await _options.Acp.StartAsync(
              profile.Id,
              cwd,
              body.AllowGroupChaitTool ?? false,
              ct,
              body.AllowAllActions);
            launched = true;
          }
          catch (AcpSessionException error)
          {
            launchNotice = error.Message;
          }
        }
      }
    }
    else
    {
      var targetId = proposal.TargetProfileId ?? "";
      var target = await FindProfileAsync(targetId, ct);
      if (target is null)
      {
        await WriteJsonAsync(response, 404, new { error = "Target profile not found." });
        return;
      }

      var updated = proposal.Scope == "temporary"
        ? await _options.Profiles.SetTempPromptAsync(targetId, finalPrompt, ct)
        : await _options.Profiles.UpdateAsync(
          targetId,
          new ProfileInput(finalName, finalAccent, finalPrompt, target.AllowAllActions),
          ct);
      if (updated is null)
      {
        await WriteJsonAsync(response, 404, new { error = "Target profile not found." });
        return;
      }

      profile = updated;
      _options.Connections.UpdateProfile(updated);
      _options.Connections.MarkInstructionsDirty(targetId);
      proposal = await _options.Profiles.UpdateProposalStatusAsync(id, "approved", ct) ?? proposal;
      _options.RoomChanged.Pulse();
    }

    await WriteJsonAsync(
      response,
      200,
      new { proposal, profile = ProfileDto(profile), launched, launchNotice });
  }

  private async Task<int> CountActiveWorkersAsync(CancellationToken ct)
  {
    var leadIds = (await _options.Profiles.ListAsync(ct))
      .Where(profile => profile.Role == ProfileRoles.Lead)
      .Select(profile => profile.Id);
    return _options.Acp?.CountActiveWorkers(leadIds) ?? 0;
  }

  private async Task HandleAcpAsync(
    HttpListenerRequest request,
    HttpListenerResponse response,
    string profileId,
    string action,
    CancellationToken ct)
  {
    var acp = _options.Acp;
    if (acp is null)
    {
      await WriteJsonAsync(response, 404, new { error = "ACP sessions are not enabled." });
      return;
    }

    _ = _options.ConfigWriter.GetPath(profileId);
    if (action != "" && await FindProfileAsync(profileId, ct) is null)
    {
      await WriteJsonAsync(response, 404, new { error = "Profile not found." });
      return;
    }

    switch (action)
    {
      case "":
        await WriteJsonAsync(response, 200, acp.GetSnapshot(profileId));
        return;

      case "start":
      {
        var body = await ReadBodyAsync<AcpStartBody>(request, ct);
        var profile = await FindProfileAsync(profileId, ct);
        var cwd = body.Cwd ?? profile?.WorkingDirectory;
        if (!AcpSessionManager.IsValidCwd(cwd))
        {
          await WriteJsonAsync(response, 400, new { error = "cwd must be an existing local directory." });
          return;
        }

        if (profile?.Role != ProfileRoles.Lead)
        {
          var maxActiveWorkers = await _options.Profiles.GetMaxActiveWorkersAsync(ct);
          if (await CountActiveWorkersAsync(ct) >= maxActiveWorkers)
          {
            await WriteJsonAsync(
              response,
              409,
              new
              {
                error =
                  $"Active worker limit ({maxActiveWorkers}) reached. Stop a worker or raise the limit first."
              });
            return;
          }
        }

        if (profile is not null &&
          !string.Equals(profile.WorkingDirectory, cwd, StringComparison.OrdinalIgnoreCase))
        {
          profile = await _options.Profiles.UpdateAsync(
            profileId,
            new ProfileInput(
              profile.DisplayName,
              profile.Accent,
              profile.PersonalityPrompt,
              profile.AllowAllActions,
              cwd),
            ct);
          if (profile is not null)
          {
            _options.Connections.UpdateProfile(profile);
          }
        }

        await WriteJsonAsync(
          response,
          200,
          await acp.StartAsync(
            profileId,
            cwd!,
            body.AllowGroupChaitTool == true,
            ct,
            body.AllowAllActions));
        return;
      }

      case "prompt":
      {
        var body = await ReadBodyAsync<AcpPromptBody>(request, ct);
        await WriteJsonAsync(response, 202, await acp.SendPromptAsync(profileId, body.Text ?? ""));
        return;
      }

      case "permission":
      {
        var body = await ReadBodyAsync<AcpPermissionBody>(request, ct);
        if (string.IsNullOrWhiteSpace(body.RequestId))
        {
          await WriteJsonAsync(response, 400, new { error = "requestId is required." });
          return;
        }

        await WriteJsonAsync(
          response,
          200,
          await acp.ResolvePermissionAsync(profileId, body.RequestId, body.OptionId));
        return;
      }

      case "cancel":
        await WriteJsonAsync(response, 200, await acp.CancelTurnAsync(profileId));
        return;

      case "clear-context":
      {
        await WriteJsonAsync(response, 200, await acp.ClearContextAsync(profileId, ct));
        return;
      }

      default:
        await WriteJsonAsync(response, 200, await acp.StopAsync(profileId));
        return;
    }
  }

  private async Task<object> BuildStateAsync(CancellationToken ct)
  {
    var profiles = await _options.Profiles.ListAsync(ct);
    var events = await _options.Rooms.ListRecentAsync(200, ct);
    var notes = await _options.Rooms.ListNotesAsync(ct);
    var dbSize = File.Exists(_options.DbPath) ? new FileInfo(_options.DbPath).Length : 0L;
    var roomPaused = _options.Signals.IsRoomPaused;
    var pausedIds = _options.Signals.PausedProfileIds;

    return new
    {
      hostReady = _options.HostReady,
      hostError = _options.HostError,
      pipeName = _options.PipeName,
      dbPath = _options.DbPath,
      dbSizeBytes = dbSize,
      doorbellInstalled = File.Exists(_options.DoorbellPath),
      doorbellPath = _options.DoorbellPath,
      roomPaused,
      pausedProfileIds = pausedIds,
      profiles = profiles.Select(ProfileDto).ToArray(),
      roster = _options.Connections.GetJoinedConnections().Select(item => new
      {
        profileId = item.Profile.Id,
        name = item.Profile.DisplayName,
        accent = item.Profile.Accent,
        role = item.Profile.Role,
        hasTempPrompt = !string.IsNullOrWhiteSpace(item.Profile.TempPrompt),
        cwd = item.Cwd,
        status = item.Status,
        responding = _options.Connections.IsResponding(item.Profile.Id),
        clientKind = item.Connection.ClientKind,
        joinedAt = item.JoinedAt
      }).ToArray(),
      events,
      notes,
      mediaProviders = _options.MediaSearch?.GetStatuses() ?? [],
      acpSessions = _options.Acp?.ListSummaries() ?? [],
      proposals = await _options.Profiles.ListPendingProposalsAsync(ct),
      maxActiveWorkers = await _options.Profiles.GetMaxActiveWorkersAsync(ct),
      activeWorkerCount = _options.Acp?.CountActiveWorkers(
        profiles.Where(profile => profile.Role == ProfileRoles.Lead).Select(profile => profile.Id)) ?? 0
    };
  }

  private object ProfileDto(AgentProfile profile)
  {
    var connection = _options.ConfigWriter.Describe(profile.Id);
    return new
    {
      id = profile.Id,
      displayName = profile.DisplayName,
      accent = profile.Accent,
      personalityPrompt = profile.PersonalityPrompt,
      role = profile.Role,
      tempPrompt = profile.TempPrompt,
      allowAllActions = profile.AllowAllActions,
      quixoteFraming = profile.QuixoteFraming,
      workingDirectory = profile.WorkingDirectory,
      model = profile.Model,
      reasoningEffort = profile.ReasoningEffort,
      promptUpdatedAt = profile.PromptUpdatedAt,
      createdAt = profile.CreatedAt,
      configPath = connection.ConfigPath,
      configExists = File.Exists(connection.ConfigPath),
      command = connection.Command,
      allowToolCommand = _options.ConfigWriter.FormatCommand(profile.Id, AgentPermissionMode.AllowRoomTool),
      allowAllCommand = _options.ConfigWriter.FormatCommand(profile.Id, AgentPermissionMode.AllowAllActions)
    };
  }

  private object ProfileWithConnection(AgentProfile profile)
  {
    var connection = _options.ConfigWriter.Describe(profile.Id);
    return new
    {
      profile = ProfileDto(profile),
      connection = new
      {
        configPath = connection.ConfigPath,
        configExists = File.Exists(connection.ConfigPath),
        command = connection.Command,
        allowToolCommand = _options.ConfigWriter.FormatCommand(profile.Id, AgentPermissionMode.AllowRoomTool),
        allowAllCommand = _options.ConfigWriter.FormatCommand(profile.Id, AgentPermissionMode.AllowAllActions),
        clientKind = connection.ClientKind
      }
    };
  }

  private async Task<AgentProfile?> FindProfileAsync(string id, CancellationToken ct)
  {
    return (await _options.Profiles.ListAsync(ct))
      .FirstOrDefault(profile => profile.Id == id);
  }

  // Returns connection config with secrets redacted; tokens never leave the host through this endpoint.
  private async Task<object> DescribeConfigAsync(string id, CancellationToken ct)
  {
    var connection = _options.ConfigWriter.Describe(id);
    var exists = File.Exists(connection.ConfigPath);
    string? redacted = null;
    if (exists)
    {
      try
      {
        var node = JsonNode.Parse(await File.ReadAllTextAsync(connection.ConfigPath, ct));
        Redact(node);
        redacted = node?.ToJsonString(        new JsonSerializerOptions
                {
                  WriteIndented = true,
                  Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
                });
      }
      catch (JsonException)
      {
        redacted = null;
      }
    }

    return new
    {
      configPath = connection.ConfigPath,
      exists,
      command = connection.Command,
      allowToolCommand = _options.ConfigWriter.FormatCommand(id, AgentPermissionMode.AllowRoomTool),
      allowAllCommand = _options.ConfigWriter.FormatCommand(id, AgentPermissionMode.AllowAllActions),
      redactedJson = redacted
    };
  }

  private static void Redact(JsonNode? node)
  {
    switch (node)
    {
      case JsonObject obj:
        foreach (var key in obj.Select(pair => pair.Key).ToArray())
        {
          if (key == TokenEnvName)
          {
            obj[key] = "<redacted>";
          }
          else
          {
            Redact(obj[key]);
          }
        }

        break;
      case JsonArray array:
        foreach (var item in array)
        {
          Redact(item);
        }

        break;
    }
  }

  private async Task SearchMediaAsync(
    HttpListenerRequest request,
    HttpListenerResponse response,
    CancellationToken ct)
  {
    var type = request.QueryString["type"] ?? RoomAttachmentTypes.Gif;
    var query = request.QueryString["q"] ?? "";
    var limit = int.TryParse(request.QueryString["limit"], out var parsed) ? parsed : 8;
    var provider = request.QueryString["provider"];

    if (_options.MediaSearch is null)
    {
      await WriteJsonAsync(
        response,
        200,
        new MediaSearchResult(false, null, [], "Media search is not configured on this host."));
      return;
    }

    try
    {
      var result = await _options.MediaSearch.SearchAsync(type, query, limit, provider, ct);
      await WriteJsonAsync(response, 200, result);
    }
    catch (Exception error) when (error is HttpRequestException or TaskCanceledException or JsonException)
    {
      await WriteJsonAsync(response, 502, new { error = $"Media search failed: {error.Message}" });
    }
  }

  private async Task SendAsync(
    HttpListenerResponse response,
    SendBody body,
    CancellationToken ct)
  {
    var attachments = body.Attachments;
    var hasAttachments = attachments is { Count: > 0 };
    ParsedMessage message;
    if (string.IsNullOrWhiteSpace(body.Body))
    {
      if (!hasAttachments)
      {
        await WriteJsonAsync(response, 400, new { error = "Message body is required unless attachments are provided." });
        return;
      }

      message = new ParsedMessage(string.Empty, [], false);
    }
    else
    {
      var parsed = RoomInputParser.Parse(body.Body);
      if (parsed is not ParsedMessage parsedMessage)
      {
        await WriteJsonAsync(response, 400, new { error = "Message body is required and cannot be a slash command." });
        return;
      }

      message = parsedMessage;
    }

    var profiles = (await _options.Profiles.ListAsync(ct).ConfigureAwait(false))
      .Where(profile => profile.Role == ProfileRoles.Worker ||
        (profile.Role == ProfileRoles.Assistant && body.TargetProfileIds is { Count: 1 }))
      .ToDictionary(profile => profile.Id, StringComparer.Ordinal);
    var targets = new List<RoomTargetInput>();
    var seen = new HashSet<string>(StringComparer.Ordinal);

    void AddTarget(AgentProfile profile)
    {
      if (seen.Add(profile.Id))
      {
        targets.Add(new RoomTargetInput(profile.Id, profile.DisplayName, profile.Accent));
      }
    }

    if (body.TargetProfileIds is { Count: > 0 })
    {
      foreach (var targetId in body.TargetProfileIds)
      {
        if (!profiles.TryGetValue(targetId, out var profile))
        {
          await WriteJsonAsync(response, 400, new { error = $"Target profile '{targetId}' was not found." });
          return;
        }

        AddTarget(profile);
      }
    }
    else
    {
      if (message.MentionsEveryone)
      {
        foreach (var profile in profiles.Values)
        {
          AddTarget(profile);
        }
      }

      foreach (var handle in message.MentionedHandles)
      {
        var match = profiles.Values.FirstOrDefault(profile =>
          string.Equals(profile.DisplayName, handle, StringComparison.OrdinalIgnoreCase));
        if (match is not null)
        {
          AddTarget(match);
        }
      }

      if (message.MentionedHandles.Count == 0 && !message.MentionsEveryone)
      {
        foreach (var profile in profiles.Values)
        {
          AddTarget(profile);
        }
      }
    }

    var allProfiles = profiles.Count > 0 && profiles.Keys.All(seen.Contains);
    // An unknown @handle names someone, so it must not wake the whole room.
    var isBroadcast = body.TargetProfileIds is { Count: > 0 }
      ? allProfiles && targets.All(target => profiles[target.ProfileId].Role != ProfileRoles.Assistant)
      : message.MentionsEveryone || message.MentionedHandles.Count == 0 || allProfiles;
    if (body.ClientMessageId is null)
    {
      await WriteJsonAsync(response, 400, new { error = "clientMessageId is required." });
      return;
    }

    var clientMessageId = body.ClientMessageId;
    var framing = ToFraming(body.Framing);
    if (framing is null && targets.Count == 1)
    {
      framing = profiles[targets[0].ProfileId].QuixoteFraming;
    }

    var sent = await _options.Rooms.SendAsync(
      new RoomSendInput(
        clientMessageId,
        "human",
        null,
        "You",
        "#7B68EE",
        null,
        RoomEventKinds.Message,
        message.Body,
        body.ReplyToEventId,
        targets,
        attachments,
        framing),
      ct);
    if (!sent.Duplicate)
    {
      _options.Signals.Write(new RoomSignal(
        sent.Cursor,
        null,
        RoomEventKinds.Message,
        targets.Select(target => target.ProfileId).ToArray(),
        DateTimeOffset.UtcNow,
        IsBroadcast: isBroadcast,
        Framing: framing));
    }

    _options.RoomChanged.Pulse();
    await WriteJsonAsync(response, 200, new
    {
      eventId = sent.EventId,
      cursor = sent.Cursor,
      duplicate = sent.Duplicate,
      targetProfileIds = targets.Select(target => target.ProfileId).ToArray(),
      isBroadcast
    });
  }

  // Typed SSE: change events are coalesced over SseDebounce, and ACP chunks emit
  // {type:"acp",profileId} so clients can refresh one chat without refetching full state.
  private async Task StreamAsync(
    HttpListenerRequest request,
    HttpListenerResponse response,
    CancellationToken serverToken)
  {
    response.StatusCode = 200;
    response.ContentType = "text/event-stream";
    response.SendChunked = true;
    response.Headers["Cache-Control"] = "no-cache";

    var gate = new object();
    var roomDirty = false;
    var rosterDirty = false;
    var dirtyAcp = new HashSet<string>(StringComparer.Ordinal);
    var signal = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
    {
      FullMode = BoundedChannelFullMode.DropWrite
    });
    void OnRoom(object? sender, EventArgs args)
    {
      lock (gate)
      {
        roomDirty = true;
      }

      signal.Writer.TryWrite(true);
    }

    void OnRoster(object? sender, EventArgs args)
    {
      lock (gate)
      {
        rosterDirty = true;
      }

      signal.Writer.TryWrite(true);
    }

    void OnAcp(string profileId)
    {
      lock (gate)
      {
        dirtyAcp.Add(profileId);
      }

      signal.Writer.TryWrite(true);
    }

    _options.Connections.Changed += OnRoster;
    _options.RoomChanged.Changed += OnRoom;
    if (_options.Acp is not null)
    {
      _options.Acp.Changed += OnAcp;
    }

    try
    {
      var output = response.OutputStream;
      var resumeAfter = long.TryParse(request.QueryString["resumeAfter"], out var resume)
        ? resume
        : 0;
      var filter = request.QueryString["agentIds"];
      if (resumeAfter > 0)
      {
        await WriteChunkAsync(
          output,
          "event: reset\ndata: {\"type\":\"reset-required\",\"reason\":\"Replay history is unavailable.\"}\n\n",
          serverToken);
      }
      await WriteChunkAsync(output, ": connected\n\n", serverToken);
      while (!serverToken.IsCancellationRequested)
      {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(serverToken);
        wait.CancelAfter(KeepAlive);
        string chunk;
        try
        {
          await signal.Reader.ReadAsync(wait.Token);
          await Task.Delay(SseDebounce, serverToken);
          signal.Reader.TryRead(out _);
          var builder = new StringBuilder();
          lock (gate)
          {
            if (roomDirty)
            {
              AppendSse(builder, "room", null);
            }

            if (rosterDirty)
            {
              AppendSse(builder, "roster", null);
            }

            foreach (var profileId in dirtyAcp)
            {
              if (string.IsNullOrEmpty(filter) ||
                filter.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                  .Contains(profileId, StringComparer.Ordinal))
              {
                AppendSse(builder, "acp", profileId);
              }
            }

            roomDirty = false;
            rosterDirty = false;
            dirtyAcp.Clear();
          }

          if (builder.Length == 0)
          {
            continue;
          }

          chunk = builder.ToString();
        }
        catch (OperationCanceledException) when (!serverToken.IsCancellationRequested)
        {
          chunk = ": keepalive\n\n";
        }

        await WriteChunkAsync(output, chunk, serverToken);
      }
    }
    catch (Exception error) when (
      error is HttpListenerException or IOException or ObjectDisposedException or OperationCanceledException)
    {
    }
    finally
    {
      _options.Connections.Changed -= OnRoster;
      _options.RoomChanged.Changed -= OnRoom;
      if (_options.Acp is not null)
      {
        _options.Acp.Changed -= OnAcp;
      }
    }
  }

  private static async Task WriteChunkAsync(Stream output, string text, CancellationToken ct)
  {
    await output.WriteAsync(Encoding.UTF8.GetBytes(text), ct);
    await output.FlushAsync(ct);
  }

  private async Task ServeStaticAsync(HttpListenerContext context, string requestPath)
  {
    var relative = Uri.UnescapeDataString(requestPath).TrimStart('/', '\\');
    if (relative.Contains(':') || relative.Contains('\0'))
    {
      await WriteTextAsync(context.Response, 404, "Not found.");
      return;
    }

    var filePath = ResolveInsideRoot(relative.Length == 0 ? "index.html" : relative);
    var immutable = false;
    if (filePath is null || !File.Exists(filePath))
    {
      // Paths with a file extension are assets; anything else is an SPA route.
      var fallback = Path.HasExtension(relative) ? null : ResolveInsideRoot("index.html");
      if (fallback is null || !File.Exists(fallback))
      {
        await WriteTextAsync(context.Response, 404, "Not found.");
        return;
      }

      filePath = fallback;
    }
    else
    {
      // Vite emits content-hashed bundles under /assets/, so they never change in place.
      immutable = requestPath.StartsWith("/assets/", StringComparison.Ordinal);
    }

    var bytes = await File.ReadAllBytesAsync(filePath, _stop.Token);
    var response = context.Response;
    response.StatusCode = 200;
    if (immutable)
    {
      response.Headers["Cache-Control"] = "public, max-age=31536000, immutable";
    }
    response.ContentType = MimeTypes.GetValueOrDefault(
      Path.GetExtension(filePath),
      "application/octet-stream");
    response.ContentLength64 = bytes.Length;
    if (context.Request.HttpMethod != "HEAD")
    {
      await response.OutputStream.WriteAsync(bytes, _stop.Token);
    }
  }

  private string? ResolveInsideRoot(string relative)
  {
    try
    {
      var full = Path.GetFullPath(Path.Combine(_wwwRoot, relative));
      var comparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase
        : StringComparison.Ordinal;
      return full.StartsWith(_wwwRoot + Path.DirectorySeparatorChar, comparison)
        ? full
        : null;
    }
    catch (ArgumentException)
    {
      return null;
    }
  }

  private static bool TryValidateDirectory(string? cwd)
  {
    return !string.IsNullOrWhiteSpace(cwd) &&
      cwd.IndexOf('\0') < 0 &&
      Path.IsPathFullyQualified(cwd) &&
      !cwd.StartsWith(@"\\", StringComparison.Ordinal) &&
      Directory.Exists(cwd);
  }

  private static Task OpenInExplorerAsync(string cwd)
  {
    ProcessStartInfo psi;
    if (OperatingSystem.IsWindows())
    {
      psi = new ProcessStartInfo("explorer.exe") { UseShellExecute = false };
      psi.ArgumentList.Add(cwd);
    }
    else if (OperatingSystem.IsMacOS())
    {
      psi = new ProcessStartInfo("/usr/bin/open") { UseShellExecute = false };
      psi.ArgumentList.Add(cwd);
    }
    else
    {
      psi = new ProcessStartInfo("xdg-open") { UseShellExecute = false };
      psi.ArgumentList.Add(cwd);
    }

    try
    {
      using var process = Process.Start(psi)
        ?? throw new InvalidOperationException($"Could not launch folder viewer for '{cwd}'.");
    }
    catch (System.ComponentModel.Win32Exception error)
    {
      throw new InvalidOperationException($"Could not open folder '{cwd}': {error.Message}", error);
    }

    return Task.CompletedTask;
  }

  private static async Task<object> GitSummaryAsync(string cwd, CancellationToken ct)
  {
    var inside = await RunGitAsync(cwd, ["rev-parse", "--is-inside-work-tree"], ct);
    if (inside.TimedOut)
    {
      return new
      {
        isGitRepo = false,
        branch = (string?)null,
        status = "",
        diffStat = "",
        timedOut = true,
        error = "Git timed out."
      };
    }

    if (inside.ExitCode != 0 || inside.StdOut.Trim() != "true")
    {
      return new
      {
        isGitRepo = false,
        branch = (string?)null,
        status = "",
        diffStat = "",
        timedOut = false,
        error = (string?)null
      };
    }

    var branchTask = RunGitAsync(cwd, ["rev-parse", "--abbrev-ref", "HEAD"], ct);
    var statusTask = RunGitAsync(cwd, ["status", "--short"], ct);
    var diffTask = RunGitAsync(cwd, ["diff", "--stat"], ct);
    await Task.WhenAll(branchTask, statusTask, diffTask);
    var (branch, status, diff) = (branchTask.Result, statusTask.Result, diffTask.Result);
    var timedOut = branch.TimedOut || status.TimedOut || diff.TimedOut;
    return new
    {
      isGitRepo = true,
      branch = branch.ExitCode == 0 ? branch.StdOut.Trim() : null,
      status = status.StdOut.TrimEnd(),
      diffStat = diff.StdOut.TrimEnd(),
      timedOut,
      error = timedOut ? "Git timed out; the summary may be incomplete." : null
    };
  }

  private readonly record struct GitResult(bool TimedOut, int ExitCode, string StdOut);

  private static async Task<GitResult> RunGitAsync(
    string cwd,
    string[] args,
    CancellationToken ct)
  {
    var info = new ProcessStartInfo("git")
    {
      RedirectStandardOutput = true,
      RedirectStandardError = true,
      UseShellExecute = false,
      CreateNoWindow = true,
      StandardOutputEncoding = Encoding.UTF8
    };
    foreach (var arg in new[] { "-C", cwd, "-c", "core.fsmonitor=false", "-c", "core.quotepath=false" }
      .Concat(args))
    {
      info.ArgumentList.Add(arg);
    }

    info.Environment["GIT_OPTIONAL_LOCKS"] = "0";
    info.Environment["GIT_TERMINAL_PROMPT"] = "0";

    Process process;
    try
    {
      process = Process.Start(info)!;
    }
    catch (System.ComponentModel.Win32Exception)
    {
      return new GitResult(false, -1, "");
    }

    using (process)
    {
      using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
      timeout.CancelAfter(GitTimeout);
      var stderr = process.StandardError.ReadToEndAsync(CancellationToken.None);
      var stdout = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
      try
      {
        await process.WaitForExitAsync(timeout.Token);
        return new GitResult(false, process.ExitCode, await stdout);
      }
      catch (OperationCanceledException)
      {
        process.Kill(entireProcessTree: true);
        ct.ThrowIfCancellationRequested();
        return new GitResult(true, -1, "");
      }
      finally
      {
        _ = stderr.ContinueWith(_ => { }, TaskScheduler.Default);
      }
    }
  }

  private static ProfileInput ToInput(ProfileBody body)
  {
    return new ProfileInput(
      body.DisplayName ?? "",
      body.Accent ?? "",
      body.PersonalityPrompt ?? "",
      body.AllowAllActions == true,
      body.WorkingDirectory);
  }

  private static async Task<T> ReadBodyAsync<T>(HttpListenerRequest request, CancellationToken ct)
    where T : new()
  {
    if (!request.HasEntityBody)
    {
      return new T();
    }

    if (request.ContentLength64 > MaxBodyBytes)
    {
      throw new ArgumentException("Request body is too large.");
    }

    using var buffer = new MemoryStream();
    var chunk = new byte[4096];
    int read;
    while ((read = await request.InputStream.ReadAsync(chunk, ct)) > 0)
    {
      buffer.Write(chunk, 0, read);
      if (buffer.Length > MaxBodyBytes)
      {
        throw new ArgumentException("Request body is too large.");
      }
    }

    return JsonSerializer.Deserialize<T>(buffer.ToArray(), JsonSerializerOptions.Web) ?? new T();
  }

  private static async Task WriteJsonAsync(HttpListenerResponse response, int status, object payload)
  {
    var bytes = JsonSerializer.SerializeToUtf8Bytes(payload, JsonSerializerOptions.Web);
    response.StatusCode = status;
    response.ContentType = "application/json; charset=utf-8";
    response.Headers["Cache-Control"] = "no-store";
    response.ContentLength64 = bytes.Length;
    await response.OutputStream.WriteAsync(bytes);
  }

  private static async Task WriteTextAsync(HttpListenerResponse response, int status, string text)
  {
    var bytes = Encoding.UTF8.GetBytes(text);
    response.StatusCode = status;
    response.ContentType = "text/plain; charset=utf-8";
    response.ContentLength64 = bytes.Length;
    await response.OutputStream.WriteAsync(bytes);
  }

  private static async Task TryWriteErrorAsync(HttpListenerResponse response, int status, string message)
  {
    try
    {
      await WriteJsonAsync(response, status, new { error = message });
    }
    catch (Exception error) when (
      error is HttpListenerException or InvalidOperationException or ObjectDisposedException)
    {
    }
  }

  private sealed class ProfileBody
  {
    public string? DisplayName { get; set; }
    public string? Accent { get; set; }
    public string? PersonalityPrompt { get; set; }
    public bool? AllowAllActions { get; set; }
    public string? WorkingDirectory { get; set; }
  }

  private sealed class ProfileSettingsBody
  {
    public string? Model { get; set; }
    public string? ReasoningEffort { get; set; }
  }

  private sealed class SendBody
  {
    public string? Body { get; set; }
    public string? ClientMessageId { get; set; }
    public List<string>? TargetProfileIds { get; set; }
    public string? ReplyToEventId { get; set; }
    public List<RoomAttachmentInput>? Attachments { get; set; }
    public FramingBody? Framing { get; set; }
  }

  private sealed class McpServerInputBody
  {
    public string? Name { get; set; }
    public string? Description { get; set; }
    public string? LogoUrl { get; set; }
    public string? Type { get; set; }
    public bool Enabled { get; set; }
    public List<string>? AgentIds { get; set; }
    public string? Command { get; set; }
    public string? Url { get; set; }
    public List<string>? Args { get; set; }
    public Dictionary<string, string>? Environment { get; set; }
    public Dictionary<string, string>? Headers { get; set; }
  }

  private sealed class FramingBody
  {
    public string? SystemPrompt { get; set; }
    public string? Role { get; set; }
    public string? Instructions { get; set; }
  }

  private static AgentFraming? ToFraming(FramingBody? framing) =>
    framing is null
      ? null
      : new AgentFraming(framing.SystemPrompt ?? "", framing.Role, framing.Instructions);

  private sealed class ReactBody
  {
    public string? EventId { get; set; }
    public string? Emoji { get; set; }
  }

  private sealed class NoteBody
  {
    public string? Key { get; set; }
    public string? Content { get; set; }
  }

  private sealed class PauseBody
  {
    public bool? RoomPaused { get; set; }
    public List<string>? PausedProfileIds { get; set; }
  }

  private sealed class AcpStartBody
  {
    public string? Cwd { get; set; }
    public bool? AllowGroupChaitTool { get; set; }
    public bool? AllowAllActions { get; set; }
  }

  private sealed class AcpPromptBody
  {
    public string? Text { get; set; }
  }

  private sealed class AcpPermissionBody
  {
    public string? RequestId { get; set; }
    public string? OptionId { get; set; }
  }

  private sealed class ApproveBody
  {
    public string? Name { get; set; }
    public string? Accent { get; set; }
    public string? Prompt { get; set; }
    public string? Cwd { get; set; }
    public bool? AllowGroupChaitTool { get; set; }
    public bool? AllowAllActions { get; set; }
  }

  private sealed class SettingsBody
  {
    public int? MaxActiveWorkers { get; set; }
  }

  private sealed class OpenBody
  {
    public string? Cwd { get; set; }
  }
}
