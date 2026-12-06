# Engine contract

`Quixote.Engine.IAgentEngine` is the only way Quixote talks to an engine.

## Baseline operations

| Operation | Purpose | Capability flag |
|---|---|---|
| `GetStatusAsync` | Is the engine reachable? A false status with no detail means startup is still in progress; an unavailable engine includes an error detail. | — |
| `ListAgentsAsync` | Agents Quixote may control (`Id`, `Name`). | — |
| `SendMessageAsync` | Queue text for an agent. `ClientMessageId` is a retry key: same id = same message. | `Messaging` |
| `GetDeliveryAsync` | Delivery status (`Queued` … `Completed`/`Failed`/`Interrupted`/`Cancelled`) and final answer. | `DeliveryTracking` |
| `GetPendingAsync` | Questions, approvals, and handoffs that need a person. | — |
| `AnswerPromptAsync` | Answer a question by question id. | `PromptAnswers` |
| `RespondToApprovalAsync` | Accept or decline an approval. | `Approvals` |
| `UpdateSettingsAsync` | Change provider, model, reasoning effort, or provider account. | `ModelSettings` |
| `ClearContextAsync` | Start a fresh conversation; identity and setup stay. | `ClearContext` |

`AgentEngineExtensions.WaitForDeliveryAsync` polls a delivery until it ends. Cancelling the wait
never stops the agent.

Runtime state is informational for known agents: `SendMessageAsync` and `SendRoomMessageAsync` must
accept stopped/cold targets and return a queued receipt. The engine persists the message, starts one
session if needed, and advances `DeliveryStatus` to `Running`/`Completed`; a startup error remains a
failed lifecycle state while the queued event is retained for retry.

## Optional capabilities

- `PromptOverrides` (`IAgentFramingEngine` + optional `AgentMessage.Framing`): lets Quixote push
  Quixote-owned system prompts, roles, and instructions to an engine rather than letting the engine
  own agent framing.
- `LiveEvents` (`IEngineEventStream`): streams `EngineEvent` notifications (`DeliveryUpdated`,
  `PendingUpdated`, `AgentsUpdated`, `RoomStateUpdated`, `ResetRequired`) with optional
  `resumeAfter` sequence cursor so Quixote can update live without polling.
- `RoomControl` (`IRoomControlEngine`): send one room message to multiple recipients
  (`SendRoomMessageAsync`), pause/resume room dispatch (`GetRoomControlStateAsync`,
  `SetRoomPausedAsync`), and cancel an active turn (`CancelTurnAsync`).
- `AgentLifecycle` (`IAgentLifecycleEngine`): inspect runtime state and working directories
  (`ListAgentDetailsAsync`), create/update/delete agents, and start/stop agent runtimes.
- `ModelSettings` (`IAgentEngine.UpdateSettingsAsync`): persist the provider-specific model and
  reasoning-effort selection for one agent. `GroupChAItEngine` accepts only the `copilot` provider
  and passes the stored values through Copilot CLI's native `--model` and `--reasoning-effort`
  options. Copilot validates model availability for the signed-in account when a session starts;
  Quixote does not maintain a hardcoded model catalog.
- `McpManagement` (advertised via `EngineCapabilities.McpManagement`; currently exposed on
  `GroupChAItEngine` via `ListMcpServersAsync`, `UpsertMcpServerAsync`, and
  `DeleteMcpServerAsync`): manage engine-owned MCP server configurations while returning secret
  names only, never secret values.
- `Marketplace` (`EngineCapabilities.Marketplace`): reserved flag; not yet backed by an engine
  interface or advertised by `GroupChAItEngine`.
- Only advertise a capability flag when the engine adapter and backing runtime actually implement it.
  Currently `GroupChAItEngine` advertises `Messaging`, `DeliveryTracking`, `Approvals`,
  `ClearContext`, `PromptOverrides`, `LiveEvents`, `RoomControl`, `AgentLifecycle`, and
  `McpManagement`, and `ModelSettings` (it does not advertise `PromptAnswers` or `Marketplace`).

## Errors

Everything that the engine refuses becomes `EngineException` with an `EngineErrorKind`:

| Kind | Meaning |
|---|---|
| `Unavailable` | Engine not running, unreachable, or timed out. Safe to retry later. |
| `InvalidRequest` | Malformed input. Do not retry unchanged. |
| `Unauthorized` / `Forbidden` | Token rejected, or the agent does not allow this. |
| `NotFound` | Unknown agent, delivery, or request. |
| `Conflict` | The agent is busy or the request expired; refresh and retry. |
| `PayloadTooLarge` | The body is over the engine limit. |
| `RateLimited` | Too many requests; `RetryAfter` is set when the engine sends it. |
| `Protocol` | The engine answered with something the adapter does not understand. |

## Adding an engine

1. Create the adapter under `Quixote/src`, referencing `Quixote.Engine`.
2. Implement `IAgentEngine`, returning only the capability flags you really support.
3. Map engine errors to `EngineErrorKind`; never leak tokens into messages.
4. Add tests with a fake transport, as the GroupChAIt adapter tests do.
