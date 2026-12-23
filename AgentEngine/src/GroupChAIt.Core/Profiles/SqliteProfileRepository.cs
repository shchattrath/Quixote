using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace GroupChAIt.Core.Profiles;

public sealed partial class SqliteProfileRepository(string databasePath)
  : IProfileRepository
{
  private const int CurrentSchemaVersion = 1;
  private const int MaxPromptLength = 16 * 1024;
  private const int DefaultMaxActiveWorkers = 3;
  private const string MaxActiveWorkersKey = "max_active_workers";
  private const string ProposalColumns =
    "id, kind, target_profile_id, target_profile_name, proposed_by_profile_id, " +
    "proposed_by_name, proposed_name, proposed_accent, proposed_description, " +
    "proposed_prompt, current_prompt, scope, reason, status, created_at";
  private const string LeadDefaultPrompt =
    "You are the lead coordinator (host) of this room. Break the user's goals into " +
    "tasks, delegate them to worker agents by @mentioning them, and keep the room " +
    "focused. Use /agents list and /agents inspect <name> to see the roster; use " +
    "/agents propose-create or /agents propose-edit to suggest new or changed " +
    "workers (the human approves every proposal). Do the work yourself when " +
    "delegating would be slower.";
  private readonly string _connectionString =
    new SqliteConnectionStringBuilder
    {
      DataSource = databasePath,
      Mode = SqliteOpenMode.ReadWriteCreate,
      DefaultTimeout = 5
    }.ToString();

  public async Task InitializeAsync(
    CancellationToken cancellationToken = default)
  {
    var directory = Path.GetDirectoryName(databasePath);
    if (!string.IsNullOrWhiteSpace(directory))
    {
      Directory.CreateDirectory(directory);
    }

    await using var connection = await OpenAsync(cancellationToken);
    await ExecuteAsync(
      connection,
      null,
      "PRAGMA journal_mode = WAL;",
      cancellationToken);
    await using var transaction =
      (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
    await ExecuteAsync(
      connection,
      transaction,
      "CREATE TABLE IF NOT EXISTS schema_version (" +
      "version INTEGER NOT NULL, applied_at TEXT NOT NULL);",
      cancellationToken);
    await ExecuteAsync(
      connection,
      transaction,
      """
      CREATE TABLE IF NOT EXISTS profiles (
        id TEXT PRIMARY KEY,
        display_name TEXT NOT NULL,
        accent TEXT NOT NULL,
        personality_prompt TEXT NOT NULL,
        prompt_updated_at TEXT NOT NULL,
        token_hash TEXT NULL,
        created_at TEXT NOT NULL,
        deleted_at TEXT NULL
      );
      """,
      cancellationToken);
    await ExecuteAsync(
      connection,
      transaction,
      """
      CREATE UNIQUE INDEX IF NOT EXISTS ux_profiles_active_name
      ON profiles(display_name COLLATE NOCASE)
      WHERE deleted_at IS NULL;
      """,
      cancellationToken);

    var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    await using (var info = connection.CreateCommand())
    {
      info.Transaction = transaction;
      info.CommandText = "PRAGMA table_info(profiles);";
      await using var reader = await info.ExecuteReaderAsync(cancellationToken);
      while (await reader.ReadAsync(cancellationToken))
      {
        columns.Add(reader.GetString(1));
      }
    }

    if (!columns.Contains("role"))
    {
      await ExecuteAsync(
        connection,
        transaction,
        "ALTER TABLE profiles ADD COLUMN role TEXT NOT NULL DEFAULT 'worker';",
        cancellationToken);
    }

    if (!columns.Contains("temp_prompt"))
    {
      await ExecuteAsync(
        connection,
        transaction,
        "ALTER TABLE profiles ADD COLUMN temp_prompt TEXT NULL;",
        cancellationToken);
    }

    if (!columns.Contains("allow_all_actions"))
    {
      await ExecuteAsync(
        connection,
        transaction,
        "ALTER TABLE profiles ADD COLUMN allow_all_actions INTEGER NOT NULL DEFAULT 0;",
        cancellationToken);
    }

    if (!columns.Contains("quixote_system_prompt"))
    {
      await ExecuteAsync(
        connection,
        transaction,
        "ALTER TABLE profiles ADD COLUMN quixote_system_prompt TEXT NULL;",
        cancellationToken);
      await ExecuteAsync(
        connection,
        transaction,
        "ALTER TABLE profiles ADD COLUMN quixote_role TEXT NULL;",
        cancellationToken);
      await ExecuteAsync(
        connection,
        transaction,
        "ALTER TABLE profiles ADD COLUMN quixote_instructions TEXT NULL;",
        cancellationToken);
    }

    if (!columns.Contains("working_directory"))
    {
      await ExecuteAsync(
        connection,
        transaction,
        "ALTER TABLE profiles ADD COLUMN working_directory TEXT NULL;",
        cancellationToken);
    }

    if (!columns.Contains("model"))
    {
      await ExecuteAsync(
        connection,
        transaction,
        "ALTER TABLE profiles ADD COLUMN model TEXT NULL;",
        cancellationToken);
    }

    if (!columns.Contains("reasoning_effort"))
    {
      await ExecuteAsync(
        connection,
        transaction,
        "ALTER TABLE profiles ADD COLUMN reasoning_effort TEXT NULL;",
        cancellationToken);
    }

    await ExecuteAsync(
      connection,
      transaction,
      """
      CREATE UNIQUE INDEX IF NOT EXISTS ux_profiles_single_lead
      ON profiles(role)
      WHERE role = 'lead' AND deleted_at IS NULL;
      CREATE UNIQUE INDEX IF NOT EXISTS ux_profiles_single_assistant
      ON profiles(role)
      WHERE role = 'assistant' AND deleted_at IS NULL;
      """,
      cancellationToken);
    await ExecuteAsync(
      connection,
      transaction,
      """
      CREATE TABLE IF NOT EXISTS profile_proposals (
        id TEXT PRIMARY KEY,
        kind TEXT NOT NULL,
        target_profile_id TEXT NULL,
        target_profile_name TEXT NULL,
        proposed_by_profile_id TEXT NOT NULL,
        proposed_by_name TEXT NOT NULL,
        proposed_name TEXT NOT NULL,
        proposed_accent TEXT NOT NULL,
        proposed_description TEXT NOT NULL,
        proposed_prompt TEXT NOT NULL,
        current_prompt TEXT NULL,
        scope TEXT NOT NULL,
        reason TEXT NOT NULL,
        status TEXT NOT NULL,
        created_at TEXT NOT NULL
      );
      """,
      cancellationToken);
    await ExecuteAsync(
      connection,
      transaction,
      """
      CREATE TABLE IF NOT EXISTS app_settings (
        key TEXT PRIMARY KEY,
        value TEXT NOT NULL
      );
      """,
      cancellationToken);
    await ExecuteAsync(
      connection,
      transaction,
      """
      INSERT INTO schema_version(version, applied_at)
      SELECT $version, $appliedAt
      WHERE NOT EXISTS (
        SELECT 1 FROM schema_version WHERE version = $version
      );
      """,
      cancellationToken,
      ("$version", CurrentSchemaVersion),
      ("$appliedAt", Format(DateTimeOffset.UtcNow)));

    await transaction.CommitAsync(cancellationToken);
  }

  public async Task<IReadOnlyList<AgentProfile>> ListAsync(
    CancellationToken cancellationToken = default)
  {
    await using var connection = await OpenAsync(cancellationToken);
    await using var command = connection.CreateCommand();
    command.CommandText =
      """
      SELECT id, display_name, accent, personality_prompt,
             prompt_updated_at, created_at, role, temp_prompt, allow_all_actions,
             quixote_system_prompt, quixote_role, quixote_instructions,
             working_directory, model, reasoning_effort
      FROM profiles
      WHERE deleted_at IS NULL
      ORDER BY display_name COLLATE NOCASE;
      """;

    var profiles = new List<AgentProfile>();
    await using var reader = await command.ExecuteReaderAsync(cancellationToken);
    while (await reader.ReadAsync(cancellationToken))
    {
      profiles.Add(ReadProfile(reader));
    }

    return profiles;
  }

  public Task<CreateProfileResult> CreateAsync(
    ProfileInput input,
    CancellationToken cancellationToken = default)
  {
    return CreateCoreAsync(input, ProfileRoles.Worker, cancellationToken);
  }

  private async Task<CreateProfileResult> CreateCoreAsync(
    ProfileInput input,
    string role,
    CancellationToken cancellationToken)
  {
    var normalized = Validate(input);
    var now = DateTimeOffset.UtcNow;
    var rawToken = ProfileToken.Generate();
    var profile = new AgentProfile(
      Guid.NewGuid().ToString("N"),
      normalized.DisplayName,
      normalized.Accent,
      normalized.PersonalityPrompt,
      now,
      now,
      role,
      null,
      normalized.AllowAllActions,
      null,
      normalized.WorkingDirectory);

    await using var connection = await OpenAsync(cancellationToken);
    await using var command = connection.CreateCommand();
    command.CommandText =
      """
      INSERT INTO profiles (
        id, display_name, accent, personality_prompt,
          prompt_updated_at, token_hash, created_at, deleted_at, role, allow_all_actions,
          working_directory
      )
      VALUES (
        $id, $displayName, $accent, $prompt,
        $promptUpdatedAt, $tokenHash, $createdAt, NULL, $role, $allowAllActions,
        $workingDirectory
      );
      """;
    Add(command, "$id", profile.Id);
    Add(command, "$role", role);
    Add(command, "$allowAllActions", profile.AllowAllActions ? 1 : 0);
    Add(command, "$displayName", profile.DisplayName);
    Add(command, "$accent", profile.Accent);
    Add(command, "$prompt", profile.PersonalityPrompt);
    Add(command, "$promptUpdatedAt", Format(profile.PromptUpdatedAt));
    Add(command, "$tokenHash", ProfileToken.Hash(rawToken));
    Add(command, "$createdAt", Format(profile.CreatedAt));
    Add(command, "$workingDirectory", normalized.WorkingDirectory);

    try
    {
      await command.ExecuteNonQueryAsync(cancellationToken);
    }
    catch (SqliteException error)
      when (error.SqliteExtendedErrorCode == 2067)
    {
      throw new ProfileConflictException(profile.DisplayName);
    }

    return new CreateProfileResult(profile, rawToken);
  }

  public async Task<AgentProfile?> UpdateAsync(
    string profileId,
    ProfileInput input,
    CancellationToken cancellationToken = default)
  {
    var normalized = Validate(input);
    var updatedAt = DateTimeOffset.UtcNow;

    await using var connection = await OpenAsync(cancellationToken);
    await using var command = connection.CreateCommand();
    command.CommandText =
      """
      UPDATE profiles
      SET display_name = $displayName,
          accent = $accent,
          personality_prompt = $prompt,
          prompt_updated_at = $promptUpdatedAt,
          allow_all_actions = $allowAllActions,
          working_directory = COALESCE($workingDirectory, working_directory)
      WHERE id = $id AND deleted_at IS NULL;
      """;
    Add(command, "$id", profileId);
    Add(command, "$displayName", normalized.DisplayName);
    Add(command, "$accent", normalized.Accent);
    Add(command, "$prompt", normalized.PersonalityPrompt);
    Add(command, "$promptUpdatedAt", Format(updatedAt));
    Add(command, "$allowAllActions", normalized.AllowAllActions ? 1 : 0);
    Add(command, "$workingDirectory", normalized.WorkingDirectory);

    try
    {
      var affected = await command.ExecuteNonQueryAsync(cancellationToken);
      return affected == 0
        ? null
        : await ReadAsync(connection, profileId, cancellationToken);
    }
    catch (SqliteException error)
      when (error.SqliteExtendedErrorCode == 2067)
    {
      throw new ProfileConflictException(normalized.DisplayName);
    }
  }

  public async Task<bool> DeleteAsync(
    string profileId,
    CancellationToken cancellationToken = default)
  {
    await using var connection = await OpenAsync(cancellationToken);
    if (await ReadAsync(connection, profileId, cancellationToken) is
        { Role: ProfileRoles.Lead or ProfileRoles.Assistant })
    {
      throw new ProfileValidationException("The host agent cannot be deleted.");
    }

    await using var command = connection.CreateCommand();
    command.CommandText =
      """
      UPDATE profiles
      SET deleted_at = $deletedAt,
          token_hash = NULL
      WHERE id = $id AND deleted_at IS NULL;
      """;
    Add(command, "$id", profileId);
    Add(command, "$deletedAt", Format(DateTimeOffset.UtcNow));
    return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
  }

  public async Task<string?> RegenerateTokenAsync(
    string profileId,
    CancellationToken cancellationToken = default)
  {
    var rawToken = ProfileToken.Generate();

    await using var connection = await OpenAsync(cancellationToken);
    await using var command = connection.CreateCommand();
    command.CommandText =
      """
      UPDATE profiles
      SET token_hash = $tokenHash
      WHERE id = $id AND deleted_at IS NULL;
      """;
    Add(command, "$id", profileId);
    Add(command, "$tokenHash", ProfileToken.Hash(rawToken));

    return await command.ExecuteNonQueryAsync(cancellationToken) == 1
      ? rawToken
      : null;
  }

  public async Task<AgentProfile?> FindByTokenAsync(
    string rawToken,
    CancellationToken cancellationToken = default)
  {
    var tokenHash = ProfileToken.Hash(rawToken);

    await using var connection = await OpenAsync(cancellationToken);
    await using var command = connection.CreateCommand();
    command.CommandText =
      """
      SELECT id, display_name, accent, personality_prompt,
             prompt_updated_at, created_at, role, temp_prompt, allow_all_actions,
             quixote_system_prompt, quixote_role, quixote_instructions,
             working_directory, model, reasoning_effort
      FROM profiles
      WHERE token_hash = $tokenHash AND deleted_at IS NULL
      LIMIT 1;
      """;
    Add(command, "$tokenHash", tokenHash);

    await using var reader = await command.ExecuteReaderAsync(cancellationToken);
    return await reader.ReadAsync(cancellationToken)
      ? ReadProfile(reader)
      : null;
  }

  public async Task<CreateProfileResult?> EnsureAssistantAsync(
    string workspace,
    CancellationToken cancellationToken)
  {
    var existing = await ListAsync(cancellationToken);
    if (existing.Any(profile => profile.Role == ProfileRoles.Assistant))
    {
      return null;
    }

    var names = existing.Select(profile => profile.DisplayName).ToHashSet(StringComparer.OrdinalIgnoreCase);
    var name = "Quixote";
    for (var suffix = 2; names.Contains(name); suffix++)
    {
      name = $"Quixote-{suffix}";
    }
    return await CreateCoreAsync(
      new ProfileInput(name, "#535D4F", "You are Quixote. Respond directly to the user.", WorkingDirectory: workspace),
      ProfileRoles.Assistant,
      cancellationToken);
  }

  public async Task<CreateProfileResult?> EnsureLeadProfileAsync(
    CancellationToken cancellationToken = default)
  {
    var existing = await ListAsync(cancellationToken);
    if (existing.Any(profile => profile.Role == ProfileRoles.Lead))
    {
      return null;
    }

    var name = existing.Any(profile =>
        string.Equals(profile.DisplayName, "Host", StringComparison.OrdinalIgnoreCase))
      ? "HostLead"
      : "Host";
    return await CreateCoreAsync(
      new ProfileInput(name, "#6366F1", LeadDefaultPrompt),
      ProfileRoles.Lead,
      cancellationToken);
  }

  public async Task<AgentProfile?> SetTempPromptAsync(
    string profileId,
    string? tempPrompt,
    CancellationToken cancellationToken = default)
  {
    var trimmed = string.IsNullOrWhiteSpace(tempPrompt) ? null : tempPrompt.Trim();
    if (trimmed?.Length > MaxPromptLength)
    {
      throw new ProfileValidationException(
        "Temporary prompt must contain at most 16384 characters.");
    }

    await using var connection = await OpenAsync(cancellationToken);
    await using var command = connection.CreateCommand();
    command.CommandText =
      "UPDATE profiles SET temp_prompt = $tempPrompt WHERE id = $id AND deleted_at IS NULL;";
    Add(command, "$id", profileId);
    Add(command, "$tempPrompt", trimmed);
    return await command.ExecuteNonQueryAsync(cancellationToken) == 0
      ? null
      : await ReadAsync(connection, profileId, cancellationToken);
  }

  public async Task<AgentProfile?> SetQuixoteFramingAsync(
    string profileId,
    AgentFraming framing,
    CancellationToken cancellationToken = default)
  {
    ArgumentNullException.ThrowIfNull(framing);
    var systemPrompt = framing.SystemPrompt?.Trim();
    var role = string.IsNullOrWhiteSpace(framing.Role) ? null : framing.Role.Trim();
    var instructions = string.IsNullOrWhiteSpace(framing.Instructions) ? null : framing.Instructions.Trim();
    if (string.IsNullOrWhiteSpace(systemPrompt) || systemPrompt.Length > MaxPromptLength)
    {
      throw new ProfileValidationException(
        "Quixote system prompt must contain between 1 and 16384 characters.");
    }

    if (role?.Length > 256 || instructions?.Length > MaxPromptLength)
    {
      throw new ProfileValidationException(
        "Quixote framing role or instructions exceed their limits.");
    }

    await using var connection = await OpenAsync(cancellationToken);
    await using var command = connection.CreateCommand();
    command.CommandText =
      """
      UPDATE profiles
      SET quixote_system_prompt = $systemPrompt,
          quixote_role = $role,
          quixote_instructions = $instructions
      WHERE id = $id AND deleted_at IS NULL;
      """;
    Add(command, "$id", profileId);
    Add(command, "$systemPrompt", systemPrompt);
    Add(command, "$role", role);
    Add(command, "$instructions", instructions);
    return await command.ExecuteNonQueryAsync(cancellationToken) == 0
      ? null
      : await ReadAsync(connection, profileId, cancellationToken);
  }

  public async Task<AgentProfile?> SetModelSettingsAsync(
    string profileId,
    string? model,
    string? reasoningEffort,
    CancellationToken cancellationToken = default)
  {
    var normalizedModel = NormalizeModel(model);
    var normalizedEffort = NormalizeReasoningEffort(reasoningEffort);

    await using var connection = await OpenAsync(cancellationToken);
    await using var command = connection.CreateCommand();
    command.CommandText =
      """
      UPDATE profiles
      SET model = $model,
          reasoning_effort = $reasoningEffort
      WHERE id = $id AND deleted_at IS NULL;
      """;
    Add(command, "$id", profileId);
    Add(command, "$model", normalizedModel);
    Add(command, "$reasoningEffort", normalizedEffort);
    return await command.ExecuteNonQueryAsync(cancellationToken) == 0
      ? null
      : await ReadAsync(connection, profileId, cancellationToken);
  }

  public async Task<ProfileProposal> CreateProposalAsync(
    string kind,
    string? targetProfileId,
    string? targetProfileName,
    string proposedByProfileId,
    string proposedByName,
    string proposedName,
    string proposedAccent,
    string proposedDescription,
    string proposedPrompt,
    string? currentPrompt,
    string scope,
    string reason,
    CancellationToken cancellationToken = default)
  {
    if (kind is not ("create" or "edit"))
    {
      throw new ProfileValidationException("Proposal kind must be 'create' or 'edit'.");
    }

    if (scope is not ("permanent" or "temporary"))
    {
      throw new ProfileValidationException("Proposal scope must be 'permanent' or 'temporary'.");
    }

    if (kind == "edit" && string.IsNullOrWhiteSpace(targetProfileId))
    {
      throw new ProfileValidationException("Edit proposals require a target profile.");
    }

    var normalized = Validate(new ProfileInput(proposedName, proposedAccent, proposedPrompt));
    var trimmedReason = reason.Trim();
    if (trimmedReason.Length is < 1 or > 1024)
    {
      throw new ProfileValidationException(
        "Reason must contain between 1 and 1024 characters.");
    }

    var description = proposedDescription.Trim();
    if (description.Length > 512)
    {
      throw new ProfileValidationException(
        "Description must contain at most 512 characters.");
    }

    var proposal = new ProfileProposal(
      Guid.NewGuid().ToString("N"),
      kind,
      kind == "edit" ? targetProfileId : null,
      kind == "edit" ? targetProfileName : null,
      proposedByProfileId,
      proposedByName,
      normalized.DisplayName,
      normalized.Accent,
      description,
      normalized.PersonalityPrompt,
      currentPrompt,
      scope,
      trimmedReason,
      "pending",
      DateTimeOffset.UtcNow);

    await using var connection = await OpenAsync(cancellationToken);
    await using var transaction =
      (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
    if (kind == "edit")
    {
      await ExecuteAsync(
        connection,
        transaction,
        """
        UPDATE profile_proposals SET status = 'superseded'
        WHERE kind = 'edit' AND status = 'pending' AND target_profile_id = $target;
        """,
        cancellationToken,
        ("$target", proposal.TargetProfileId));
    }

    await ExecuteAsync(
      connection,
      transaction,
      """
      INSERT INTO profile_proposals (
        id, kind, target_profile_id, target_profile_name,
        proposed_by_profile_id, proposed_by_name, proposed_name, proposed_accent,
        proposed_description, proposed_prompt, current_prompt, scope, reason,
        status, created_at
      )
      VALUES (
        $id, $kind, $targetId, $targetName,
        $byId, $byName, $name, $accent,
        $description, $prompt, $currentPrompt, $scope, $reason,
        $status, $createdAt
      );
      """,
      cancellationToken,
      ("$id", proposal.Id),
      ("$kind", proposal.Kind),
      ("$targetId", proposal.TargetProfileId),
      ("$targetName", proposal.TargetProfileName),
      ("$byId", proposal.ProposedByProfileId),
      ("$byName", proposal.ProposedByName),
      ("$name", proposal.ProposedName),
      ("$accent", proposal.ProposedAccent),
      ("$description", proposal.ProposedDescription),
      ("$prompt", proposal.ProposedPrompt),
      ("$currentPrompt", proposal.CurrentPrompt),
      ("$scope", proposal.Scope),
      ("$reason", proposal.Reason),
      ("$status", proposal.Status),
      ("$createdAt", Format(proposal.CreatedAt)));
    await transaction.CommitAsync(cancellationToken);
    return proposal;
  }

  public async Task<IReadOnlyList<ProfileProposal>> ListPendingProposalsAsync(
    CancellationToken cancellationToken = default)
  {
    await using var connection = await OpenAsync(cancellationToken);
    await using var command = connection.CreateCommand();
    command.CommandText =
      $"SELECT {ProposalColumns} FROM profile_proposals WHERE status = 'pending' " +
      "ORDER BY created_at DESC;";

    var proposals = new List<ProfileProposal>();
    await using var reader = await command.ExecuteReaderAsync(cancellationToken);
    while (await reader.ReadAsync(cancellationToken))
    {
      proposals.Add(ReadProposal(reader));
    }

    return proposals;
  }

  public async Task<ProfileProposal?> GetProposalAsync(
    string id,
    CancellationToken cancellationToken = default)
  {
    await using var connection = await OpenAsync(cancellationToken);
    return await ReadProposalAsync(connection, id, cancellationToken);
  }

  public async Task<ProfileProposal?> UpdateProposalStatusAsync(
    string id,
    string status,
    CancellationToken cancellationToken = default)
  {
    if (status is not ("pending" or "approved" or "rejected" or "superseded"))
    {
      throw new ProfileValidationException("Unknown proposal status.");
    }

    await using var connection = await OpenAsync(cancellationToken);
    await using var command = connection.CreateCommand();
    command.CommandText = "UPDATE profile_proposals SET status = $status WHERE id = $id;";
    Add(command, "$id", id);
    Add(command, "$status", status);
    return await command.ExecuteNonQueryAsync(cancellationToken) == 0
      ? null
      : await ReadProposalAsync(connection, id, cancellationToken);
  }

  public async Task<int> GetMaxActiveWorkersAsync(
    CancellationToken cancellationToken = default)
  {
    await using var connection = await OpenAsync(cancellationToken);
    await using var command = connection.CreateCommand();
    command.CommandText = "SELECT value FROM app_settings WHERE key = $key;";
    Add(command, "$key", MaxActiveWorkersKey);
    return await command.ExecuteScalarAsync(cancellationToken) is string text &&
      int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value) &&
      value is >= 1 and <= 16
        ? value
        : DefaultMaxActiveWorkers;
  }

  public async Task SetMaxActiveWorkersAsync(
    int value,
    CancellationToken cancellationToken = default)
  {
    if (value is < 1 or > 16)
    {
      throw new ProfileValidationException(
        "Max active workers must be between 1 and 16.");
    }

    await using var connection = await OpenAsync(cancellationToken);
    await ExecuteAsync(
      connection,
      null,
      """
      INSERT INTO app_settings(key, value) VALUES ($key, $value)
      ON CONFLICT(key) DO UPDATE SET value = excluded.value;
      """,
      cancellationToken,
      ("$key", MaxActiveWorkersKey),
      ("$value", value.ToString(CultureInfo.InvariantCulture)));
  }

  private static async Task<ProfileProposal?> ReadProposalAsync(
    SqliteConnection connection,
    string id,
    CancellationToken cancellationToken)
  {
    await using var command = connection.CreateCommand();
    command.CommandText =
      $"SELECT {ProposalColumns} FROM profile_proposals WHERE id = $id;";
    Add(command, "$id", id);

    await using var reader = await command.ExecuteReaderAsync(cancellationToken);
    return await reader.ReadAsync(cancellationToken) ? ReadProposal(reader) : null;
  }

  private static ProfileProposal ReadProposal(SqliteDataReader reader)
  {
    return new ProfileProposal(
      reader.GetString(0),
      reader.GetString(1),
      reader.IsDBNull(2) ? null : reader.GetString(2),
      reader.IsDBNull(3) ? null : reader.GetString(3),
      reader.GetString(4),
      reader.GetString(5),
      reader.GetString(6),
      reader.GetString(7),
      reader.GetString(8),
      reader.GetString(9),
      reader.IsDBNull(10) ? null : reader.GetString(10),
      reader.GetString(11),
      reader.GetString(12),
      reader.GetString(13),
      DateTimeOffset.Parse(reader.GetString(14), CultureInfo.InvariantCulture));
  }

  private static ProfileInput Validate(ProfileInput input)
  {
    var displayName = input.DisplayName.Trim();
    var accent = input.Accent.Trim().ToUpperInvariant();
    var prompt = input.PersonalityPrompt.Trim();

    if (displayName.Length is < 1 or > 80)
    {
      throw new ProfileValidationException(
        "Profile name must contain between 1 and 80 characters.");
    }

    if (!NamePattern().IsMatch(displayName))
    {
      throw new ProfileValidationException(
        "Profile name cannot contain spaces; use letters, numbers, '-' or '_'.");
    }

    if (string.Equals(displayName, "everyone", StringComparison.OrdinalIgnoreCase))
    {
      throw new ProfileValidationException(
        "Profile name 'everyone' is reserved for @everyone mentions.");
    }

    if (!AccentPattern().IsMatch(accent))
    {
      throw new ProfileValidationException(
        "Accent must be a six-digit hexadecimal color, for example #29C7D8.");
    }

    if (prompt.Length is < 1 or > 16 * 1024)
    {
      throw new ProfileValidationException(
        "Personality prompt must contain between 1 and 16384 characters.");
    }

    var workingDirectory = string.IsNullOrWhiteSpace(input.WorkingDirectory)
      ? null
      : Path.GetFullPath(input.WorkingDirectory.Trim());
    if (workingDirectory is not null &&
      (!Directory.Exists(workingDirectory) || workingDirectory.StartsWith(@"\\", StringComparison.Ordinal)))
    {
      throw new ProfileValidationException("Working directory must be an existing local directory.");
    }

    return new ProfileInput(displayName, accent, prompt, input.AllowAllActions, workingDirectory);
  }

  private static AgentProfile ReadProfile(SqliteDataReader reader)
  {
    return new AgentProfile(
      reader.GetString(0),
      reader.GetString(1),
      reader.GetString(2),
      reader.GetString(3),
      DateTimeOffset.Parse(reader.GetString(4), CultureInfo.InvariantCulture),
      DateTimeOffset.Parse(reader.GetString(5), CultureInfo.InvariantCulture),
      reader.GetString(6),
      reader.IsDBNull(7) ? null : reader.GetString(7),
      reader.GetInt64(8) != 0,
      reader.IsDBNull(9)
        ? null
        : new AgentFraming(
          reader.GetString(9),
          reader.IsDBNull(10) ? null : reader.GetString(10),
          reader.IsDBNull(11) ? null : reader.GetString(11)),
      reader.IsDBNull(12) ? null : reader.GetString(12),
      reader.IsDBNull(13) ? null : reader.GetString(13),
      reader.IsDBNull(14) ? null : reader.GetString(14));
  }

  private static async Task<AgentProfile?> ReadAsync(
    SqliteConnection connection,
    string profileId,
    CancellationToken cancellationToken)
  {
    await using var command = connection.CreateCommand();
    command.CommandText =
      """
      SELECT id, display_name, accent, personality_prompt,
             prompt_updated_at, created_at, role, temp_prompt, allow_all_actions,
             quixote_system_prompt, quixote_role, quixote_instructions,
             working_directory, model, reasoning_effort
      FROM profiles
      WHERE id = $id AND deleted_at IS NULL;
      """;
    Add(command, "$id", profileId);

    await using var reader = await command.ExecuteReaderAsync(cancellationToken);
    return await reader.ReadAsync(cancellationToken)
      ? ReadProfile(reader)
      : null;
  }

  private static string? NormalizeModel(string? model)
  {
    var normalized = string.IsNullOrWhiteSpace(model) ? null : model.Trim();
    if (normalized is null)
    {
      return null;
    }
    if (normalized.Length > 200 ||
        !Regex.IsMatch(normalized, @"^[A-Za-z0-9][A-Za-z0-9._:/+-]*$"))
    {
      throw new ProfileValidationException("Copilot model must be a valid model identifier.");
    }
    return normalized;
  }

  private static string? NormalizeReasoningEffort(string? reasoningEffort)
  {
    var normalized = string.IsNullOrWhiteSpace(reasoningEffort)
      ? null
      : reasoningEffort.Trim().ToLowerInvariant();
    if (normalized is null)
    {
      return null;
    }
    if (normalized is not ("none" or "minimal" or "low" or "medium" or "high" or "xhigh" or "max"))
    {
      throw new ProfileValidationException(
        "Reasoning effort must be none, minimal, low, medium, high, xhigh, or max.");
    }
    return normalized;
  }

  private async Task<SqliteConnection> OpenAsync(
    CancellationToken cancellationToken)
  {
    var connection = new SqliteConnection(_connectionString);
    await connection.OpenAsync(cancellationToken);
    await ExecuteAsync(
      connection,
      null,
      "PRAGMA synchronous = NORMAL;",
      cancellationToken);
    return connection;
  }

  private static async Task ExecuteAsync(
    SqliteConnection connection,
    SqliteTransaction? transaction,
    string sql,
    CancellationToken cancellationToken,
    params (string Name, object? Value)[] parameters)
  {
    await using var command = connection.CreateCommand();
    command.Transaction = transaction;
    command.CommandText = sql;

    foreach (var (name, value) in parameters)
    {
      Add(command, name, value);
    }

    await command.ExecuteNonQueryAsync(cancellationToken);
  }

  private static void Add(
    SqliteCommand command,
    string name,
    object? value)
  {
    command.Parameters.AddWithValue(name, value ?? DBNull.Value);
  }

  private static string Format(DateTimeOffset value)
  {
    return value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
  }

  [GeneratedRegex("^#[0-9A-F]{6}$", RegexOptions.CultureInvariant)]
  private static partial Regex AccentPattern();

  [GeneratedRegex("^[A-Za-z0-9_-]{1,80}$", RegexOptions.CultureInvariant)]
  private static partial Regex NamePattern();
}
