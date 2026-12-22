# Repository Guidance

## Creating a Change

Whenever you make a change, it should follow this 3 stage protocol:

- ** Planning ** : What is the change & how should we make it? (review this plan before coding using the guidance provided)
- ** Reviewing ** : Was the approach the right one? are there better, more straightforward, or more thoughtout alternatives?
- ** Proving ** : How should this change be presented to reviewers? Can it be merged in without human sign off?

## Pull Requests

- Every change goes through a Pull Request from a feature branch. Never push directly to `main`, and never merge a PR without explicit user approval.
- Follow `.github/pull_request_template.md` for every PR.
- NEVER ever change (outsideo of architecture and ownership) an MD file unless I explicitly tell to do so or if its for a new feature. NEVER ever change the repo description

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

# Proving

<Screenshots, recordings, benchmark numbers, build/curl output, or other proof it works.>
If its a UI change, a series of screenshots.
If it involves agent responses, UX animations, or anything that is only demonstratable through video, a video RECORDING with a mock agent output.
It is NOT okay to create a PR without proof. Its important for human review, although merging without a human in the loop is not strictly blocked unless gates explicitly made to block HITL changes fail.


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
- **Use Ponytail:** Always use the ponytail skill for audits, before merging please follow the review process documented in the review section

## Reviewing your code before putting up a PR & reviewing plans before beginning a PR.

The standard for this codebase should be high. Otherwise small issues and architectural inefficiences can cascade and lead to wasted time spent fixing the app. When you're finalizing a change, please have it go through the subagent review process documented below:

3 subagents with different personalities should review your change 1. pre-coding, and 2. pre-PR.
The different personalities could be defined in a file-system specific reviewing guidance (eg. front end changes might have different specified reviewers compared to back end changes). Before kicking off a review cycle check that first.

If none else specified, have one subagent that uses the Ponytail Audit skill (prioritizes leanness), have another that is more focused on user experience, and have another that is more focused on ensuring good OOP practices that make it easier for the app to remain extendable.  Once they review, do a round of changes, then resubmit to the reviewers that had feedback. If it gets past 2 rounds of feedback, just get the change to a point where its in PR form, and add follow ups in the scrum board so that they can get picked up later.


## Scrum Board
<To do: add notion scrum board info>




