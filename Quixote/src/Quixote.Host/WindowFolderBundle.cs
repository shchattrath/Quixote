using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Quixote.Host;

public sealed record WindowManifest(
  int FormatVersion,
  string? Title,
  string Entry,
  IReadOnlyList<string> Styles,
  IReadOnlyList<string> Scripts,
  IReadOnlyList<string> Libs,
  bool KeepState,
  int StateSchemaVersion);

public sealed record AssembledWindowBundle(
  WindowManifest Manifest,
  string AssembledHtml,
  string ContentHash,
  IReadOnlyDictionary<string, byte[]> Files);

/// <summary>
/// Validates agent-authored window folders (`window.json` formatVersion 1) and assembles
/// styles and classic scripts inline into one HTML document (Option A) with strict path containment.
/// </summary>
public static partial class WindowFolderBundle
{
  public const int CurrentFormatVersion = 1;
  public const long MaxBundleBytes = 2 * 1024 * 1024; // 2 MiB

  private static readonly HashSet<string> AllowedKeys = new(StringComparer.OrdinalIgnoreCase)
  {
    "formatVersion", "title", "entry", "styles", "scripts", "libs", "keepState", "stateSchemaVersion"
  };

  private static readonly HashSet<string> ForbiddenKeys = new(StringComparer.OrdinalIgnoreCase)
  {
    "host", "trusted", "privileged", "runtime", "type", "id", "pinned", "chrome",
    "agentSelectable", "closable", "popout", "fullSize", "hostsWindows"
  };

  private static readonly JsonSerializerOptions WriteJson = new(JsonSerializerDefaults.Web)
  {
    WriteIndented = true
  };

  public static WindowManifest ParseManifest(string json, string sourceName = "window.json")
  {
    JsonNode? rootNode;
    try
    {
      rootNode = JsonNode.Parse(json);
    }
    catch (JsonException ex)
    {
      throw new ArgumentException($"{sourceName}: invalid JSON ({ex.Message}).");
    }

    if (rootNode is not JsonObject obj)
    {
      throw new ArgumentException($"{sourceName}: root must be a JSON object.");
    }

    foreach (var (key, _) in obj)
    {
      if (ForbiddenKeys.Contains(key))
      {
        throw new ArgumentException($"{sourceName}: field '{key}' is forbidden in agent window manifests.");
      }

      if (!AllowedKeys.Contains(key))
      {
        throw new ArgumentException($"{sourceName}: unknown field '{key}'.");
      }
    }

    if (!TryGetPropertyIgnoreCase(obj, "formatVersion", out var versionNode) ||
        versionNode is not JsonValue versionVal ||
        !versionVal.TryGetValue<int>(out var formatVersion))
    {
      throw new ArgumentException($"{sourceName}: 'formatVersion' is required and must be integer {CurrentFormatVersion}.");
    }

    if (formatVersion != CurrentFormatVersion)
    {
      throw new ArgumentException($"{sourceName}: unsupported formatVersion {formatVersion} (expected {CurrentFormatVersion}).");
    }

    var title = GetOptionalString(obj, "title", sourceName);
    var entry = GetOptionalString(obj, "entry", sourceName) ?? "index.html";
    if (string.IsNullOrWhiteSpace(entry))
    {
      throw new ArgumentException($"{sourceName}: 'entry' must be a non-empty relative path.");
    }

    var styles = GetOptionalStringArray(obj, "styles", sourceName);
    var scripts = GetOptionalStringArray(obj, "scripts", sourceName);
    var libs = GetOptionalStringArray(obj, "libs", sourceName);

    var keepState = false;
    if (TryGetPropertyIgnoreCase(obj, "keepState", out var keepNode) && keepNode is not null)
    {
      if (keepNode is not JsonValue keepVal || !keepVal.TryGetValue<bool>(out keepState))
      {
        throw new ArgumentException($"{sourceName}: 'keepState' must be a boolean.");
      }
    }

    var stateSchemaVersion = 1;
    if (TryGetPropertyIgnoreCase(obj, "stateSchemaVersion", out var schemaNode) && schemaNode is not null)
    {
      if (schemaNode is not JsonValue schemaVal || !schemaVal.TryGetValue<int>(out stateSchemaVersion) || stateSchemaVersion < 1)
      {
        throw new ArgumentException($"{sourceName}: 'stateSchemaVersion' must be a positive integer.");
      }
    }

    return new WindowManifest(
      FormatVersion: formatVersion,
      Title: title,
      Entry: entry,
      Styles: styles,
      Scripts: scripts,
      Libs: libs,
      KeepState: keepState,
      StateSchemaVersion: stateSchemaVersion);
  }

  public static string SerializeManifest(WindowManifest manifest) =>
    JsonSerializer.Serialize(new
    {
      formatVersion = manifest.FormatVersion,
      title = manifest.Title,
      entry = manifest.Entry,
      styles = manifest.Styles,
      scripts = manifest.Scripts,
      libs = manifest.Libs,
      keepState = manifest.KeepState,
      stateSchemaVersion = manifest.StateSchemaVersion
    }, WriteJson);

  public static AssembledWindowBundle AssembleFromDirectory(string folderPath)
  {
    if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath))
    {
      throw new ArgumentException($"Window folder '{folderPath}' does not exist.");
    }

    var rootReal = ResolveRealDirectory(folderPath)
      ?? throw new ArgumentException($"Window folder '{folderPath}' could not be resolved.");

    var manifestPath = ResolveContainedFile(rootReal, "window.json");
    long totalBytes = 0;
    var manifestBytes = ReadFileBounded(manifestPath, ref totalBytes, "window.json");
    var manifestText = Encoding.UTF8.GetString(manifestBytes);
    var manifest = ParseManifest(manifestText, "window.json");

    var files = new Dictionary<string, byte[]>(StringComparer.Ordinal)
    {
      ["window.json"] = manifestBytes
    };

    byte[] ReadContained(string relativePath)
    {
      var normalized = NormalizeRelativePath(relativePath);
      var fullPath = ResolveContainedFile(rootReal, normalized);
      var bytes = ReadFileBounded(fullPath, ref totalBytes, relativePath);
      files[normalized] = bytes;
      return bytes;
    }

    var entryBytes = ReadContained(manifest.Entry);
    var entryHtml = Encoding.UTF8.GetString(entryBytes);
    if (string.IsNullOrWhiteSpace(entryHtml))
    {
      throw new ArgumentException($"Entry file '{manifest.Entry}' is empty.");
    }

    var styleBlocks = new StringBuilder();
    foreach (var style in manifest.Styles)
    {
      var css = Encoding.UTF8.GetString(ReadContained(style));
      styleBlocks.Append("<style data-quixote-bundle=\"")
        .Append(HtmlEncodeAttr(style))
        .Append("\">\n")
        .Append(EscapeClosingStyle(css))
        .Append("\n</style>\n");
    }

    var scriptBlocks = new StringBuilder();
    foreach (var script in manifest.Scripts)
    {
      var js = Encoding.UTF8.GetString(ReadContained(script));
      scriptBlocks.Append("<script data-quixote-bundle=\"")
        .Append(HtmlEncodeAttr(script))
        .Append("\">\n")
        .Append(EscapeClosingScript(js))
        .Append("\n</script>\n");
    }

    var assembled = InjectAssets(entryHtml, styleBlocks.ToString(), scriptBlocks.ToString());
    var contentHash = ComputeBundleHash(files);
    return new AssembledWindowBundle(manifest, assembled, contentHash, files);
  }

  public static string ComputeContentHash(string html) =>
    Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(html))).ToLowerInvariant();

  public static string ComputeBundleHash(IReadOnlyDictionary<string, byte[]> files)
  {
    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    foreach (var (name, bytes) in files.OrderBy(kv => kv.Key, StringComparer.Ordinal))
    {
      var nameBytes = Encoding.UTF8.GetBytes(name);
      hash.AppendData(nameBytes);
      hash.AppendData([0]);
      hash.AppendData(bytes);
      hash.AppendData([0]);
    }

    return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
  }

  public static string EscapeClosingStyle(string css) =>
    ClosingStylePattern().Replace(css, "<\\/style");

  public static string EscapeClosingScript(string js) =>
    ClosingScriptPattern().Replace(js, "<\\/script");

  private static string InjectAssets(string html, string styleBlocks, string scriptBlocks)
  {
    var result = html;
    if (!string.IsNullOrEmpty(styleBlocks))
    {
      if (HeadCloseTagPattern().IsMatch(result))
      {
        result = HeadCloseTagPattern().Replace(result, m => $"{styleBlocks}{m.Value}", 1);
      }
      else
      {
        result = styleBlocks + result;
      }
    }

    if (!string.IsNullOrEmpty(scriptBlocks))
    {
      if (BodyCloseTagPattern().IsMatch(result))
      {
        result = BodyCloseTagPattern().Replace(result, m => $"{scriptBlocks}{m.Value}", 1);
      }
      else
      {
        result += "\n" + scriptBlocks;
      }
    }

    return result;
  }

  private static string NormalizeRelativePath(string relativePath)
  {
    if (string.IsNullOrWhiteSpace(relativePath))
    {
      throw new ArgumentException("Asset path must be non-empty.");
    }

    if (Path.IsPathRooted(relativePath) || relativePath.StartsWith('/') || relativePath.StartsWith('\\') ||
        (relativePath.Length >= 2 && relativePath[1] == ':'))
    {
      throw new ArgumentException($"Asset path '{relativePath}' must be relative to the window folder.");
    }

    var parts = relativePath.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
    if (parts.Length == 0 || parts.Any(p => p is ".." or "."))
    {
      throw new ArgumentException($"Asset path '{relativePath}' cannot contain '.' or '..' segments.");
    }

    return string.Join('/', parts);
  }

  private static string ResolveContainedFile(string rootReal, string relativePath)
  {
    var normalized = NormalizeRelativePath(relativePath);
    var candidate = Path.Combine(rootReal, normalized.Replace('/', Path.DirectorySeparatorChar));
    if (!File.Exists(candidate))
    {
      throw new ArgumentException($"Referenced file '{relativePath}' was not found in the window folder.");
    }

    // Reject symlinks/reparse points that escape the folder root.
    var realFile = ResolveRealFile(candidate)
      ?? throw new ArgumentException($"Referenced file '{relativePath}' could not be resolved.");

    if (!IsStrictlyInside(realFile, rootReal))
    {
      throw new ArgumentException($"Referenced file '{relativePath}' escapes the window folder root.");
    }

    return realFile;
  }

  private static byte[] ReadFileBounded(string fullPath, ref long totalBytes, string displayName)
  {
    using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
    using var ms = new MemoryStream();
    var buffer = new byte[16 * 1024];
    int read;
    while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
    {
      totalBytes += read;
      if (totalBytes > MaxBundleBytes)
      {
        throw new ArgumentException($"Window bundle exceeds the {MaxBundleBytes} byte size limit (failed at '{displayName}').");
      }

      ms.Write(buffer, 0, read);
    }

    return ms.ToArray();
  }

  private static bool IsStrictlyInside(string path, string root)
  {
    // Conservative Ordinal on macOS/Linux so case-sensitive APFS volumes never accept differently cased siblings.
    var comparison = OperatingSystem.IsWindows()
      ? StringComparison.OrdinalIgnoreCase
      : StringComparison.Ordinal;
    var rootWithSep = root.EndsWith(Path.DirectorySeparatorChar)
      ? root
      : root + Path.DirectorySeparatorChar;
    return path.StartsWith(rootWithSep, comparison);
  }

  private static string? ResolveRealDirectory(string path) =>
    ResolveRealFile(path)?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

  private static string? ResolveRealFile(string path, int depth = 0)
  {
    if (depth > 32 || string.IsNullOrEmpty(path))
    {
      return null;
    }

    try
    {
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
        FileSystemInfo info = Directory.Exists(next) ? new DirectoryInfo(next) : new FileInfo(next);
        if (info.LinkTarget is { } target)
        {
          var full = Path.IsPathRooted(target) ? target : Path.Combine(current, target);
          if (ResolveRealFile(full, depth + 1) is not { } resolved) return null;
          next = resolved;
        }

        current = next;
      }

      return current;
    }
    catch (Exception)
    {
      return null;
    }
  }

  private static bool TryGetPropertyIgnoreCase(JsonObject obj, string name, out JsonNode? value)
  {
    foreach (var (key, node) in obj)
    {
      if (string.Equals(key, name, StringComparison.OrdinalIgnoreCase))
      {
        value = node;
        return true;
      }
    }

    value = null;
    return false;
  }

  private static string? GetOptionalString(JsonObject obj, string name, string sourceName)
  {
    if (!TryGetPropertyIgnoreCase(obj, name, out var node) || node is null)
    {
      return null;
    }

    if (node is not JsonValue val || !val.TryGetValue<string>(out var str))
    {
      throw new ArgumentException($"{sourceName}: '{name}' must be a string.");
    }

    return str;
  }

  private static IReadOnlyList<string> GetOptionalStringArray(JsonObject obj, string name, string sourceName)
  {
    if (!TryGetPropertyIgnoreCase(obj, name, out var node) || node is null)
    {
      return [];
    }

    if (node is not JsonArray arr)
    {
      throw new ArgumentException($"{sourceName}: '{name}' must be an array of strings.");
    }

    var list = new List<string>(arr.Count);
    foreach (var item in arr)
    {
      if (item is not JsonValue val || !val.TryGetValue<string>(out var s) || string.IsNullOrWhiteSpace(s))
      {
        throw new ArgumentException($"{sourceName}: '{name}' must contain only non-empty strings.");
      }

      list.Add(s);
    }

    return list;
  }

  private static string HtmlEncodeAttr(string value) =>
    value.Replace("&", "&amp;").Replace("\"", "&quot;").Replace("<", "&lt;").Replace(">", "&gt;");

  [GeneratedRegex(@"</style", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
  private static partial Regex ClosingStylePattern();

  [GeneratedRegex(@"</script", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
  private static partial Regex ClosingScriptPattern();

  [GeneratedRegex(@"</head\s*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
  private static partial Regex HeadCloseTagPattern();

  [GeneratedRegex(@"</body\s*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
  private static partial Regex BodyCloseTagPattern();
}
