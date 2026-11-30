# OpenBot fork bridge

This document defines a local HTTP/WebSocket boundary between Quixote and the separate
OpenBot fork. It is a Quixote-authored protocol specification: OpenBot stays in its own
PolyForm-Noncommercial workspace, and Quixote consumes only the bridge contract below.

The bridge extends OpenBot's Local scripts model but does not expose OpenBot internal types,
database records, UI payloads, or provider-native schemas. No OpenBot code, schema, or asset
belongs in Quixote.

## Scope and ownership

| Concern | Owner |
|---|---|
| Lead/worker team framing, role selection, system prompts, and instructions | Quixote |
| User-visible Quixote UI and engine selection | Quixote |
| Agent sessions, provider processes, queues, model state, and tool execution | OpenBot fork |
| Bridge DTOs and adapter behavior consumed by Quixote | This specification |
| MCP credentials, OAuth, secret storage, and provider sign-in UI | OpenBot fork |
| Approval decisions and pending-request presentation | Quixote; OpenBot enforces authorization |

The bridge is noncommercial under the OpenBot fork's upstream license. Its service code remains in
`OpenBot-Fork`; Quixote keeps only a protocol adapter and this documentation.

## Protocol baseline

- Protocol identifier: `openbot-fork-bridge-v1`
- Base path: `/v1`
- Transport: JSON over loopback HTTP; JSON messages over a WebSocket at `/v1/events`
- Address: exactly `http://127.0.0.1:<port>`; never bind to `0.0.0.0` or a non-loopback address
- Encoding: UTF-8 JSON; send `Content-Type: application/json` for JSON bodies
- Body limit: 32 KiB for control and message requests
- IDs: opaque strings, echoed without interpretation
- Timestamps: RFC 3339 UTC
- Authentication: a per-start bearer token in `Authorization: Bearer <token>`
- Tokens: never appear in URLs, query strings, responses, logs, or WebSocket messages
- Browser safety: reject requests containing an `Origin` header and requests whose `Host` is not the
  exact loopback host and active port
- Resource safety: authenticated endpoints are unavailable for agents unless their Local scripts
  permission is enabled

As with Local scripts, the host writes `url` and `token` files under
`%APPDATA%\OpenBot\automation\` (or the configured automation directory) for the same operating
system user. It writes `protocol` with `openbot-fork-bridge-v1`. A client rereads these files before
requests so an OpenBot restart, new port, or new token does not require reconfiguration.

## Common response and error rules

Successful asynchronous operations use `202`; completed reads and updates use `200`. Delete or
stop operations that accept a request may use `202` so Quixote can follow their state through
delivery events.

Errors use one small stable envelope:

```json
{
  "error": {
    "code": "conflict",
    "message": "The agent is busy.",
    "retryable": false,
    "retryAfterSeconds": null
  }
}
```

`code` values are:

| HTTP status | Bridge code | Quixote `EngineErrorKind` |
|---:|---|---|
| 400, 422 | `invalid_request` | `InvalidRequest` |
| 401 | `unauthorized` | `Unauthorized` |
| 403 | `forbidden` | `Forbidden` |
| 404 | `not_found` | `NotFound` |
| 409 | `conflict` | `Conflict` |
| 413 | `payload_too_large` | `PayloadTooLarge` |
| 429 | `rate_limited` | `RateLimited` |
| 415 | `unsupported_media_type` | `InvalidRequest` |
| 500, 503 | `unavailable` | `Unavailable` |

Malformed JSON or unknown protocol fields return `invalid_request`; they are not silently ignored.
Errors must be secret-redacted before crossing the bridge. A malformed response, unexpected event,
or unknown required version maps to `Protocol`.

## Capability discovery

`GET /v1/status` returns:

```json
{
  "protocol": "openbot-fork-bridge-v1",
  "engineId": "openbot",
  "available": true,
  "detail": null,
  "revision": "1",
  "capabilities": [
    "messaging",
    "delivery_tracking",
    "prompt_answers",
    "approvals",
    "model_settings",
    "clear_context",
    "prompt_overrides",
    "events",
    "mcp_marketplace",
    "subagents"
  ]
}
```

Capabilities are feature detection, not promises that every provider or agent supports every
operation. Quixote maps the baseline names to `EngineCapabilities` and enables additional UI only
when the corresponding capability is present. The WebSocket exposes the same `revision`.

## `IAgentEngine` baseline

### List and status

| `IAgentEngine` method | Bridge operation | Result |
|---|---|---|
| `GetStatusAsync` | `GET /v1/status` | `EngineStatus` |
| `ListAgentsAsync` | `GET /v1/agents` | `{ id, name }[]` for permitted agents |

`GET /v1/agents` does not include hidden, deleted, or permission-disabled agents. Agent IDs are
stable inside the OpenBot host; names are display values only.

### Send a message

`POST /v1/agents/{agentId}/messages`

```json
{
  "text": "Run the focused tests.",
  "clientMessageId": "quixote-7e6a8f",
  "framing": {
    "systemPrompt": "Quixote-owned system prompt",
    "role": "worker",
    "instructions": "Use the repository's existing tooling."
  }
}
```

Rules:

- `text` is required and nonblank.
- `clientMessageId` is 1-128 characters.
- Repeating the same `{agentId, clientMessageId}` returns the first receipt for 24 hours.
- A different payload with an existing key is `409 conflict`, not a new send.
- `framing` is optional and has per-message precedence over the framing set by
  `SetAgentFramingAsync`.
- No framing is synthesized by the bridge. The bridge passes the supplied Quixote framing into
  OpenBot's prompt-construction boundary without copying it into another system prompt.

Response:

```json
{
  "messageId": "opaque-message-id",
  "deliveries": [
    {
      "id": "opaque-delivery-id",
      "recipientAgentId": "opaque-agent-id",
      "status": "queued",
      "position": 1
    }
  ]
}
```

`position` is nullable. Status values are `queued`, `starting`, `running`, `completed`, `failed`,
`interrupted`, and `cancelled`.

### Delivery tracking

`GET /v1/agents/{agentId}/deliveries/{deliveryId}`

```json
{
  "id": "opaque-delivery-id",
  "status": "completed",
  "turnId": "opaque-turn-id",
  "error": null,
  "answer": "The focused tests pass."
}
```

A delivery belonging to another agent is `404`, not a disclosure-bearing `403`. Reads do not alter
the agent queue or consume message quota.

### Pending attention

`GET /v1/agents/{agentId}/pending`

```json
{
  "prompts": [
    {
      "requestId": "opaque-request-id",
      "requiresEngineUi": false,
      "questions": [
        {
          "id": "build",
          "header": "Build",
          "question": "Which build?",
          "options": [
            { "label": "Debug", "description": "Use debug settings" }
          ]
        }
      ]
    }
  ],
  "approvals": [],
  "handoffs": []
}
```

`options` is `null` for free text. A prompt with secret or UI-bound values has
`requiresEngineUi: true` and an empty `questions` array. Approval rows contain redacted display
details, never executable permission material that Quixote could replay. Handoffs identify work
that must be completed in OpenBot, such as browser takeover.

### Answer and approval responses

- `POST /v1/agents/{agentId}/prompts/{requestId}/answer`
  - Body: `{ "answers": { "<questionId>": ["answer"] } }`
- `POST /v1/agents/{agentId}/approvals/{requestId}/respond`
  - Body: `{ "decision": "accept" }` or `{ "decision": "decline" }`

Request IDs expire with the pending request and do not survive host restart. Quixote refreshes
`pending` after `409`. The bridge cannot press owner-only UI controls, supply secrets, or bypass
OpenBot policy; those requests return `403` or `requiresEngineUi`.

### Model settings and context

- `POST /v1/agents/{agentId}/settings`
  - Any subset of `provider`, `model`, `reasoningEffort`, and `providerAccountId`
  - Null clears an account override where OpenBot permits it
  - Success returns the authoritative `{ id, name, provider, model, reasoningEffort,
    providerAccountId }`
- `POST /v1/agents/{agentId}/context/clear`
  - No body; success returns `{ "ok": true }`
  - Preserves agent identity, framing, tools, workspace, and persistent setup

Both operations return `409` while the agent is running when OpenBot cannot apply the change
safely. Quixote decides whether to ask the person to retry.

## `IAgentFramingEngine`

`PUT /v1/agents/{agentId}/framing`

```json
{
  "systemPrompt": "Quixote-owned system prompt",
  "role": "worker",
  "instructions": "Repository and task constraints"
}
```

The write atomically replaces the agent's bridge-level framing snapshot and returns:

```json
{
  "revision": 3,
  "agentId": "opaque-agent-id"
}
```

Semantics:

1. Quixote owns every character in the framing fields.
2. The bridge applies this snapshot to future messages unless a message supplies its own
   `framing`; it never prepends an OpenBot-authored role or lead prompt.
3. The snapshot is host-local bridge state. It is replaced, not merged, and is not copied into the
   agent profile or marketplace listing.
4. A restart clears in-memory framing. The Quixote adapter reapplies its desired framing before
   sending work when capability discovery indicates `prompt_overrides`.
5. Supplying an empty `role` or `instructions` clears that field. `systemPrompt` is required,
   including when Quixote intentionally supplies an empty prompt.
6. The bridge must not log framing contents because prompts can contain private project context.

`SetAgentFramingAsync` maps to this endpoint. `AgentMessage.Framing` maps to the per-message
field and takes precedence for that message only.

## Monitoring and event stream

The optional `events` capability adds a WebSocket at `/v1/events`. It uses the same loopback
address, bearer header, `Origin` rejection, and token rotation as HTTP.

After connecting, the client sends one subscribe frame:

```json
{
  "type": "subscribe",
  "protocol": "openbot-fork-bridge-v1",
  "resumeAfter": 1842,
  "agentIds": ["opaque-agent-id"]
}
```

An empty `agentIds` list means all locally permitted agents. The server acknowledges:

```json
{ "type": "subscribed", "revision": "1", "lastSequence": 1842 }
```

Each event uses this envelope:

```json
{
  "type": "event",
  "eventId": "unique-event-id",
  "sequence": 1843,
  "occurredAt": "2026-11-29T19:30:00.000Z",
  "kind": "delivery.changed",
  "agentId": "opaque-agent-id",
  "data": {
    "deliveryId": "opaque-delivery-id",
    "status": "running"
  }
}
```

The bridge emits only these public event kinds:

| Event kind | Meaning |
|---|---|
| `engine.status` | Availability or capability changed |
| `agent.changed` | Listable agent or settings changed |
| `delivery.changed` | Queue state, answer, or delivery error changed |
| `attention.changed` | Pending prompt, approval, or handoff set changed |
| `subagent.changed` | Planned with the subagents capability; a visible snapshot changed |
| `mcp.changed` | Planned with the MCP capability; server or assignment state changed |

Event data uses the same public DTO as the corresponding read endpoint. Events are ordered per
connection and include a monotonically increasing sequence. The bridge keeps a bounded replay
buffer. If `resumeAfter` is too old, it sends `{ "type": "reset", "reason": "history-expired" }`;
Quixote then reloads HTTP snapshots before accepting further events.

The replay log contains domain events only; connection liveness is a transport concern.
After a disconnect, the adapter reconnects with the last sequence and then
falls back to snapshot polling if replay is unavailable. WebSocket failure never changes the
truthfulness of `IAgentEngine` HTTP operations.

## MCP marketplace

The optional `mcp_marketplace` capability is a management facade over catalog and installed MCP
state. It is deliberately smaller than OpenBot's internal Marketplace UI.

### Read routes

- `GET /v1/mcp/catalog?query=<text>&cursor=<opaque>`
  - Returns catalog entries with stable `listingId`, display metadata, transport kind, required
    configuration field names, and current install state
- `GET /v1/mcp/servers`
  - Returns installed server ID, display name, transport, enabled state, assigned agent IDs,
    connection state, and last non-secret test result

Example catalog entry:

```json
{
  "listingId": "example-service",
  "name": "Example service",
  "description": "A marketplace integration",
  "transport": "http",
  "requiredFields": ["account"],
  "installedServerId": null
}
```

The bridge returns only field names and redaction indicators. It never returns an MCP token,
password, private key, OAuth access token, environment value, or full secret-bearing header.

### Install, test, and assign

- `POST /v1/mcp/catalog/{listingId}/install`
  - Body: `{ "clientOperationId": "<stable retry key>", "agentIds": ["..."] }`
  - Creates or updates the local installation with the stable client operation ID
  - The response is `202` with `{ operationId, serverId, state, attention }`
- `POST /v1/mcp/servers/{serverId}/test`
  - Body: `{ "clientOperationId": "<stable retry key>" }`
  - Uses only credentials already held by OpenBot
- `PUT /v1/mcp/servers/{serverId}/assignment`
  - Body: `{ "enabled": true, "agentIds": ["..."] }`
- `POST /v1/mcp/servers/{serverId}/disable`
  - Keeps the installation and credentials but removes it from new provider sessions

An installation requiring OAuth, a key, or another secret returns an `attention` object:

```json
{
  "kind": "mcp_sign_in",
  "requiresEngineUi": true,
  "requestId": "opaque-request-id"
}
```

Quixote directs the person to OpenBot; it does not collect or transport the credential through the
bridge. Mutations require the same local host policy as OpenBot's own Marketplace operations.
Ownership-restricted or administrator-only changes return `403`.

Every catalog and server mutation is idempotent by `clientOperationId` for the same target and
payload. Conflicting reuse returns `409`.

## Subagents

The optional `subagents` capability exposes provider-neutral monitoring and lifecycle commands. It
does not expose provider task IDs as control primitives or attempt to copy provider-specific tool
schemas.

### Read and monitor

- `GET /v1/agents/{agentId}/subagents?turnId=<opaque>`
- `GET /v1/agents/{agentId}/subagents/{subagentId}`

Response item:

```json
{
  "id": "opaque-subagent-id",
  "parentAgentId": "opaque-agent-id",
  "turnId": "opaque-turn-id",
  "title": "Inspect parser tests",
  "kind": "worker",
  "status": "running",
  "background": true,
  "startedAt": "2026-11-29T19:25:00.000Z",
  "endedAt": null,
  "result": null,
  "error": null
}
```

Status values are `queued`, `running`, `completed`, `failed`, `stopped`, and `cancelled`.
Monitoring returns bounded progress summaries, not raw provider transcripts, thoughts, secrets,
or complete tool arguments. Detailed work remains accessible through OpenBot when the user needs
it.

### Start, follow up, and stop

- `POST /v1/agents/{agentId}/subagents`
  - Body: `{ "clientOperationId", "title", "task", "kind"?, "background"?, "framing"? }`
  - Framing follows the same Quixote ownership rule as ordinary agent messages
  - Response: `202` with a subagent snapshot and a `turnId`
- `POST /v1/agents/{agentId}/subagents/{subagentId}/messages`
  - Body: `{ "clientMessageId", "text", "framing"? }`
- `POST /v1/agents/{agentId}/subagents/{subagentId}/stop`
  - No body; stops provider work but does not delete its history

Starting or stopping a subagent is exposed only when OpenBot's selected provider supports a safe
lifecycle mapping. Otherwise capability discovery omits the operation and the bridge returns
`409 unsupported_for_provider`. A UI request to monitor provider-created subagents does not require
the provider to support direct creation.

Subagent start and follow-up reuse the 128-character idempotency key limit. Results are delivered
through `subagent.changed`; HTTP reads provide recovery after reconnect.

## Polling fallback and monitoring

The `events` WebSocket is an optimization. Without it, Quixote polls:

1. agent/delivery state every 2 seconds while a delivery is active;
2. pending attention every 2 seconds while active and every 15 seconds while idle;
3. subagent state every 3 seconds while any subagent is running;
4. MCP and status every 30 seconds, with immediate refresh after a mutation.

Polling respects `429 Retry-After`, backs off exponentially to at most 30 seconds after transport
failure, and rereads bridge discovery files on 401, connection failure, or status `unavailable`.

## Limits and security invariants

- No network interface except loopback.
- No CORS allowance or browser-origin access.
- No token in a URL, event payload, error, or log.
- No secret-bearing MCP state in Quixote.
- No OpenBot internal database, IPC, Team API, provider, or tool schema at the bridge boundary.
- No request may create arbitrary agents or expose a full workspace unless separately added to the
  contract and authorized by the user.
- Every mutable endpoint validates agent permission and ID again at execution time.
- Queueing, MCP install/test, and subagent starts use stable idempotency keys.
- Responses redact secrets before serialization, not only at the UI.
- A stopped OpenBot host removes discovery files and closes the loopback listener.
- Quixote treats `requiresEngineUi` and `forbidden` as a handoff to a person, never as permission to
  retry with a different route.

## Quixote adapter behavior

The current `Quixote.Engines.OpenBot` adapter can migrate incrementally:

1. Locate and validate the loopback `url`, then read the bearer token.
2. Read `/v1/status`; advertise existing `EngineCapabilities` plus runtime-only optional features.
3. Use the baseline routes for `IAgentEngine` and `IAgentFramingEngine`.
4. Prefer `subagent.changed`, `delivery.changed`, and `attention.changed` events; use the polling
   fallback for older fork revisions.
5. Preserve the existing client idempotency and `EngineException` mapping.
6. Never persist bridge tokens or put bridge DTOs in Quixote.Engine.

## Wave 2 implementation plan

Work stays on a reviewed feature branch. No push to GitHub and no public fork are part of Wave 2.

### 2A — bridge foundation and baseline parity

Files in `OpenBot-Fork`:

- Refactor the loopback server behind a narrow `bridge` service facade; keep the existing agent
  service, attention registry, queue, settings, and clear-context operations as dependencies.
- Add public bridge DTO validation and secret-redaction helpers.
- Extend discovery with protocol/capability metadata and shared HTTP/WebSocket authentication.
- Add the framing application point at prompt construction, storing only the active Quixote
  snapshot for the bridge lifetime.
- Add a test suite for loopback binding, Host/Origin rejection, token rotation, permission
  filtering, request-size limits, idempotency, status/error mapping, and framing precedence.

Exit criteria: all current Local scripts operations pass through the facade; baseline HTTP tests
pass; upstream `LICENSE` and `NOTICE` hashes remain unchanged.

### 2B — monitoring and reconnect

- Add `/v1/events` using the facade's domain events as source.
- Publish bounded, redacted event envelopes with sequence replay and reset signaling.
- Add reconnect and replay tests, including buffer expiry, disconnect, host restart, and snapshot
  reconciliation.

Exit criteria: Quixote can subscribe, receive delivery/attention/subagent/MCP changes, reconnect
after a lost socket, and recover with HTTP snapshots.

### 2C — MCP Marketplace facade

- Add read-only catalog/server projections over existing Marketplace and MCP services.
- Add idempotent install/test/assign/disable operations.
- Return an OpenBot handoff for credentials; do not add secret fields to the bridge.
- Add redaction tests for headers, environment values, URLs containing credentials, and OAuth
  material.

Exit criteria: Quixote can browse, install, test, enable, disable, and assign supported MCP apps
without receiving a credential.

### 2D — provider-neutral subagents

- Project provider subagent state into the bridge DTO.
- Add create/follow-up/stop only for provider mappings that can guarantee ownership and cleanup.
- Emit `subagent.changed` events and keep provider raw events inside the fork.
- Add failure, cancellation, restart, and background-completion tests.

Exit criteria: supported providers expose lifecycle state consistently; unsupported operations are
advertised as unavailable rather than emulated with unsafe commands.

### 2E — Quixote integration follow-up

After the fork bridge passes its tests:

- update `Quixote.Engines.OpenBot` to consume the public endpoints;
- add fake-HTTP and fake-WebSocket contract tests in Quixote;
- run one real local integration covering framing, a delivery, a prompt, reconnect, and an MCP
  handoff;
- update `docs/engines/openbot.md` with the verified capabilities and remove polling-only
  limitations that are no longer true.

No Wave 2 change should import OpenBot packages into Quixote or modify `Quixote.Engine` to mirror
OpenBot types.

## Contract acceptance checklist

- [ ] The listener is loopback-only and rejects `Origin` and foreign `Host`.
- [ ] Every baseline `IAgentEngine` method has one deterministic bridge mapping.
- [ ] Quixote framing is accepted for both persistent and per-message use.
- [ ] Bridge tokens, MCP credentials, raw permissions, and secret prompts never appear in output.
- [ ] WebSocket replay and reset are recoverable from HTTP snapshots.
- [ ] MCP Marketplace operations are secret-free and idempotent.
- [ ] Subagent control is feature-gated by provider support.
- [ ] The adapter can run against baseline-only and fully featured bridge revisions.
- [ ] `LICENSE` and `NOTICE` in `OpenBot-Fork` are byte-for-byte unchanged from upstream.
