using System.Diagnostics;
using System.Text;
using System.Text.Json;
using GroupChAIt.Core.Acp;

if (args.Length > 0 && args[0] == "--owner-death-helper")
{
  // Spawns a child + grandchild assigned to ChildProcessJob, prints their PIDs, and waits to be SIGKILLed.
  using var job = new ChildProcessJob();
  var psi = new ProcessStartInfo("/bin/sh")
  {
    RedirectStandardOutput = true,
    UseShellExecute = false,
    CreateNoWindow = true
  };
  psi.ArgumentList.Add("-c");
  psi.ArgumentList.Add("/bin/sleep 60 & echo $!; wait");
  using var child = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start child.");
  var grandchildLine = child.StandardOutput.ReadLine()?.Trim() ?? "";
  if (!job.TryAssign(child))
  {
    throw new InvalidOperationException("TryAssign failed.");
  }

  Console.Out.WriteLine($"{child.Id}|{grandchildLine}");
  Console.Out.Flush();
  Console.In.ReadLine();
  return;
}

// Minimal cross-platform fake Copilot ACP executable for real child-process tests.
var cwd = Directory.GetCurrentDirectory();
File.AppendAllText(Path.Combine(cwd, "args.txt"), string.Join(' ', args) + Environment.NewLine, Encoding.UTF8);

var outputLock = new object();
void Send(string json)
{
  lock (outputLock)
  {
    Console.Out.WriteLine(json);
    Console.Out.Flush();
  }
}

string? heldId = null;
var promptIndex = 0;

string? line;
while ((line = Console.In.ReadLine()) is not null)
{
  if (string.IsNullOrWhiteSpace(line))
  {
    continue;
  }

  using var doc = JsonDocument.Parse(line);
  var root = doc.RootElement;
  var method = root.TryGetProperty("method", out var m) ? m.GetString() : null;
  var idRaw = root.TryGetProperty("id", out var idEl) ? idEl.GetRawText() : null;

  if (method == "initialize" && idRaw is not null)
  {
    Send($"{{\"jsonrpc\":\"2.0\",\"id\":{idRaw},\"result\":{{\"protocolVersion\":1}}}}");
  }
  else if (method == "session/new" && idRaw is not null)
  {
    Send($"{{\"jsonrpc\":\"2.0\",\"id\":{idRaw},\"result\":{{\"sessionId\":\"s-1\"}}}}");
  }
  else if (method == "session/prompt" && idRaw is not null)
  {
    var text = root.GetProperty("params").GetProperty("prompt")[0].GetProperty("text").GetString() ?? "";
    promptIndex++;
    File.WriteAllText(Path.Combine(cwd, $"prompt-{promptIndex}.txt"), text, Encoding.UTF8);
    if (text.StartsWith("hold", StringComparison.Ordinal))
    {
      heldId = idRaw;
      continue;
    }

    var chunk = JsonSerializer.Serialize("echo: " + text);
    Send($"{{\"jsonrpc\":\"2.0\",\"method\":\"session/update\",\"params\":{{\"sessionId\":\"s-1\",\"update\":{{\"sessionUpdate\":\"agent_message_chunk\",\"content\":{{\"type\":\"text\",\"text\":{chunk}}}}}}}}}");
    Send($"{{\"jsonrpc\":\"2.0\",\"id\":{idRaw},\"result\":{{\"stopReason\":\"end_turn\"}}}}");
  }
  else if (method == "session/cancel" && heldId is not null)
  {
    Send($"{{\"jsonrpc\":\"2.0\",\"id\":{heldId},\"result\":{{\"stopReason\":\"cancelled\"}}}}");
    heldId = null;
  }
}
