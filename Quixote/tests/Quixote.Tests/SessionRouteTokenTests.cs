using System.Net;
using System.Text;
using Quixote.Host;
using Xunit;

namespace Quixote.Tests;

public sealed class SessionRouteTokenTests
{
  [Theory]
  [InlineData("start")]
  [InlineData("stop")]
  [InlineData("prompt")]
  [InlineData("cancel")]
  [InlineData("config")]
  [InlineData("model")]
  [InlineData("permissions/p1")]
  public async Task UnderTheDesktopAppOnlyItsTokenDrivesTheSession(string route)
  {
    await using var host = await QuixoteHostSession.StartAsync(new QuixoteHostOptions { RequireWebUi = false });
    using var client = new HttpClient { BaseAddress = new Uri(host.WebUiUrl) };
    async Task<HttpStatusCode> Post(string? token)
    {
      using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/session/{route}") { Content = new StringContent("{", Encoding.UTF8, "application/json") };
      if (token is not null) request.Headers.Add("X-Quixote-Ui-Token", token);
      return (await client.SendAsync(request)).StatusCode;
    }

    // A plain browser has no token to send.
    Assert.NotEqual(HttpStatusCode.Forbidden, await Post(null));
    host.SetUiApprovalToken("desktop");
    Assert.Equal(HttpStatusCode.Forbidden, await Post(null));
    Assert.Equal(HttpStatusCode.Forbidden, await Post(host.SessionToken));
    Assert.NotEqual(HttpStatusCode.Forbidden, await Post("desktop"));
  }
}
