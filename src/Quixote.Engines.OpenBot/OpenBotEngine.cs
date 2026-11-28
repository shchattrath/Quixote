using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Quixote.Engine;

namespace Quixote.Engines.OpenBot;

/// <summary>
/// <see cref="IAgentEngine"/> over OpenBot's Local scripts API: a loopback HTTP listener that OpenBot
/// opens while at least one agent has <b>Local scripts</b> turned on. Only those agents are visible.
/// </summary>
public sealed class OpenBotEngine : IAgentEngine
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
    | EngineCapabilities.ClearContext;

  public async Task<EngineStatus> GetStatusAsync(CancellationToken cancellationToken = default)
  {
    if (!_locator.TryLocate(out _, out var reason))
    {
      return EngineStatus.Unavailable(reason!);
    }

    try
    {
      await ListAgentsAsync(cancellationToken).ConfigureAwait(false);
      return EngineStatus.Available;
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

  public async Task<MessageReceipt> SendMessageAsync(
    string agentId,
    AgentMessage message,
    CancellationToken cancellationToken = default)
  {
    ArgumentNullException.ThrowIfNull(message);
    var receipt = await SendAsync<MessageReceiptDto>(
        HttpMethod.Post,
        AgentPath(agentId, "messages"),
        new SendMessageRequestDto(message.Text, message.ClientMessageId),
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
        prompt.RequiresOpenBot,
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
        approval.Cwd,
        approval.Reason,
        approval.GrantRoot,
        approval.Permissions is { ValueKind: not JsonValueKind.Null and not JsonValueKind.Undefined } permissions
          ? permissions.GetRawText()
          : null))
      .ToList();

    var handoffs = (pending.BrowserTakeovers ?? [])
      .Select(takeover => new PendingHandoff(takeover.RequestId, "browser-takeover"))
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
      HttpStatusCode.BadRequest or HttpStatusCode.UnsupportedMediaType => EngineErrorKind.InvalidRequest,
      HttpStatusCode.Unauthorized => EngineErrorKind.Unauthorized,
      HttpStatusCode.Forbidden => EngineErrorKind.Forbidden,
      HttpStatusCode.NotFound => EngineErrorKind.NotFound,
      HttpStatusCode.Conflict => EngineErrorKind.Conflict,
      HttpStatusCode.RequestEntityTooLarge => EngineErrorKind.PayloadTooLarge,
      HttpStatusCode.TooManyRequests => EngineErrorKind.RateLimited,
      _ => EngineErrorKind.Unknown,
    };

    var retryAfter = response.Headers.RetryAfter switch
    {
      { Delta: { } delta } => delta,
      { Date: { } date } => date - DateTimeOffset.UtcNow is var wait && wait > TimeSpan.Zero ? wait : TimeSpan.Zero,
      _ => (TimeSpan?)null,
    };

    var detail = ExtractErrorDetail(content);
    var message = detail is null
      ? $"OpenBot refused the request ({statusCode})."
      : $"OpenBot refused the request ({statusCode}): {detail}";
    return new EngineException(kind, message, statusCode, retryAfter);
  }

  private static string? ExtractErrorDetail(string content)
  {
    if (string.IsNullOrWhiteSpace(content))
    {
      return null;
    }

    string detail = content.Trim();
    try
    {
      using var document = JsonDocument.Parse(content);
      if (document.RootElement.ValueKind == JsonValueKind.Object)
      {
        foreach (var name in new[] { "error", "message", "reason" })
        {
          if (document.RootElement.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String)
          {
            detail = value.GetString()!;
            break;
          }
        }
      }
    }
    catch (JsonException)
    {
    }

    return detail.Length <= MaxErrorDetailLength ? detail : detail[..MaxErrorDetailLength] + "…";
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
