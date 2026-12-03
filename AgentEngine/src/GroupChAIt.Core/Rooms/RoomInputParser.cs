using System.Globalization;
using System.Text.RegularExpressions;

namespace GroupChAIt.Core.Rooms;

public enum AgentAvailability
{
  Ready,
  Busy
}

public abstract record ParsedRoomInput;

public sealed record ParsedMessage(
  string Body,
  IReadOnlyList<string> MentionedHandles,
  bool MentionsEveryone) : ParsedRoomInput;

public sealed record ParsedJoinCommand(
  AgentAvailability? Availability,
  string? Note) : ParsedRoomInput;

public sealed record ParsedReadCommand(
  long? AfterCursor,
  int? WaitSeconds) : ParsedRoomInput;

public sealed record ParsedSetStatusCommand(
  AgentAvailability Availability,
  string? Note) : ParsedRoomInput;

public sealed record ParsedAckCommand(
  string EventId,
  string? Note) : ParsedRoomInput;

public sealed record ParsedReactCommand(
  string EventId,
  string Emoji) : ParsedRoomInput;

public sealed record ParsedNoteSetCommand(
  string Key,
  string Content) : ParsedRoomInput;

public sealed record ParsedNoteListCommand : ParsedRoomInput;

public sealed record ParsedNoteDeleteCommand(
  string Key) : ParsedRoomInput;

public sealed record ParsedGifCommand(
  string Query,
  string? Caption,
  bool SearchOnly,
  IReadOnlyList<string> MentionedHandles,
  bool MentionsEveryone) : ParsedRoomInput;

public sealed record ParsedAgentsListCommand : ParsedRoomInput;

public sealed record ParsedAgentsInspectCommand(
  string TargetName) : ParsedRoomInput;

public sealed record ParsedAgentsClearTempCommand(
  string TargetName) : ParsedRoomInput;

public sealed record ParsedAgentsProposeCreateCommand(
  string Name,
  string? Accent,
  string Reason,
  string Prompt) : ParsedRoomInput;

public sealed record ParsedAgentsProposeEditCommand(
  string TargetName,
  bool Temporary,
  string Reason,
  string Prompt) : ParsedRoomInput;

public sealed record ParsedUnknownCommand(
  string CommandName) : ParsedRoomInput;

public sealed record ParsedInvalidCommand(
  string CommandName,
  string Reason) : ParsedRoomInput;

/// <summary>
/// Pure, stateless parser for raw room input (Layer 1): classifies text as a message or
/// slash command with no I/O or profile lookups; handle resolution happens elsewhere.
/// </summary>
public static partial class RoomInputParser
{
  public static ParsedRoomInput Parse(string rawInput)
  {
    if (string.IsNullOrWhiteSpace(rawInput))
    {
      return new ParsedInvalidCommand("", "Input cannot be empty.");
    }

    var trimmed = rawInput.Trim();
    if (!trimmed.StartsWith('/'))
    {
      return ParseMessage(trimmed);
    }

    var (commandName, rest) = SplitFirstToken(trimmed[1..]);
    if (string.IsNullOrWhiteSpace(commandName))
    {
      return new ParsedInvalidCommand("/", "Command name cannot be empty.");
    }

    return commandName.ToLowerInvariant() switch
    {
      "join" => ParseJoin(rest),
      "read" => ParseRead(rest),
      "setstatus" => ParseSetStatus(rest),
      "ack" => ParseAck(rest),
      "note" => ParseNote(rest),
      "react" => ParseReact(rest),
      "gif" => ParseGif(rest),
      "agents" => ParseAgents(rest),
      _ => new ParsedUnknownCommand(commandName)
    };
  }

  public static bool IsValidNoteKey(string? key)
  {
    return key is not null && NoteKeyPattern().IsMatch(key);
  }

  public static bool TryParseAvailability(
    string? value,
    out AgentAvailability availability)
  {
    if (string.Equals(value, "ready", StringComparison.OrdinalIgnoreCase))
    {
      availability = AgentAvailability.Ready;
      return true;
    }

    if (string.Equals(value, "busy", StringComparison.OrdinalIgnoreCase))
    {
      availability = AgentAvailability.Busy;
      return true;
    }

    availability = AgentAvailability.Ready;
    return false;
  }

  public static string FormatStatus(
    AgentAvailability availability,
    string? note)
  {
    var prefix = availability == AgentAvailability.Busy ? "busy" : "ready";
    var trimmed = note?.Trim();
    return string.IsNullOrWhiteSpace(trimmed)
      ? prefix
      : $"{prefix}: {trimmed}";
  }

  private static ParsedMessage ParseMessage(string body)
  {
    var handles = new List<string>();
    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    var mentionsEveryone = false;

    foreach (Match match in MentionPattern().Matches(body))
    {
      var handle = match.Groups[1].Value;
      if (string.Equals(handle, "everyone", StringComparison.OrdinalIgnoreCase))
      {
        mentionsEveryone = true;
        continue;
      }

      if (seen.Add(handle))
      {
        handles.Add(handle);
      }
    }

    return new ParsedMessage(body, handles, mentionsEveryone);
  }

  private static ParsedRoomInput ParseJoin(string rest)
  {
    if (string.IsNullOrWhiteSpace(rest))
    {
      return new ParsedJoinCommand(null, null);
    }

    var (first, note) = SplitFirstToken(rest);
    return TryParseAvailability(first, out var availability)
      ? new ParsedJoinCommand(availability, EmptyToNull(note))
      : new ParsedJoinCommand(null, rest);
  }

  private static ParsedRoomInput ParseRead(string rest)
  {
    if (string.IsNullOrWhiteSpace(rest))
    {
      return new ParsedReadCommand(null, null);
    }

    var parts = rest.Split(
      ' ',
      StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    if (parts.Length > 2)
    {
      return new ParsedInvalidCommand(
        "read",
        "Usage: /read [afterCursor] [waitSeconds]");
    }

    if (!long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var afterCursor))
    {
      return new ParsedInvalidCommand(
        "read",
        "afterCursor must be a non-negative integer.");
    }

    int? waitSeconds = null;
    if (parts.Length == 2)
    {
      if (!int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var parsedWait) ||
          parsedWait is < 0 or > 25)
      {
        return new ParsedInvalidCommand(
          "read",
          "waitSeconds must be between 0 and 25.");
      }

      waitSeconds = parsedWait;
    }

    return new ParsedReadCommand(afterCursor, waitSeconds);
  }

  private static ParsedRoomInput ParseSetStatus(string rest)
  {
    if (string.IsNullOrWhiteSpace(rest))
    {
      return new ParsedInvalidCommand(
        "setStatus",
        "Usage: /setStatus <ready|busy> [note]");
    }

    var (value, note) = SplitFirstToken(rest);
    if (!TryParseAvailability(value, out var availability))
    {
      return new ParsedInvalidCommand(
        "setStatus",
        "Status must be 'ready' or 'busy'.");
    }

    return new ParsedSetStatusCommand(availability, EmptyToNull(note));
  }

  private static ParsedRoomInput ParseAck(string rest)
  {
    if (string.IsNullOrWhiteSpace(rest))
    {
      return new ParsedInvalidCommand(
        "ack",
        "Usage: /ack <eventId> [note]");
    }

    var (eventId, note) = SplitFirstToken(rest);
    return new ParsedAckCommand(eventId, EmptyToNull(note));
  }

  private static ParsedRoomInput ParseReact(string rest)
  {
    const string usage = "Usage: /react <eventId> <emoji>";
    var (eventId, emoji) = SplitFirstToken(rest);
    if (eventId.Length == 0 ||
        emoji.Length == 0 ||
        emoji.Any(char.IsWhiteSpace))
    {
      return new ParsedInvalidCommand("react", usage);
    }

    return new ParsedReactCommand(eventId, emoji);
  }

  private static ParsedRoomInput ParseGif(string rest)
  {
    const string usage = "Usage: /gif <query> [-- <caption>] | /gif search <query>";
    if (string.IsNullOrWhiteSpace(rest))
    {
      return new ParsedInvalidCommand("gif", usage);
    }

    var (first, afterFirst) = SplitFirstToken(rest);
    if (string.Equals(first, "search", StringComparison.OrdinalIgnoreCase))
    {
      if (string.IsNullOrWhiteSpace(afterFirst) || afterFirst.Length > 120)
      {
        return new ParsedInvalidCommand("gif", usage);
      }

      return new ParsedGifCommand(afterFirst, null, SearchOnly: true, [], false);
    }

    var query = rest;
    string? caption = null;
    var splitIdx = rest.IndexOf(" -- ", StringComparison.Ordinal);
    if (splitIdx >= 0)
    {
      query = rest[..splitIdx].Trim();
      caption = EmptyToNull(rest[(splitIdx + 4)..]);
    }

    if (query.Length is < 1 or > 120)
    {
      return new ParsedInvalidCommand(
        "gif",
        "GIF query must be 1-120 characters. " + usage);
    }

    var parsedCaption = caption is null ? null : ParseMessage(caption);
    return new ParsedGifCommand(
      query,
      caption,
      SearchOnly: false,
      parsedCaption?.MentionedHandles ?? [],
      parsedCaption?.MentionsEveryone ?? false);
  }

  private static ParsedRoomInput ParseNote(string rest)
  {
    const string usage =
      "Usage: /note set <key> <text> | /note list | /note delete <key>";
    var (action, afterAction) = SplitFirstToken(rest);

    switch (action.ToLowerInvariant())
    {
      case "list" when afterAction.Length == 0:
        return new ParsedNoteListCommand();

      case "set":
      {
        var (key, content) = SplitFirstToken(afterAction);
        if (!IsValidNoteKey(key))
        {
          return new ParsedInvalidCommand(
            "note",
            "Note key must be 1-64 characters of letters, digits, '_' or '-'. " + usage);
        }

        if (content.Length is < 1 or > 2048)
        {
          return new ParsedInvalidCommand(
            "note",
            "Note text must be 1-2048 characters.");
        }

        return new ParsedNoteSetCommand(key, content);
      }

      case "delete":
      {
        var (key, extra) = SplitFirstToken(afterAction);
        return IsValidNoteKey(key) && extra.Length == 0
          ? new ParsedNoteDeleteCommand(key)
          : new ParsedInvalidCommand("note", usage);
      }

      default:
        return new ParsedInvalidCommand("note", usage);
    }
  }

  private static ParsedRoomInput ParseAgents(string rest)
  {
    const string usage =
      "Usage: /agents list | /agents inspect <name> | /agents clear-temp <name> | " +
      "/agents propose-create <name> [--accent #hex] --reason <text> -- <prompt> | " +
      "/agents propose-edit <name> --scope <temp|perm> --reason <text> -- <prompt>";
    var (action, afterAction) = SplitFirstToken(rest);

    switch (action.ToLowerInvariant())
    {
      case "list" when afterAction.Length == 0:
        return new ParsedAgentsListCommand();

      case "inspect" or "clear-temp":
      {
        if (afterAction.Length == 0 || afterAction.Any(char.IsWhiteSpace))
        {
          return new ParsedInvalidCommand("agents", usage);
        }

        return action.Equals("inspect", StringComparison.OrdinalIgnoreCase)
          ? new ParsedAgentsInspectCommand(afterAction)
          : new ParsedAgentsClearTempCommand(afterAction);
      }

      case "propose-create" or "propose-edit":
      {
        // The first standalone "--" ends the flags; everything after it is the prompt, verbatim.
        var delimiter = PromptDelimiterPattern().Match(afterAction);
        if (!delimiter.Success)
        {
          return new ParsedInvalidCommand("agents", usage);
        }

        var prompt = afterAction[(delimiter.Index + delimiter.Length)..].Trim();
        var parts = AgentFlagPattern().Split(" " + afterAction[..delimiter.Index]);
        var name = parts[0].Trim();
        string? accent = null;
        string? scope = null;
        string? reason = null;
        for (var i = 1; i + 1 < parts.Length; i += 2)
        {
          var value = parts[i + 1].Trim();
          switch (parts[i])
          {
            case "accent":
              accent = value;
              break;
            case "scope":
              scope = value;
              break;
            default:
              reason = value;
              break;
          }
        }

        if (name.Length == 0 ||
            name.Any(char.IsWhiteSpace) ||
            string.IsNullOrEmpty(reason) ||
            prompt.Length == 0)
        {
          return new ParsedInvalidCommand("agents", usage);
        }

        if (action.Equals("propose-create", StringComparison.OrdinalIgnoreCase))
        {
          return new ParsedAgentsProposeCreateCommand(name, accent, reason, prompt);
        }

        return scope?.ToLowerInvariant() switch
        {
          "temp" or "temporary" => new ParsedAgentsProposeEditCommand(name, true, reason, prompt),
          "perm" or "permanent" => new ParsedAgentsProposeEditCommand(name, false, reason, prompt),
          _ => new ParsedInvalidCommand("agents", "--scope must be 'temp' or 'perm'. " + usage)
        };
      }

      default:
        return new ParsedInvalidCommand("agents", usage);
    }
  }

  private static (string First, string Remainder) SplitFirstToken(string text)
  {
    var trimmed = text.Trim();
    var spaceIndex = trimmed.IndexOfAny([' ', '\t', '\r', '\n']);
    if (spaceIndex < 0)
    {
      return (trimmed, string.Empty);
    }

    return (trimmed[..spaceIndex], trimmed[(spaceIndex + 1)..].Trim());
  }

  private static string? EmptyToNull(string text)
  {
    return string.IsNullOrWhiteSpace(text) ? null : text;
  }

  [GeneratedRegex(@"\A[A-Za-z0-9_-]{1,64}\z", RegexOptions.CultureInvariant)]
  private static partial Regex NoteKeyPattern();

  [GeneratedRegex(@"(?<=\s)--(?=\s|\z)", RegexOptions.CultureInvariant)]
  private static partial Regex PromptDelimiterPattern();

  [GeneratedRegex(@"\s--(accent|scope|reason)\s+", RegexOptions.CultureInvariant)]
  private static partial Regex AgentFlagPattern();

  // The (?<!\w) lookbehind skips emails such as a@b.com; only standalone @handle tokens match.
  [GeneratedRegex(@"(?<!\w)@([A-Za-z0-9_-]+)\b", RegexOptions.CultureInvariant)]
  private static partial Regex MentionPattern();
}
