namespace Quixote.Engine;

/// <summary>
/// The operational layer Quixote drives. Implementations own agent sessions, queues, and providers;
/// Quixote only talks to them through this contract.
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

/// <summary>
/// Optional engine capability for pushing live state updates instead of polling.
/// Advertised via <see cref="EngineCapabilities.LiveEvents"/>.
/// </summary>
public interface IEngineEventStream
{
  IAsyncEnumerable<EngineEvent> WatchEventsAsync(
    long resumeAfter = 0,
    IReadOnlyCollection<string>? agentIds = null,
    CancellationToken cancellationToken = default);
}

/// <summary>
/// Optional engine capability for pausing/resuming room dispatch and cancelling active turns.
/// Advertised via <see cref="EngineCapabilities.RoomControl"/>.
/// </summary>
public interface IRoomControlEngine
{
  Task<MessageReceipt> SendRoomMessageAsync(
    IReadOnlyCollection<string> agentIds,
    AgentMessage message,
    CancellationToken cancellationToken = default);

  Task<RoomControlState> GetRoomControlStateAsync(CancellationToken cancellationToken = default);

  Task<RoomControlState> SetRoomPausedAsync(bool paused, CancellationToken cancellationToken = default);

  Task CancelTurnAsync(string agentId, string? deliveryId = null, CancellationToken cancellationToken = default);
}

/// <summary>
/// Optional engine capability for creating, configuring, starting, and stopping agents.
/// Advertised via <see cref="EngineCapabilities.AgentLifecycle"/>.
/// </summary>
public interface IAgentLifecycleEngine
{
  Task<IReadOnlyList<AgentLifecycleInfo>> ListAgentDetailsAsync(CancellationToken cancellationToken = default);

  Task<AgentLifecycleInfo> CreateAgentAsync(AgentCreateRequest request, CancellationToken cancellationToken = default);

  Task<AgentLifecycleInfo> UpdateAgentAsync(
    string agentId,
    AgentUpdateRequest request,
    CancellationToken cancellationToken = default);

  Task DeleteAgentAsync(string agentId, CancellationToken cancellationToken = default);

  Task<AgentLifecycleInfo> StartAgentAsync(
    string agentId,
    string? workingDirectory = null,
    CancellationToken cancellationToken = default);

  Task<AgentLifecycleInfo> StopAgentAsync(string agentId, CancellationToken cancellationToken = default);
}

/// <summary>
/// Optional engine capability for managing MCP servers used by agent sessions.
/// Advertised via <see cref="EngineCapabilities.McpManagement"/>.
/// </summary>
public interface IMcpManagementEngine
{
  Task<IReadOnlyList<McpServer>> ListMcpServersAsync(
    CancellationToken cancellationToken = default);

  Task<McpServer> UpsertMcpServerAsync(
    McpServerUpdate update,
    CancellationToken cancellationToken = default);

  Task DeleteMcpServerAsync(
    string id,
    CancellationToken cancellationToken = default);
}

/// <summary>
/// Optional engine capability for returning the engine-owned status, roster, and lifecycle state
/// in one request. Advertised via <see cref="EngineCapabilities.StateSnapshot"/>.
/// </summary>
public interface IEngineStateSnapshot
{
  Task<EngineStateSnapshot> GetStateSnapshotAsync(
    CancellationToken cancellationToken = default);
}
