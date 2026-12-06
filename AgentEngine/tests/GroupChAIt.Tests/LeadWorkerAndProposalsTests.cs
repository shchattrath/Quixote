using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using GroupChAIt.Core.Connections;
using GroupChAIt.Core.Profiles;
using GroupChAIt.Core.Protocol;
using GroupChAIt.Core.Rooms;
using GroupChAIt.Core.Transport;
using GroupChAIt.Core.Web;
using Microsoft.Data.Sqlite;

namespace GroupChAIt.Tests;

public sealed class LeadWorkerAndProposalsTests : IDisposable
{
  private readonly string _tempDir = Path.Combine(
    Path.GetTempPath(),
    $"groupchait-lead-{Guid.NewGuid():N}");

  public void Dispose()
  {
    SqliteConnection.ClearAllPools();
    if (Directory.Exists(_tempDir))
    {
      Directory.Delete(_tempDir, recursive: true);
    }
  }

  [Fact]
  public async Task EnsureLeadProfileAsync_SeedsOnce_AvoidsNameCollision_AndBlocksLeadDelete()
  {
    var dbPath = Path.Combine(_tempDir, "profiles.db");
    var repo = new SqliteProfileRepository(dbPath);
    await repo.InitializeAsync();

    // If a worker already took "Host", lead falls back to "HostLead".
    var worker = await repo.CreateAsync(new ProfileInput("Host", "#10B981", "Worker prompt"));
    Assert.Equal(ProfileRoles.Worker, worker.Profile.Role);

    var seeded = await repo.EnsureLeadProfileAsync();
    Assert.NotNull(seeded);
    Assert.Equal(ProfileRoles.Lead, seeded!.Profile.Role);
    Assert.Equal("HostLead", seeded.Profile.DisplayName);

    // Second call is a no-op.
    Assert.Null(await repo.EnsureLeadProfileAsync());

    // Lead cannot be deleted.
    var ex = await Assert.ThrowsAsync<ProfileValidationException>(() =>
      repo.DeleteAsync(seeded.Profile.Id));
    Assert.Contains("cannot be deleted", ex.Message, StringComparison.OrdinalIgnoreCase);

    // Worker can still be deleted.
    Assert.True(await repo.DeleteAsync(worker.Profile.Id));
  }

  [Fact]
  public async Task ModelSettings_PersistAcrossRepositoryReload_AndValidateEffort()
  {
    var dbPath = Path.Combine(_tempDir, "model-profiles.db");
    var repo = new SqliteProfileRepository(dbPath);
    await repo.InitializeAsync();
    var profile = (await repo.CreateAsync(
      new ProfileInput("Coder", "#10B981", "Write clean C#"))).Profile;

    var updated = await repo.SetModelSettingsAsync(
      profile.Id,
      " gpt-5.6-sol ",
      " HIGH ");
    var reloaded = new SqliteProfileRepository(dbPath);
    await reloaded.InitializeAsync();
    var persisted = Assert.Single(
      await reloaded.ListAsync(),
      item => item.Id == profile.Id);

    Assert.Equal("gpt-5.6-sol", updated!.Model);
    Assert.Equal("high", persisted.ReasoningEffort);
    var error = await Assert.ThrowsAsync<ProfileValidationException>(
      () => repo.SetModelSettingsAsync(profile.Id, "auto", "turbo"));
    Assert.Contains("Reasoning effort", error.Message, StringComparison.Ordinal);
  }

  [Fact]
  public async Task SqliteProfileRepository_MigratesLegacyProfilesTable()
  {
    Directory.CreateDirectory(_tempDir);
    var dbPath = Path.Combine(_tempDir, "legacy.db");

    await using (var conn = new SqliteConnection($"Data Source={dbPath}"))
    {
      await conn.OpenAsync();
      await using var cmd = conn.CreateCommand();
      cmd.CommandText =
        """
        CREATE TABLE profiles (
          id TEXT PRIMARY KEY,
          display_name TEXT NOT NULL COLLATE NOCASE,
          accent TEXT NOT NULL,
          personality_prompt TEXT NOT NULL,
          prompt_updated_at TEXT NOT NULL,
          token_hash TEXT NULL UNIQUE,
          created_at TEXT NOT NULL,
          deleted_at TEXT NULL
        );
        INSERT INTO profiles (id, display_name, accent, personality_prompt, prompt_updated_at, token_hash, created_at, deleted_at)
        VALUES ('old1', 'LegacyWorker', '#10B981', 'Old prompt', '2026-01-01T00:00:00Z', NULL, '2026-01-01T00:00:00Z', NULL);
        """;
      await cmd.ExecuteNonQueryAsync();
    }

    var repo = new SqliteProfileRepository(dbPath);
    await repo.InitializeAsync();

    var profiles = await repo.ListAsync();
    Assert.Single(profiles);
    Assert.Equal(ProfileRoles.Worker, profiles[0].Role);
    Assert.Null(profiles[0].TempPrompt);

    var lead = await repo.EnsureLeadProfileAsync();
    Assert.NotNull(lead);
    Assert.Equal("Host", lead!.Profile.DisplayName);
    Assert.Equal(ProfileRoles.Lead, lead.Profile.Role);
  }

  [Fact]
  public void RoomInputParser_ParsesAgentsCommandsIncludingMultilinePrompts()
  {
    Assert.IsType<ParsedAgentsListCommand>(RoomInputParser.Parse("/agents list"));

    var inspect = Assert.IsType<ParsedAgentsInspectCommand>(
      RoomInputParser.Parse("/agents inspect @Reviewer"));
    Assert.Equal("@Reviewer", inspect.TargetName);

    var clear = Assert.IsType<ParsedAgentsClearTempCommand>(
      RoomInputParser.Parse("/agents clear-temp Reviewer"));
    Assert.Equal("Reviewer", clear.TargetName);

    var create = Assert.IsType<ParsedAgentsProposeCreateCommand>(
      RoomInputParser.Parse(
        "/agents propose-create QA --accent #F59E0B --reason Need regression testing -- Line 1\nLine 2"));
    Assert.Equal("QA", create.Name);
    Assert.Equal("#F59E0B", create.Accent);
    Assert.Equal("Need regression testing", create.Reason);
    Assert.Equal("Line 1\nLine 2", create.Prompt);

    var edit = Assert.IsType<ParsedAgentsProposeEditCommand>(
      RoomInputParser.Parse(
        "/agents propose-edit Reviewer --scope temp --reason Focus on SQL -- Check queries\nCheck indexes"));
    Assert.Equal("Reviewer", edit.TargetName);
    Assert.True(edit.Temporary);
    Assert.Equal("Focus on SQL", edit.Reason);
    Assert.Equal("Check queries\nCheck indexes", edit.Prompt);
  }

  [Fact]
  public async Task PipeCommandHandler_EnforcesLeadRole_AndDeliversUpdatedInstructionsOnRead()
  {
    var dbPath = Path.Combine(_tempDir, "room-agents.db");
    var profiles = new SqliteProfileRepository(dbPath);
    var rooms = new SqliteRoomRepository(dbPath);
    await profiles.InitializeAsync();
    await rooms.InitializeAsync();

    var lead = (await profiles.EnsureLeadProfileAsync())!.Profile;
    var worker = (await profiles.CreateAsync(new ProfileInput("Reviewer", "#10B981", "Baseline prompt"))).Profile;

    var connections = new ProfileConnectionRegistry();
    var notifier = new RoomEventNotifier();
    var handler = new ProfilePipeCommandHandler(connections, rooms, notifier, profiles: profiles);

    var leadConn = new PipeConnectionInfo("c-lead", "copilot", "1.0.0", null);
    var workerConn = new PipeConnectionInfo("c-worker", "copilot", "1.0.0", null);
    Assert.True(connections.TryReserve(lead, leadConn));
    Assert.True(connections.TryReserve(worker, workerConn));
    await handler.HandleAsync(leadConn, Cmd(new { input = "/join", cwd = _tempDir }), CancellationToken.None);
    await handler.HandleAsync(workerConn, Cmd(new { input = "/join", cwd = _tempDir }), CancellationToken.None);

    // Worker cannot call /agents commands.
    var forbidden = await handler.HandleAsync(
      workerConn,
      Cmd(new { input = "/agents list" }),
      CancellationToken.None);
    Assert.False(forbidden.Succeeded);
    Assert.Equal(RoomErrorCodes.ForbiddenRole, forbidden.ErrorCode);

    // Lead lists and inspects workers.
    var listRes = await handler.HandleAsync(leadConn, Cmd(new { input = "/agents list" }), CancellationToken.None);
    Assert.True(listRes.Succeeded);
    Assert.Equal(2, listRes.Payload!.Value.GetProperty("agents").GetArrayLength());

    var inspectRes = await handler.HandleAsync(leadConn, Cmd(new { input = "/agents inspect @Reviewer" }), CancellationToken.None);
    Assert.True(inspectRes.Succeeded);
    Assert.Equal("Baseline prompt", inspectRes.Payload!.Value.GetProperty("personalityPrompt").GetString());

    // Lead proposes two temp edits for Reviewer -> second supersedes first.
    var edit1 = await handler.HandleAsync(
      leadConn,
      Cmd(new { input = "/agents propose-edit Reviewer --scope temp --reason First -- Prompt 1" }),
      CancellationToken.None);
    Assert.True(edit1.Succeeded);
    var edit2 = await handler.HandleAsync(
      leadConn,
      Cmd(new { input = "/agents propose-edit Reviewer --scope temp --reason Second -- Prompt 2" }),
      CancellationToken.None);
    Assert.True(edit2.Succeeded);

    var pending = await profiles.ListPendingProposalsAsync();
    Assert.Single(pending);
    Assert.Equal("Prompt 2", pending[0].ProposedPrompt);

    // Simulate approval of temp prompt and verify running worker sees it on next /read.
    var updated = await profiles.SetTempPromptAsync(worker.Id, "Prompt 2");
    connections.UpdateProfile(updated!);
    connections.MarkInstructionsDirty(worker.Id);

    var readWithUpdate = await handler.HandleAsync(workerConn, Cmd(new { input = "/read 0" }), CancellationToken.None);
    Assert.True(readWithUpdate.Succeeded);
    Assert.Equal("Prompt 2", readWithUpdate.Payload!.Value.GetProperty("updatedInstructions").GetString());

    // Subsequent /read does not repeat updatedInstructions.
    var readClean = await handler.HandleAsync(workerConn, Cmd(new { input = "/read 0" }), CancellationToken.None);
    Assert.Equal(JsonValueKind.Null, readClean.Payload!.Value.GetProperty("updatedInstructions").ValueKind);

    // Lead clears temp prompt -> worker receives baseline on next /read.
    var clearRes = await handler.HandleAsync(leadConn, Cmd(new { input = "/agents clear-temp Reviewer" }), CancellationToken.None);
    Assert.True(clearRes.Succeeded);

    var readReverted = await handler.HandleAsync(workerConn, Cmd(new { input = "/read 0" }), CancellationToken.None);
    Assert.Equal("Baseline prompt", readReverted.Payload!.Value.GetProperty("updatedInstructions").GetString());
  }

  [Fact]
  public async Task LocalWebApiServer_HandlesProposalsSettingsClearTempAndLeadDeleteGuard()
  {
    var dbPath = Path.Combine(_tempDir, "web.db");
    var wwwRoot = Path.Combine(_tempDir, "wwwroot");
    Directory.CreateDirectory(wwwRoot);

    var profiles = new SqliteProfileRepository(dbPath);
    var rooms = new SqliteRoomRepository(dbPath);
    await profiles.InitializeAsync();
    await rooms.InitializeAsync();
    var lead = (await profiles.EnsureLeadProfileAsync())!.Profile;
    var worker = (await profiles.CreateAsync(new ProfileInput("Coder", "#10B981", "Write clean C#"))).Profile;

    var connections = new ProfileConnectionRegistry();
    var notifier = new RoomEventNotifier();
    var signals = new RoomSignalWriter(Path.Combine(_tempDir, "signals"));
    var configWriter = new CopilotConnectionConfigWriter(Path.Combine(_tempDir, "configs"));

    await using var server = new LocalWebApiServer(new LocalWebApiOptions(
      wwwRoot,
      profiles,
      rooms,
      connections,
      notifier,
      signals,
      configWriter,
      Path.Combine(_tempDir, "bridge.exe"),
      "test-pipe",
      dbPath,
      Path.Combine(_tempDir, "doorbell.mjs")));
    server.Start();

    using var http = new HttpClient { BaseAddress = new Uri(server.BaseUrl!) };

    // Deleting the Lead returns 400.
    var deleteLead = await http.DeleteAsync($"/api/profiles/{lead.Id}");
    Assert.Equal(HttpStatusCode.BadRequest, deleteLead.StatusCode);

    // Settings validation & persistence.
    var badSetting = await http.PostAsJsonAsync("/api/settings", new { maxActiveWorkers = 0 });
    Assert.Equal(HttpStatusCode.BadRequest, badSetting.StatusCode);

    var okSetting = await http.PostAsJsonAsync("/api/settings", new { maxActiveWorkers = 5 });
    Assert.Equal(HttpStatusCode.OK, okSetting.StatusCode);
    Assert.Equal(5, await profiles.GetMaxActiveWorkersAsync());

    // Create proposal -> approve with edited name & prompt -> profile created.
    var createProp = await profiles.CreateProposalAsync(
      "create",
      null,
      null,
      lead.Id,
      lead.DisplayName,
      "QA",
      "#F59E0B",
      "Testing",
      "Run tests",
      null,
      "permanent",
      "Need QA");

    var approveCreate = await http.PostAsJsonAsync(
      $"/api/proposals/{createProp.Id}/approve",
      new { name = "Tester", prompt = "Run thorough tests" });
    Assert.Equal(HttpStatusCode.OK, approveCreate.StatusCode);
    var createJson = await approveCreate.Content.ReadFromJsonAsync<JsonElement>();
    Assert.Equal("Tester", createJson.GetProperty("profile").GetProperty("displayName").GetString());
    Assert.False(createJson.GetProperty("launched").GetBoolean());

    // Temp edit proposal -> approve -> clear-temp via HTTP.
    var editProp = await profiles.CreateProposalAsync(
      "edit",
      worker.Id,
      worker.DisplayName,
      lead.Id,
      lead.DisplayName,
      worker.DisplayName,
      worker.Accent,
      "Focus on perf",
      "Temporary perf focus",
      worker.PersonalityPrompt,
      "temporary",
      "Benchmarking");

    var approveEdit = await http.PostAsJsonAsync($"/api/proposals/{editProp.Id}/approve", new { });
    Assert.Equal(HttpStatusCode.OK, approveEdit.StatusCode);
    var afterEdit = (await profiles.ListAsync()).Single(p => p.Id == worker.Id);
    Assert.Equal("Temporary perf focus", afterEdit.TempPrompt);

    var clearTemp = await http.PostAsync($"/api/profiles/{worker.Id}/clear-temp", null);
    Assert.Equal(HttpStatusCode.OK, clearTemp.StatusCode);
    var afterClear = (await profiles.ListAsync()).Single(p => p.Id == worker.Id);
    Assert.Null(afterClear.TempPrompt);

    // Reject proposal flow.
    var rejectProp = await profiles.CreateProposalAsync(
      "create",
      null,
      null,
      lead.Id,
      lead.DisplayName,
      "Docs",
      "#6366F1",
      "Docs",
      "Write docs",
      null,
      "permanent",
      "Docs needed");
    var rejectRes = await http.PostAsync($"/api/proposals/{rejectProp.Id}/reject", null);
    Assert.Equal(HttpStatusCode.OK, rejectRes.StatusCode);
    Assert.Empty(await profiles.ListPendingProposalsAsync());

    // Per-agent AllowAllActions persists through PUT /api/profiles/{id} and translates via adapter.
    var updateAllowAll = await http.PutAsJsonAsync(
      $"/api/profiles/{worker.Id}",
      new
      {
        displayName = worker.DisplayName,
        accent = worker.Accent,
        personalityPrompt = worker.PersonalityPrompt,
        allowAllActions = true
      });
    Assert.Equal(HttpStatusCode.OK, updateAllowAll.StatusCode);
    var updatedWorker = (await profiles.ListAsync()).Single(p => p.Id == worker.Id);
    Assert.True(updatedWorker.AllowAllActions);
    Assert.Equal(["--allow-all"], configWriter.GetPermissionArgs(AgentPermissionMode.AllowAllActions));
    Assert.Empty(configWriter.GetPermissionArgs(AgentPermissionMode.Manual));
  }

  private static PipeCommand Cmd(object payload)
  {
    return new PipeCommand(
      Guid.NewGuid().ToString("N"),
      RoomToolNames.Command,
      JsonSerializer.SerializeToElement(payload, JsonSerializerOptions.Web));
  }
}
