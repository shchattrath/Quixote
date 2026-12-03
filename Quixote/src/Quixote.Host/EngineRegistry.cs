using Quixote.Engine;
using Quixote.Engines.GroupChAIt;

namespace Quixote.Host;

internal sealed class EngineRegistry
{
  private readonly HttpClient _httpClient;

  public EngineRegistry(HttpClient httpClient, string groupChAItBaseUrl)
  {
    _httpClient = httpClient;
    GroupChAItBaseUrl = groupChAItBaseUrl;
    Active = new GroupChAItEngine(
      _httpClient,
      new GroupChAItEngineOptions { BaseUrl = GroupChAItBaseUrl });
  }

  public IAgentEngine Active { get; private set; }
  public string GroupChAItBaseUrl { get; private set; }

  public IAgentEngine Switch(string engineId, string? groupChAItBaseUrl)
  {
    if (!string.Equals(engineId, "groupchait", StringComparison.OrdinalIgnoreCase))
    {
      throw new ArgumentException("Quixote uses its embedded AgentEngine.", nameof(engineId));
    }
    return Active;
  }
}
