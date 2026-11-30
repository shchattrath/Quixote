using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Quixote.Engine;

namespace Quixote.Engines.GroupChAIt;

/// <summary>
/// Quixote adapter for GroupChAIt's loopback Web API. GroupChAIt owns sessions and room state;
/// this adapter supplies Quixote's framing as message context.
/// </summary>
public sealed class GroupChAItEngine : IAgentEngine, IAgentFramingEngine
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
    | EngineCapabilities.PromptOverrides;

  public async Task<EngineStatus> GetStatusAsync(CancellationToken cancellationToken = default)
  {
    try
    {
      var state = await GetStateAsync(cancellationToken).ConfigureAwait(false);
      return state.HostReady
        ? EngineStatus.Available
        : EngineStatus.Unavailable(state.HostError ?? "GroupChAIt is not ready.");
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
    var state = await GetStateAsync(cancellationToken).ConfigureAwait(false);
    return (state.Roster ?? [])
      .Select(agent => new EngineAgent(agent.ProfileId, agent.Name))
      .ToList();
  }

  public async Task<MessageReceipt> SendMessageAsync(
    string agentId,
    AgentMessage message,
    CancellationToken cancellationToken = default)
  {
    ArgumentException.ThrowIfNullOrEmpty(agentId);
    ArgumentNullException.ThrowIfNull(message);

    var sent = await SendAsync<SendRoomResponse>(
      HttpMethod.Post,
      "api/room/send",
      new SendRoomRequest(
        message.Text,
        message.ClientMessageId,
        [agentId],
        ToWire(message.Framing)),
      cancellationToken).ConfigureAwait(false);
    return new MessageReceipt(
      sent.EventId,
      [new DeliveryReceipt(
        sent.EventId,
        agentId,
        DeliveryStatus.Queued,
        null)]);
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
      "api/deliveries/" + Uri.EscapeDataString(deliveryId) +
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
      state.Id,
      status,
      null,
      null,
      state.Answer);
  }

  public async Task<PendingAttention> GetPendingAsync(
    string agentId,
    CancellationToken cancellationToken = default)
  {
    var snapshot = await SendAsync<AcpSessionDto>(
      HttpMethod.Get,
      AcpPath(agentId),
      body: null,
      cancellationToken).ConfigureAwait(false);
    var approvals = (snapshot.Permissions ?? [])
      .Select(permission => new PendingApproval(
        permission.RequestId,
        "acp-permission",
        permission.Title,
        snapshot.Cwd,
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
    CancellationToken cancellationToken = default) =>
    Task.FromException<AgentModelSettings>(
      Unsupported("GroupChAIt does not expose per-agent model settings."));

  public Task ClearContextAsync(string agentId, CancellationToken cancellationToken = default) =>
    SendAsync<JsonElement>(
      HttpMethod.Post,
      AcpPath(agentId, "clear-context"),
      body: null,
      cancellationToken);

  private Task<StateDto> GetStateAsync(CancellationToken cancellationToken) =>
    SendAsync<StateDto>(HttpMethod.Get, "api/state", body: null, cancellationToken);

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
