using Quixote.Engine;
using Quixote.Engines.OpenBot;

// Manual spike against a running OpenBot with Local scripts turned on for at least one agent.
// Usage:
//   quixote-spike status
//   quixote-spike agents
//   quixote-spike send <agent id or name> <text> [--wait]
//   quixote-spike pending <agent id or name>

if (args.Length == 0)
{
  Console.Error.WriteLine("Usage: quixote-spike status | agents | send <agent> <text> [--wait] | pending <agent>");
  return 2;
}

using var httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
var locator = new OpenBotAutomationLocator(new OpenBotEngineOptions());
IAgentEngine engine = new OpenBotEngine(httpClient, locator);

try
{
  switch (args[0])
  {
    case "status":
    {
      var status = await engine.GetStatusAsync();
      Console.WriteLine(status.IsAvailable ? $"OpenBot is available ({locator.AutomationDirectory})." : status.Detail);
      return status.IsAvailable ? 0 : 5;
    }

    case "agents":
      foreach (var agent in await engine.ListAgentsAsync())
      {
        Console.WriteLine($"{agent.Id}\t{agent.Name}");
      }

      return 0;

    case "send" when args.Length >= 3:
    {
      var agent = await ResolveAgentAsync(engine, args[1]);
      var wait = args.Contains("--wait");
      var text = string.Join(' ', args.Skip(2).Where(arg => arg != "--wait"));
      var receipt = await engine.SendMessageAsync(agent.Id, AgentMessage.Create(text));
      var delivery = receipt.Deliveries.FirstOrDefault(d => d.RecipientAgentId == agent.Id) ?? receipt.Deliveries.FirstOrDefault();
      Console.WriteLine($"Queued message {receipt.MessageId} (delivery {delivery?.Id ?? "none"}).");
      if (!wait || delivery is null)
      {
        return 0;
      }

      using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(30));
      var state = await engine.WaitForDeliveryAsync(agent.Id, delivery.Id, TimeSpan.FromSeconds(2), timeout.Token);
      Console.WriteLine($"[{state.Status}] {state.Answer ?? state.Error}");
      return state.Status == DeliveryStatus.Completed ? 0 : 1;
    }

    case "pending" when args.Length >= 2:
    {
      var agent = await ResolveAgentAsync(engine, args[1]);
      var pending = await engine.GetPendingAsync(agent.Id);
      Console.WriteLine(
        $"{pending.Prompts.Count} question(s), {pending.Approvals.Count} approval(s), {pending.Handoffs.Count} handoff(s).");
      return 0;
    }

    default:
      Console.Error.WriteLine("Unknown command or missing arguments.");
      return 2;
  }
}
catch (EngineException exception)
{
  Console.Error.WriteLine($"{exception.Kind}: {exception.Message}");
  return exception.Kind == EngineErrorKind.Unavailable ? 5 : 1;
}
catch (OperationCanceledException)
{
  Console.Error.WriteLine("The wait timed out. The agent continues.");
  return 4;
}

static async Task<EngineAgent> ResolveAgentAsync(IAgentEngine engine, string idOrName)
{
  var agents = await engine.ListAgentsAsync();
  var byId = agents.FirstOrDefault(agent => agent.Id == idOrName);
  if (byId is not null)
  {
    return byId;
  }

  var byName = agents.Where(agent => string.Equals(agent.Name, idOrName, StringComparison.OrdinalIgnoreCase)).ToList();
  return byName.Count switch
  {
    1 => byName[0],
    0 => throw new EngineException(EngineErrorKind.NotFound, $"No agent with Local scripts on is named '{idOrName}'."),
    _ => throw new EngineException(EngineErrorKind.InvalidRequest, $"More than one agent is named '{idOrName}'; use its id."),
  };
}
