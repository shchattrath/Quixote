# Quixote

Quixote is a simple desktop layer for working with a team of AI agents. It does not run agents
itself: it drives an **engine** that owns agent sessions, queues, and providers.

- **Today:** [OpenBot](https://github.com/nightly-labs/openbot) is the engine, through its Local
  scripts API.
- **Later:** the [GroupChAIt](https://github.com/shchattrath/GroupChAIt) engine catches up and
  replaces it behind the same contract.

See [docs/vision.md](docs/vision.md) for the plan.

## Layout

| Path | Role |
|---|---|
| `src/Quixote.Engine` | Engine-neutral contract (`IAgentEngine`, `IAgentFramingEngine`), models, and errors. |
| `src/Quixote.Engines.OpenBot` | `OpenBotEngine`: adapter over the OpenBot Fork `openbot-fork-bridge-v1` loopback API. |
| `src/Quixote.Engines.GroupChAIt` | `GroupChAItEngine`: adapter over the GroupChAIt local engine API. |
| `src/Quixote.App` / `src/Quixote.Web` | Desktop shell (WinUI 3 + WebView2 + React) and Quixote-owned prompt framing. |
| `tests/Quixote.Tests` | xUnit tests for `OpenBotEngine` and core contracts. |
| `tests/Quixote.Engines.GroupChAIt.Tests` | xUnit tests for `GroupChAItEngine`. |
| `docs/` | Vision, engine contract, OpenBot Fork bridge contract, and GroupChAIt migration status. |

## Build and test

Requires the .NET 10 SDK (`global.json` pins 10.0.404 with `latestFeature` roll-forward).

```powershell
dotnet test Quixote.sln
```

## Licensing

Quixote is MIT. OpenBot Fork stays strictly under upstream **PolyForm Noncommercial 1.0.0**:
Quixote talks to it only over the separate loopback `openbot-fork-bridge-v1` API and contains no
OpenBot code. Using OpenBot for anything commercial needs a license from its authors.
