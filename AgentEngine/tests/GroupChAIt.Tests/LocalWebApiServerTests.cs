using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using GroupChAIt.Core.Acp;
using GroupChAIt.Core.Connections;
using GroupChAIt.Core.Profiles;
using GroupChAIt.Core.Rooms;
using GroupChAIt.Core.Transport;
using GroupChAIt.Core.Web;

namespace GroupChAIt.Tests;

public sealed class LocalWebApiServerTests : IAsyncLifetime
{
  private readonly string _root = Path.Combine(
    Path.GetTempPath(),
    "groupchait-web-" + Guid.NewGuid().ToString("N"));
  private readonly ProfileConnectionRegistry _connections = new();
  private readonly RoomEventNotifier _notifier = new();
  private SqliteProfileRepository _profiles = null!;
  private SqliteRoomRepository _rooms = null!;
  private RoomSignalWriter _signals = null!;
  private LocalWebApiServer _server = null!;
  private HttpClient _http = null!;
  private McpServerManager _mcp = null!;
  private CopilotConnectionConfigWriter _configWriter = null!;
  private string _openedFolder = "";

  public async Task InitializeAsync()
  {
    Directory.CreateDirectory(Path.Combine(_root, "wwwroot", "assets"));
    File.WriteAllText(Path.Combine(_root, "wwwroot", "index.html"), "<html>spa</html>");
    File.WriteAllText(Path.Combine(_root, "wwwroot", "assets", "app.js"), "console.log(1)");
    File.WriteAllText(Path.Combine(_root, "secret.txt"), "secret");

    var db = Path.Combine(_root, "room.db");
    _profiles = new SqliteProfileRepository(db);
    _rooms = new SqliteRoomRepository(db);
    await _profiles.InitializeAsync();
    await _rooms.InitializeAsync();
    _signals = new RoomSignalWriter(Path.Combine(_root, "signals"));

    _configWriter = new CopilotConnectionConfigWriter(Path.Combine(_root, "configs"));
    _mcp = new McpServerManager(Path.Combine(_root, "mcp-servers.json"), _configWriter);
    _server = new LocalWebApiServer(new LocalWebApiOptions(
      Path.Combine(_root, "wwwroot"),
      _profiles,
      _rooms,
      _connections,
      _notifier,
      _signals,
      _configWriter,
      Path.Combine(_root, "bridge.exe"),
      "test-pipe",
      db,
      Path.Combine(_root, "extension.mjs"),
      OpenFolder: folder =>
      {
        _openedFolder = folder;
        return Task.CompletedTask;
      },
      McpServers: _mcp));
    _server.Start();
    _http = new HttpClient { BaseAddress = new Uri(_server.BaseUrl!) };
  }

  public async Task DisposeAsync()
  {
    _http.Dispose();
    await _server.DisposeAsync();
    Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    try
    {
      Directory.Delete(_root, true);
    }
    catch (IOException)
    {
    }
  }

  [Fact]
  public async Task ServesStaticFilesWithSpaFallbackAndBlocksTraversal()
  {
    var index = await _http.GetAsync("/rooms/42");
    Assert.Equal("<html>spa</html>", await index.Content.ReadAsStringAsync());
    Assert.Equal("text/html", index.Content.Headers.ContentType!.MediaType);

    var js = await _http.GetAsync("/assets/app.js");
    Assert.Equal("text/javascript", js.Content.Headers.ContentType!.MediaType);
    Assert.Equal(HttpStatusCode.NotFound, (await _http.GetAsync("/assets/missing.js")).StatusCode);

    var traversal = await _http.GetAsync("/%2e%2e/secret.txt");
    Assert.NotEqual("secret", await traversal.Content.ReadAsStringAsync());
    var encodedSlash = await _http.GetAsync("/..%5Csecret.txt");
    Assert.NotEqual("secret", await encodedSlash.Content.ReadAsStringAsync());
  }

  [Fact]
  public async Task RejectsForeignHostAndOrigin()
  {
    using var request = new HttpRequestMessage(HttpMethod.Post, "/api/room/pause");
    request.Headers.Add("Origin", "http://evil.example");
    request.Content = JsonContent.Create(new { roomPaused = true });
    Assert.Equal(HttpStatusCode.Forbidden, (await _http.SendAsync(request)).StatusCode);
  }

  [Fact]
  public async Task StateReportsHostAndEmptyRoom()
  {
    var state = await GetJsonAsync("/api/state");
    Assert.True(state.GetProperty("hostReady").GetBoolean());
    Assert.Equal("test-pipe", state.GetProperty("pipeName").GetString());
    Assert.False(state.GetProperty("doorbellInstalled").GetBoolean());
    Assert.False(state.GetProperty("roomPaused").GetBoolean());
    Assert.Equal(0, state.GetProperty("profiles").GetArrayLength());
    Assert.Equal(0, state.GetProperty("events").GetArrayLength());
    Assert.Equal(0, state.GetProperty("notes").GetArrayLength());
  }

  [Fact]
  public async Task ProfileCrudNeverLeaksRawToken()
  {
    var create = await _http.PostAsJsonAsync(
      "/api/profiles",
      new { displayName = "Ada", accent = "#112233", personalityPrompt = "Be kind." });
    Assert.Equal(HttpStatusCode.Created, create.StatusCode);
    var createdText = await create.Content.ReadAsStringAsync();
    var created = JsonDocument.Parse(createdText).RootElement;
    var id = created.GetProperty("profile").GetProperty("id").GetString()!;
    Assert.True(created.GetProperty("connection").GetProperty("configExists").GetBoolean());

    var configPath = Path.Combine(_root, "configs", id + ".json");
    var token = ReadToken(configPath);
    Assert.DoesNotContain(token, createdText);

    var duplicate = await _http.PostAsJsonAsync(
      "/api/profiles",
      new { displayName = "ada", accent = "#112233", personalityPrompt = "x" });
    Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
    var invalid = await _http.PostAsJsonAsync(
      "/api/profiles",
      new { displayName = "", accent = "nope", personalityPrompt = "" });
    Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);

    var configText = await _http.GetStringAsync($"/api/profiles/{id}/config");
    Assert.DoesNotContain(token, configText);
    var config = JsonDocument.Parse(configText).RootElement;
    Assert.True(config.GetProperty("exists").GetBoolean());
    Assert.Contains("<redacted>", config.GetProperty("redactedJson").GetString());
    Assert.EndsWith(
      " --allow-tool \"groupchait\"",
      config.GetProperty("allowToolCommand").GetString());

    var stateText = await _http.GetStringAsync("/api/state");
    Assert.DoesNotContain(token, stateText);
    Assert.Equal(1, JsonDocument.Parse(stateText).RootElement.GetProperty("profiles").GetArrayLength());

    var put = await _http.PutAsJsonAsync(
      $"/api/profiles/{id}",
      new { displayName = "AdaL", accent = "#445566", personalityPrompt = "Be brief." });
    Assert.Equal(HttpStatusCode.OK, put.StatusCode);
    Assert.Equal(
      "AdaL",
      (await put.Content.ReadFromJsonAsync<JsonElement>())
        .GetProperty("profile").GetProperty("displayName").GetString());

    var regenerate = await _http.PostAsync($"/api/profiles/{id}/regenerate", null);
    var regenerateText = await regenerate.Content.ReadAsStringAsync();
    var newToken = ReadToken(configPath);
    Assert.NotEqual(token, newToken);
    Assert.DoesNotContain(newToken, regenerateText);

    Assert.Equal(HttpStatusCode.OK, (await _http.DeleteAsync($"/api/profiles/{id}")).StatusCode);
    Assert.False(File.Exists(configPath));
    Assert.Equal(HttpStatusCode.NotFound, (await _http.DeleteAsync($"/api/profiles/{id}")).StatusCode);
    Assert.Equal(
      HttpStatusCode.NotFound,
      (await _http.PutAsJsonAsync(
        $"/api/profiles/{id}",
        new { displayName = "Xavier", accent = "#445566", personalityPrompt = "p" })).StatusCode);
  }

  [Fact]
  public async Task ProfileSettings_PersistAndRejectInvalidReasoningEffort()
  {
    var create = await _http.PostAsJsonAsync(
      "/api/profiles",
      new { displayName = "Ada", accent = "#112233", personalityPrompt = "Be kind." });
    var created = await create.Content.ReadFromJsonAsync<JsonElement>();
    var id = created.GetProperty("profile").GetProperty("id").GetString()!;

    var settings = await _http.PutAsJsonAsync(
      $"/api/profiles/{id}/settings",
      new { model = "gpt-5.6-sol", reasoningEffort = "high" });

    Assert.Equal(HttpStatusCode.OK, settings.StatusCode);
    var value = await settings.Content.ReadFromJsonAsync<JsonElement>();
    Assert.Equal("copilot", value.GetProperty("provider").GetString());
    Assert.Equal("gpt-5.6-sol", value.GetProperty("model").GetString());
    var state = await GetJsonAsync("/api/state");
    var profile = state.GetProperty("profiles").EnumerateArray().Single();
    Assert.Equal("gpt-5.6-sol", profile.GetProperty("model").GetString());
    Assert.Equal("high", profile.GetProperty("reasoningEffort").GetString());

    var invalid = await _http.PutAsJsonAsync(
      $"/api/profiles/{id}/settings",
      new { model = "auto", reasoningEffort = "turbo" });
    Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
  }

  [Fact]
  public async Task SendToDisconnectedProfileQueuesMessageBeforeWakeFailure()
  {
    var create = await _http.PostAsJsonAsync(
      "/api/profiles",
      new
      {
        displayName = "Ada",
        accent = "#112233",
        personalityPrompt = "Be kind.",
        workingDirectory = _root,
      });
    var profile = await create.Content.ReadFromJsonAsync<JsonElement>();
    var profileId = profile.GetProperty("profile").GetProperty("id").GetString()!;
    var failingWake = new FailingWakeTarget();
    using var coordinator = new RoomWakeCoordinator(
      _signals,
      _connections,
      failingWake,
      () => TimeSpan.Zero);

    var sent = await PostJsonAsync(
      "/api/room/send",
      new
      {
        body = "hello while sleeping",
        clientMessageId = "cold-start-message",
        targetProfileIds = new[] { profileId },
      });

    var eventId = sent.GetProperty("eventId").GetString()!;
    Assert.Equal(
      [profileId],
      sent.GetProperty("targetProfileIds").EnumerateArray().Select(item => item.GetString()));
    var delivery = await GetJsonAsync(
      $"/api/deliveries/{eventId}?agentId={Uri.EscapeDataString(profileId)}");
    Assert.False(delivery.GetProperty("delivered").GetBoolean());
    Assert.False(delivery.GetProperty("acknowledged").GetBoolean());
    Assert.Equal(JsonValueKind.Null, delivery.GetProperty("answer").ValueKind);

    var replay = await PostJsonAsync(
      "/api/room/send",
      new
      {
        body = "hello while sleeping",
        clientMessageId = "cold-start-message",
        targetProfileIds = new[] { profileId },
      });
    Assert.True(replay.GetProperty("duplicate").GetBoolean());
    Assert.Equal(eventId, replay.GetProperty("eventId").GetString());
    await Task.Delay(100);
    Assert.Equal([profileId], failingWake.WakeAttempts);

    var reopened = new SqliteRoomRepository(Path.Combine(_root, "room.db"));
    await reopened.InitializeAsync();
    var persisted = await reopened.GetDeliveryAsync(eventId, profileId);
    Assert.NotNull(persisted);
    Assert.False(persisted!.Delivered);
    Assert.False(persisted.Acknowledged);
  }

  [Fact]
  public async Task AssistantIsProtectedAndExplicitDeliveryNeverBroadcasts()
  {
    var assistant = await _profiles.EnsureAssistantAsync(_root, CancellationToken.None);
    var id = assistant!.Profile.Id;
    await Assert.ThrowsAsync<ProfileValidationException>(() => _profiles.DeleteAsync(id));
    var result = await PostJsonAsync(
      "/api/room/send",
      new { body = "hi @everyone", clientMessageId = "first", targetProfileIds = new[] { id } });
    Assert.Equal([id], result.GetProperty("targetProfileIds").EnumerateArray().Select(item => item.GetString()));
    Assert.False(result.GetProperty("isBroadcast").GetBoolean());
    Assert.False(ReadSignal().GetProperty("isBroadcast").GetBoolean());
  }

  [Fact]
  public async Task SendParsesMentionsAndFlagsBroadcast()
  {
    var ada = await JoinAsync("Ada");
    var bo = await JoinAsync("Bo");

    var direct = await PostJsonAsync(
      "/api/room/send",
      new { body = "hi @ada", clientMessageId = "mention-direct" });
    Assert.Equal([ada], direct.GetProperty("targetProfileIds").EnumerateArray().Select(e => e.GetString()));
    Assert.False(direct.GetProperty("isBroadcast").GetBoolean());
    Assert.False(ReadSignal().GetProperty("isBroadcast").GetBoolean());

    var everyone = await PostJsonAsync(
      "/api/room/send",
      new { body = "hey @everyone", clientMessageId = "mention-everyone" });
    Assert.Equal(2, everyone.GetProperty("targetProfileIds").GetArrayLength());
    Assert.True(everyone.GetProperty("isBroadcast").GetBoolean());
    Assert.True(ReadSignal().GetProperty("isBroadcast").GetBoolean());

    var explicitTarget = await PostJsonAsync(
      "/api/room/send",
      new
      {
        body = "just you",
        clientMessageId = "explicit-target",
        targetProfileIds = new[] { bo }
      });
    Assert.Equal([bo], explicitTarget.GetProperty("targetProfileIds").EnumerateArray().Select(e => e.GetString()));

    var room = await PostJsonAsync(
      "/api/room/send",
      new { body = "anyone?", clientMessageId = "room-message" });
    Assert.True(room.GetProperty("isBroadcast").GetBoolean());

    var bad = await _http.PostAsJsonAsync(
      "/api/room/send",
      new { body = "x", targetProfileIds = new[] { "nope" } });
    Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);

    var state = await GetJsonAsync("/api/state");
    Assert.Equal(4, state.GetProperty("events").GetArrayLength());
    Assert.Equal(2, state.GetProperty("roster").GetArrayLength());
  }

  [Fact]
  public async Task SendSupportsServerIdempotencyUpTo128Characters()
  {
    var ada = await JoinAsync("Ada");
    var id = new string('a', 128);
    var first = await PostJsonAsync(
      "/api/room/send",
      new { body = "run tests", clientMessageId = id, targetProfileIds = new[] { ada } });
    var retry = await PostJsonAsync(
      "/api/room/send",
      new { body = "run tests", clientMessageId = id, targetProfileIds = new[] { ada } });

    Assert.False(first.GetProperty("duplicate").GetBoolean());
    Assert.True(retry.GetProperty("duplicate").GetBoolean());
    Assert.Equal(first.GetProperty("eventId").GetString(), retry.GetProperty("eventId").GetString());
    Assert.Single((await GetJsonAsync("/api/state")).GetProperty("events").EnumerateArray());

    var conflict = await _http.PostAsJsonAsync(
      "/api/room/send",
      new { body = "different", clientMessageId = id, targetProfileIds = new[] { ada } });
    Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
    var tooLong = await _http.PostAsJsonAsync(
      "/api/room/send",
      new { body = "run", clientMessageId = id + "b", targetProfileIds = new[] { ada } });
    Assert.Equal(HttpStatusCode.BadRequest, tooLong.StatusCode);
    var blank = await _http.PostAsJsonAsync(
      "/api/room/send",
      new { body = "run", clientMessageId = " ", targetProfileIds = new[] { ada } });
    Assert.Equal(HttpStatusCode.BadRequest, blank.StatusCode);
  }

  [Fact]
  public async Task FramingPersistsAndPerMessageOverrideIsTyped()
  {
    var ada = await JoinAsync("Ada");
    var framing = await _http.PutAsJsonAsync(
      $"/api/profiles/{ada}/framing",
      new
      {
        systemPrompt = "Quixote owns this prompt.",
        role = "Reviewer",
        instructions = "Test first."
      });
    Assert.Equal(HttpStatusCode.OK, framing.StatusCode);

    var persisted = await PostJsonAsync(
      "/api/room/send",
      new { body = "review", clientMessageId = "persistent", targetProfileIds = new[] { ada } });
    var overridden = await PostJsonAsync(
      "/api/room/send",
      new
      {
        body = "review one file",
        clientMessageId = "override",
        targetProfileIds = new[] { ada },
        framing = new
        {
          systemPrompt = "One-message prompt.",
          role = "Coder",
          instructions = "Small diff."
        }
      });

    var state = await GetJsonAsync("/api/state");
    var events = state.GetProperty("events").EnumerateArray().ToArray();
    Assert.Equal("Quixote owns this prompt.",
      events[0].GetProperty("framing").GetProperty("systemPrompt").GetString());
    Assert.Equal("One-message prompt.",
      events[1].GetProperty("framing").GetProperty("systemPrompt").GetString());
    Assert.All(events, item => Assert.DoesNotContain("Quixote owns", item.GetProperty("body").GetString()));

    var reopened = new SqliteProfileRepository(Path.Combine(_root, "room.db"));
    await reopened.InitializeAsync();
    var persistedProfile = (await reopened.ListAsync()).Single(profile => profile.Id == ada);
    Assert.Equal("Quixote owns this prompt.", persistedProfile.QuixoteFraming?.SystemPrompt);
  }

  [Fact]
  public async Task DeliveryLookupIsStableAndIncludesLatestReply()
  {
    var ada = await JoinAsync("Ada");
    var sent = await PostJsonAsync(
      "/api/room/send",
      new { body = "run", clientMessageId = "delivery-1", targetProfileIds = new[] { ada } });
    var deliveryId = sent.GetProperty("eventId").GetString()!;
    var read = await _rooms.ReadAsync(ada, 0, 50);
    await _rooms.AcknowledgeAsync(deliveryId, ada, "done");
    await _rooms.SendAsync(new RoomSendInput(
      "answer-1",
      "agent",
      ada,
      "Ada",
      "#123456",
      @"C:\work",
      RoomEventKinds.Message,
      "Tests pass.",
      deliveryId,
      []));

    var delivery = await GetJsonAsync(
      $"/api/deliveries/{deliveryId}?agentId={Uri.EscapeDataString(ada)}");
    Assert.True(delivery.GetProperty("delivered").GetBoolean());
    Assert.True(delivery.GetProperty("acknowledged").GetBoolean());
    Assert.Equal("Tests pass.", delivery.GetProperty("answer").GetString());
  }

  [Fact]
  public async Task ReactTogglesHumanReactionWithoutWakingAgents()
  {
    await JoinAsync("Ada");
    var sent = await PostJsonAsync(
      "/api/room/send",
      new { body = "hi @ada", clientMessageId = "reaction-target" });
    var eventId = sent.GetProperty("eventId").GetString();
    var signalBefore = File.ReadAllText(_signals.SignalPath);

    var added = await PostJsonAsync("/api/room/react", new { eventId, emoji = "👍" });
    Assert.True(added.GetProperty("added").GetBoolean());
    var state = await GetJsonAsync("/api/state");
    Assert.Equal(
      "👍",
      state.GetProperty("events")[0].GetProperty("reactions")[0].GetProperty("emoji").GetString());

    var removed = await PostJsonAsync("/api/room/react", new { eventId, emoji = "👍" });
    Assert.False(removed.GetProperty("added").GetBoolean());
    Assert.Equal(signalBefore, File.ReadAllText(_signals.SignalPath));

    Assert.Equal(
      HttpStatusCode.NotFound,
      (await _http.PostAsJsonAsync("/api/room/react", new { eventId = "nope", emoji = "👍" })).StatusCode);
    Assert.Equal(
      HttpStatusCode.BadRequest,
      (await _http.PostAsJsonAsync("/api/room/react", new { eventId, emoji = "a b" })).StatusCode);
  }

  [Fact]
  public async Task NotesCanBeSetAndDeleted()
  {
    await PostJsonAsync("/api/room/notes", new { key = "plan", content = "ship it" });
    var state = await GetJsonAsync("/api/state");
    Assert.Equal("ship it", state.GetProperty("notes")[0].GetProperty("content").GetString());
    Assert.Equal("You", state.GetProperty("notes")[0].GetProperty("authorName").GetString());

    Assert.Equal(
      HttpStatusCode.BadRequest,
      (await _http.PostAsJsonAsync("/api/room/notes", new { key = "bad key", content = "x" })).StatusCode);
    Assert.Equal(HttpStatusCode.OK, (await _http.DeleteAsync("/api/room/notes/plan")).StatusCode);
    Assert.Equal(HttpStatusCode.NotFound, (await _http.DeleteAsync("/api/room/notes/plan")).StatusCode);
  }

  [Fact]
  public async Task PauseUpdatesSignalFile()
  {
    await PostJsonAsync("/api/room/pause", new { roomPaused = true, pausedProfileIds = new[] { "abc" } });
    var signal = ReadSignal();
    Assert.True(signal.GetProperty("roomPaused").GetBoolean());
    Assert.Equal("abc", signal.GetProperty("pausedProfileIds")[0].GetString());
    Assert.True((await GetJsonAsync("/api/state")).GetProperty("roomPaused").GetBoolean());

    Assert.Equal(
      HttpStatusCode.BadRequest,
      (await _http.PostAsJsonAsync("/api/room/pause", new { })).StatusCode);
  }

  [Fact]
  public async Task RoomPauseCanBeReadAndResumed()
  {
    await PostJsonAsync("/api/room/pause", new { roomPaused = true });

    var paused = await GetJsonAsync("/api/room/pause");
    Assert.True(paused.GetProperty("roomPaused").GetBoolean());

    await PostJsonAsync("/api/room/pause", new { roomPaused = false });
    Assert.False((await GetJsonAsync("/api/room/pause")).GetProperty("roomPaused").GetBoolean());
  }

  [Fact]
  public async Task ProfileLifecyclePersistsWorkingDirectory()
  {
    var create = await _http.PostAsJsonAsync(
      "/api/profiles",
      new
      {
        displayName = "Lifecycle",
        accent = "#123456",
        personalityPrompt = "Managed by Quixote.",
        workingDirectory = _root
      });
    Assert.Equal(HttpStatusCode.Created, create.StatusCode);
    var profile = (await create.Content.ReadFromJsonAsync<JsonElement>())
      .GetProperty("profile");
    var id = profile.GetProperty("id").GetString()!;
    Assert.Equal(Path.GetFullPath(_root), profile.GetProperty("workingDirectory").GetString());

    var updated = await _http.PutAsJsonAsync(
      $"/api/profiles/{id}",
      new
      {
        displayName = "Lifecycle2",
        accent = "#123456",
        personalityPrompt = "Managed by Quixote.",
        workingDirectory = Path.Combine(_root, "wwwroot")
      });
    Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
    Assert.Equal(
      Path.Combine(_root, "wwwroot"),
      (await updated.Content.ReadFromJsonAsync<JsonElement>())
        .GetProperty("profile").GetProperty("workingDirectory").GetString());
  }

  [Fact]
  public async Task McpManagerListsMetadataWithoutSecretsAndAssignsConfig()
  {
    var ada = await JoinAsync("Ada");
    var save = await _http.PutAsJsonAsync(
      "/api/mcp/servers/github",
      new
      {
        name = "GitHub",
        description = "Repository tools and pull requests.",
        logoUrl = "https://example.test/github.svg",
        type = "http",
        enabled = true,
        agentIds = new[] { ada },
        url = "https://mcp.example.test/github",
        headers = new Dictionary<string, string> { ["Authorization"] = "Bearer secret" },
        environment = new Dictionary<string, string> { ["GITHUB_TOKEN"] = "secret" }
      });
    Assert.Equal(HttpStatusCode.OK, save.StatusCode);

    var list = await GetJsonAsync("/api/mcp/servers");
    var server = Assert.Single(list.EnumerateArray());
    Assert.Equal("GitHub", server.GetProperty("name").GetString());
    Assert.Equal("https://example.test/github.svg", server.GetProperty("logoUrl").GetString());
    Assert.Equal("Repository tools and pull requests.", server.GetProperty("description").GetString());
    Assert.Equal(["GITHUB_TOKEN"], server.GetProperty("environmentVariableNames").EnumerateArray()
      .Select(value => value.GetString()));
    Assert.DoesNotContain("secret", list.GetRawText());

    var config = JsonDocument.Parse(File.ReadAllText(Path.Combine(_root, "configs", ada + ".json")));
    var github = config.RootElement.GetProperty("mcpServers").GetProperty("github");
    Assert.Equal("Bearer secret", github.GetProperty("headers").GetProperty("Authorization").GetString());

    Assert.Equal(HttpStatusCode.OK, (await _http.DeleteAsync("/api/mcp/servers/github")).StatusCode);
    Assert.Empty((await GetJsonAsync("/api/mcp/servers")).EnumerateArray());
    config = JsonDocument.Parse(File.ReadAllText(Path.Combine(_root, "configs", ada + ".json")));
    Assert.False(config.RootElement.GetProperty("mcpServers").TryGetProperty("github", out _));
  }

  [Fact]
  public async Task StreamIncludesSequenceAndResetNoticeForResume()
  {
    using var response = await _http.GetAsync(
      "/api/stream?resumeAfter=4&agentIds=Ada",
      HttpCompletionOption.ResponseHeadersRead);
    using var reader = new StreamReader(await response.Content.ReadAsStreamAsync());
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

    var lines = new List<string>();
    while (lines.Count < 4)
    {
      var line = await reader.ReadLineAsync(timeout.Token);
      Assert.NotNull(line);
      lines.Add(line!);
    }

    Assert.Contains("event: reset", lines);
    Assert.Contains(lines, line => line.Contains("reset-required", StringComparison.Ordinal));

    await JoinAsync("Ada");
    var dataLine = "";
    var idLine = "";
    do
    {
      var line = await reader.ReadLineAsync(timeout.Token);
      Assert.NotNull(line);
      if (line!.StartsWith("id:", StringComparison.Ordinal))
      {
        idLine = line;
      }

      if (line.StartsWith("data:", StringComparison.Ordinal))
      {
        dataLine = line;
      }
    }
    while (string.IsNullOrEmpty(dataLine));

    Assert.StartsWith("id: ", idLine);
    Assert.Contains("\"sequence\"", dataLine);
  }

  [Fact]
  public async Task WorkspaceEndpointsValidateDirectory()
  {
    var missing = Path.Combine(_root, "nope");
    Assert.Equal(
      HttpStatusCode.BadRequest,
      (await _http.GetAsync($"/api/workspace/git-summary?cwd={Uri.EscapeDataString(missing)}")).StatusCode);
    Assert.Equal(
      HttpStatusCode.BadRequest,
      (await _http.PostAsJsonAsync("/api/workspace/open", new { cwd = missing })).StatusCode);

    var summary = await GetJsonAsync($"/api/workspace/git-summary?cwd={Uri.EscapeDataString(_root)}");
    Assert.False(summary.GetProperty("isGitRepo").GetBoolean());
    Assert.False(summary.GetProperty("timedOut").GetBoolean());

    await PostJsonAsync("/api/workspace/open", new { cwd = _root });
    Assert.Equal(Path.GetFullPath(_root), _openedFolder);
  }

  [Fact]
  public async Task GitSummaryShowsNonAsciiFileNamesUnescaped()
  {
    var repo = Path.Combine(_root, "repo");
    Directory.CreateDirectory(repo);
    File.WriteAllText(Path.Combine(repo, "café.txt"), "x");
    using (var init = System.Diagnostics.Process.Start(
      new System.Diagnostics.ProcessStartInfo("git", ["-C", repo, "init", "-q"]) { CreateNoWindow = true })!)
    {
      await init.WaitForExitAsync();
      Assert.Equal(0, init.ExitCode);
    }

    var summary = await GetJsonAsync($"/api/workspace/git-summary?cwd={Uri.EscapeDataString(repo)}");
    Assert.True(summary.GetProperty("isGitRepo").GetBoolean());
    Assert.False(summary.GetProperty("timedOut").GetBoolean());
    Assert.Contains("café.txt", summary.GetProperty("status").GetString());
  }

  [Fact]
  public async Task StreamEmitsTypedRoomEventWhenRoomChanges()
  {
    using var response = await _http.GetAsync("/api/stream", HttpCompletionOption.ResponseHeadersRead);
    Assert.Equal("text/event-stream", response.Content.Headers.ContentType!.MediaType);
    using var reader = new StreamReader(await response.Content.ReadAsStreamAsync());
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

    await reader.ReadLineAsync(timeout.Token);
    _notifier.Pulse();
    string? line;
    do
    {
      line = await reader.ReadLineAsync(timeout.Token);
    }
    while (line is not null && !line.StartsWith("data:", StringComparison.Ordinal));
    Assert.StartsWith("data: ", line);
    using var data = JsonDocument.Parse(line!["data: ".Length..]);
    Assert.Equal("room", data.RootElement.GetProperty("type").GetString());
    Assert.True(data.RootElement.GetProperty("sequence").GetInt64() > 0);
  }

  [Fact]
  public async Task StreamEmitsTypedRosterEvent()
  {
    using var response = await _http.GetAsync("/api/stream", HttpCompletionOption.ResponseHeadersRead);
    using var reader = new StreamReader(await response.Content.ReadAsStreamAsync());
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

    await reader.ReadLineAsync(timeout.Token);
    await JoinAsync("Ada");
    string? line;
    do
    {
      line = await reader.ReadLineAsync(timeout.Token);
    }
    while (line is not null && !line.StartsWith("data:", StringComparison.Ordinal));
    Assert.StartsWith("data: ", line);
    using var data = JsonDocument.Parse(line!["data: ".Length..]);
    Assert.Equal("roster", data.RootElement.GetProperty("type").GetString());
  }

  [Fact]
  public async Task AssetsAreImmutableButSpaRoutesAreNot()
  {
    var asset = await _http.GetAsync("/assets/app.js");
    var cache = asset.Headers.CacheControl!;
    Assert.True(cache.Public);
    Assert.Equal(TimeSpan.FromDays(365), cache.MaxAge);
    Assert.Contains("immutable", asset.Headers.GetValues("Cache-Control").Single());

    Assert.False((await _http.GetAsync("/rooms/42")).Headers.Contains("Cache-Control"));
    Assert.False((await _http.GetAsync("/assets/missing")).Headers.Contains("Cache-Control"));
  }

  [Fact]
  public async Task UnknownHandleDoesNotBroadcast()
  {
    await JoinAsync("Ada");

    var unknown = await PostJsonAsync(
      "/api/room/send",
      new { body = "hi @Nobody", clientMessageId = "unknown-handle" });
    Assert.Equal(0, unknown.GetProperty("targetProfileIds").GetArrayLength());
    Assert.False(unknown.GetProperty("isBroadcast").GetBoolean());
    Assert.False(ReadSignal().GetProperty("isBroadcast").GetBoolean());
  }

  private async Task<string> JoinAsync(string name)
  {
    var created = await _profiles.CreateAsync(new ProfileInput(name, "#123456", "p"));
    await _configWriter.WriteAsync(
      created.Profile.Id,
      Path.Combine(_root, "bridge.exe"),
      "profile-token");
    var info = new PipeConnectionInfo(Guid.NewGuid().ToString("N"), "copilot-cli", "1", null);
    Assert.True(_connections.TryReserve(created.Profile, info));
    Assert.True(_connections.TryJoin(info, @"C:\work", "ready", 0));
    return created.Profile.Id;
  }

  private async Task<JsonElement> GetJsonAsync(string url)
  {
    return await _http.GetFromJsonAsync<JsonElement>(url);
  }

  private async Task<JsonElement> PostJsonAsync(string url, object body)
  {
    var response = await _http.PostAsJsonAsync(url, body);
    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    return await response.Content.ReadFromJsonAsync<JsonElement>();
  }

  private JsonElement ReadSignal()
  {
    return JsonDocument.Parse(File.ReadAllText(_signals.SignalPath)).RootElement;
  }

  private static string ReadToken(string configPath)
  {
    return JsonDocument.Parse(File.ReadAllText(configPath)).RootElement
      .GetProperty("mcpServers").GetProperty("groupchait")
      .GetProperty("env").GetProperty("GROUPCHAIT_PROFILE_TOKEN").GetString()!;
  }

  private sealed class FailingWakeTarget : IAcpWakeTarget
  {
    public event Action<string>? SessionBecameIdle
    {
      add { }
      remove { }
    }
    public List<string> WakeAttempts { get; } = [];
    public IReadOnlyList<string> ListReadyProfileIds() => [];
    public bool IsSessionWorking(string profileId) => false;

    public Task<bool> TryWakeAsync(
      string profileId,
      string prompt,
      CancellationToken cancellationToken = default)
    {
      WakeAttempts.Add(profileId);
      throw new AcpSessionException("Copilot failed to start.");
    }
  }
}
