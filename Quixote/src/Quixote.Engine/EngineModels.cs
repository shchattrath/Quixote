namespace Quixote.Engine;

[Flags]
public enum EngineCapabilities
{
  None = 0,
  Messaging = 1 << 0,
  DeliveryTracking = 1 << 1,
  PromptAnswers = 1 << 2,
  Approvals = 1 << 3,
  ModelSettings = 1 << 4,
  ClearContext = 1 << 5,
  PromptOverrides = 1 << 6,
  LiveEvents = 1 << 7,
  RoomControl = 1 << 8,
  AgentLifecycle = 1 << 9,
  McpManagement = 1 << 10,
  StateSnapshot = 1 << 11,
}

public sealed record EngineStatus(bool IsAvailable, string? Detail = null)
{
  public static EngineStatus Available { get; } = new(true);

  public static EngineStatus Starting { get; } = new(false);

  public static EngineStatus Unavailable(string detail) => new(false, detail);
}

public sealed record EngineAgent(string Id, string Name);

public sealed record EngineStateSnapshot(
  EngineStatus Status,
  IReadOnlyList<EngineAgent> Agents,
  IReadOnlyList<AgentLifecycleInfo> AgentDetails,
  IReadOnlyDictionary<string, PendingAttention> PendingByAgent);

public sealed record AgentFraming(
  string SystemPrompt,
  string? Role = null,
  string? Instructions = null);

public sealed record AgentMessage
{
  public const int MaxClientMessageIdLength = 128;

  public AgentMessage(string text, string clientMessageId, AgentFraming? framing = null)
  {
    if (string.IsNullOrWhiteSpace(text))
    {
      throw new ArgumentException("Message text is required.", nameof(text));
    }

    if (string.IsNullOrEmpty(clientMessageId) || clientMessageId.Length > MaxClientMessageIdLength)
    {
      throw new ArgumentException(
        $"Client message id must be 1-{MaxClientMessageIdLength} characters.",
        nameof(clientMessageId));
    }

    Text = text;
    ClientMessageId = clientMessageId;
    Framing = framing;
  }

  public string Text { get; }

  /// <summary>Stable retry key: resend the same id to retry, use a new id for new work.</summary>
  public string ClientMessageId { get; }

  /// <summary>Optional Quixote-owned framing/system prompt override for this message.</summary>
  public AgentFraming? Framing { get; }

  public static AgentMessage Create(string text, AgentFraming? framing = null) =>
    new(text, Guid.NewGuid().ToString("N"), framing);
}

public sealed record MessageReceipt(string MessageId, IReadOnlyList<DeliveryReceipt> Deliveries);

public sealed record DeliveryReceipt(string Id, string RecipientAgentId, DeliveryStatus Status, int? Position);

public enum DeliveryStatus
{
  Unknown,
  Queued,
  Starting,
  Running,
  Completed,
  Failed,
  Interrupted,
  Cancelled,
}

public static class DeliveryStatusExtensions
{
  public static bool IsTerminal(this DeliveryStatus status) =>
    status is DeliveryStatus.Completed
      or DeliveryStatus.Failed
      or DeliveryStatus.Interrupted
      or DeliveryStatus.Cancelled;
}

public sealed record DeliveryState(
  string Id,
  DeliveryStatus Status,
  string? TurnId,
  string? Error,
  string? Answer);

public sealed record PendingAttention(
  IReadOnlyList<PendingPrompt> Prompts,
  IReadOnlyList<PendingApproval> Approvals,
  IReadOnlyList<PendingHandoff> Handoffs)
{
  public static PendingAttention Empty { get; } = new([], [], []);

  public bool IsEmpty => Prompts.Count == 0 && Approvals.Count == 0 && Handoffs.Count == 0;
}

/// <param name="RequiresEngineUi">True when the request can only be completed in the engine's own UI.</param>
public sealed record PendingPrompt(string RequestId, bool RequiresEngineUi, IReadOnlyList<PromptQuestion> Questions);

/// <param name="Options">Null when the question takes free text.</param>
public sealed record PromptQuestion(string Id, string? Header, string Question, IReadOnlyList<PromptOption>? Options);

public sealed record PromptOption(string Label, string? Description);

/// <param name="PermissionsJson">Engine-specific permission details as raw JSON, shown to the person verbatim.</param>
public sealed record PendingApproval(
  string RequestId,
  string? Kind,
  string? Command,
  string? WorkingDirectory,
  string? Reason,
  string? GrantRoot,
  string? PermissionsJson);

/// <summary>A request (for example a browser takeover) that must be completed in the engine's own UI.</summary>
public sealed record PendingHandoff(string RequestId, string Kind);

public enum ApprovalDecision
{
  Accept,
  Decline,
}

public sealed record AgentSettingsUpdate(
  string? Provider = null,
  string? Model = null,
  string? ReasoningEffort = null,
  string? ProviderAccountId = null);

public sealed record AgentModelSettings(
  string Id,
  string Name,
  string? Provider,
  string? Model,
  string? ReasoningEffort,
  string? ProviderAccountId);

public enum EngineEventKind
{
  Unknown,
  ResetRequired,
  DeliveryUpdated,
  PendingUpdated,
  AgentsUpdated,
  RoomStateUpdated,
}

public sealed record EngineEvent(
  EngineEventKind Kind,
  long? Sequence = null,
  string? AgentId = null,
  string? DeliveryId = null,
  DeliveryStatus? DeliveryStatus = null,
  string? Reason = null,
  DateTimeOffset? OccurredAt = null);

public sealed record RoomControlState(bool IsPaused, string? Reason = null);

public sealed record McpServer(
  string Id,
  string Name,
  string Description,
  string? LogoUrl,
  string Type,
  bool Enabled,
  IReadOnlyList<string> AgentIds,
  string? Command,
  string? Url,
  int ArgumentCount,
  IReadOnlyList<string> EnvironmentVariableNames,
  IReadOnlyList<string> HeaderNames);

public sealed record McpServerUpdate(
  string Id,
  string Name,
  string Description,
  string? LogoUrl,
  string Type,
  bool Enabled,
  IReadOnlyList<string> AgentIds,
  string? Command = null,
  string? Url = null,
  IReadOnlyList<string>? Args = null,
  IReadOnlyDictionary<string, string>? Environment = null,
  IReadOnlyDictionary<string, string>? Headers = null);

public enum AgentRuntimeState
{
  Unknown,
  Stopped,
  Starting,
  Running,
  Error,
}

public sealed record AgentLifecycleInfo(
  string Id,
  string Name,
  AgentRuntimeState RuntimeState,
  string? WorkingDirectory = null,
  string? Provider = null,
  string? Model = null,
  string? Role = null,
  string? Detail = null);

public sealed record AgentCreateRequest
{
  public AgentCreateRequest(
    string name,
    string? workingDirectory = null,
    string? provider = null,
    string? model = null,
    AgentFraming? framing = null)
  {
    if (string.IsNullOrWhiteSpace(name))
    {
      throw new ArgumentException("Agent name is required.", nameof(name));
    }

    Name = name.Trim();
    WorkingDirectory = workingDirectory;
    Provider = provider;
    Model = model;
    Framing = framing;
  }

  public string Name { get; }
  public string? WorkingDirectory { get; }
  public string? Provider { get; }
  public string? Model { get; }
  public AgentFraming? Framing { get; }
}

public sealed record AgentUpdateRequest(
  string? Name = null,
  string? WorkingDirectory = null,
  string? Provider = null,
  string? Model = null,
  AgentFraming? Framing = null);
