using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Quixote.Engine;

namespace Quixote.Engines.GroupChAIt;

/// <summary>
/// Quixote adapter for GroupChAIt's loopback Web API. GroupChAIt owns sessions and room state;
/// this adapter supplies Quixote's framing as message context.
/// </summary>
public sealed class GroupChAItEngine :
  IAgentEngine,
  IAgentFramingEngine,
  IEngineEventStream,
  IRoomControlEngine,
  IAgentLifecycleEngine,
  IMcpManagementEngine,
  IEngineStateSnapshot
{
  public const int MaxRequestBodyBytes = 64 * 1024;

  private const int MaxErrorDetailLength = 500;
  private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

  private readonly HttpClient _httpClient;
  private readonly Uri _baseUri;

  public GroupChAItEngine(HttpClient httpClient, GroupChAItEngineOptions options)
  {
    _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
    _baseUri = (options ?? throw new ArgumentNullException(nameof(options))).ResolveBaseUri();
  }

  public string EngineId => "groupchait";

  public EngineCapabilities Capabilities =>
    EngineCapabilities.Messaging
    | EngineCapabilities.DeliveryTracking
    | EngineCapabilities.Approvals
    | EngineCapabilities.ClearContext
    | EngineCapabilities.PromptOverrides
    | EngineCapabilities.LiveEvents
    | EngineCapabilities.RoomControl
    | EngineCapabilities.AgentLifecycle
    | EngineCapabilities.McpManagement
    | EngineCapabilities.ModelSettings
    | EngineCapabilities.StateSnapshot;

  public async Task<EngineStatus> GetStatusAsync(CancellationToken cancellationToken = default)
  {
    try
    {
      return (await GetStateSnapshotAsync(cancellationToken).ConfigureAwait(false)).Status;
    }
    catch (EngineException error) when (
      error.Kind is EngineErrorKind.Unavailable or EngineErrorKind.Unauthorized
        or EngineErrorKind.Forbidden or EngineErrorKind.Protocol)
    {
      return EngineStatus.Unavailable(error.Message);
    }
  }

  public async Task<IReadOnlyList<EngineAgent>> ListAgentsAsync(CancellationToken cancellationToken = default)
  {
    return (await GetStateSnapshotAsync(cancellationToken).ConfigureAwait(false)).Agents;
  }

  public async Task<MessageReceipt> SendMessageAsync(
    string agentId,
    AgentMessage message,
    CancellationToken cancellationToken = default)
  {
    ArgumentException.ThrowIfNullOrEmpty(agentId);
    return await SendRoomMessageAsync([agentId], message, cancellationToken).ConfigureAwait(false);
  }

  public async Task<MessageReceipt> SendRoomMessageAsync(
    IReadOnlyCollection<string> agentIds,
    AgentMessage message,
    CancellationToken cancellationToken = default)
  {
    ArgumentNullException.ThrowIfNull(agentIds);
    ArgumentNullException.ThrowIfNull(message);
    var recipients = agentIds
      .Where(id => !string.IsNullOrWhiteSpace(id))
      .Distinct(StringComparer.Ordinal)
      .ToArray();
    if (recipients.Length == 0)
    {
      throw new ArgumentException("At least one target profile is required.", nameof(agentIds));
    }

    var sent = await SendAsync<SendRoomResponse>(
      HttpMethod.Post,
      "api/room/send",
      new SendRoomRequest(
        message.Text,
        message.ClientMessageId,
        recipients,
        ToWire(message.Framing)),
      cancellationToken).ConfigureAwait(false);
    return new MessageReceipt(
      sent.EventId,
      recipients.Select((agentId, position) =>
        new DeliveryReceipt(
          DeliveryId(sent.EventId, agentId),
          agentId,
          DeliveryStatus.Queued,
          position)).ToArray());
  }

  public async Task<DeliveryState> GetDeliveryAsync(
    string agentId,
    string deliveryId,
    CancellationToken cancellationToken = default)
  {
    ArgumentException.ThrowIfNullOrEmpty(agentId);
    ArgumentException.ThrowIfNullOrEmpty(deliveryId);

    var state = await SendAsync<DeliveryDto>(
      HttpMethod.Get,
      "api/deliveries/" + Uri.EscapeDataString(RawDeliveryId(deliveryId)) +
        "?agentId=" + Uri.EscapeDataString(agentId),
      body: null,
      cancellationToken).ConfigureAwait(false);

    var status = DeliveryStatus.Queued;
    if (state.Acknowledged || state.Answer is not null)
    {
      status = DeliveryStatus.Completed;
    }
    else if (state.Delivered)
    {
      status = DeliveryStatus.Running;
    }

    return new DeliveryState(
      deliveryId,
      status,
      null,
      null,
      state.Answer);
  }

  private const string DeliverySeparator = "::";
  private static string DeliveryId(string eventId, string agentId) =>
    $"{eventId}{DeliverySeparator}{agentId}";
  private static string RawDeliveryId(string deliveryId) =>
    deliveryId.Split(DeliverySeparator, 2, StringSplitOptions.None)[0];

  public async Task<PendingAttention> GetPendingAsync(
    string agentId,
    CancellationToken cancellationToken = default)
  {
    var snapshot = await SendAsync<AcpSessionDto>(
      HttpMethod.Get,
      AcpPath(agentId),
      body: null,
      cancellationToken).ConfigureAwait(false);
    return ToPendingAttention(snapshot.Cwd, snapshot.Permissions);
  }

  private static PendingAttention ToPendingAttention(
    string? cwd,
    IReadOnlyList<AcpPendingPermissionDto>? permissions)
  {
    var approvals = (permissions ?? [])
      .Select(permission => new PendingApproval(
        permission.RequestId,
        "acp-permission",
        permission.Title,
        cwd,
        permission.Detail,
        null,
        WireJson.SerializePermissions(permission)))
      .ToList();
    return new PendingAttention([], approvals, []);
  }

  public Task SetAgentFramingAsync(
    string agentId,
    AgentFraming framing,
    CancellationToken cancellationToken = default)
  {
    ArgumentException.ThrowIfNullOrEmpty(agentId);
    ArgumentNullException.ThrowIfNull(framing);
    return SendAsync<JsonElement>(
      HttpMethod.Put,
      ProfilePath(agentId, "framing"),
      ToWire(framing),
      cancellationToken);
  }

  public Task AnswerPromptAsync(
    string agentId,
    string requestId,
    IReadOnlyDictionary<string, IReadOnlyList<string>> answers,
    CancellationToken cancellationToken = default) =>
    Task.FromException(Unsupported("GroupChAIt does not expose a pending prompt-answer endpoint."));

  public async Task RespondToApprovalAsync(
    string agentId,
    string requestId,
    ApprovalDecision decision,
    CancellationToken cancellationToken = default)
  {
    var snapshot = await SendAsync<AcpSessionDto>(
      HttpMethod.Get,
      AcpPath(agentId),
      body: null,
      cancellationToken).ConfigureAwait(false);
    var permission = (snapshot.Permissions ?? [])
      .FirstOrDefault(item => string.Equals(item.RequestId, requestId, StringComparison.Ordinal))
      ?? throw new EngineException(EngineErrorKind.NotFound, "Approval request was not found.", 404);
    var option = SelectPermissionOption(permission, decision)
      ?? throw new EngineException(
        EngineErrorKind.Protocol,
        $"GroupChAIt did not offer an option for the {decision.ToString().ToLowerInvariant()} decision.");

    await SendAsync<PermissionResponseDto>(
      HttpMethod.Post,
      AcpPath(agentId, "permission"),
      new PermissionResponseRequest(requestId, option.OptionId),
      cancellationToken).ConfigureAwait(false);
  }

  public Task<AgentModelSettings> UpdateSettingsAsync(
    string agentId,
    AgentSettingsUpdate update,
    CancellationToken cancellationToken = default)
  {
    ArgumentException.ThrowIfNullOrEmpty(agentId);
    ArgumentNullException.ThrowIfNull(update);
    if (update.Provider is not null &&
        !update.Provider.Equals("copilot", StringComparison.OrdinalIgnoreCase) &&
        !update.Provider.Equals("antigravity", StringComparison.OrdinalIgnoreCase))
    {
      throw new ArgumentException(
        "GroupChAIt model provider must be 'copilot' or 'antigravity'.",
        nameof(update));
    }
    if (update.ProviderAccountId is not null)
    {
      throw new ArgumentException(
        "Provider account selection is not part of the GroupChAIt agent contract.",
        nameof(update));
    }

    return SendAsync<AgentModelSettings>(
      HttpMethod.Put,
      ProfilePath(agentId, "settings"),
      new ProfileSettingsWriteDto(update.Model, update.ReasoningEffort, update.Provider),
      cancellationToken);
  }

  public Task ClearContextAsync(string agentId, CancellationToken cancellationToken = default) =>
    SendAsync<JsonElement>(
      HttpMethod.Post,
      AcpPath(agentId, "clear-context"),
      body: null,
      cancellationToken);

  public async IAsyncEnumerable<EngineEvent> WatchEventsAsync(
    long resumeAfter = 0,
    IReadOnlyCollection<string>? agentIds = null,
    [EnumeratorCancellation] CancellationToken cancellationToken = default)
  {
    ArgumentOutOfRangeException.ThrowIfNegative(resumeAfter);
    var path = "api/stream?resumeAfter=" + resumeAfter;
    if (agentIds is { Count: > 0 })
    {
      path += "&agentIds=" + Uri.EscapeDataString(string.Join(',', agentIds));
    }

    using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(_baseUri, path));
    request.Headers.Accept.Clear();
    request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
    HttpResponseMessage response;
    try
    {
      response = await _httpClient.SendAsync(
        request,
        HttpCompletionOption.ResponseHeadersRead,
        cancellationToken).ConfigureAwait(false);
    }
    catch (HttpRequestException error)
    {
      throw new EngineException(
        EngineErrorKind.Unavailable,
        "GroupChAIt's event stream could not be opened.",
        innerException: error);
    }

    using (response)
    {
      if (!response.IsSuccessStatusCode)
      {
        var content = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        throw CreateError(response.StatusCode, content);
      }

      await using var stream = await response.Content
        .ReadAsStreamAsync(cancellationToken)
        .ConfigureAwait(false);
      using var reader = new StreamReader(stream, Encoding.UTF8);
      var eventName = "";
      var data = new StringBuilder();
      var eventId = "";
      while (!cancellationToken.IsCancellationRequested)
      {
        var line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
        if (line is null)
        {
          yield break;
        }

        if (line.Length == 0)
        {
          var parsed = ParseEvent(eventName, eventId, data.ToString());
          eventName = "";
          eventId = "";
          data.Clear();
          if (parsed is not null)
          {
            yield return parsed;
          }

          continue;
        }

        if (line.StartsWith(":", StringComparison.Ordinal))
        {
          continue;
        }

        if (line.StartsWith("event:", StringComparison.Ordinal))
        {
          eventName = line["event:".Length..].TrimStart();
        }
        else if (line.StartsWith("id:", StringComparison.Ordinal))
        {
          eventId = line["id:".Length..].TrimStart();
        }
        else if (line.StartsWith("data:", StringComparison.Ordinal))
        {
          if (data.Length > 0)
          {
            data.Append('\n');
          }

          data.Append(line["data:".Length..].TrimStart());
        }
      }
    }
  }

  public async Task<RoomControlState> GetRoomControlStateAsync(
    CancellationToken cancellationToken = default)
  {
    var state = await SendAsync<PauseResponseDto>(
      HttpMethod.Get,
      "api/room/pause",
      body: null,
      cancellationToken).ConfigureAwait(false);
    return new RoomControlState(state.RoomPaused);
  }

  public async Task<RoomControlState> SetRoomPausedAsync(
    bool paused,
    CancellationToken cancellationToken = default)
  {
    var state = await SendAsync<PauseResponseDto>(
      HttpMethod.Post,
      "api/room/pause",
      new { roomPaused = paused },
      cancellationToken).ConfigureAwait(false);
    return new RoomControlState(state.RoomPaused);
  }

  public Task CancelTurnAsync(
    string agentId,
    string? deliveryId = null,
    CancellationToken cancellationToken = default) =>
    SendAsync<JsonElement>(
      HttpMethod.Post,
      AcpPath(agentId, "cancel"),
      body: null,
      cancellationToken);

  public async Task<IReadOnlyList<AgentLifecycleInfo>> ListAgentDetailsAsync(
    CancellationToken cancellationToken = default)
  {
    return (await GetStateSnapshotAsync(cancellationToken).ConfigureAwait(false)).AgentDetails;
  }

  public async Task<EngineStateSnapshot> GetStateSnapshotAsync(
    CancellationToken cancellationToken = default)
  {
    var state = await GetStateAsync(cancellationToken).ConfigureAwait(false);
    var status = state.HostReady
      ? EngineStatus.Available
      : string.IsNullOrWhiteSpace(state.HostError)
        ? EngineStatus.Starting
        : EngineStatus.Unavailable(state.HostError);
    var sessions = (state.AcpSessions ?? [])
      .ToDictionary(session => session.ProfileId, StringComparer.Ordinal);
    var agentDetails = (state.Profiles ?? [])
      .Select(profile => ToLifecycleInfo(
        profile,
        sessions.GetValueOrDefault(profile.Id),
        state.HostReady))
      .ToList();
    var agents = (state.Roster ?? [])
      .Select(agent => new EngineAgent(agent.ProfileId, agent.Name))
      .ToList();
    var pending = (state.Profiles ?? [])
      .ToDictionary(
        profile => profile.Id,
        profile =>
        {
          var session = sessions.GetValueOrDefault(profile.Id);
          return ToPendingAttention(session?.Cwd, session?.Permissions);
        },
        StringComparer.Ordinal);
    return new EngineStateSnapshot(status, agents, agentDetails, pending);
  }

  public async Task<AgentLifecycleInfo> CreateAgentAsync(
    AgentCreateRequest request,
    CancellationToken cancellationToken = default)
  {
    ArgumentNullException.ThrowIfNull(request);
    ValidateProvider(request.Provider);
    var created = await SendAsync<ProfileResponseDto>(
      HttpMethod.Post,
      "api/profiles",
      new ProfileWriteDto(
        request.Name,
        "#6366F1",
        "Complete the tasks assigned by Quixote.",
        false,
        request.WorkingDirectory),
      cancellationToken).ConfigureAwait(false);
    var profile = created.Profile;
    if (request.Provider is not null || request.Model is not null)
    {
      var settings = await UpdateSettingsAsync(
        profile.Id,
        new AgentSettingsUpdate(request.Provider, request.Model, null, null),
        cancellationToken).ConfigureAwait(false);
      profile = profile with { Provider = settings.Provider, Model = settings.Model };
    }
    if (request.Framing is not null)
    {
      await SetAgentFramingAsync(profile.Id, request.Framing, cancellationToken).ConfigureAwait(false);
    }

    return ToLifecycleInfo(profile, null, hostReady: true);
  }

  public async Task<AgentLifecycleInfo> UpdateAgentAsync(
    string agentId,
    AgentUpdateRequest request,
    CancellationToken cancellationToken = default)
  {
    ArgumentNullException.ThrowIfNull(request);
    ValidateProvider(request.Provider);
    var current = (await GetStateAsync(cancellationToken).ConfigureAwait(false)).Profiles?
      .FirstOrDefault(profile => profile.Id == agentId)
      ?? throw new EngineException(EngineErrorKind.NotFound, "Agent was not found.", 404);
    var updated = await SendAsync<ProfileResponseDto>(
      HttpMethod.Put,
      ProfilePath(agentId),
      new ProfileWriteDto(
        request.Name ?? current.DisplayName,
        current.Accent,
        current.PersonalityPrompt,
        current.AllowAllActions,
        request.WorkingDirectory ?? current.WorkingDirectory),
      cancellationToken).ConfigureAwait(false);
    var profile = updated.Profile;
    if (request.Provider is not null || request.Model is not null)
    {
      var settings = await UpdateSettingsAsync(
        agentId,
        new AgentSettingsUpdate(
          request.Provider ?? profile.Provider,
          request.Model ?? profile.Model,
          profile.ReasoningEffort,
          null),
        cancellationToken).ConfigureAwait(false);
      profile = profile with { Provider = settings.Provider, Model = settings.Model };
    }
    if (request.Framing is not null)
    {
      await SetAgentFramingAsync(agentId, request.Framing, cancellationToken).ConfigureAwait(false);
    }

    return ToLifecycleInfo(profile, null, hostReady: true);
  }

  public Task DeleteAgentAsync(string agentId, CancellationToken cancellationToken = default) =>
    SendAsync<JsonElement>(
      HttpMethod.Delete,
      ProfilePath(agentId),
      body: null,
      cancellationToken);

  public async Task<AgentLifecycleInfo> StartAgentAsync(
    string agentId,
    string? workingDirectory = null,
    CancellationToken cancellationToken = default)
  {
    var profile = await GetProfileAsync(agentId, cancellationToken).ConfigureAwait(false);
    var snapshot = await SendAsync<AcpSessionDto>(
      HttpMethod.Post,
      AcpPath(agentId, "start"),
      new StartAgentRequestDto(workingDirectory),
      cancellationToken).ConfigureAwait(false);
    return new AgentLifecycleInfo(
      snapshot.ProfileId,
      profile.DisplayName,
      ParseRuntimeState(snapshot.Status),
      snapshot.Cwd ?? profile.WorkingDirectory,
      Role: profile.Role);
  }

  public async Task<AgentLifecycleInfo> StopAgentAsync(
    string agentId,
    CancellationToken cancellationToken = default)
  {
    var profile = await GetProfileAsync(agentId, cancellationToken).ConfigureAwait(false);
    var snapshot = await SendAsync<AcpSessionDto>(
      HttpMethod.Post,
      AcpPath(agentId, "stop"),
      body: null,
      cancellationToken).ConfigureAwait(false);
    return new AgentLifecycleInfo(
      snapshot.ProfileId,
      profile.DisplayName,
      ParseRuntimeState(snapshot.Status),
      snapshot.Cwd ?? profile.WorkingDirectory,
      Role: profile.Role);
  }

  public async Task<IReadOnlyList<McpServer>> ListMcpServersAsync(
    CancellationToken cancellationToken = default)
  {
    var servers = await SendAsync<List<McpServerDto>>(
      HttpMethod.Get,
      "api/mcp/servers",
      body: null,
      cancellationToken).ConfigureAwait(false);
    return servers.Select(ToMcpServer).ToList();
  }

  public async Task<McpServer> UpsertMcpServerAsync(
    McpServerUpdate update,
    CancellationToken cancellationToken = default)
  {
    ArgumentNullException.ThrowIfNull(update);
    var saved = await SendAsync<McpServerDto>(
      HttpMethod.Put,
      "api/mcp/servers/" + Uri.EscapeDataString(update.Id),
      update,
      cancellationToken).ConfigureAwait(false);
    return ToMcpServer(saved);
  }

  public Task DeleteMcpServerAsync(
    string id,
    CancellationToken cancellationToken = default)
  {
    ArgumentException.ThrowIfNullOrEmpty(id);
    return SendAsync<JsonElement>(
      HttpMethod.Delete,
      "api/mcp/servers/" + Uri.EscapeDataString(id),
      body: null,
      cancellationToken);
  }

  private Task<StateDto> GetStateAsync(CancellationToken cancellationToken) =>
    SendAsync<StateDto>(HttpMethod.Get, "api/state", body: null, cancellationToken);

  private async Task<ProfileDto> GetProfileAsync(
    string agentId,
    CancellationToken cancellationToken)
  {
    return (await GetStateAsync(cancellationToken).ConfigureAwait(false)).Profiles?
      .FirstOrDefault(profile => profile.Id == agentId)
      ?? throw new EngineException(EngineErrorKind.NotFound, "Agent was not found.", 404);
  }

  private static string AcpPath(string agentId, params string[] segments)
  {
    ArgumentException.ThrowIfNullOrEmpty(agentId);
    return "api/acp/" + string.Join('/', new[] { agentId }.Concat(segments).Select(Uri.EscapeDataString));
  }

  private static string ProfilePath(string agentId, params string[] segments)
  {
    ArgumentException.ThrowIfNullOrEmpty(agentId);
    return "api/profiles/" + string.Join('/', new[] { agentId }.Concat(segments).Select(Uri.EscapeDataString));
  }

  private static AgentFramingDto? ToWire(AgentFraming? framing) =>
    framing is null ? null : new(framing.SystemPrompt, framing.Role, framing.Instructions);

  private static AgentLifecycleInfo ToLifecycleInfo(
    ProfileDto profile,
    AcpSessionSummaryDto? session,
    bool hostReady) =>
    new(
      profile.Id,
      profile.DisplayName,
      session is not null
        ? ParseRuntimeState(session.Status)
        : profile.Role.Equals("lead", StringComparison.OrdinalIgnoreCase)
          ? hostReady
            ? AgentRuntimeState.Running
            : AgentRuntimeState.Starting
          : AgentRuntimeState.Stopped,
      session?.Cwd ?? profile.WorkingDirectory,
      Provider: string.IsNullOrWhiteSpace(profile.Provider) ? "copilot" : profile.Provider,
      Model: profile.Model,
      Role: profile.Role,
      Detail: profile.QuixoteFraming is null ? null : "Quixote framing applied");

  private static McpServer ToMcpServer(McpServerDto server) =>
    new(
      server.Id,
      server.Name,
      server.Description,
      server.LogoUrl,
      server.Type,
      server.Enabled,
      server.AgentIds ?? [],
      server.Command,
      server.Url,
      server.ArgumentCount,
      server.EnvironmentVariableNames ?? [],
      server.HeaderNames ?? []);

  private static AgentRuntimeState ParseRuntimeState(string? status) => status switch
  {
    "stopped" => AgentRuntimeState.Stopped,
    "starting" => AgentRuntimeState.Starting,
    "ready" => AgentRuntimeState.Running,
    "error" => AgentRuntimeState.Error,
    _ => AgentRuntimeState.Unknown
  };

  private static void ValidateProvider(string? provider)
  {
    if (provider is not null &&
        !provider.Equals("copilot", StringComparison.OrdinalIgnoreCase) &&
        !provider.Equals("antigravity", StringComparison.OrdinalIgnoreCase))
    {
      throw new ArgumentException(
        "GroupChAIt model provider must be 'copilot' or 'antigravity'.",
        nameof(provider));
    }
  }

  private static EngineEvent? ParseEvent(string eventName, string eventId, string data)
  {
    if (string.IsNullOrWhiteSpace(data))
    {
      return null;
    }

    try
    {
      using var document = JsonDocument.Parse(data);
      var root = document.RootElement;
      var type = eventName == "reset"
        ? "reset-required"
        : root.TryGetProperty("type", out var typeValue)
          ? typeValue.GetString()
          : null;
      var sequence = root.TryGetProperty("sequence", out var sequenceValue) &&
        sequenceValue.TryGetInt64(out var value)
          ? value
          : long.TryParse(eventId, out var parsedId)
            ? parsedId
            : (long?)null;
      var agentId = root.TryGetProperty("profileId", out var profileId)
        ? profileId.GetString()
        : null;
      var reason = root.TryGetProperty("reason", out var reasonValue)
        ? reasonValue.GetString()
        : null;
      var kind = type switch
      {
        "reset-required" => EngineEventKind.ResetRequired,
        "roster" => EngineEventKind.AgentsUpdated,
        "acp" => EngineEventKind.PendingUpdated,
        "room" => EngineEventKind.RoomStateUpdated,
        _ => EngineEventKind.Unknown
      };
      return new EngineEvent(kind, sequence, agentId, Reason: reason);
    }
    catch (JsonException error)
    {
      throw new EngineException(
        EngineErrorKind.Protocol,
        "GroupChAIt sent an event Quixote does not understand.",
        innerException: error);
    }
  }

  private static AcpPermissionOptionDto? SelectPermissionOption(
    AcpPendingPermissionDto permission,
    ApprovalDecision decision)
  {
    var options = permission.Options ?? [];
    string[] kinds = decision switch
    {
      ApprovalDecision.Accept => ["allow_once", "allow_always", "allow", "grant", "accept"],
      ApprovalDecision.Decline => ["reject_once", "reject_always", "deny", "reject", "decline", "cancel"],
      _ => throw new ArgumentOutOfRangeException(nameof(decision))
    };

    return kinds
      .Select(kind => options.FirstOrDefault(option =>
        option.Kind.Equals(kind, StringComparison.OrdinalIgnoreCase)))
      .FirstOrDefault(option => option is not null)
      ?? options.FirstOrDefault(option => kinds.Any(kind =>
        option.Name.Contains(kind.Replace('_', ' '), StringComparison.OrdinalIgnoreCase)));
  }

  private async Task<T> SendAsync<T>(
    HttpMethod method,
    string relativePath,
    object? body,
    CancellationToken cancellationToken)
  {
    using var request = new HttpRequestMessage(method, new Uri(_baseUri, relativePath));
    request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    if (body is not null)
    {
      var bytes = JsonSerializer.SerializeToUtf8Bytes(body, body.GetType(), JsonOptions);
      if (bytes.Length > MaxRequestBodyBytes)
      {
        throw new EngineException(
          EngineErrorKind.PayloadTooLarge,
          $"The request body is {bytes.Length} bytes; GroupChAIt accepts at most {MaxRequestBodyBytes}.");
      }

      request.Content = new ByteArrayContent(bytes);
      request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
    }

    HttpResponseMessage response;
    try
    {
      response = await _httpClient
        .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
        .ConfigureAwait(false);
    }
    catch (HttpRequestException error)
    {
      throw new EngineException(
        EngineErrorKind.Unavailable,
        "GroupChAIt could not be reached. It may have quit or restarted.",
        innerException: error);
    }
    catch (TaskCanceledException error) when (!cancellationToken.IsCancellationRequested)
    {
      throw new EngineException(
        EngineErrorKind.Unavailable,
        "GroupChAIt did not answer in time.",
        innerException: error);
    }

    using (response)
    {
      var content = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
      if (!response.IsSuccessStatusCode)
      {
        throw CreateError(response.StatusCode, content);
      }

      if (typeof(T) == typeof(JsonElement) && string.IsNullOrWhiteSpace(content))
      {
        return default!;
      }

      try
      {
        return JsonSerializer.Deserialize<T>(content, JsonOptions)
          ?? throw new EngineException(EngineErrorKind.Protocol, "GroupChAIt returned an empty response.");
      }
      catch (JsonException error)
      {
        throw new EngineException(
          EngineErrorKind.Protocol,
          "GroupChAIt returned a response Quixote does not understand.",
          (int)response.StatusCode,
          innerException: error);
      }
    }
  }

  private static EngineException CreateError(HttpStatusCode statusCode, string content)
  {
    var kind = statusCode switch
    {
      HttpStatusCode.BadRequest or HttpStatusCode.UnsupportedMediaType => EngineErrorKind.InvalidRequest,
      HttpStatusCode.Unauthorized => EngineErrorKind.Unauthorized,
      HttpStatusCode.Forbidden => EngineErrorKind.Forbidden,
      HttpStatusCode.NotFound => EngineErrorKind.NotFound,
      HttpStatusCode.Conflict => EngineErrorKind.Conflict,
      HttpStatusCode.RequestEntityTooLarge => EngineErrorKind.PayloadTooLarge,
      HttpStatusCode.TooManyRequests => EngineErrorKind.RateLimited,
      _ => EngineErrorKind.Unknown,
    };
    var detail = ExtractErrorDetail(content);
    var message = detail is null
      ? $"GroupChAIt refused the request ({(int)statusCode})."
      : $"GroupChAIt refused the request ({(int)statusCode}): {detail}";
    return new EngineException(kind, message, (int)statusCode);
  }

  private static string? ExtractErrorDetail(string content)
  {
    if (string.IsNullOrWhiteSpace(content))
    {
      return null;
    }

    var detail = content.Trim();
    try
    {
      using var document = JsonDocument.Parse(content);
      if (document.RootElement.TryGetProperty("error", out var error) &&
        error.ValueKind == JsonValueKind.String)
      {
        detail = error.GetString()!;
      }
    }
    catch (JsonException)
    {
    }

    return detail.Length <= MaxErrorDetailLength
      ? detail
      : detail[..MaxErrorDetailLength] + "...";
  }

  private static EngineException Unsupported(string detail) =>
    new(EngineErrorKind.Protocol, detail);

}
