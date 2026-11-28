# Migration from GroupChAIt

GroupChAIt becomes an **engine only**. Everything about the lead agent and leading a team moves to
Quixote. This file lists what moves, and what the GroupChAIt engine must do to replace OpenBot.

## What moves to Quixote

Today these live in the GroupChAIt repo. They will be rebuilt in Quixote on `IAgentEngine` and
then removed from GroupChAIt.

| GroupChAIt today | Where | Quixote home |
|---|---|---|
| Lead/Worker `role` on profiles, lead seeding, "host cannot be deleted" | `Core/Profiles/AgentProfile.cs`, `SqliteProfileRepository.cs` | Quixote's own team model (lead = Quixote; workers = engine agents) |
| `/agents list|inspect|propose-create|propose-edit|clear-temp`, `FORBIDDEN_ROLE` | `Core/Profiles/ProfilePipeCommandHandler.cs`, `Protocol/RoomErrorCodes.cs` | Quixote team-assembly service |
| `profile_proposals`, `temp_prompt`, `max_active_workers` | `SqliteProfileRepository.cs` | Quixote store |
| `/api/proposals*`, `/api/settings` worker limit | `Core/Web/LocalWebApiServer.cs` | Quixote app API |
| `ProfileProposalCard`, crown badge, lead pinning, worker limit control | `Web/src/components/*`, `styles.css` | Quixote UI |
| Quixote owl identity and appearance | `docs/design/07-appearance.md`, `Web/src/components/Avatars.tsx` | Quixote UI |
| Pillar 09 design | `docs/design/09-agent-types-and-capabilities.md` | Quixote `docs/` |
| Tests | `tests/GroupChAIt.Tests/LeadWorkerAndProposalsTests.cs` | `tests/Quixote.Tests` |

The WinUI 3 + WebView2 + React shell (`GroupChAIt.App`, `GroupChAIt.Web`) is the starting point
for the Quixote app. Copy it into this repo (both repos are yours and MIT), then remove the
engine-only screens from it.

Removal from GroupChAIt happens **after** Quixote has the replacement. Until then the code stays
so nothing breaks.

## Engine parity checklist (GroupChAIt backlog)

The GroupChAIt engine replaces OpenBot once it covers what Quixote uses. Rows are ordered by how
soon Quixote needs them.

| Capability | OpenBot (via Local scripts) | GroupChAIt engine today | To do |
|---|---|---|---|
| List controllable agents | Yes | Profiles over HTTP (`/api/state`) | Expose through a GroupChAIt `IAgentEngine` adapter |
| Send message with retry key | Yes (`clientMessageId` ≤ 128 chars, 24 h) | Yes (`clientMessageId` ≤ 64 chars, idempotent in SQLite) | Raise the limit to 128 to match the contract |
| Per-message delivery status + final answer | Yes | Delivery/ack per room message; ACP turns | Map to `DeliveryState`; capture last answer |
| Pending questions | Yes | No | Surface ACP/CLI questions |
| Pending approvals + accept/decline | Yes | ACP permission requests in managed sessions | Expose and route decisions |
| Change model / provider | Yes | No | Add per-agent model settings |
| Clear context / new chat | Yes | No | Restart ACP session, keep profile |
| Managed sessions for many CLIs | 12+ providers via ACP/app servers | Copilot CLI (ACP + MCP bridge + doorbell) | Add adapters as needed |
| Agent-to-agent messaging | Yes | Yes (room, `@Name`) | — |
| Shared channels with task owner | Yes (not in Local scripts API) | Room | Define `SharedChannels` interface |
| Agent creation | Yes (UI only) | Yes (profiles API) | Define `AgentProvisioning` interface; **GroupChAIt can lead here** |
| Attachments | Yes (not in Local scripts API) | Yes | Define `Attachments` interface; **GroupChAIt can lead here** |
| Push events instead of polling | No (Local scripts) | Yes (SSE) | Optional engine event stream; **GroupChAIt can lead here** |

Rows marked "GroupChAIt can lead here" are features Quixote may want that OpenBot's Local scripts API
cannot give it. They are a reason to switch sooner.
