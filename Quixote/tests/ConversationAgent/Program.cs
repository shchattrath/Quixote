using System.Text.Json;
using ModelContextProtocol.Client;

// Only the CLI is scripted. Use the bridge, profile and workspace supplied by Quixote.
var configPath = args[Array.IndexOf(args, "--additional-mcp-config") + 1].TrimStart('@');
using var config = JsonDocument.Parse(File.ReadAllText(configPath));
var server = config.RootElement.GetProperty("mcpServers").GetProperty("groupchait");
await using var bridge = await McpClient.CreateAsync(new StdioClientTransport(new()
{
  Command = server.GetProperty("command").GetString()!,
  Arguments = server.GetProperty("args").Deserialize<string[]>(),
  EnvironmentVariables = server.GetProperty("env").Deserialize<Dictionary<string, string?>>()
}));

const string sessionId = "conversation";
var seen = new HashSet<string>();
var joined = false;
var file = "";
while (Console.ReadLine() is { } line)
{
  var request = JsonSerializer.Deserialize<JsonElement>(line);
  var id = request.GetProperty("id");
  switch (request.GetProperty("method").GetString())
  {
    case "initialize":
      Send(new { jsonrpc = "2.0", id, result = new { protocolVersion = 1 } });
      break;
    case "session/new":
      Send(new { jsonrpc = "2.0", id, result = new { sessionId } });
      break;
    case "session/prompt":
      var parameters = request.GetProperty("params");
      if (parameters.GetProperty("sessionId").GetString() != sessionId)
        throw new InvalidOperationException("Unexpected session");
      SessionEvent("assistant.turn_start");
      var prompt = parameters.GetProperty("prompt")[0].GetProperty("text").GetString()!;
      if (!joined && prompt.Contains("/join"))
      {
        await Tool("/join");
        joined = true;
      }
      if (joined && prompt.Contains("/read"))
        await Respond();
      SessionEvent("session.idle");
      Send(new { jsonrpc = "2.0", id, result = new { stopReason = "end_turn" } });
      break;
  }
}

async Task Respond()
{
  var read = await Tool("/read");
  foreach (var item in read.GetProperty("events").EnumerateArray().Concat(read.GetProperty("pending").EnumerateArray()))
  {
    var eventId = item.GetProperty("eventId").GetString()!;
    if (item.GetProperty("kind").GetString() != "message" ||
        item.GetProperty("authorProfileId").ValueKind == JsonValueKind.String || !seen.Add(eventId))
      continue;

    var body = item.GetProperty("body").GetString()!;
    string answer;
    if (body.StartsWith("Remember "))
    {
      file = body["Remember ".Length..];
      answer = $"I'll remember {file}.";
    }
    else if (body == "Read it" && Permission("Read", file))
      answer = "The deadline is Friday.";
    else if (body == "Change it to Monday" && !Permission("Edit", file))
      answer = "Edit denied. Nothing changed.";
    else if (body == "What did we leave unchanged?")
      answer = $"{file} still says Friday.";
    else
      throw new InvalidOperationException("Unexpected message or permission decision");

    var split = answer.IndexOf(' ');
    foreach (var text in new[] { answer[..split], answer[split..] })
      Update(new { sessionUpdate = "agent_message_chunk", content = new { type = "text", text } });
    await Tool(answer, eventId);
    await Tool($"/ack {eventId}");
  }
}

bool Permission(string action, string path)
{
  var toolCallId = $"tool-{seen.Count}";
  var title = $"{action} {path}";
  var toolCall = new { sessionUpdate = "tool_call", toolCallId, title, status = "pending", rawInput = path };
  Update(toolCall);
  var id = $"permission-{seen.Count}";
  var options = new[]
  {
    new { optionId = "yes", kind = "allow_once", name = "Allow" },
    new { optionId = "no", kind = "reject_once", name = "Deny" }
  };
  Send(new { jsonrpc = "2.0", id, method = "session/request_permission", @params = new { sessionId, toolCall, options } });
  var response = JsonSerializer.Deserialize<JsonElement>(Console.ReadLine()!);
  var outcome = response.GetProperty("result").GetProperty("outcome");
  if (response.GetProperty("id").GetString() != id || outcome.GetProperty("outcome").GetString() != "selected")
    throw new InvalidOperationException("Missing permission decision");
  var allowed = outcome.GetProperty("optionId").GetString() switch
  {
    "yes" => true,
    "no" => false,
    _ => throw new InvalidOperationException("Unknown option")
  };
  Update(new { sessionUpdate = "tool_call_update", toolCallId, status = allowed ? "completed" : "failed" });
  return allowed;
}

async Task<JsonElement> Tool(string input, string? replyToEventId = null)
{
  var result = await bridge.CallToolAsync("groupchait", new Dictionary<string, object?>
  {
    ["input"] = input, ["cwd"] = Environment.CurrentDirectory, ["replyToEventId"] = replyToEventId
  });
  if (result.IsError == true) throw new InvalidOperationException("Bridge rejected tool call");
  return result.StructuredContent!.Value.GetProperty("result");
}

static void SessionEvent(string type) =>
  Send(new { jsonrpc = "2.0", method = "github.com/copilot/sessionEvent", @params = new { sessionId, type } });

static void Update(object update) =>
  Send(new { jsonrpc = "2.0", method = "session/update", @params = new { sessionId, update } });

static void Send(object message) => Console.WriteLine(JsonSerializer.Serialize(message));
