using System.Text.Json.Serialization;

namespace Quixote.Engines.OpenBot;

// Wire shapes of the openbot-fork-bridge-v1 contract (docs/engines/openbot-fork-bridge.md).
// Written from Quixote's bridge specification; no OpenBot source is copied.

internal sealed record StatusResponseDto(
  string? Protocol,
  string? EngineId,
  bool Available,
  string? Detail);

internal sealed record AgentDto(string Id, string Name);

internal sealed record FramingDto(
  string SystemPrompt,
  [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Role,
  [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Instructions);

internal sealed record SendMessageRequestDto(
  string Text,
  string ClientMessageId,
  [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] FramingDto? Framing = null);

internal sealed record MessageReceiptDto(string MessageId, List<DeliveryReceiptDto>? Deliveries);

internal sealed record DeliveryReceiptDto(string Id, string RecipientAgentId, string? Status, int? Position);

internal sealed record DeliveryStateDto(string Id, string? Status, string? TurnId, string? Error, string? Answer);

internal sealed record PendingDto(
  List<PromptDto>? Prompts,
  List<ApprovalDto>? Approvals,
  List<HandoffDto>? Handoffs);

internal sealed record PromptDto(
  string RequestId,
  bool RequiresEngineUi,
  List<QuestionDto>? Questions);

internal sealed record QuestionDto(string Id, string? Header, string Question, List<OptionDto>? Options);

internal sealed record OptionDto(string Label, string? Description);

internal sealed record ApprovalDto(
  string RequestId,
  string? Kind,
  string? Command,
  string? WorkingDirectory,
  string? Reason,
  string? GrantRoot,
  string? PermissionsJson);

internal sealed record HandoffDto(string RequestId, string Kind);

internal sealed record AnswerPromptRequestDto(IReadOnlyDictionary<string, IReadOnlyList<string>> Answers);

internal sealed record ApprovalResponseRequestDto(string Decision);

internal sealed record SettingsRequestDto(
  [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Provider,
  [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Model,
  [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ReasoningEffort,
  [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ProviderAccountId);

internal sealed record SettingsResponseDto(
  string Id,
  string Name,
  string? Provider,
  string? Model,
  string? ReasoningEffort,
  string? ProviderAccountId);

public sealed record OpenBotMarketplaceSnapshot(
  IReadOnlyList<OpenBotMarketplacePlugin> Plugins,
  IReadOnlyList<OpenBotMarketplaceServer> Servers);

public sealed record OpenBotMarketplacePlugin(
  string Slug,
  string Name,
  string Tagline,
  string Description,
  string Category,
  string CreatorName,
  string? IconUrl,
  string Version,
  bool Featured,
  string UpdatedAt,
  string? WebsiteUrl,
  string? PrivacyPolicyUrl,
  string? TermsUrl,
  bool Installed,
  bool Enabled,
  IReadOnlyList<OpenBotMarketplacePrompt> Prompts,
  IReadOnlyList<OpenBotMarketplaceApp> Apps);

public sealed record OpenBotMarketplacePrompt(string Id, string Text);

public sealed record OpenBotMarketplaceApp(
  string Id,
  string Name,
  string Description,
  string? IconUrl,
  string Transport,
  IReadOnlyList<string> Setup);

public sealed record OpenBotMarketplaceServer(
  string Id,
  string Name,
  string Transport,
  bool Enabled,
  string? CatalogSlug);
