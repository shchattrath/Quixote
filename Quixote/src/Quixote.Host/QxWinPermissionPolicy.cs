using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Quixote.Engine;

namespace Quixote.Host;

/// <summary>
/// Approves a single `qx win` command without asking (allow_once only). Anything the shell would do
/// besides running qx, or a --file outside the workspace and temp folders, is left to the user.
/// </summary>
public static partial class QxWinPermissionPolicy
{
  // qx.cmd runs under cmd.exe, which quotes differently, so Windows keeps the strict text check.
  private static readonly string[] WindowsForbidden =
    [";", "&", "|", "`", "$(", ">", "<", "\n", "\r", "%", "^", "!"];

  public static string? TryAutoApprove(PermissionRequest request) => TryAutoApprove(request, workspace: null);

  public static string? TryAutoApprove(PermissionRequest request, string? workspace)
  {
    var command = ExtractCommand(request.Detail)?.Trim();
    if (command is null ||
        (OperatingSystem.IsWindows() && !IsPlainForWindows(command)) ||
        SplitWords(command) is not ["qx", "win", ..] words ||
        !HasPlainNames(words) ||
        !FilesAreAllowed(words, workspace))
    {
      return null;
    }

    // Never auto-select allow_always; require an explicit allow_once option.
    foreach (var option in request.Options)
    {
      if (string.Equals(option.Kind, "allow_once", StringComparison.OrdinalIgnoreCase) ||
          (option.OptionId.Contains("allow_once", StringComparison.OrdinalIgnoreCase) &&
           !option.OptionId.Contains("always", StringComparison.OrdinalIgnoreCase)))
      {
        return option.OptionId;
      }
    }

    return null;
  }

  private static bool IsPlainForWindows(string command) =>
    command.Length <= 1000 &&
    !WindowsForbidden.Any(token => command.Contains(token, StringComparison.Ordinal)) &&
    !command.Replace("'", "").Replace("\"", "").Replace("\\", "").Contains("--file", StringComparison.Ordinal);

  // qx reads the word after --file, so every such word must be a file the agent may show.
  private static bool FilesAreAllowed(List<string> words, string? workspace)
  {
    for (var i = 2; i < words.Count; i++)
    {
      if (words[i] == "--file" && (i + 1 >= words.Count || !IsAllowedFile(words[i + 1], workspace)))
      {
        return false;
      }
    }

    return true;
  }

  private static bool IsAllowedFile(string path, string? workspace)
  {
    if (path.Length == 0 || (!Path.IsPathRooted(path) && workspace is null))
    {
      return false;
    }

    try
    {
      // Not Path.GetFullPath: it removes ".." before symlinks are followed, unlike the shell's tools.
      var real = RealPath(Path.IsPathRooted(path) ? path : workspace + Path.DirectorySeparatorChar + path);
      if (real is null || !File.Exists(real))
      {
        return false;
      }

      var roots = new List<string?> { RealPath(Path.GetTempPath()), OperatingSystem.IsWindows() ? null : RealPath("/tmp") };
      var home = RealPath(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
      // A workspace that holds the whole home folder would open keys and other private files.
      if (workspace is not null && RealPath(workspace) is { } folder && home is not null && !IsInside(home + Path.DirectorySeparatorChar, folder))
      {
        roots.Add(folder);
      }

      return roots.Any(root => root is not null && IsInside(real, root));
    }
    catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
    {
      return false;
    }
  }

  private static bool IsInside(string path, string folder) =>
    path.StartsWith(Path.TrimEndingDirectorySeparator(folder) + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
    (Path.TrimEndingDirectorySeparator(folder).Length == 0 && Path.IsPathRooted(path));

  // Follows every symlink on the way, as opening the file would. Null on a link loop.
  private static string? RealPath(string path, int depth = 0)
  {
    if (depth > 32 || path.Length == 0)
    {
      return null;
    }

    var current = Path.GetPathRoot(path)!;
    foreach (var part in path[current.Length..].Split(['/', Path.DirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
    {
      if (part == ".") continue;
      if (part == "..")
      {
        current = Path.GetDirectoryName(current) ?? current;
        continue;
      }

      var next = Path.Combine(current, part);
      if (new FileInfo(next).LinkTarget is { } target)
      {
        var full = Path.IsPathRooted(target) ? target : current + Path.DirectorySeparatorChar + target;
        if (RealPath(full, depth + 1) is not { } resolved) return null;
        next = resolved;
      }

      current = next;
    }

    return current;
  }

  // qx puts these arguments into a URL (and a tool name into JSON), where ../, {..} or a quote
  // would reach another host route, so only plain names are approved.
  private static readonly string[] SubcommandsWithName =
    ["get", "state", "tools", "call", "close", "data", "template", "patch"];

  // Anything else, such as g\et or get,x, is a word a shell would read differently.
  private static readonly string[] Subcommands =
    [.. SubcommandsWithName, "list", "html", "shelf", "templates", "create"];

  [GeneratedRegex(@"^[A-Za-z0-9_-]+\z", RegexOptions.CultureInvariant)]
  private static partial Regex PlainName();

  private static bool HasPlainNames(List<string> words) =>
    words.Count < 3 || (Subcommands.Contains(words[2]) &&
    (!SubcommandsWithName.Contains(words[2]) ||
      words.Skip(3).Take(words[2] == "call" ? 2 : 1).All(PlainName().IsMatch)));

  /// <summary>
  /// The words sh passes to qx. Null when the shell would do more than that (chaining, redirects,
  /// variables, globs, open quotes), so what is checked is not what runs.
  /// </summary>
  private static List<string>? SplitWords(string command)
  {
    var words = new List<string>();
    var word = new StringBuilder();
    var started = false;
    var quote = '\0';
    for (var i = 0; i < command.Length; i++)
    {
      var c = command[i];
      if (quote == '\0' && c is ' ' or '\t')
      {
        if (started) words.Add(word.ToString());
        word.Clear();
        started = false;
        continue;
      }

      var startsWord = !started;
      started = true;
      if (quote != '\0' && c == quote) quote = '\0';
      else if (quote == '\'') word.Append(c);
      else if (quote == '"')
      {
        if (c is '$' or '`') return null;
        if (c == '\\' && i + 1 < command.Length && command[i + 1] is '"' or '\\' or '$' or '`') c = command[++i];
        word.Append(c);
      }
      else if (c is '\'' or '"') quote = c;
      else if (c == '\\')
      {
        // sh drops the backslash and keeps the next character; a backslash-newline joins the lines.
        if (++i >= command.Length || command[i] == '\r') return null;
        if (command[i] != '\n') word.Append(command[i]);
        else if (startsWord) started = false;
      }
      else if (";&|<>()$`\n\r{}*?[]%^!".Contains(c) || (startsWord && c is '~' or '#' or '=')) return null;
      else word.Append(c);
    }

    if (quote != '\0') return null;
    if (started) words.Add(word.ToString());
    return words;
  }

  private static string? ExtractCommand(string? detail)
  {
    if (string.IsNullOrWhiteSpace(detail))
    {
      return null;
    }

    var trimmed = detail.Trim();
    if (trimmed.StartsWith('{'))
    {
      try
      {
        using var doc = JsonDocument.Parse(trimmed);
        if (doc.RootElement.ValueKind == JsonValueKind.Object)
        {
          if (doc.RootElement.TryGetProperty("command", out var cmd) && cmd.ValueKind == JsonValueKind.String)
          {
            return cmd.GetString();
          }
          if (doc.RootElement.TryGetProperty("cmd", out var cmd2) && cmd2.ValueKind == JsonValueKind.String)
          {
            return cmd2.GetString();
          }
        }
      }
      catch (JsonException)
      {
      }
      return null;
    }

    return trimmed;
  }
}
