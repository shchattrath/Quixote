# OpenBot engine adapter

`Quixote.Engines.OpenBot.OpenBotEngine` implements `IAgentEngine` over OpenBot's **Local scripts
API**, as documented in `docs/automation.md` of
[nightly-labs/openbot](https://github.com/nightly-labs/openbot). It was written from that
documentation; no OpenBot code is used.

## Prerequisites

- OpenBot is running on the same computer, as the same Windows user.
- **Local scripts** is on for each agent Quixote should see (agent settings → Permissions). It is
  off by default, and an agent cannot turn it on for itself.

## Discovery and auth

While at least one agent allows Local scripts, OpenBot writes `url` and `token` to
`%APPDATA%\OpenBot\automation\` (override with `OPENBOT_AUTOMATION_DIR` or
`OpenBotEngineOptions.AutomationDirectory`). OpenBot picks a new port and token on each start, so
`OpenBotAutomationLocator` re-reads the files for every request.

The adapter refuses to send the token unless `url` is exactly `http://127.0.0.1:<port>` and the
token has no whitespace or control characters. It sends the token only in the `Authorization`
header and never sends an `Origin` header (OpenBot rejects requests that have one).

## Route mapping

| `IAgentEngine` | OpenBot route |
|---|---|
| `ListAgentsAsync` | `GET /v1/agents` |
| `SendMessageAsync` | `POST /v1/agents/:id/messages` `{ text, clientMessageId }` |
| `GetDeliveryAsync` | `GET /v1/agents/:id/deliveries/:deliveryId` |
| `GetPendingAsync` | `GET /v1/agents/:id/pending` (`browserTakeovers` → `Handoffs`) |
| `AnswerPromptAsync` | `POST /v1/agents/:id/prompts/:requestId/answer` `{ answers }` |
| `RespondToApprovalAsync` | `POST /v1/agents/:id/approvals/:requestId/respond` `{ decision }` |
| `UpdateSettingsAsync` | `POST /v1/agents/:id/settings` (only non-null fields are sent) |
| `ClearContextAsync` | `POST /v1/agents/:id/context/clear` |

Not mapped yet: `POST /v1/agents/:id/routines/:routineId/run` (routines have no retry key, so a
retry can run twice).

## Limits to design around

- Request bodies ≤ 32 KiB (checked before sending); routine payloads ≤ 4,000 characters.
- Messages and routine runs share a per-agent limit, 30 per hour by default → `RateLimited`.
- Delivery reads, pending reads, answers, settings, and clear-context do not count toward it.
- Request ids for questions and approvals expire when the request ends and do not survive an
  OpenBot restart (`Conflict` → refresh the pending list).
- A script is not the owner: answers that need the owner or an admin return `Forbidden`.
- Secret questions and browser takeovers (`RequiresEngineUi`) must be completed in OpenBot.
- No attachments, agent creation, channels, or push events. Quixote polls.

## Not verified yet

OpenBot is not installed on the development machine, so the adapter is verified only against the
documented contract with fake HTTP. Before building on it, run the steps in the
[README](../../README.md#try-it-against-openbot) against a real OpenBot and confirm:

- [ ] `status` and `agents` work, and only Local-scripts agents are listed.
- [ ] `send --wait` returns the agent's answer; retrying with the same `ClientMessageId` returns
      the same receipt.
- [ ] Error bodies (409, 429) carry a readable reason in the fields the adapter reads
      (`error`, `message`, or `reason`).
- [ ] `pending` shows a question and an approval, and answering them resumes the agent.
- [ ] Restarting OpenBot mid-wait recovers (new port and token picked up).
