using GroupChAIt.Core.Rooms;

namespace GroupChAIt.Tests;

public sealed class RoomInputParserTests
{
  [Fact]
  public void Plain_text_extracts_unique_mentions_and_ignores_emails()
  {
    var parsed = Assert.IsType<ParsedMessage>(
      RoomInputParser.Parse(
        "Hey @Commedian and @comedic-relief (cc @commedian, test@example.com)!"));

    Assert.False(parsed.MentionsEveryone);
    Assert.Equal(["Commedian", "comedic-relief"], parsed.MentionedHandles);
  }

  [Fact]
  public void React_command_parses_event_and_emoji_and_rejects_bad_input()
  {
    var parsed = Assert.IsType<ParsedReactCommand>(
      RoomInputParser.Parse("/react evt_1 👍"));
    Assert.Equal("evt_1", parsed.EventId);
    Assert.Equal("👍", parsed.Emoji);

    Assert.IsType<ParsedInvalidCommand>(RoomInputParser.Parse("/react"));
    Assert.IsType<ParsedInvalidCommand>(RoomInputParser.Parse("/react evt_1"));
    Assert.IsType<ParsedInvalidCommand>(RoomInputParser.Parse("/react evt_1 👍 nice"));
  }

  [Fact]
  public void Everyone_mention_is_tracked_separately_from_handles()
  {
    var parsed = Assert.IsType<ParsedMessage>(
      RoomInputParser.Parse("@everyone please check @Architect's diff"));

    Assert.True(parsed.MentionsEveryone);
    Assert.Equal(["Architect"], parsed.MentionedHandles);
  }

  [Fact]
  public void Note_commands_parse_set_list_and_delete()
  {
    var set = Assert.IsType<ParsedNoteSetCommand>(
      RoomInputParser.Parse("/note set api-style Use REST, not RPC."));
    Assert.Equal("api-style", set.Key);
    Assert.Equal("Use REST, not RPC.", set.Content);

    Assert.IsType<ParsedNoteListCommand>(RoomInputParser.Parse("/NOTE list"));
    Assert.Equal(
      "api-style",
      Assert.IsType<ParsedNoteDeleteCommand>(
        RoomInputParser.Parse("/note delete api-style")).Key);
  }

  [Theory]
  [InlineData("/note")]
  [InlineData("/note set")]
  [InlineData("/note set only-key")]
  [InlineData("/note set bad.key text")]
  [InlineData("/note delete")]
  [InlineData("/note delete a b")]
  [InlineData("/note list extra")]
  [InlineData("/note frobnicate x")]
  public void Note_commands_reject_malformed_input(string input)
  {
    Assert.IsType<ParsedInvalidCommand>(RoomInputParser.Parse(input));
  }

  [Fact]
  public void Note_set_rejects_oversized_content()
  {
    Assert.IsType<ParsedInvalidCommand>(
      RoomInputParser.Parse("/note set k " + new string('x', 2049)));
  }

  [Fact]
  public void SetStatus_enforces_ready_or_busy_enum()
  {
    var busy = Assert.IsType<ParsedSetStatusCommand>(
      RoomInputParser.Parse("/setStatus busy refactoring parser"));
    Assert.Equal(AgentAvailability.Busy, busy.Availability);
    Assert.Equal("refactoring parser", busy.Note);

    var ready = Assert.IsType<ParsedSetStatusCommand>(
      RoomInputParser.Parse("/setStatus READY"));
    Assert.Equal(AgentAvailability.Ready, ready.Availability);
    Assert.Null(ready.Note);

    Assert.IsType<ParsedInvalidCommand>(
      RoomInputParser.Parse("/setStatus away"));
  }

  [Fact]
  public void Read_and_ack_and_join_parse_arguments()
  {
    var join = Assert.IsType<ParsedJoinCommand>(
      RoomInputParser.Parse("/join busy starting build"));
    Assert.Equal(AgentAvailability.Busy, join.Availability);
    Assert.Equal("starting build", join.Note);

    var read = Assert.IsType<ParsedReadCommand>(
      RoomInputParser.Parse("/read 42 15"));
    Assert.Equal(42L, read.AfterCursor);
    Assert.Equal(15, read.WaitSeconds);

    var ack = Assert.IsType<ParsedAckCommand>(
      RoomInputParser.Parse("/ack evt-123 done"));
    Assert.Equal("evt-123", ack.EventId);
    Assert.Equal("done", ack.Note);
  }

  [Fact]
  public void Unknown_slash_commands_are_reported_distinctly()
  {
    var unknown = Assert.IsType<ParsedUnknownCommand>(
      RoomInputParser.Parse("/dance now"));

    Assert.Equal("dance", unknown.CommandName);
  }
}
