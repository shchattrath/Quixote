using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Quixote.Engine;

namespace Quixote.Engines.OpenBot;

/// <summary>
/// <see cref="IAgentEngine"/> and <see cref="IAgentFramingEngine"/> over OpenBot Fork's
/// <c>openbot-fork-bridge-v1</c> loopback HTTP bridge. Only agents with <b>Local scripts</b> enabled are visible.
/// </summary>
public sealed class OpenBotEngine : IAgentEngine, IAgentFramingEngine, IEngineEventStream
{
  /// <summary>OpenBot rejects request bodies above 32 KiB with 413.</summary>
  public const int MaxRequestBodyBytes = 32 * 1024;

  private const int MaxErrorDetailLength = 500;

  private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

  private readonly HttpClient _httpClient;
  private readonly OpenBotAutomationLocator _locator;

  public OpenBotEngine(HttpClient httpClient, OpenBotAutomationLocator locator)
  {
    _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
    _locator = locator ?? throw new ArgumentNullException(nameof(locator));
  }

  public string EngineId => "openbot";

  public EngineCapabilities Capabilities =>
    EngineCapabilities.Messaging
    | EngineCapabilities.DeliveryTracking
    | EngineCapabilities.PromptAnswers
    | EngineCapabilities.Approvals
    | EngineCapabilities.ModelSettings
    | EngineCapabilities.ClearContext
    | EngineCapabilities.PromptOverrides
    | EngineCapabilities.LiveEvents
    | EngineCapabilities.Marketplace;

  public async Task<EngineStatus> GetStatusAsync(CancellationToken cancellationToken = default)
  {
    if (!_locator.TryLocate(out _, out var reason))
    {
      return EngineStatus.Unavailable(reason!);
    }

    try
    {
      var status = await SendAsync<StatusResponseDto>(HttpMethod.Get, "v1/status", body: null, cancellationToken)
        .ConfigureAwait(false);
      if (!string.Equals(status.Protocol, OpenBotAutomationLocator.ExpectedProtocol, StringComparison.Ordinal))
      {
        return EngineStatus.Unavailable(
          $"OpenBot bridge protocol '{status.Protocol}' is unsupported; expected '{OpenBotAutomationLocator.ExpectedProtocol}'.");
      }

      return status.Available
        ? EngineStatus.Available
        : EngineStatus.Unavailable(status.Detail ?? "OpenBot bridge is unavailable.");
    }
    catch (EngineException exception) when (exception.Kind is EngineErrorKind.Unavailable
      or EngineErrorKind.Unauthorized
      or EngineErrorKind.Forbidden
      or EngineErrorKind.Protocol)
    {
      return EngineStatus.Unavailable(exception.Message);
    }
  }

  public async Task<IReadOnlyList<EngineAgent>> ListAgentsAsync(CancellationToken cancellationToken = default)
  {
    var agents = await SendAsync<List<AgentDto>>(HttpMethod.Get, "v1/agents", body: null, cancellationToken)
      .ConfigureAwait(false);
    return agents.Select(agent => new EngineAgent(agent.Id, agent.Name)).ToList();
  }

  public async Task<OpenBotMarketplaceSnapshot> GetMarketplaceAsync(
    CancellationToken cancellationToken = default)
  {
    var snapshot = await SendAsync<OpenBotMarketplaceSnapshot>(
        HttpMethod.Get,
        "v1/marketplace",
        body: null,
        cancellationToken)
      .ConfigureAwait(false);
    return snapshot with
    {
      Plugins = snapshot.Plugins ?? [],
      Servers = snapshot.Servers ?? [],
    };
  }

  public async Task<MessageReceipt> SendMessageAsync(
    string agentId,
    AgentMessage message,
    CancellationToken cancellationToken = default)
  {
    ArgumentNullException.ThrowIfNull(message);
    var framing = message.Framing is { } f ? new FramingDto(f.SystemPrompt, f.Role, f.Instructions) : null;
    var receipt = await SendAsync<MessageReceiptDto>(
        HttpMethod.Post,
        AgentPath(agentId, "messages"),
        new SendMessageRequestDto(message.Text, message.ClientMessageId, framing),
        cancellationToken)
      .ConfigureAwait(false);

    var deliveries = (receipt.Deliveries ?? [])
      .Select(delivery => new DeliveryReceipt(
        delivery.Id,
        delivery.RecipientAgentId,
        ParseStatus(delivery.Status),
        delivery.Position))
      .ToList();
    return new MessageReceipt(receipt.MessageId, deliveries);
  }

  public Task SetAgentFramingAsync(
    string agentId,
    AgentFraming framing,
    CancellationToken cancellationToken = default)
  {
    ArgumentNullException.ThrowIfNull(framing);
    return SendAsync<JsonElement>(
      HttpMethod.Put,
      AgentPath(agentId, "framing"),
      new FramingDto(framing.SystemPrompt, framing.Role, framing.Instructions),
      cancellationToken);
  }

  public async Task<DeliveryState> GetDeliveryAsync(
    string agentId,
    string deliveryId,
    CancellationToken cancellationToken = default)
  {
    var state = await SendAsync<DeliveryStateDto>(
        HttpMethod.Get,
        AgentPath(agentId, "deliveries", deliveryId),
        body: null,
        cancellationToken)
      .ConfigureAwait(false);
    return new DeliveryState(state.Id, ParseStatus(state.Status), state.TurnId, state.Error, state.Answer);
  }

  public async Task<PendingAttention> GetPendingAsync(string agentId, CancellationToken cancellationToken = default)
  {
    var pending = await SendAsync<PendingDto>(HttpMethod.Get, AgentPath(agentId, "pending"), body: null, cancellationToken)
      .ConfigureAwait(false);

    var prompts = (pending.Prompts ?? [])
      .Select(prompt => new PendingPrompt(
        prompt.RequestId,
        prompt.RequiresEngineUi,
        (prompt.Questions ?? [])
          .Select(question => new PromptQuestion(
            question.Id,
            question.Header,
            question.Question,
            question.Options?.Select(option => new PromptOption(option.Label, option.Description)).ToList()))
          .ToList()))
      .ToList();

    var approvals = (pending.Approvals ?? [])
      .Select(approval => new PendingApproval(
        approval.RequestId,
        approval.Kind,
        approval.Command,
        approval.WorkingDirectory,
        approval.Reason,
        approval.GrantRoot,
        approval.PermissionsJson))
      .ToList();

    var handoffs = (pending.Handoffs ?? [])
      .Select(handoff => new PendingHandoff(handoff.RequestId, handoff.Kind))
      .ToList();

    return new PendingAttention(prompts, approvals, handoffs);
  }

  public Task AnswerPromptAsync(
    string agentId,
    string requestId,
    IReadOnlyDictionary<string, IReadOnlyList<string>> answers,
    CancellationToken cancellationToken = default)
  {
    ArgumentNullException.ThrowIfNull(answers);
    return SendAsync<JsonElement>(
      HttpMethod.Post,
      AgentPath(agentId, "prompts", requestId, "answer"),
      new AnswerPromptRequestDto(answers),
      cancellationToken);
  }

  public Task RespondToApprovalAsync(
    string agentId,
    string requestId,
    ApprovalDecision decision,
    CancellationToken cancellationToken = default)
  {
    var wireDecision = decision switch
    {
      ApprovalDecision.Accept => "accept",
      ApprovalDecision.Decline => "decline",
      _ => throw new ArgumentOutOfRangeException(nameof(decision)),
    };

    return SendAsync<JsonElement>(
      HttpMethod.Post,
      AgentPath(agentId, "approvals", requestId, "respond"),
      new ApprovalResponseRequestDto(wireDecision),
      cancellationToken);
  }

  /// <remarks>Null fields are left unchanged; OpenBot's own "null account" reset is not exposed.</remarks>
  public async Task<AgentModelSettings> UpdateSettingsAsync(
    string agentId,
    AgentSettingsUpdate update,
    CancellationToken cancellationToken = default)
  {
    ArgumentNullException.ThrowIfNull(update);
    if (update is { Provider: null, Model: null, ReasoningEffort: null, ProviderAccountId: null })
    {
      throw new ArgumentException("At least one setting must be provided.", nameof(update));
    }

    var settings = await SendAsync<SettingsResponseDto>(
        HttpMethod.Post,
        AgentPath(agentId, "settings"),
        new SettingsRequestDto(update.Provider, update.Model, update.ReasoningEffort, update.ProviderAccountId),
        cancellationToken)
      .ConfigureAwait(false);

    return new AgentModelSettings(
      settings.Id,
      settings.Name,
      settings.Provider,
      settings.Model,
      settings.ReasoningEffort,
      settings.ProviderAccountId);
  }

  public Task ClearContextAsync(string agentId, CancellationToken cancellationToken = default) =>
    SendAsync<JsonElement>(HttpMethod.Post, AgentPath(agentId, "context", "clear"), body: null, cancellationToken);

  public async IAsyncEnumerable<EngineEvent> WatchEventsAsync(
    long resumeAfter = 0,
    IReadOnlyCollection<string>? agentIds = null,
    [EnumeratorCancellation] CancellationToken cancellationToken = default)
  {
    ArgumentOutOfRangeException.ThrowIfNegative(resumeAfter);
    if (!_locator.TryLocate(out var endpoint, out var reason))
    {
      throw new EngineException(EngineErrorKind.Unavailable, reason!);
    }

    var eventUri = new UriBuilder(endpoint!.BaseUri)
    {
      Scheme = Uri.UriSchemeWs,
      Path = "v1/events",
    }.Uri;

    using var socket = new ClientWebSocket();
    socket.Options.SetRequestHeader("Authorization", $"Bearer {endpoint.Token}");
    try
    {
      await socket.ConnectAsync(eventUri, cancellationToken).ConfigureAwait(false);
    }
    catch (WebSocketException exception)
    {
      throw new EngineException(
        EngineErrorKind.Unavailable,
        "OpenBot's event stream could not be opened. It may have quit or restarted.",
        innerException: exception);
    }

    var subscribe = JsonSerializer.SerializeToUtf8Bytes(
      new
      {
        type = "subscribe",
        protocol = OpenBotAutomationLocator.ExpectedProtocol,
        resumeAfter,
        agentIds = agentIds ?? [],
      },
      JsonOptions);
    if (subscribe.Length > MaxRequestBodyBytes)
    {
      throw new EngineException(EngineErrorKind.PayloadTooLarge, "The event subscription is larger than 32 KiB.");
    }

    await socket.SendAsync(subscribe, WebSocketMessageType.Text, true, cancellationToken).ConfigureAwait(false);
    var buffer = new byte[64 * 1024];
    while (socket.State == WebSocketState.Open && !cancellationToken.IsCancellationRequested)
    {
      using var message = new MemoryStream();
      WebSocketReceiveResult result;
      do
      {
        result = await socket.ReceiveAsync(buffer, cancellationToken).ConfigureAwait(false);
        if (result.MessageType == WebSocketMessageType.Close)
        {
          yield break;
        }

        message.Write(buffer, 0, result.Count);
        if (message.Length > 1024 * 1024)
        {
          throw new EngineException(EngineErrorKind.Protocol, "OpenBot sent an event frame larger than 1 MiB.");
        }
      } while (!result.EndOfMessage);

      var engineEvent = ParseBridgeEvent(message.ToArray());
      if (engineEvent is not null)
      {
        yield return engineEvent;
      }
    }
  }

  private static string AgentPath(string agentId, params string[] segments)
  {
    ArgumentException.ThrowIfNullOrEmpty(agentId);
    foreach (var segment in segments)
    {
      ArgumentException.ThrowIfNullOrEmpty(segment);
    }

    return "v1/agents/" + string.Join('/', new[] { agentId }.Concat(segments).Select(Uri.EscapeDataString));
  }

  private async Task<T> SendAsync<T>(
    HttpMethod method,
    string relativePath,
    object? body,
    CancellationToken cancellationToken)
  {
    if (!_locator.TryLocate(out var endpoint, out var reason))
    {
      throw new EngineException(EngineErrorKind.Unavailable, reason!);
    }

    using var request = new HttpRequestMessage(method, new Uri(endpoint!.BaseUri, relativePath));
    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", endpoint.Token);
    request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

    if (body is not null)
    {
      var json = JsonSerializer.SerializeToUtf8Bytes(body, body.GetType(), JsonOptions);
      if (json.Length > MaxRequestBodyBytes)
      {
        throw new EngineException(
          EngineErrorKind.PayloadTooLarge,
          $"The request body is {json.Length} bytes; OpenBot accepts at most {MaxRequestBodyBytes}.");
      }

      request.Content = new ByteArrayContent(json);
      request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
    }

    HttpResponseMessage response;
    try
    {
      response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
        .ConfigureAwait(false);
    }
    catch (HttpRequestException exception)
    {
      throw new EngineException(
        EngineErrorKind.Unavailable,
        "OpenBot could not be reached. It may have quit or restarted.",
        innerException: exception);
    }
    catch (TaskCanceledException exception) when (!cancellationToken.IsCancellationRequested)
    {
      throw new EngineException(EngineErrorKind.Unavailable, "OpenBot did not answer in time.", innerException: exception);
    }

    using (response)
    {
      var content = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
      if (!response.IsSuccessStatusCode)
      {
        throw CreateError(response, content);
      }

      if (typeof(T) == typeof(JsonElement) && string.IsNullOrWhiteSpace(content))
      {
        return default!;
      }

      try
      {
        return JsonSerializer.Deserialize<T>(content, JsonOptions)
          ?? throw new EngineException(EngineErrorKind.Protocol, "OpenBot returned an empty response.");
      }
      catch (JsonException exception)
      {
        throw new EngineException(
          EngineErrorKind.Protocol,
          "OpenBot returned a response Quixote does not understand.",
          (int)response.StatusCode,
          innerException: exception);
      }
    }
  }

  private static EngineException CreateError(HttpResponseMessage response, string content)
  {
    var statusCode = (int)response.StatusCode;
    var kind = response.StatusCode switch
    {
      HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity or HttpStatusCode.UnsupportedMediaType =>
        EngineErrorKind.InvalidRequest,
      HttpStatusCode.Unauthorized => EngineErrorKind.Unauthorized,
      HttpStatusCode.Forbidden => EngineErrorKind.Forbidden,
      HttpStatusCode.NotFound => EngineErrorKind.NotFound,
      HttpStatusCode.Conflict => EngineErrorKind.Conflict,
      HttpStatusCode.RequestEntityTooLarge => EngineErrorKind.PayloadTooLarge,
      HttpStatusCode.TooManyRequests => EngineErrorKind.RateLimited,
      HttpStatusCode.InternalServerError or HttpStatusCode.ServiceUnavailable => EngineErrorKind.Unavailable,
      _ => EngineErrorKind.Unknown,
    };

    var retryAfter = response.Headers.RetryAfter switch
    {
      { Delta: { } delta } => delta,
      { Date: { } date } => date - DateTimeOffset.UtcNow is var wait && wait > TimeSpan.Zero ? wait : TimeSpan.Zero,
      _ => (TimeSpan?)null,
    };

    var (detail, bodyRetryAfter) = ExtractErrorDetail(content);
    retryAfter ??= bodyRetryAfter;
    var message = detail is null
      ? $"OpenBot refused the request ({statusCode})."
      : $"OpenBot refused the request ({statusCode}): {detail}";
    return new EngineException(kind, message, statusCode, retryAfter);
  }

  private static (string? Detail, TimeSpan? RetryAfter) ExtractErrorDetail(string content)
  {
    if (string.IsNullOrWhiteSpace(content))
    {
      return (null, null);
    }

    string detail = content.Trim();
    TimeSpan? retryAfter = null;
    try
    {
      using var document = JsonDocument.Parse(content);
      if (document.RootElement.ValueKind == JsonValueKind.Object
        && document.RootElement.TryGetProperty("error", out var errorElement))
      {
        if (errorElement.ValueKind == JsonValueKind.Object)
        {
          if (errorElement.TryGetProperty("message", out var msg) && msg.ValueKind == JsonValueKind.String)
          {
            detail = msg.GetString()!;
          }

          if (errorElement.TryGetProperty("retryAfterSeconds", out var retrySec)
            && retrySec.ValueKind == JsonValueKind.Number
            && retrySec.TryGetDouble(out var seconds)
            && seconds >= 0)
          {
            retryAfter = TimeSpan.FromSeconds(seconds);
          }
        }
        else if (errorElement.ValueKind == JsonValueKind.String)
        {
          detail = errorElement.GetString()!;
        }
      }
    }
    catch (JsonException)
    {
    }

    var clipped = detail.Length <= MaxErrorDetailLength ? detail : detail[..MaxErrorDetailLength] + "…";
    return (clipped, retryAfter);
  }

  private static EngineEvent? ParseBridgeEvent(ReadOnlyMemory<byte> content)
  {
    try
    {
      using var document = JsonDocument.Parse(content);
      var root = document.RootElement;
      var type = root.GetProperty("type").GetString();
      if (type == "subscribed")
      {
        return null;
      }

      if (type == "reset")
      {
        return new EngineEvent(
          EngineEventKind.ResetRequired,
          Reason: root.TryGetProperty("reason", out var reason) ? reason.GetString() : null);
      }

      if (type == "error")
      {
        var message = "OpenBot rejected the event subscription.";
        if (root.TryGetProperty("error", out var error)
          && error.TryGetProperty("message", out var errorMessage)
          && errorMessage.ValueKind == JsonValueKind.String)
        {
          message = errorMessage.GetString() ?? message;
        }

        throw new EngineException(EngineErrorKind.Protocol, message);
      }

      if (type != "event"
        || !root.TryGetProperty("sequence", out var sequenceElement)
        || !sequenceElement.TryGetInt64(out var sequence)
        || !root.TryGetProperty("kind", out var kindElement))
      {
        throw new EngineException(EngineErrorKind.Protocol, "OpenBot sent an event Quixote does not understand.");
      }

      var occurredAt = root.TryGetProperty("occurredAt", out var occurredAtElement)
        && occurredAtElement.TryGetDateTimeOffset(out var parsedTime)
          ? parsedTime
          : (DateTimeOffset?)null;
      var agentId = root.TryGetProperty("agentId", out var agentIdElement)
        && agentIdElement.ValueKind == JsonValueKind.String
          ? agentIdElement.GetString()
          : null;
      var data = root.TryGetProperty("data", out var dataElement) ? dataElement : default;
      var kind = kindElement.GetString();
      return kind switch
      {
        "delivery.changed" when data.ValueKind == JsonValueKind.Object => new EngineEvent(
            EngineEventKind.DeliveryUpdated,
            sequence,
            agentId,
            data.TryGetProperty("deliveryId", out var deliveryId) ? deliveryId.GetString() : null,
            data.TryGetProperty("status", out var deliveryStatus) ? ParseStatus(deliveryStatus.GetString()) : null,
            OccurredAt: occurredAt),
        "attention.changed" => new EngineEvent(
          EngineEventKind.PendingUpdated,
          sequence,
          agentId,
          OccurredAt: occurredAt),
        "agent.changed" => new EngineEvent(
          EngineEventKind.AgentsUpdated,
          sequence,
          agentId,
          OccurredAt: occurredAt),
        _ => null,
      };
    }
    catch (JsonException exception)
    {
      throw new EngineException(
        EngineErrorKind.Protocol,
        "OpenBot sent an event Quixote does not understand.",
        innerException: exception);
    }
  }

  private static DeliveryStatus ParseStatus(string? status) => status?.ToLowerInvariant() switch
  {
    "queued" => DeliveryStatus.Queued,
    "starting" => DeliveryStatus.Starting,
    "running" => DeliveryStatus.Running,
    "completed" => DeliveryStatus.Completed,
    "failed" => DeliveryStatus.Failed,
    "interrupted" => DeliveryStatus.Interrupted,
    "cancelled" or "canceled" => DeliveryStatus.Cancelled,
    _ => DeliveryStatus.Unknown,
  };
}
