using System.Text.Json;
using Quixote.Engine;

namespace Quixote.App;

internal sealed class AgentFramingService
{
  private readonly EngineRegistry _engines;
  private readonly GitHubIdentityService _githubIdentity;
  private readonly string _filePath;
  private readonly SemaphoreSlim _gate = new(1, 1);
  private FramingFile _data = new(DefaultLeadFraming(), new(StringComparer.Ordinal));

  public AgentFramingService(
    EngineRegistry engines,
    GitHubIdentityService githubIdentity)
  {
    _engines = engines;
    _githubIdentity = githubIdentity;
    _filePath = Path.Combine(
      Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
      "Quixote",
      "framing.json");
  }

  public async Task LoadAsync(CancellationToken token)
  {
    if (!File.Exists(_filePath))
    {
      return;
    }

    try
    {
      await using var stream = File.OpenRead(_filePath);
      var stored = await JsonSerializer.DeserializeAsync<FramingFile>(
        stream,
        new JsonSerializerOptions(JsonSerializerDefaults.Web),
        token);
      if (stored is not null)
      {
        _data = stored;
      }
    }
    catch (JsonException error)
    {
      throw new InvalidDataException($"Quixote framing file is invalid: {_filePath}", error);
    }
  }

  public AgentFraming Lead => _githubIdentity.ApplyToFraming(_data.Lead);

  public AgentFraming Get(string engineId, string agentId) =>
    _githubIdentity.ApplyToFraming(
      _data.Agents.GetValueOrDefault(Key(engineId, agentId)) ?? DefaultWorkerFraming());

  public Task SetLeadAsync(AgentFraming framing, CancellationToken token)
  {
    framing = _githubIdentity.RemoveFromFraming(framing);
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
    framing = _githubIdentity.RemoveFromFraming(framing);
    Validate(framing);
    await UpdateAsync(data => data.Agents[Key(engineId, agentId)] = framing, token);

    var engine = _engines.Active;
    if (applyToEngine &&
        engine.EngineId == engineId &&
        engine.Capabilities.HasFlag(EngineCapabilities.PromptOverrides) &&
        engine is IAgentFramingEngine framingEngine)
    {
      await framingEngine.SetAgentFramingAsync(agentId, framing, token);
    }

    return framing;
  }

  public async Task ApplyToEngineAsync(IAgentEngine engine, CancellationToken token)
  {
    if (!engine.Capabilities.HasFlag(EngineCapabilities.PromptOverrides) ||
        engine is not IAgentFramingEngine framingEngine)
    {
      return;
    }

    foreach (var pair in _data.Agents.Where(pair => pair.Key.StartsWith(engine.EngineId + ":", StringComparison.Ordinal)))
    {
      var agentId = pair.Key[(engine.EngineId.Length + 1)..];
      await framingEngine.SetAgentFramingAsync(
        agentId,
        Get(engine.EngineId, agentId),
        token);
    }
  }

  private async Task UpdateAsync(Action<FramingFile> update, CancellationToken token)
  {
    Validate(token);
    await _gate.WaitAsync(token);
    try
    {
      var next = new FramingFile(
        _data.Lead,
        new Dictionary<string, AgentFraming>(_data.Agents, StringComparer.Ordinal));
      update(next);
      var directory = Path.GetDirectoryName(_filePath)!;
      Directory.CreateDirectory(directory);
      var tempPath = _filePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
      try
      {
        await using (var stream = new FileStream(
          tempPath,
          FileMode.CreateNew,
          FileAccess.Write,
          FileShare.None,
          16 * 1024,
          FileOptions.Asynchronous | FileOptions.WriteThrough))
        {
          await JsonSerializer.SerializeAsync(
            stream,
            next,
            new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true },
            token);
        }
        File.Move(tempPath, _filePath, overwrite: true);
        _data = next;
      }
      finally
      {
        if (File.Exists(tempPath))
        {
          File.Delete(tempPath);
        }
      }
    }
    finally
    {
      _gate.Release();
    }
  }

  private static void Validate(AgentFraming framing) =>
    ArgumentException.ThrowIfNullOrWhiteSpace(framing.SystemPrompt);

  private static void Validate(CancellationToken token) => token.ThrowIfCancellationRequested();

  private static string Key(string engineId, string agentId) => $"{engineId}:{agentId}";

  private static AgentFraming DefaultLeadFraming() => new(
    "You are Quixote, the lead owl. Own the plan, delegate clear work to engine agents, and report outcomes directly to the user.",
    "Lead",
    "Keep prompts concise. Engine agents follow Quixote-owned framing; they do not define the lead's identity.");

  private static AgentFraming DefaultWorkerFraming() => new(
    "You are a focused worker agent coordinated by Quixote, the lead owl. Deliver concrete work, surface risks, and ask only when the answer is needed to proceed.",
    "Worker");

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
