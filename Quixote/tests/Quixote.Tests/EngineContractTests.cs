using Quixote.Engine;

namespace Quixote.Tests;

public sealed class EngineContractTests
{
  [Fact]
  public void EngineCapabilities_Tier1FlagsAreDistinctPowersOfTwo()
  {
    var flags = new[]
    {
      EngineCapabilities.Messaging,
      EngineCapabilities.DeliveryTracking,
      EngineCapabilities.PromptAnswers,
      EngineCapabilities.Approvals,
      EngineCapabilities.ModelSettings,
      EngineCapabilities.ClearContext,
      EngineCapabilities.PromptOverrides,
      EngineCapabilities.LiveEvents,
      EngineCapabilities.RoomControl,
      EngineCapabilities.AgentLifecycle,
      EngineCapabilities.McpManagement,
      EngineCapabilities.Marketplace,
    };

    var combined = EngineCapabilities.None;
    foreach (var flag in flags)
    {
      Assert.Equal(EngineCapabilities.None, combined & flag);
      combined |= flag;
    }
  }

  [Fact]
  public void AgentCreateRequest_RejectsBlankName_AndTrimsValidName()
  {
    Assert.Throws<ArgumentException>(() => new AgentCreateRequest("   "));

    var framing = new AgentFraming("You are a reviewer.", Role: "worker");
    var request = new AgentCreateRequest("  Reviewer  ", workingDirectory: @"C:\repo", framing: framing);

    Assert.Equal("Reviewer", request.Name);
    Assert.Equal(@"C:\repo", request.WorkingDirectory);
    Assert.Same(framing, request.Framing);
  }
}
