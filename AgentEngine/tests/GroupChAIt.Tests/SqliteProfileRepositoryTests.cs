using GroupChAIt.Core.Profiles;

namespace GroupChAIt.Tests;

public sealed class SqliteProfileRepositoryTests
{
  [Fact]
  public async Task Initialize_is_safe_when_app_restarts()
  {
    await using var scope = await ProfileTestScope.CreateAsync();

    await scope.Repository.InitializeAsync();
    var profiles = await scope.Repository.ListAsync();

    Assert.Empty(profiles);
  }

  [Fact]
  public async Task Profiles_round_trip_without_persisting_raw_tokens()
  {
    await using var scope = await ProfileTestScope.CreateAsync();
    var created = await scope.Repository.CreateAsync(
      new ProfileInput(
        "Architect",
        "#29c7d8",
        "Design the smallest complete solution."));

    var profiles = await scope.Repository.ListAsync();
    Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    var dbText = await File.ReadAllBytesAsync(scope.DatabasePath);

    Assert.Single(profiles);
    Assert.Equal("Architect", profiles[0].DisplayName);
    Assert.Equal("#29C7D8", profiles[0].Accent);
    Assert.NotEmpty(created.RawToken);
    Assert.False(ContainsSequence(
      dbText,
      System.Text.Encoding.UTF8.GetBytes(created.RawToken)));
  }

  [Fact]
  public async Task Updating_preserves_the_profile_and_updates_prompt_time()
  {
    await using var scope = await ProfileTestScope.CreateAsync();
    var created = await scope.Repository.CreateAsync(
      new ProfileInput("Architect", "#29C7D8", "First prompt."));

    var updated = await scope.Repository.UpdateAsync(
      created.Profile.Id,
      new ProfileInput("Architect-Prime", "#8A72FF", "Updated prompt."));

    Assert.NotNull(updated);
    Assert.Equal("Architect-Prime", updated.DisplayName);
    Assert.Equal("#8A72FF", updated.Accent);
    Assert.Equal("Updated prompt.", updated.PersonalityPrompt);
    Assert.True(updated.PromptUpdatedAt >= created.Profile.PromptUpdatedAt);
    Assert.Equal(updated, (await scope.Repository.ListAsync()).Single());
  }

  [Fact]
  public async Task Active_profile_names_are_unique_without_blocking_soft_deleted_names()
  {
    await using var scope = await ProfileTestScope.CreateAsync();
    var original = await scope.Repository.CreateAsync(
      new ProfileInput("Architect", "#29C7D8", "Prompt."));

    await Assert.ThrowsAsync<ProfileConflictException>(() =>
      scope.Repository.CreateAsync(
        new ProfileInput("architect", "#8A72FF", "Other prompt.")));

    Assert.True(await scope.Repository.DeleteAsync(original.Profile.Id));
    var replacement = await scope.Repository.CreateAsync(
      new ProfileInput("Architect", "#31A57A", "Replacement."));

    Assert.NotEqual(original.Profile.Id, replacement.Profile.Id);
    Assert.Single(await scope.Repository.ListAsync());
  }

  [Fact]
  public async Task Rotating_token_invalidates_the_previous_token()
  {
    await using var scope = await ProfileTestScope.CreateAsync();
    var created = await scope.Repository.CreateAsync(
      new ProfileInput("Architect", "#29C7D8", "Prompt."));

    var replacement = await scope.Repository.RegenerateTokenAsync(
      created.Profile.Id);

    Assert.NotNull(replacement);
    Assert.NotEqual(created.RawToken, replacement);
    Assert.Null(await scope.Repository.FindByTokenAsync(created.RawToken));
    Assert.Equal(
      created.Profile.Id,
      (await scope.Repository.FindByTokenAsync(replacement!))!.Id);
  }

  [Fact]
  public async Task Invalid_profile_input_is_rejected_before_writing()
  {
    await using var scope = await ProfileTestScope.CreateAsync();

    await Assert.ThrowsAsync<ProfileValidationException>(() =>
      scope.Repository.CreateAsync(
        new ProfileInput("", "#29C7D8", "Prompt.")));
    await Assert.ThrowsAsync<ProfileValidationException>(() =>
      scope.Repository.CreateAsync(
        new ProfileInput("has space", "#29C7D8", "Prompt.")));
    await Assert.ThrowsAsync<ProfileValidationException>(() =>
      scope.Repository.CreateAsync(
        new ProfileInput("everyone", "#29C7D8", "Prompt.")));
    await Assert.ThrowsAsync<ProfileValidationException>(() =>
      scope.Repository.CreateAsync(
        new ProfileInput("Architect", "cyan", "Prompt.")));

    Assert.Empty(await scope.Repository.ListAsync());
  }

  [Fact]
  public async Task Delete_revokes_the_token_and_preserves_the_record()
  {
    await using var scope = await ProfileTestScope.CreateAsync();
    var created = await scope.Repository.CreateAsync(
      new ProfileInput("Architect", "#29C7D8", "Prompt."));

    Assert.True(await scope.Repository.DeleteAsync(created.Profile.Id));
    Assert.Null(await scope.Repository.FindByTokenAsync(created.RawToken));
    Assert.Empty(await scope.Repository.ListAsync());
    Assert.True(File.Exists(scope.DatabasePath));
  }

  private static bool ContainsSequence(byte[] haystack, byte[] needle)
  {
    return haystack.AsSpan().IndexOf(needle) >= 0;
  }

  private sealed class ProfileTestScope : IAsyncDisposable
  {
    private ProfileTestScope(string directory, string databasePath)
    {
      Directory = directory;
      DatabasePath = databasePath;
      Repository = new SqliteProfileRepository(databasePath);
    }

    public string Directory { get; }
    public string DatabasePath { get; }
    public SqliteProfileRepository Repository { get; }

    public static async Task<ProfileTestScope> CreateAsync()
    {
      var directory = Path.Combine(
        Path.GetTempPath(),
        "GroupChAIt.Tests",
        Guid.NewGuid().ToString("N"));
      var scope = new ProfileTestScope(
        directory,
        Path.Combine(directory, "room.db"));
      await scope.Repository.InitializeAsync();
      return scope;
    }

    public ValueTask DisposeAsync()
    {
      Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
      if (System.IO.Directory.Exists(Directory))
      {
        System.IO.Directory.Delete(Directory, true);
      }

      return ValueTask.CompletedTask;
    }
  }
}
