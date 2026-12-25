# Work Item Spec Guidelines

**Database Properties (`Quixote Tasks`):** `Owner` (required), `Status` (`Queued` / `In Progress` / `In Review` / `Done` / `Blocked`), `Priority` (`P0` / `P1` / `P2`), `Order` (numeric), `Depends On` (relation), `PR Link` (URL), `Notes` (1-line status/blocker/reorder log).

Every `Queued` task in **Quixote Tasks** must include the sections below that apply (at minimum **1**, **2**, and **6**). If a required section is missing or ambiguous, clarify with Project Manager / Scrum Leader or mark the card `Blocked` with the exact missing detail.

## 1. Summary & User Outcome
- **Problem / Gap:** 1–2 sentences on what is broken or missing today (with repro steps if a bug).
- **Desired Outcome:** What the user experiences once shipped, in plain words.

## 2. Scope & Boundaries
- **In Scope:** Explicit bullet list of deliverables.
- **Out of Scope (Do Not Touch):** Explicit list of things intentionally deferred so agents don't over-build.
- **Owned Files / Modules:** Target projects and key files to modify (or `N/A` for research/planning tasks).

## 3. Contracts & Interfaces *(if applicable)*
- **HTTP / SSE / CLI Contracts:** Exact endpoints, HTTP methods, query/body JSON schemas, status codes (`200`, `400`, `401`, `409`, `413`), and SSE event names + payloads.
- **Cross-Team Dependencies:** Link `Depends On` to any prerequisite card; state whether this task can be mocked/built in parallel.

## 4. UX, Visual & Theme Requirements *(UI tasks only)*
- **Layout & States:** Default, loading, empty, error, narrow viewport (`420px`), and Light/Dark Japandi theme behavior.
- **Interaction Details:** Keyboard shortcuts, focus/scroll behavior, animations, and truncation/overflow rules.

## 5. Edge Cases & Failure Modes *(if applicable)*
- Key edge cases (e.g., race conditions, stale refreshes, large payloads, rapid retries, offline/error states) and the exact expected behavior for each.

## 6. Verification & Proof Requirements
- **Automated Tests Required:** Exact test suites and specific new unit/integration/Playwright test cases to add (or `N/A` for non-code tasks).
- **Visual / Live Proof Required:** Exact screenshots (Light & Dark), live API/Electron checks, or deliverable artifacts required.
- Standard PR workflow (isolated worktree, 3-subagent reviews, PR template, and Notion status updates) is governed by [AGENTS.md](AGENTS.md).
