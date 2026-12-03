# Quixote

Quixote is an all-in-one Windows desktop app for coordinating a team of AI agents. Launching
`Quixote.App` starts the embedded GroupChAIt AgentEngine in-process; no separate engine window or
base URL is required.

## Layout

- `AgentEngine/` owns rooms, profiles, SQLite state, ACP sessions, named pipes, wake signals, and
  MCP bridge support.
- `Quixote/` owns the WinUI/WebView2 product, React UI, framing, `IAgentEngine`, and the adapter
  between the UI host and AgentEngine.

## Build and test

```powershell
dotnet build Quixote.sln -c Release
dotnet test Quixote.sln -c Release --no-build
```

Build the web UI from `Quixote\src\Quixote.Web` before packaging the desktop app:

```powershell
npm ci
npm run build
```
