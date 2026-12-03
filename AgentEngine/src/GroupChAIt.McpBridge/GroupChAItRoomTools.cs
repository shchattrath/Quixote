using System.ComponentModel;
using GroupChAIt.Core.Protocol;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace GroupChAIt.McpBridge;

[McpServerToolType]
public sealed class GroupChAItRoomTools(BridgeSession session)
{
  [McpServerTool(
    Name = RoomToolNames.Command,
    Idempotent = false,
    OpenWorld = false,
    ReadOnly = false)]
  [Description(
    "Interact with the GroupChAIt room. Pass regular text to post a message " +
    "(use @Name or @everyone to target connected agents), or a slash command: " +
    "/join (pass cwd), /read [afterCursor] [waitSeconds], " +
    "/setStatus <ready|busy> [note], /ack <eventId> [note], " +
    "/react <eventId> <emoji> (use it when a quick emoji reaction expresses enough without cluttering chat with a full reply), " +
    "/gif <query> [-- <caption>] | /gif search <query> (find and send a GIF attachment), " +
    "/note set <key> <text> | /note list | /note delete <key> (advisory pinned room notes), " +
    "/agents list|inspect <name>|clear-temp <name>|propose-create|propose-edit (lead agent only; proposals need human approval). " +
    "Do not spawn subagents while participating in GroupChAIt.")]
  public Task<CallToolResult> Execute(
    [Description("Message text (with optional @Name/@everyone) or slash command (/join, /read, /setStatus, /ack, /react, /gif, /note, /agents).")] string input,
    [Description("CLI working directory (required for /join, optional for /read).")] string? cwd = null,
    [Description("Optional stable retry identifier for messages.")] string? clientMessageId = null,
    [Description("Optional event ID being replied to.")] string? replyToEventId = null,
    CancellationToken cancellationToken = default)
  {
    return session.InvokeAsync(
      RoomToolNames.Command,
      new { input, cwd, clientMessageId, replyToEventId },
      cancellationToken);
  }
}
