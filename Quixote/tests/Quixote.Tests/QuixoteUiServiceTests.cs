using System.Net;
using System.Net.Http.Json;
using Quixote.Engines.GroupChAIt;
using Quixote.Host;

namespace Quixote.Tests;

public sealed class QuixoteUiServiceTests
{
  [Fact]
  public async Task TrimMessages_PrunesDeliveryStatesForEvictedMessages()
  {
    var tempDir = Path.Combine(Path.GetTempPath(), "quixote-c3-test-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(tempDir);
    try
    {
      using var http = new HttpClient(new StubGroupChAItHandler());
      var engine = new GroupChAItEngine(http, new GroupChAItEngineOptions { BaseUrl = "http://127.0.0.1:49999" });
      using var framing = new AgentFramingService(engine, tempDir);
      using var notes = new RoomNotesService(tempDir);
      var service = new QuixoteUiService(engine, "http://127.0.0.1:49999", framing, notes);

      for (var i = 0; i < 200; i++)
      {
        await service.SendAsync("agent-1", $"msg-{i}", CancellationToken.None);
      }
      var beforeEviction = await service.GetStateAsync(CancellationToken.None);
      Assert.Equal(200, beforeEviction.Messages.Count);
      Assert.Equal(200, beforeEviction.DeliveryStates.Count);

      for (var i = 200; i < 205; i++)
      {
        await service.SendAsync("agent-1", $"msg-{i}", CancellationToken.None);
      }
      var afterEviction = await service.GetStateAsync(CancellationToken.None);
      Assert.Equal(200, afterEviction.Messages.Count);
      Assert.Equal(200, afterEviction.DeliveryStates.Count);

      var retainedDeliveryIds = afterEviction.Messages
        .SelectMany(message => message.Deliveries)
        .Select(receipt => receipt.Id)
        .ToHashSet(StringComparer.Ordinal);
      Assert.All(
        afterEviction.DeliveryStates,
        state => Assert.Contains(state.Id, retainedDeliveryIds));
    }
    finally
    {
      if (Directory.Exists(tempDir))
      {
        Directory.Delete(tempDir, recursive: true);
      }
    }
  }

  private sealed class StubGroupChAItHandler : HttpMessageHandler
  {
    private int _sequence;

    protected override Task<HttpResponseMessage> SendAsync(
      HttpRequestMessage request,
      CancellationToken cancellationToken)
    {
      var path = request.RequestUri?.AbsolutePath ?? string.Empty;
      object payload = path switch
      {
        "/api/state" => new
        {
          hostReady = true,
          roster = new[] { new { profileId = "agent-1", name = "Agent 1" } }
        },
        "/api/profiles" => new { profiles = Array.Empty<object>() },
        "/api/room/control" => new { mode = "open", activeAgentId = (string?)null, queue = Array.Empty<object>() },
        "/api/room/send" => new { eventId = $"evt-{Interlocked.Increment(ref _sequence):D4}" },
        var p when p.Contains("/deliveries/", StringComparison.Ordinal) => new
        {
          delivered = true,
          acknowledged = true,
          answer = "ok"
        },
        _ => new { permissions = Array.Empty<object>() }
      };

      return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
      {
        Content = JsonContent.Create(payload)
      });
    }
  }
}
