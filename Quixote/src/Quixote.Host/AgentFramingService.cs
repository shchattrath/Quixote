using System.Text.Json;
using Quixote.Engine;

namespace Quixote.Host;

internal sealed class AgentFramingService : IDisposable
{
  private readonly IAgentEngine _engine;
  private readonly AtomicJsonFile<FramingFile> _store;
  private FramingFile _data = new(DefaultLeadFraming(), new(StringComparer.Ordinal));

  public AgentFramingService(IAgentEngine engine, string dataDirectory)
  {
    ArgumentNullException.ThrowIfNull(engine);
    ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
    _engine = engine;
    _store = new AtomicJsonFile<FramingFile>(Path.Combine(dataDirectory, "framing.json"));
  }

  public async Task LoadAsync(CancellationToken token)
  {
    try
    {
      var stored = await _store.LoadAsync(token);
      if (stored is not null)
      {
        _data = stored;
      }
    }
    catch (JsonException error)
    {
      throw new InvalidDataException($"Quixote framing file is invalid: {_store.FilePath}", error);
    }
  }

  public AgentFraming Lead => _data.Lead;

  public AgentFraming Get(string engineId, string agentId) =>
    _data.Agents.GetValueOrDefault(Key(engineId, agentId)) ?? DefaultWorkerFraming();

  public Task SetLeadAsync(AgentFraming framing, CancellationToken token)
  {
    Validate(framing);
    return UpdateAsync(data => data.Lead = framing, token);
  }

  public async Task<AgentFraming> SetAsync(
    string engineId,
    string agentId,
    AgentFraming framing,
    CancellationToken token,
    bool applyToEngine = true)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
    Validate(framing);
    await UpdateAsync(data => data.Agents[Key(engineId, agentId)] = framing, token);

    if (applyToEngine &&
        _engine.EngineId == engineId &&
        _engine.Capabilities.HasFlag(EngineCapabilities.PromptOverrides) &&
        _engine is IAgentFramingEngine framingEngine)
    {
      await framingEngine.SetAgentFramingAsync(agentId, framing, token);
    }

    return framing;
  }

  private Task UpdateAsync(Action<FramingFile> update, CancellationToken token) =>
    _store.UpdateAsync(
      () =>
      {
        var next = new FramingFile(
          _data.Lead,
          new Dictionary<string, AgentFraming>(_data.Agents, StringComparer.Ordinal));
        update(next);
        return next;
      },
      next => _data = next,
      token);

  private static void Validate(AgentFraming framing) =>
    ArgumentException.ThrowIfNullOrWhiteSpace(framing.SystemPrompt);

  private static string Key(string engineId, string agentId) => $"{engineId}:{agentId}";

  private static AgentFraming DefaultLeadFraming() => new(
    "You are Quixote, the lead owl. Own the plan, delegate clear work to engine agents, and report outcomes directly to the user.",
    "Lead",
    "Keep prompts concise. Engine agents follow Quixote-owned framing; they do not define the lead's identity.");

  private static AgentFraming DefaultWorkerFraming() => new(
    "You are a focused worker agent coordinated by Quixote, the lead owl. Deliver concrete work, surface risks, and ask only when the answer is needed to proceed.",
    "Worker");

  public void Dispose() => _store.Dispose();

  private sealed class FramingFile
  {
    public FramingFile(AgentFraming lead, Dictionary<string, AgentFraming> agents)
    {
      Lead = lead;
      Agents = agents;
    }

    public AgentFraming Lead { get; set; }
    public Dictionary<string, AgentFraming> Agents { get; }
  }
}
