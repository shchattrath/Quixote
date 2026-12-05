using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Quixote.Host;

namespace Quixote.Tests;

public sealed class LocalAppHostBoundaryTests
{
  [Fact]
  public async Task ApiRequests_RequireTrustedHostAndOrigin()
  {
    var dataDirectory = CreateDataDirectory();
    await using var engine = await FakeAgentEngine.StartAsync();
    await using var host = await LocalAppHostProbe.StartAsync(engine.BaseUrl, dataDirectory);
    using var http = new HttpClient { BaseAddress = new Uri(host.WebUiUrl) };

    var trustedOrigin = host.WebUiUrl.TrimEnd('/');
    using (var request = new HttpRequestMessage(HttpMethod.Get, "/api/mcp/servers"))
    {
      request.Headers.Add("Origin", trustedOrigin);
      Assert.Equal(HttpStatusCode.OK, (await http.SendAsync(request)).StatusCode);
    }

    Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/api/mcp/servers")).StatusCode);
    Assert.Equal(
      HttpStatusCode.OK,
      (await http.PostAsJsonAsync("/api/notes", new { key = "test", content = "trusted" })).StatusCode);

    using (var request = new HttpRequestMessage(HttpMethod.Get, "/api/mcp/servers"))
    {
      request.Headers.Add("Origin", "http://evil.example");
      Assert.Equal(HttpStatusCode.Forbidden, (await http.SendAsync(request)).StatusCode);
    }

    using (var request = new HttpRequestMessage(HttpMethod.Get, "/api/mcp/servers"))
    {
      request.Headers.Host = "evil.example";
      Assert.Equal(HttpStatusCode.Forbidden, (await http.SendAsync(request)).StatusCode);
    }

    using var foreignPost = new HttpRequestMessage(HttpMethod.Post, "/api/notes")
    {
      Content = JsonContent.Create(new { key = "test", content = "foreign" })
    };
    foreignPost.Headers.Add("Origin", "http://evil.example");
    Assert.Equal(HttpStatusCode.Forbidden, (await http.SendAsync(foreignPost)).StatusCode);

    DeleteDirectory(dataDirectory);
  }

  [Fact]
  public async Task ChunkedBody_OverLimit_IsRejected()
  {
    var dataDirectory = CreateDataDirectory();
    await using var engine = await FakeAgentEngine.StartAsync();
    await using var host = await LocalAppHostProbe.StartAsync(engine.BaseUrl, dataDirectory);
    using var http = new HttpClient { BaseAddress = new Uri(host.WebUiUrl) };
    var bytes = JsonSerializer.SerializeToUtf8Bytes(
      new { key = "large", content = new string('x', 40 * 1024) });
    using var request = new HttpRequestMessage(HttpMethod.Post, "/api/notes")
    {
      Content = new UnknownLengthContent(bytes)
    };

    Assert.Null(request.Content.Headers.ContentLength);
    var response = await http.SendAsync(request);

    Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    DeleteDirectory(dataDirectory);
  }

  [Fact]
  public async Task Stop_CancelsBlockedEngineRequest_WithoutInFlightLeak()
  {
    var dataDirectory = CreateDataDirectory();
    await using var engine = await FakeAgentEngine.StartAsync(blockState: true);
    var host = await LocalAppHostProbe.StartAsync(engine.BaseUrl, dataDirectory);
    using var http = new HttpClient
    {
      BaseAddress = new Uri(host.WebUiUrl),
      Timeout = TimeSpan.FromSeconds(10)
    };

    var request = http.GetAsync("/api/state");
    await engine.StateRequestStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

    var errors = await host.DisposeAsync(TimeSpan.FromSeconds(1));

    Assert.Empty(errors);
    try
    {
      await request.WaitAsync(TimeSpan.FromSeconds(2));
    }
    catch (HttpRequestException)
    {
    }
    engine.ReleaseState();
    DeleteDirectory(dataDirectory);
  }

  private static string CreateDataDirectory()
  {
    var path = Path.Combine(
      AppContext.BaseDirectory,
      "local-app-host-tests",
      Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(path);
    return path;
  }

  private static void DeleteDirectory(string path)
  {
    if (Directory.Exists(path))
    {
      Directory.Delete(path, recursive: true);
    }
  }

  private sealed class UnknownLengthContent(byte[] bytes) : HttpContent
  {
    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
      stream.WriteAsync(bytes).AsTask();

    protected override bool TryComputeLength(out long length)
    {
      length = 0;
      return false;
    }
  }

  private sealed class LocalAppHostProbe : IAsyncDisposable
  {
    private readonly object _host;
    private readonly Type _hostType;

    private LocalAppHostProbe(object host)
    {
      _host = host;
      _hostType = host.GetType();
    }

    public string WebUiUrl => (string)_hostType.GetProperty("WebUiUrl")!.GetValue(_host)!;

    public static async Task<LocalAppHostProbe> StartAsync(
      string agentEngineBaseUrl,
      string dataDirectory)
    {
      var assembly = typeof(QuixoteHostSession).Assembly;
      var optionsType = assembly.GetType("Quixote.Host.LocalAppHostOptions", throwOnError: true)!;
      var hostType = assembly.GetType("Quixote.Host.LocalAppHost", throwOnError: true)!;
      var options = optionsType
        .GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
        .Single(constructor => constructor.GetParameters().Length == 5)
        .Invoke([agentEngineBaseUrl, dataDirectory, null, false, null]);
      var host = hostType
        .GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
        .Single()
        .Invoke([options]);
      var start = hostType.GetMethod("StartAsync")!;
      await (Task)start.Invoke(host, [CancellationToken.None])!;
      return new LocalAppHostProbe(host);
    }

    public async Task<IReadOnlyList<Exception>> DisposeAsync(TimeSpan timeout)
    {
      var dispose = _hostType.GetMethod(
        "DisposeAsync",
        BindingFlags.Instance | BindingFlags.Public,
        binder: null,
        [typeof(TimeSpan)],
        modifiers: null)!;
      var task = (Task)dispose.Invoke(_host, [timeout])!;
      await task;
      return (IReadOnlyList<Exception>)task.GetType().GetProperty("Result")!.GetValue(task)!;
    }

    public async ValueTask DisposeAsync()
    {
      await DisposeAsync(TimeSpan.FromSeconds(5));
    }
  }

  private sealed class FakeAgentEngine : IAsyncDisposable
  {
    private readonly bool _blockState;
    private readonly HttpListener _listener = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly List<Task> _requests = [];
    private readonly TaskCompletionSource _releaseState =
      new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task _acceptLoop;

    private FakeAgentEngine(bool blockState, string baseUrl)
    {
      _blockState = blockState;
      BaseUrl = baseUrl;
      _listener.Prefixes.Add(baseUrl);
      _listener.Start();
      _acceptLoop = RunAsync();
    }

    public string BaseUrl { get; }
    public TaskCompletionSource StateRequestStarted { get; } =
      new(TaskCreationOptions.RunContinuationsAsynchronously);

    public static Task<FakeAgentEngine> StartAsync(bool blockState = false)
    {
      using var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
      probe.Start();
      var port = ((IPEndPoint)probe.LocalEndpoint).Port;
      probe.Stop();
      return Task.FromResult(
        new FakeAgentEngine(blockState, $"http://127.0.0.1:{port}/"));
    }

    public void ReleaseState() => _releaseState.TrySetResult();

    public async ValueTask DisposeAsync()
    {
      _stop.Cancel();
      ReleaseState();
      _listener.Close();
      try
      {
        await _acceptLoop;
      }
      catch (ObjectDisposedException)
      {
      }
      await Task.WhenAll(_requests);
      _stop.Dispose();
    }

    private async Task RunAsync()
    {
      while (!_stop.IsCancellationRequested)
      {
        HttpListenerContext context;
        try
        {
          context = await _listener.GetContextAsync();
        }
        catch (Exception error) when (
          error is HttpListenerException or ObjectDisposedException)
        {
          return;
        }
        _requests.Add(HandleAsync(context));
      }
    }

    private async Task HandleAsync(HttpListenerContext context)
    {
      try
      {
        if (_blockState && context.Request.Url!.AbsolutePath == "/api/state")
        {
          StateRequestStarted.TrySetResult();
          await _releaseState.Task;
        }

        var response = context.Request.Url!.AbsolutePath == "/api/mcp/servers"
          ? "[]"
          : """{"hostReady":true,"roster":[],"profiles":[],"acpSessions":[]}""";
        var bytes = Encoding.UTF8.GetBytes(response);
        context.Response.ContentType = "application/json";
        context.Response.ContentLength64 = bytes.Length;
        await context.Response.OutputStream.WriteAsync(bytes);
      }
      catch (Exception error) when (
        error is HttpListenerException or ObjectDisposedException or IOException)
      {
      }
      finally
      {
        try
        {
          context.Response.Close();
        }
        catch (Exception)
        {
        }
      }
    }
  }
}
