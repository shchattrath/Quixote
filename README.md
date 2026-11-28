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
| `src/Quixote.Engine` | Engine-neutral contract (`IAgentEngine`), models, and errors. |
| `src/Quixote.Engines.OpenBot` | `OpenBotEngine`: adapter over OpenBot's loopback Local scripts API. |
| `src/Quixote.Spike` | `quixote-spike` console for manual checks against a running OpenBot. |
| `tests/Quixote.Tests` | xUnit tests for the adapter (fake HTTP, no OpenBot needed). |
| `docs/` | Vision, engine contract, OpenBot adapter notes, and the GroupChAIt migration plan. |

## Build and test

Requires the .NET 10 SDK (`global.json` pins 10.0.404 with `latestFeature` roll-forward).

```powershell
dotnet test Quixote.sln
```

## Try it against OpenBot

1. Install OpenBot and create an agent.
2. In the agent's settings, open **Permissions** and turn on **Local scripts**.
3. Run:

```powershell
dotnet run --project src\Quixote.Spike -- status
dotnet run --project src\Quixote.Spike -- agents
dotnet run --project src\Quixote.Spike -- send "Ada" "Say hello in one sentence" --wait
dotnet run --project src\Quixote.Spike -- pending "Ada"
```

Exit codes: `0` ok, `1` failed or refused, `2` bad arguments, `4` wait timed out, `5` OpenBot unavailable.

## Licensing

Quixote is MIT. OpenBot is **PolyForm Noncommercial 1.0.0**: Quixote talks to it only over its
documented API and contains no OpenBot code. Using OpenBot for anything commercial needs a license
from its authors.
