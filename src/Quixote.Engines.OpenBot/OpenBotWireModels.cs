using System.Text.Json;
using System.Text.Json.Serialization;

namespace Quixote.Engines.OpenBot;

// Wire shapes of OpenBot's Local scripts API (docs/automation.md in nightly-labs/openbot).
// Written from the public documentation; no OpenBot source is copied.

internal sealed record AgentDto(string Id, string Name);

internal sealed record SendMessageRequestDto(string Text, string ClientMessageId);

internal sealed record MessageReceiptDto(string MessageId, List<DeliveryReceiptDto>? Deliveries);

internal sealed record DeliveryReceiptDto(string Id, string RecipientAgentId, string? Status, int? Position);

internal sealed record DeliveryStateDto(string Id, string? Status, string? TurnId, string? Error, string? Answer);

internal sealed record PendingDto(
  List<PromptDto>? Prompts,
  List<ApprovalDto>? Approvals,
  List<BrowserTakeoverDto>? BrowserTakeovers);

internal sealed record PromptDto(string RequestId, bool RequiresOpenBot, List<QuestionDto>? Questions);

internal sealed record QuestionDto(string Id, string? Header, string Question, List<OptionDto>? Options);

internal sealed record OptionDto(string Label, string? Description);

internal sealed record ApprovalDto(
  string RequestId,
  string? Kind,
  string? Command,
  string? Cwd,
  string? Reason,
  string? GrantRoot,
  JsonElement? Permissions);

internal sealed record BrowserTakeoverDto(string RequestId);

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
