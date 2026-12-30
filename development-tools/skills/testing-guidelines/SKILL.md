---
name: testing-guidelines
description: >
  How to write and run Quixote tests: which test type to use, exact commands and what to report.
  Use when adding or changing a test, fixing a bug, or preparing a PR.
---

# Testing guidelines

## What runs when

Backend tests, screen (Playwright) tests and the web build run on every PR.

CI does not do this yet. On a PR it runs only `InterruptOnSendTests`, `activity-interrupt.spec.ts`, desktop unit tests and Mac packaging (which builds the web app). The full backend, screen and smoke runs need a manual run of the CI workflow. Until that changes, run the backend tests, screen tests and web build locally and report passed, failed and skipped counts in the PR.

## Commands

Needs the .NET SDK in `global.json` and Node 22. Run each line from the repo root. First time:

```sh
(cd Quixote/src/Quixote.Web && npm ci && npx playwright install chromium)
(cd Quixote/src/Quixote.Desktop && npm ci)
```

| Type | What it checks | Command |
| --- | --- | --- |
| .NET (backend) | Engine, Host and Runner | `dotnet test Quixote.sln` |
| Web build | Types and production build | `(cd Quixote/src/Quixote.Web && npm run build)` |
| Screen (Playwright) | What the user sees and does | `(cd Quixote/src/Quixote.Web && CI=1 npm run test:visual)` |
| Agent simulation | User journeys, for behavior changes | `(cd Quixote/src/Quixote.Web && CI=1 npm run test:simulation)` |
| Desktop unit | How the desktop app runs the Runner | `(cd Quixote/src/Quixote.Desktop && npm run test:unit)` |
| Desktop smoke | The real Electron app starts and behaves | `(cd Quixote/src/Quixote.Desktop && npm run package && npm run test:smoke)` |

- Screen tests use port 5179. With `CI=1` they fail if it is taken, instead of testing a server from another checkout.
- Screen tests can write screenshots into `docs/pr-proofs/`. Commit only the ones your PR shows.
- Simulation: follow [Agent simulation](../../../Quixote/docs/testing/agent-simulation.md), including the blind agent and judge. The command alone only replays saved cases.
- Desktop smoke opens the app. Never run it against the user's app or data, and do not launch it on the user's computer without their OK. The same goes for `tests/electron-window-download.test.mjs`, which no script runs.

## Writing a test

- Bug: reproduce it in a failing test before fixing it.
- Keep the component under test real. Backend tests fake the provider with the fake ACP transport (ACP is how Quixote talks to agents); screen tests mock the Host API. Examples: `InterruptOnSendTests.cs`, `activity-interrupt.spec.ts`.
- Control event order by holding a request or event and releasing it. No fixed sleeps.
- Find controls by accessible role and name (`getByRole`). Use a test id only when that is ambiguous. No CSS classes. See the [UI contract](../../../Quixote/docs/testing/semantic-ui-contract.md) for the rule; its Room and agent examples are out of date.
- Check the outcome the user sees. A successful POST alone does not prove it worked.
- For prompt, streaming, cancel or permission changes, extend one existing scenario with the event order most likely to break.

## Reporting in the PR

Under `# Testing` in the [PR template](../../../.github/pull_request_template.md): each new or changed test and why, the commands run with counts, the failure seen before the fix, and what was mocked. No new tests: say why and list the checks run.
