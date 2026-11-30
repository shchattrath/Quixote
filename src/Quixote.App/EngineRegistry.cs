using Quixote.Engine;
using Quixote.Engines.GroupChAIt;
using Quixote.Engines.OpenBot;

namespace Quixote.App;

internal sealed class EngineRegistry
{
  private readonly HttpClient _httpClient;

  public EngineRegistry(HttpClient httpClient)
  {
    _httpClient = httpClient;
    Active = new OpenBotEngine(
      _httpClient,
      new OpenBotAutomationLocator(new OpenBotEngineOptions()));
    GroupChAItBaseUrl = Environment.GetEnvironmentVariable("QUIXOTE_GROUPCHAIT_BASE_URL")
      ?? "http://127.0.0.1:5178";
  }

  public IAgentEngine Active { get; private set; }
  public string GroupChAItBaseUrl { get; private set; }

  public IAgentEngine Switch(string engineId, string? groupChAItBaseUrl)
  {
    switch (engineId)
    {
      case "openbot":
        Active = new OpenBotEngine(_httpClient, new OpenBotAutomationLocator(new OpenBotEngineOptions()));
        break;
      case "groupchait":
        GroupChAItBaseUrl = string.IsNullOrWhiteSpace(groupChAItBaseUrl)
          ? GroupChAItBaseUrl
          : groupChAItBaseUrl.Trim();
        Active = new GroupChAItEngine(
          _httpClient,
          new GroupChAItEngineOptions { BaseUrl = GroupChAItBaseUrl });
        break;
      default:
        throw new ArgumentException("Unknown engine id.", nameof(engineId));
    }

    return Active;
  }
}
