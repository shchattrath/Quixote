# Work Item Spec Guidelines

Every `Queued` task in **Quixote Tasks** must include the following sections in its page body before an agent claims it. If a required section is missing or ambiguous, the agent must either clarify with Project Manager / Scrum Leader or mark the card `Blocked` with the exact missing detail.

## 1. Summary & User Outcome
- **Problem / Gap:** 1–2 sentences on what is broken or missing today (with repro steps if a bug).
- **Desired Outcome:** What the user experiences once shipped, in plain words.

## 2. Scope & Boundaries
- **In Scope:** Explicit bullet list of deliverables.
- **Out of Scope (Do Not Touch):** Explicit list of things intentionally deferred so agents don't over-build.
- **Owned Files / Modules:** Target projects (`Quixote.Engine`, `Quixote.Host`, `Quixote.Web`, `Quixote.Desktop`) and key files to modify.

## 3. Contracts & Interfaces (Exact Shapes)
- **HTTP / SSE / CLI Contracts:** Exact endpoints, HTTP methods, query/body JSON schemas, status codes (`200`, `400`, `401`, `409`, `413`), and SSE event names + payloads.
- **Cross-Team Dependencies:** Link `Depends On` to any prerequisite card; state whether this task can be mocked/built in parallel.

## 4. UX, Visual & Theme Requirements (UI Tasks)
- **Layout & States:** Default, loading, empty, error, narrow viewport (`420px`), and Light/Dark Japandi theme behavior.
- **Interaction Details:** Keyboard shortcuts, focus/scroll behavior, animations, and truncation/overflow rules.

## 5. Edge Cases & Failure Modes
- List at least 3 concrete edge cases (e.g., race conditions, stale refreshes, large payloads, rapid retries, offline/error states) and the exact expected behavior for each.

## 6. Verification & Proof Requirements
- **Automated Tests Required:** Exact test suites and specific new unit/integration/Playwright test cases that must be added.
- **Visual / Live Proof Required:** Exact screenshots (Light & Dark) or live API/Electron checks required under `# Proving` in the PR.
- **Definition of Done:**
  - [ ] Isolated git worktree branched from latest `main`
  - [ ] Pre-coding and pre-PR 3-subagent reviews (Ponytail, UX, OOP) completed and iterated
  - [ ] All build + test checks passing with counts reported
  - [ ] Unmerged PR opened following `.github/pull_request_template.md` with inline proof
  - [ ] Notion card updated with `PR Link` and `Status = In Review` (or `Done` for non-PR tasks)
