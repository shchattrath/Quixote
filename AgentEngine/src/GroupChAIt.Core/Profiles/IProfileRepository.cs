namespace GroupChAIt.Core.Profiles;

public interface IProfileRepository
{
  Task InitializeAsync(CancellationToken cancellationToken = default);

  Task<IReadOnlyList<AgentProfile>> ListAsync(
    CancellationToken cancellationToken = default);

  Task<CreateProfileResult> CreateAsync(
    ProfileInput input,
    CancellationToken cancellationToken = default);

  Task<AgentProfile?> UpdateAsync(
    string profileId,
    ProfileInput input,
    CancellationToken cancellationToken = default);

  Task<bool> DeleteAsync(
    string profileId,
    CancellationToken cancellationToken = default);

  Task<string?> RegenerateTokenAsync(
    string profileId,
    CancellationToken cancellationToken = default);

  Task<AgentProfile?> FindByTokenAsync(
    string rawToken,
    CancellationToken cancellationToken = default);

  // Returns a result only when a new lead profile was created, so the caller can write its MCP config.
  Task<CreateProfileResult?> EnsureLeadProfileAsync(
    CancellationToken cancellationToken = default);

  Task<AgentProfile?> SetTempPromptAsync(
    string profileId,
    string? tempPrompt,
    CancellationToken cancellationToken = default);

  Task<AgentProfile?> SetQuixoteFramingAsync(
    string profileId,
    AgentFraming framing,
    CancellationToken cancellationToken = default);

  Task<AgentProfile?> SetModelSettingsAsync(
    string profileId,
    string? model,
    string? reasoningEffort,
    CancellationToken cancellationToken = default,
    string? provider = null);

  Task<ProfileProposal> CreateProposalAsync(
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
    CancellationToken cancellationToken = default);

  Task<IReadOnlyList<ProfileProposal>> ListPendingProposalsAsync(
    CancellationToken cancellationToken = default);

  Task<ProfileProposal?> GetProposalAsync(
    string id,
    CancellationToken cancellationToken = default);

  Task<ProfileProposal?> UpdateProposalStatusAsync(
    string id,
    string status,
    CancellationToken cancellationToken = default);

  Task<int> GetMaxActiveWorkersAsync(
    CancellationToken cancellationToken = default);

  Task SetMaxActiveWorkersAsync(
    int value,
    CancellationToken cancellationToken = default);
}
