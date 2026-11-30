namespace Quixote.Engine;

/// <summary>
/// The operational layer Quixote drives. Implementations (OpenBot fork bridge and GroupChAIt)
/// own agent sessions, queues, and providers; Quixote only talks to them through this contract.
/// Optional features beyond this baseline are exposed as separate interfaces and advertised in
/// <see cref="Capabilities"/>.
/// </summary>
public interface IAgentEngine
{
  string EngineId { get; }

  EngineCapabilities Capabilities { get; }

  /// <summary>Reports whether the engine is reachable without throwing for the common "not running" case.</summary>
  Task<EngineStatus> GetStatusAsync(CancellationToken cancellationToken = default);

  /// <summary>Agents that this engine currently lets Quixote control.</summary>
  Task<IReadOnlyList<EngineAgent>> ListAgentsAsync(CancellationToken cancellationToken = default);

  /// <summary>
  /// Queues a message for an agent. Reusing <see cref="AgentMessage.ClientMessageId"/> must be idempotent,
  /// so callers can safely retry after a timeout.
  /// </summary>
  Task<MessageReceipt> SendMessageAsync(string agentId, AgentMessage message, CancellationToken cancellationToken = default);

  Task<DeliveryState> GetDeliveryAsync(string agentId, string deliveryId, CancellationToken cancellationToken = default);

  /// <summary>Questions, approvals, and other requests that are waiting for a person.</summary>
  Task<PendingAttention> GetPendingAsync(string agentId, CancellationToken cancellationToken = default);

  Task AnswerPromptAsync(
    string agentId,
    string requestId,
    IReadOnlyDictionary<string, IReadOnlyList<string>> answers,
    CancellationToken cancellationToken = default);

  Task RespondToApprovalAsync(
    string agentId,
    string requestId,
    ApprovalDecision decision,
    CancellationToken cancellationToken = default);

  Task<AgentModelSettings> UpdateSettingsAsync(
    string agentId,
    AgentSettingsUpdate update,
    CancellationToken cancellationToken = default);

  /// <summary>Starts a fresh conversation context while keeping the agent's identity and setup.</summary>
  Task ClearContextAsync(string agentId, CancellationToken cancellationToken = default);
}

/// <summary>
/// Optional engine capability for applying Quixote-owned agent framing and system prompts.
/// Advertised via <see cref="EngineCapabilities.PromptOverrides"/>.
/// </summary>
public interface IAgentFramingEngine
{
  Task SetAgentFramingAsync(string agentId, AgentFraming framing, CancellationToken cancellationToken = default);
}
