# Quixote

WIP passion project — a desktop app for managing multiple local AI agents with smooth, traceable team communication.

## Supported Targets

- **Windows x64** (`win-x64`)
- **macOS Apple Silicon** (`osx-arm64`)

Electron (`Quixote.Desktop`) wraps the shared React UI (`Quixote.Web`) and supervises the bundled .NET backend (`Quixote.Runner` -> `Quixote.Host` -> `AgentEngine`). Intel macOS, Linux, and public code signing/notarization are not currently targeted.

## Prerequisites (Development)

- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) (`10.0.x`)
- [Node.js 22 LTS](https://nodejs.org/) and `npm`
- [GitHub Copilot CLI](https://docs.github.com/en/copilot) (`copilot`) installed and signed in (required only when running live Copilot agents; headless/UI tests do not require Copilot)

Packaged local apps embed self-contained .NET runtimes (`Quixote.Runner` and `GroupChAIt.McpBridge`) and do not require a .NET SDK at runtime.

## Build, Run & Package

### 1. Build web UI and .NET backend (local dev)

```bash
cd Quixote/src/Quixote.Web
npm ci
npm run build

cd ../../..
dotnet build Quixote.sln -c Release
```

### 2. Run in development mode

```bash
cd Quixote/src/Quixote.Desktop
npm ci
npm start
```

### 3. Package a runnable local desktop app

Builds `Quixote.Web`, publishes `Quixote.Runner` and `GroupChAIt.McpBridge` self-contained for your host target (`osx-arm64` on Apple Silicon macOS, `win-x64` on Windows x64), and packages Electron via Electron Forge:

```bash
cd Quixote/src/Quixote.Desktop
npm ci
npm run package
```

Output locations:
- **macOS ARM64:** `Quixote/src/Quixote.Desktop/out/Quixote-darwin-arm64/Quixote.app`
- **Windows x64:** `Quixote/src/Quixote.Desktop/out/Quixote-win32-x64/Quixote.exe`

Use `npm run make` in `Quixote/src/Quixote.Desktop` to also produce a `.zip` archive.

## Tests

```bash
# .NET suites (Windows & macOS)
dotnet test AgentEngine/tests/GroupChAIt.Tests/GroupChAIt.Tests.csproj -c Release
dotnet test Quixote/tests/Quixote.Tests/Quixote.Tests.csproj -c Release
dotnet test Quixote/tests/Quixote.Engines.GroupChAIt.Tests/Quixote.Engines.GroupChAIt.Tests.csproj -c Release

# Web UI type-check, build, and Playwright contract tests
cd Quixote/src/Quixote.Web
npx playwright install chromium
npm run build
npm run test:visual

# Electron shell unit + smoke tests (runs against packaged app if present in out/)
cd ../Quixote.Desktop
npm run test:unit
npm run test:smoke
```

## State, Pipe & Log Locations

The app bundle stays read-only at runtime; all persistent data lives in user state folders:

| Data | Windows x64 | macOS ARM64 |
| --- | --- | --- |
| Quixote notes & framing | `%LOCALAPPDATA%\Quixote` | `~/Library/Application Support/Quixote` |
| AgentEngine DB, MCP configs, signals, lock | `%LOCALAPPDATA%\GroupChAIt` | `~/Library/Application Support/GroupChAIt` |
| Named-pipe endpoint | `\\.\pipe\groupchait-v1-<hash>` | `/tmp/gc-<uid>/groupchait-v1-<hash>` (mode `0700`) |
| Copilot doorbell extension | `%USERPROFILE%\.copilot\extensions\groupchait-doorbell\extension.mjs` | `~/.copilot/extensions/groupchait-doorbell/extension.mjs` |

Override locations for isolated runs with `QUIXOTE_DATA_DIR`, `QUIXOTE_AGENTENGINE_DATA_DIR`, and `QUIXOTE_AGENTENGINE_PIPE_NAME`. Backend diagnostics are written to `stderr` of `Quixote.Runner`.

## Copilot Authentication, Trust & Extensions

- Sign in interactively with `copilot` before starting live Copilot agents. Quixote uses your existing Copilot CLI sign-in and never stores Copilot credentials or widens tool permissions silently.
- Workspace folder trust and experimental extension approval (for `groupchait-doorbell`) remain user-owned in Copilot CLI. If Copilot blocks an unapproved extension or untrusted workspace, the error is surfaced in the agent session view.
