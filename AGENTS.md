# Repository Guidance

## Pull Requests

- Every change goes through a Pull Request from a feature branch. Never push directly to `main`, and never merge a PR without explicit user approval.
- Follow `.github/pull_request_template.md` for every PR.

### PR Title Format

```text
[CATEGORY] [Feat|Fix|Bug] <short description>
```

Use one primary category (or `[A/B]` only when a change is tightly coupled across two):

- `[UI]` — `Quixote.Web` React UI, styling, and client state
- `[HOST]` — `Quixote.Desktop` Electron shell, `Quixote.Runner` backend entry point, and `Quixote.Host` local HTTP/SSE host, framing, notes, and routing
- `[ENGINE]` — `Quixote.Engine` shared contracts, capabilities, and framing
- `[ADAPTER]` — `Quixote.Engines.GroupChAIt` adapter
- `[AGENT-ENGINE]` — `AgentEngine/` (`GroupChAIt.Core` and `GroupChAIt.McpBridge`)
- `[REPO]` — repo-wide docs, CI, or tooling

### PR Body Format

```markdown
# Description

<2-3 sentences explaining the prior gap, the solution, and how it works.>

# Proof

<Screenshots, recordings, benchmark numbers, build/curl output, or other proof it works.>

# Testing

- <TestName> — <what it verifies and why>
```

If no new tests were added, explain why under `# Testing` and list the exact checks run.

## Boundaries & Style

- **Architecture & Ownership:**
  - `AgentEngine/` (`GroupChAIt.Core`, `GroupChAIt.McpBridge`) owns agent execution, room/session
    state, ACP sessions, MCP server storage/bridge, and secrets/OAuth/API keys/credentials.
  - `Quixote.Engine` owns the `IAgentEngine` contract, optional capability interfaces, and shared
    models/errors.
  - `Quixote.Engines.GroupChAIt` adapts `AgentEngine/`'s loopback HTTP/SSE API to `Quixote.Engine`.
  - `Quixote.Host` embeds `AgentEngine/` (`EmbeddedAgentEngineHost`), serves the local HTTP/SSE UI
    API, and owns Quixote agent framing (`AgentFramingService`) and room notes (`RoomNotesService`).
  - `Quixote.Desktop` owns the Electron window shell and supervises `Quixote.Runner` (which delegates backend lifecycle to `Quixote.Host`); `Quixote.Web` owns the React UI.
  - Keep runtime calls to `AgentEngine/` behind the `Quixote.Engine` `IAgentEngine` boundary (note:
    `McpManagement` is currently advertised in `EngineCapabilities` and dispatched through
    `GroupChAItEngine` methods until promoted to a shared interface).
- **Framing & Secrets:** Quixote owns agent framing, system prompts, and room notes. Secrets, OAuth,
  API keys, and credentials stay owned by `AgentEngine/`.
- **Keep changes minimal:** Make the smallest complete change; avoid unrequested abstractions, demo/mock code, or bloat.
