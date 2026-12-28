using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Quixote.Host;

public sealed record ShelfFileDescriptor(
  [property: JsonPropertyName("path")] string Path,
  [property: JsonPropertyName("type")] string Type);

public sealed record ShelfItemSummary(
  string Name,
  string Version,
  string Kind,
  string Description,
  IReadOnlyList<string> Keywords,
  string? Global,
  string? Usage,
  string License,
  int Bytes);

public sealed class ShelfItemException : Exception
{
  public string Code { get; }
  public IReadOnlyList<string> Available { get; }
  public string Hint { get; }

  public ShelfItemException(string code, string message, IReadOnlyList<string> available, string hint)
    : base(message)
  {
    Code = code;
    Available = available;
    Hint = hint;
  }

  public object ToErrorPayload() => new
  {
    code = Code,
    error = Message,
    available = Available,
    hint = Hint
  };
}

/// <summary>
/// Read-only local shelf of reusable window libraries, icons, and styles.
/// Loads pinned items from one or more root directories (built-in shelf/, and later user-approved dirs),
/// validates path containment, pre-builds escaped inline HTML tags, and enforces the per-window budget.
/// </summary>
public sealed partial class WindowShelf
{
  public const int MaxInlinedBytesPerWindow = 1024 * 1024; // 1 MiB

  private static readonly JsonSerializerOptions JsonOptions = new()
  {
    PropertyNameCaseInsensitive = true
  };

  private sealed record RawManifest(
    string? Name,
    string? Version,
    string? Kind,
    string? Description,
    IReadOnlyList<string>? Keywords,
    string? Global,
    string? Usage,
    string? License,
    IReadOnlyList<ShelfFileDescriptor>? Files);

  private sealed record LoadedItem(ShelfItemSummary Summary, string InlineHtml);

  private readonly Dictionary<string, LoadedItem> _items;
  private readonly IReadOnlyList<ShelfItemSummary> _ordered;

  public WindowShelf(params string[] roots)
  {
    var items = new Dictionary<string, LoadedItem>(StringComparer.OrdinalIgnoreCase);
    foreach (var root in roots)
    {
      if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
      {
        continue;
      }

      var fullRoot = Path.GetFullPath(root);
      foreach (var dir in Directory.GetDirectories(fullRoot).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
      {
        var manifestPath = Path.Combine(dir, "manifest.json");
        if (!File.Exists(manifestPath))
        {
          continue;
        }

        var loaded = LoadItem(dir, manifestPath);
        items[loaded.Summary.Name] = loaded;
      }
    }

    _items = items;
    _ordered = items.Values
      .Select(i => i.Summary)
      .OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
      .ToArray();
  }

  public static WindowShelf LoadDefault()
  {
    var root = ResolveDefaultRoot();
    return root is null ? new WindowShelf() : new WindowShelf(root);
  }

  public IReadOnlyList<ShelfItemSummary> ListAll() => _ordered;

  public ShelfItemSummary? Get(string name)
  {
    if (string.IsNullOrWhiteSpace(name))
    {
      return null;
    }

    return _items.TryGetValue(name.Trim(), out var item) ? item.Summary : null;
  }

  public IReadOnlyList<ShelfItemSummary> Search(string? query)
  {
    if (string.IsNullOrWhiteSpace(query))
    {
      return _ordered;
    }

    var words = Tokenize(query);
    if (words.Length == 0)
    {
      return _ordered;
    }

    return _ordered
      .Select(item => new { item, score = Score(item, words) })
      .Where(x => x.score > 0)
      .OrderByDescending(x => x.score)
      .ThenBy(x => x.item.Name, StringComparer.OrdinalIgnoreCase)
      .Select(x => x.item)
      .ToArray();
  }

  /// <summary>
  /// Validates and normalizes requested shelf references ("name" or "name@version"),
  /// deduplicates preserving order, enforces the 1 MiB per-window inlined cap,
  /// and returns pinned "name@version" references.
  /// </summary>
  public IReadOnlyList<string> Resolve(IEnumerable<string>? refs)
  {
    if (refs is null)
    {
      return [];
    }

    var resolved = new List<string>();
    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    var totalBytes = 0;

    foreach (var raw in refs)
    {
      if (string.IsNullOrWhiteSpace(raw))
      {
        continue;
      }

      var trimmed = raw.Trim();
      var atIndex = trimmed.IndexOf('@');
      var name = atIndex >= 0 ? trimmed[..atIndex].Trim() : trimmed;
      var requestedVersion = atIndex >= 0 ? trimmed[(atIndex + 1)..].Trim() : null;

      if (!ValidNamePattern().IsMatch(name) || !_items.TryGetValue(name, out var loaded))
      {
        var available = _ordered.Select(i => $"{i.Name}@{i.Version}").ToArray();
        throw new ShelfItemException(
          "UNKNOWN_SHELF_ITEM",
          $"Shelf item '{trimmed}' is not installed on the local shelf.",
          available,
          "Run 'qx win shelf' to see installed items. On-demand package installation is not enabled yet.");
      }

      if (!string.IsNullOrEmpty(requestedVersion) &&
          !string.Equals(loaded.Summary.Version, requestedVersion, StringComparison.Ordinal))
      {
        var available = _ordered.Select(i => $"{i.Name}@{i.Version}").ToArray();
        throw new ShelfItemException(
          "UNKNOWN_SHELF_ITEM",
          $"Shelf item '{name}' is installed at version '{loaded.Summary.Version}', not '{requestedVersion}'.",
          available,
          $"Use '{loaded.Summary.Name}' or '{loaded.Summary.Name}@{loaded.Summary.Version}'.");
      }

      if (seen.Add(loaded.Summary.Name))
      {
        totalBytes += loaded.Summary.Bytes;
        if (totalBytes > MaxInlinedBytesPerWindow)
        {
          var available = _ordered.Select(i => $"{i.Name}@{i.Version}").ToArray();
          throw new ShelfItemException(
            "SHELF_BUDGET_EXCEEDED",
            $"Requested shelf libraries exceed the {MaxInlinedBytesPerWindow / 1024}KB per-window inline limit ({totalBytes / 1024}KB requested).",
            available,
            "Reduce the number of --lib items on this window.");
        }

        resolved.Add($"{loaded.Summary.Name}@{loaded.Summary.Version}");
      }
    }

    return resolved;
  }

  public string RenderHeadHtml(IEnumerable<string>? refs)
  {
    if (refs is null)
    {
      return string.Empty;
    }

    var sb = new StringBuilder();
    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    foreach (var raw in refs)
    {
      if (string.IsNullOrWhiteSpace(raw))
      {
        continue;
      }

      var trimmed = raw.Trim();
      var atIndex = trimmed.IndexOf('@');
      var name = atIndex >= 0 ? trimmed[..atIndex].Trim() : trimmed;
      if (!seen.Add(name))
      {
        continue;
      }

      if (_items.TryGetValue(name, out var loaded))
      {
        if (sb.Length > 0)
        {
          sb.Append('\n');
        }
        sb.Append(loaded.InlineHtml);
      }
    }

    return sb.ToString();
  }

  private static LoadedItem LoadItem(string itemDir, string manifestPath)
  {
    var fullItemDir = Path.GetFullPath(itemDir);
    if (!fullItemDir.EndsWith(Path.DirectorySeparatorChar))
    {
      fullItemDir += Path.DirectorySeparatorChar;
    }

    var raw = JsonSerializer.Deserialize<RawManifest>(File.ReadAllText(manifestPath), JsonOptions)
      ?? throw new InvalidDataException($"Invalid shelf manifest: {manifestPath}");

    var name = string.IsNullOrWhiteSpace(raw.Name) ? Path.GetFileName(itemDir) : raw.Name.Trim();
    if (!ValidNamePattern().IsMatch(name))
    {
      throw new InvalidDataException($"Invalid shelf item name '{name}' in {manifestPath}.");
    }

    var version = string.IsNullOrWhiteSpace(raw.Version) ? "0.0.0" : raw.Version.Trim();
    var kind = string.IsNullOrWhiteSpace(raw.Kind) ? "lib" : raw.Kind.Trim();
    var description = raw.Description?.Trim() ?? string.Empty;
    var keywords = raw.Keywords?.Where(k => !string.IsNullOrWhiteSpace(k)).Select(k => k.Trim()).ToArray() ?? [];
    var license = string.IsNullOrWhiteSpace(raw.License) ? "UNKNOWN" : raw.License.Trim();
    var files = raw.Files ?? [];

    var sb = new StringBuilder();
    var totalBytes = 0;

    foreach (var file in files)
    {
      if (string.IsNullOrWhiteSpace(file.Path))
      {
        throw new InvalidDataException($"Empty file path in shelf manifest {manifestPath}.");
      }

      var fullFilePath = Path.GetFullPath(Path.Combine(itemDir, file.Path));
      if (!fullFilePath.StartsWith(fullItemDir, StringComparison.Ordinal))
      {
        throw new InvalidDataException($"Path traversal blocked for '{file.Path}' in {manifestPath}.");
      }

      if (!File.Exists(fullFilePath))
      {
        throw new FileNotFoundException($"Shelf asset '{file.Path}' not found for '{name}'.", fullFilePath);
      }

      var content = File.ReadAllText(fullFilePath, Encoding.UTF8);
      totalBytes += Encoding.UTF8.GetByteCount(content);

      if (sb.Length > 0)
      {
        sb.Append('\n');
      }

      var attrValue = System.Net.WebUtility.HtmlEncode($"{name}@{version}");
      if (string.Equals(file.Type, "css", StringComparison.OrdinalIgnoreCase))
      {
        var safeCss = EscapeClosingTag(content, "style");
        sb.Append($"<style data-quixote-shelf=\"{attrValue}\">\n{safeCss}\n</style>");
      }
      else if (string.Equals(file.Type, "js", StringComparison.OrdinalIgnoreCase))
      {
        var safeJs = EscapeClosingTag(content, "script");
        sb.Append($"<script data-quixote-shelf=\"{attrValue}\">\n{safeJs}\n</script>");
      }
      else
      {
        throw new InvalidDataException($"Unsupported shelf file type '{file.Type}' in {manifestPath}.");
      }
    }

    var summary = new ShelfItemSummary(
      name,
      version,
      kind,
      description,
      keywords,
      raw.Global?.Trim(),
      raw.Usage?.Trim(),
      license,
      totalBytes);

    return new LoadedItem(summary, sb.ToString());
  }

  private static string EscapeClosingTag(string content, string tagName) =>
    Regex.Replace(content, $@"</{tagName}", $@"<\/{tagName}", RegexOptions.IgnoreCase);

  private static string[] Tokenize(string text) =>
    WordSplitPattern().Split(text.ToLowerInvariant())
      .Where(w => w.Length > 0)
      .Distinct(StringComparer.Ordinal)
      .ToArray();

  private static int Score(ShelfItemSummary item, string[] words)
  {
    var nameLower = item.Name.ToLowerInvariant();
    var descLower = item.Description.ToLowerInvariant();
    var kwLower = item.Keywords.Select(k => k.ToLowerInvariant()).ToArray();

    var score = 0;
    foreach (var word in words)
    {
      if (nameLower.Equals(word, StringComparison.Ordinal))
      {
        score += 10;
      }
      else if (nameLower.Contains(word, StringComparison.Ordinal))
      {
        score += 5;
      }
      else if (kwLower.Any(k => k.Equals(word, StringComparison.Ordinal)))
      {
        score += 4;
      }
      else if (kwLower.Any(k => k.Contains(word, StringComparison.Ordinal)))
      {
        score += 2;
      }
      else if (descLower.Contains(word, StringComparison.Ordinal))
      {
        score += 1;
      }
    }

    return score;
  }

  internal static string? ResolveDefaultRoot()
  {
    var candidates = new[]
    {
      Path.Combine(AppContext.BaseDirectory, "shelf"),
      Path.Combine(Directory.GetCurrentDirectory(), "shelf"),
    };

    foreach (var candidate in candidates)
    {
      if (Directory.Exists(candidate))
      {
        return Path.GetFullPath(candidate);
      }
    }

    var dir = new DirectoryInfo(AppContext.BaseDirectory);
    for (var depth = 0; depth < 8 && dir is not null; depth++, dir = dir.Parent)
    {
      var devCandidate = Path.Combine(dir.FullName, "Quixote", "src", "Quixote.Host", "shelf");
      if (Directory.Exists(devCandidate))
      {
        return devCandidate;
      }

      var directCandidate = Path.Combine(dir.FullName, "src", "Quixote.Host", "shelf");
      if (Directory.Exists(directCandidate))
      {
        return directCandidate;
      }
    }

    return null;
  }

  [GeneratedRegex(@"^[a-z0-9][a-z0-9._-]{0,63}$", RegexOptions.IgnoreCase)]
  private static partial Regex ValidNamePattern();

  [GeneratedRegex(@"[^a-z0-9]+", RegexOptions.IgnoreCase)]
  private static partial Regex WordSplitPattern();
}
