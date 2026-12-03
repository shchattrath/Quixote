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
- `[HOST]` — `Quixote.App` WinUI shell, local HTTP/SSE host, and routing
- `[ENGINE]` — `Quixote.Engine` shared contracts, capabilities, and framing
- `[ADAPTER]` — `Quixote.Engines.GroupChAIt` and `Quixote.Engines.OpenBot` adapters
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

- **Licensing:** Never copy OpenBot code, schemas, or assets into Quixote. Talk to the OpenBot fork only over its local API.
- **Framing & Secrets:** Quixote owns agent framing and system prompts. Secrets, OAuth, API keys, and credentials stay owned by the engine.
- **GitHub identity:** Quixote's configurable `Quixote-Bot` Git/PR identity is opt-in and stores no tokens. See `docs/github-agent-identity.md`.
- **Keep changes minimal:** Make the smallest complete change; avoid unrequested abstractions, demo/mock code, or bloat.
