# GroupChAIt.Tests

xUnit suite covering `GroupChAIt.Core` and `GroupChAIt.McpBridge`. Tests use temporary files and in-process pipes; no real Copilot CLI is needed.

## Run

```powershell
dotnet test GroupChAIt.sln
dotnet test AgentEngine\tests\GroupChAIt.Tests --filter "FullyQualifiedName~PipeTransport"
```

## Test files

| File | Verifies |
|---|---|
| `SqliteRoomRepositoryTests.cs` | Room persistence: messages, delivery state, acks, notes, limits. |
| `SqliteProfileRepositoryTests.cs` | Profile CRUD, token hashing, conflict and validation errors. |
| `RoomInputParserTests.cs` | Parsing of slash commands, `@Name`, and `@everyone`. |
| `RoomSignalWriterTests.cs` | `signals/room.json` contents, sequence numbers, and pause state. |
| `RoomEventNotifierTests.cs` | Room change notifications to subscribers. |
| `PipeTransportTests.cs` | Frame encoding, size limits, and client/host transport. |
| `ProfilePipeHostTests.cs` | Handshake validation and profile command handling over the pipe. |
| `McpBridgeTests.cs` | `BridgeSession` and the `groupchait` tool: token from env, lazy connect, reconnect. |
| `CliBridgeAdapterTests.cs` | Adapter registry resolution and `CopilotCliBridgeAdapter`. |
| `CopilotConnectionConfigWriterTests.cs` | Generated per-profile Copilot MCP config. |
| `CopilotDoorbellExtensionInstallerTests.cs` | Doorbell extension installation. |
| `LocalWebApiServerTests.cs` | Loopback HTTP API and SSE endpoints. |
| `AcpClientTests.cs` | ACP client protocol handling. |

## Conventions

- Add tests next to the area they cover, one file per production component.
- Keep databases and signal files in per-test temp directories and clean them up.
- Prefer real SQLite and real pipes over mocks; they are fast enough for unit scope.
