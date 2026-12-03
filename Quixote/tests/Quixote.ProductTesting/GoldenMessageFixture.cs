namespace Quixote.ProductTesting;

public sealed record SyntheticProductFixture(
  string Version,
  string AgentId,
  string AgentName,
  string RoomId,
  string SessionId,
  string ClientMessageId,
  string Prompt,
  string ExpectedAnswer,
  IReadOnlyList<ReplayTurnFixture> ReplayTurns);

public sealed record ReplayTurnFixture(
  ReplayPromptKind PromptKind,
  string ExpectedPrompt,
  IReadOnlyList<ReplayEventFixture> Events);

public sealed record ReplayEventFixture(
  ReplayEventKind Kind,
  string Detail,
  string? ToolCallId = null,
  string? Status = null);

public enum ReplayPromptKind
{
  Join,
  Wake,
}

public enum ReplayEventKind
{
  Session,
  MessageChunk,
  ToolUpdate,
  ToolInvocation,
}

public static class ProductTestFixtures
{
  public static SyntheticProductFixture GoldenMessage { get; } = new(
    Version: "1",
    AgentId: "00000000-0000-4000-8000-000000000001",
    AgentName: "Product Testing Lead",
    RoomId: "00000000-0000-4000-8000-000000000002",
    SessionId: "00000000-0000-4000-8000-000000000003",
    ClientMessageId: "product-test-golden-message-0001",
    Prompt: "Run the release gate.",
    ExpectedAnswer: "Release gate passed.",
    ReplayTurns:
    [
      new ReplayTurnFixture(
        ReplayPromptKind.Join,
        "Call the groupchait MCP tool with input '/join' and cwd '{cwd}', then follow the returned personality instructions. Do not spawn subagents.",
        [
          new ReplayEventFixture(ReplayEventKind.Session, "assistant.turn_start"),
          new ReplayEventFixture(ReplayEventKind.ToolUpdate, "Join room", "join-tool", "pending"),
          new ReplayEventFixture(ReplayEventKind.ToolInvocation, "join", "join-tool"),
          new ReplayEventFixture(ReplayEventKind.ToolUpdate, "Join room", "join-tool", "completed"),
          new ReplayEventFixture(ReplayEventKind.MessageChunk, "Joined."),
          new ReplayEventFixture(ReplayEventKind.Session, "assistant.idle"),
        ]),
      new ReplayTurnFixture(
        ReplayPromptKind.Wake,
        "{wake-prompt}",
        [
          new ReplayEventFixture(ReplayEventKind.Session, "assistant.turn_start"),
          new ReplayEventFixture(ReplayEventKind.ToolUpdate, "Read and reply", "reply-tool", "pending"),
          new ReplayEventFixture(ReplayEventKind.ToolInvocation, "complete-delivery", "reply-tool"),
          new ReplayEventFixture(ReplayEventKind.ToolUpdate, "Read and reply", "reply-tool", "completed"),
          new ReplayEventFixture(ReplayEventKind.MessageChunk, "Release gate passed."),
          new ReplayEventFixture(ReplayEventKind.Session, "assistant.idle"),
        ]),
    ]);
}
