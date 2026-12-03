# GroupChAIt.Core

Testable, UI-free library: room state, protocol, persistence, pipe transport, ACP sessions, and the local web API. Referenced by `App`, `McpBridge`, `Bench`, and the tests.

## Submodules

| Folder | Responsibility |
|---|---|
| `Protocol/` | Shared constants: protocol version, env var names, tool names, error codes, bridge handshake and connection settings. |
| `Transport/` | Named-pipe host/client, `PipeFrameCodec` framing, `PipeNameProvider`, command and handshake abstractions. |
| `Profiles/` | `AgentProfile`, `ProfileToken`, `SqliteProfileRepository`, handshake validator, connection registry, `ProfilePipeCommandHandler`. |
| `Rooms/` | `SqliteRoomRepository` (messages, delivery, acks, notes), `RoomInputParser` (`/join`, `@Name`, ...), `RoomEventNotifier`, `RoomSignalWriter`. |
| `Connections/` | Per-profile Copilot MCP config writer and the auto-installed `copilot-doorbell.mjs` extension. |
| `Acp/` | `AcpClient`, `AcpSessionManager`, `RoomWakeCoordinator`, and `ChildProcessJob` for child-process lifetime. |
| `Web/` | `LocalWebApiServer`: HTTP + SSE API and static host for the WebView2 UI. |

## Key invariants

- **Tokens:** only the SHA-256 hash of a profile token is stored (`ProfileToken`); the raw token is shown once and never persisted.
- **SQLite:** profile and room databases run in WAL mode. Event lookups are batched (`event_id IN (...)`) rather than per-row queries.
- **Pipe:** the pipe is current-user only (`PipeOptions.CurrentUserOnly`). Frames are length-prefixed and capped at `GroupChAItProtocol.MaximumFrameBytes` (1 MiB); oversized or non-positive lengths raise `PipeProtocolException`.
- **Signals:** `signals/room.json` carries sequence, kind, and target ids only, never a message body. Agents fetch content via `/read`. Pause fields are owned by the app once set; message signals do not reset them.
- **Child processes:** ACP child processes are assigned to a Win32 Job Object so they are cleaned up when the host exits.
- **Web API:** the HTTP listener binds only to `127.0.0.1` on a free port; request bodies are capped at 64 KiB; live updates use `text/event-stream`.
- **Message size:** room input bodies are limited to 4 KiB.

## Build

```powershell
dotnet build AgentEngine\src\GroupChAIt.Core
```

Targets Windows; the pipe host throws on other platforms.
