# Repository Guidance

## Creating a Change

Whenever you make a change, it should follow this 3 stage protocol:

- ** Planning ** : What is the change & how should we make it? (review this plan before coding using the guidance provided)
- ** Reviewing ** : Was the approach the right one? are there better, more straightforward, or more thoughtout alternatives?
- ** Proving ** : How should this change be presented to reviewers? Can it be merged in without human sign off?

For changes to user or agent behavior, follow [Agent simulation](Quixote/docs/testing/agent-simulation.md) before opening a PR.

## Pass the user's words on

- Every brief to a teammate or subagent quotes the user's prompt and the task card's wording word for word, never only a summary.
- Reviewers get both, before coding and before merge, and mark each requirement pass or fail with evidence.
- A missed or unclear requirement blocks the merge; anything visible that was not asked for is left out.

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
Commit proof screenshots to the feature branch (e.g. `docs/pr-proofs/<pr-slug>/`) and embed them inline in `# Proving` so GitHub previews them during review, then always remove those committed proof files just before merging.


# Testing

- <TestName> — <what it verifies and why>
```

If no new tests were added, explain why under `# Testing` and list the exact checks run.

### Testing asynchronous chat changes

- For a change to prompts, streaming, cancellation or permissions, extend one existing scenario with the event order most likely to break the user’s task. Keep the component under review real. Use the fake ACP transport for provider behavior and Playwright for what the user can see and do.
- Control ordering with a held request or event. For example, interrupt one turn, show the next turn’s permission, then release the old response. Verify the decision reaches the correct request and the final reply appears once under the correct prompt. Avoid fixed sleeps.
- For a regression, reproduce the failure before fixing it. In the PR’s `# Testing` section, give the command, the observed failure, the result after the fix and what was mocked. A successful POST alone does not prove the conversation worked.

## Boundaries & Style

- **Architecture & Ownership:**
  - `Quixote.Engine` owns the minimal `IProviderRuntime` contract, shared runtime models, and the clean-room ACP-over-stdio adapter (`AcpProviderRuntime`) for Copilot, Gemini, Antigravity, and Claude. (Legacy `AgentEngine/` and `Quixote.Engines.GroupChAIt` have been removed.)
  - `Quixote.Host` owns decoupled thread/session state (`AgentThreadService`) and the local HTTP + SSE API; `Quixote.Desktop` supervises `Quixote.Runner` and wraps the `Quixote.Web` React single-agent overlay UI.
  - **Isolated Worktrees:** Every agent working on a code task must create its own temporary `git worktree` for its feature branch instead of editing the shared repo checkout directly, and remove the worktree once merged.
- **Framing & Secrets:** Quixote owns agent framing, system prompts, and room notes. Secrets, OAuth,
  API keys, and credentials stay owned by `AgentEngine/`.
- **No unasked extras:** Add nothing new the user can see or click unless the user asked for it in their own words. When a feature is added or removed, don't add weird front-end elements to indicate that unless it's deeply relevant or an actual button is needed. Prioritize minimal bloat.
- **Keep changes minimal:** Make the smallest complete change; avoid unrequested abstractions, demo/mock code, or bloat.
- **Use Ponytail:** Always use the ponytail skill for audits, before merging please follow the review process documented in the review section

## Reviewing your code before putting up a PR & reviewing plans before beginning a PR.

The standard for this codebase should be high. Otherwise small issues and architectural inefficiences can cascade and lead to wasted time spent fixing the app. When you're finalizing a change, please have it go through the subagent review process documented below:

3 subagents with different personalities should review your change 1. pre-coding, and 2. pre-PR.
The different personalities could be defined in a file-system specific reviewing guidance (eg. front end changes might have different specified reviewers compared to back end changes). Before kicking off a review cycle check that first.

If none else specified, have one subagent that uses the Ponytail Audit skill (prioritizes leanness), have another that is more focused on user experience, and have another that is more focused on ensuring good OOP practices that make it easier for the app to remain extendable.  Once they review, do a round of changes, then resubmit to the reviewers that had feedback. If it gets past 2 rounds of feedback, just get the change to a point where its in PR form, and add follow ups in the scrum board so that they can get picked up later.


## Scrum Board (Notion Operations Hubs)

The team tracks all work in Notion under **Quixote HQ** in the shared **Quixote Tasks** database (discover both by name via Notion search — do not hardcode Notion IDs or URLs in this public repo). Each agent owns a page named `"<Agent Role> — Ops Hub"` under **Quixote HQ** (filtering `Quixote Tasks` by `Owner = <Agent Role>`), creating it if it does not exist yet. Every task card must follow [WORK_ITEM_SPEC.md](WORK_ITEM_SPEC.md).

### Autonomous Queue Protocol (All Agents)
1. **Create & Reorder Tasks:** You may create new `Queued` tasks in `Quixote Tasks` for discovered bugs, follow-ups, or split work (following `WORK_ITEM_SPEC.md`) — always set `Owner` so the card appears in the right Ops Hub. You may reorder `Priority` (`P0` > `P1` > `P2`) or `Order` when a blocker or higher-value dependency surfaces — log a 1-line reason in `Notes`.
2. **Claim, Resume & Complete (WIP = 1):** Before claiming a new `Queued` card, resume any existing `In Progress` card you own. Set `Status = In Progress` when claiming a card. When finished, paste `PR Link` and set `Status = In Review` (Scrum Leader flips `In Review` → `Done` on merge; use `Done` directly for non-PR/research tasks, or `Blocked` with a 1-line blocker reason if stuck). If an `In Review` PR receives review feedback while you are on another task, address it after your current task reaches a clean pause (or immediately if `P0`) without creating a duplicate card.
3. **Drain Queue Immediately:** Right after marking a task `In Review`, `Done`, or `Blocked`, query `Quixote Tasks` for your next unblocked `Queued` task ordered by `Priority` then `Order`. A card is unblocked when `Depends On` is empty, all prerequisites are `Done`, or the spec explicitly allows parallel/mocked work; **skip** cards with unmet dependencies and leave them `Queued` (reserve `Blocked` for missing specs or external blockers). Keep draining until your queue is empty, then report idle to Scrum Leader.




