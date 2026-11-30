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

| Capability | OpenBot Fork (`openbot-fork-bridge-v1`) | GroupChAIt engine | Status |
|---|---|---|---|
| List controllable agents | Yes | Yes (`GroupChAItEngine` over `/api/state`) | Wired |
| Send message with retry key | Yes (`clientMessageId` ≤ 128 chars) | Yes (idempotent in SQLite) | Wired |
| Quixote-owned prompt framing | Yes (`PUT /v1/agents/{id}/framing` + per-message `framing`) | Yes (`IAgentFramingEngine`) | Wired |
| Per-message delivery status + final answer | Yes | Yes | Wired |
| Pending questions & approvals | Yes | In progress | Tracked on `IAgentEngine` |
| Change model / provider | Yes | Planned | Optional via `ModelSettings` |
| Clear context / new chat | Yes | Planned | Optional via `ClearContext` |
