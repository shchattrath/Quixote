namespace GroupChAIt.Core.Profiles;

public static class ProfileRoles
{
  public const string Lead = "lead";
  public const string Worker = "worker";
}

public static class AgentProviders
{
  public const string Copilot = "copilot";
  public const string Antigravity = "antigravity";

  public static bool IsSupported(string? provider) =>
    string.IsNullOrWhiteSpace(provider) ||
    provider.Trim().Equals(Copilot, StringComparison.OrdinalIgnoreCase) ||
    provider.Trim().Equals(Antigravity, StringComparison.OrdinalIgnoreCase);

  public static string Normalize(string? provider)
  {
    if (string.IsNullOrWhiteSpace(provider))
    {
      return Copilot;
    }

    var trimmed = provider.Trim().ToLowerInvariant();
    return trimmed is Copilot or Antigravity
      ? trimmed
      : throw new ProfileValidationException(
        $"Provider must be '{Copilot}' or '{Antigravity}'.");
  }
}

public sealed record AgentProfile(
  string Id,
  string DisplayName,
  string Accent,
  string PersonalityPrompt,
  DateTimeOffset PromptUpdatedAt,
  DateTimeOffset CreatedAt,
  string Role = ProfileRoles.Worker,
  string? TempPrompt = null,
  bool AllowAllActions = false,
  AgentFraming? QuixoteFraming = null,
  string? WorkingDirectory = null,
  string? Model = null,
  string? ReasoningEffort = null,
  string Provider = AgentProviders.Copilot)
{
  public string EffectivePrompt =>
    FormatFraming(string.IsNullOrWhiteSpace(TempPrompt) ? PersonalityPrompt : TempPrompt);

  private string FormatFraming(string basePrompt)
  {
    if (QuixoteFraming is null)
    {
      return basePrompt;
    }

    return string.Join(
      "\n\n",
      new[]
      {
        QuixoteFraming.SystemPrompt,
        string.IsNullOrWhiteSpace(QuixoteFraming.Role) ? null : $"Role: {QuixoteFraming.Role}",
        QuixoteFraming.Instructions,
        basePrompt
      }.Where(part => !string.IsNullOrWhiteSpace(part)));
  }
}

public sealed record AgentFraming(
  string SystemPrompt,
  string? Role = null,
  string? Instructions = null);

public sealed record ProfileProposal(
  string Id,
  string Kind,
  string? TargetProfileId,
  string? TargetProfileName,
  string ProposedByProfileId,
  string ProposedByName,
  string ProposedName,
  string ProposedAccent,
  string ProposedDescription,
  string ProposedPrompt,
  string? CurrentPrompt,
  string Scope,
  string Reason,
  string Status,
  DateTimeOffset CreatedAt);

public sealed record CreateProfileResult(
  AgentProfile Profile,
  string RawToken);

public sealed record ProfileInput(
  string DisplayName,
  string Accent,
  string PersonalityPrompt,
  bool AllowAllActions = false,
  string? WorkingDirectory = null);
