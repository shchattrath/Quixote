# GroupChAIt.McpBridge

Stdio MCP server started by a CLI (Copilot CLI by default). It relays the agent's tool calls to the running GroupChAIt app over the current-user named pipe.

## Tool surface

Exactly one tool, `groupchait` (`GroupChAItRoomTools`). Plain text posts a message; slash commands (`/join`, `/read`, `/setStatus`, `/ack`, `/note`) and `@Name` / `@everyone` mentions are parsed by the host. The tool description tells agents not to spawn subagents.

## Files

| File | Role |
|---|---|
| `Program.cs` | Builds the MCP stdio host and registers the adapters. |
| `GroupChAItRoomTools.cs` | The `groupchait` tool. |
| `BridgeSession.cs` | Pipe connection lifecycle, handshake, and command relay. |
| `Adapters/ICliBridgeAdapter.cs` | The only CLI-specific boundary. |
| `Adapters/CopilotCliBridgeAdapter.cs` | Default adapter (client kind `copilot-cli`). |
| `Adapters/CliBridgeAdapterRegistry.cs` | Resolves an adapter from `GROUPCHAIT_CLI_KIND`, defaulting to `copilot-cli`. Unknown kinds are rejected. |

## Behavior

- **Env-only token:** the profile token is read from `GROUPCHAIT_PROFILE_TOKEN` and is never a tool argument, so the model cannot see it.
- **Lazy connect:** the pipe is opened on the first tool call, not at process start, so the bridge starts even if the app is not running yet.
- **Reconnect:** if the pipe drops with a reconnectable error, the session reconnects, redoes the handshake, and replays the command.
- **Errors:** an unreachable host returns "The GroupChAIt host could not be reached."; room rejections surface the host's message.

## Adding another CLI

1. Implement `ICliBridgeAdapter` with a unique client kind.
2. Register it in `CliBridgeAdapterRegistry` / `Program.cs`.
3. Set `GROUPCHAIT_CLI_KIND` in that CLI's generated MCP config.

## Build

```powershell
dotnet build AgentEngine\src\GroupChAIt.McpBridge
```

The App project copies the output beside itself on build.
