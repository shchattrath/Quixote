using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Quixote.Host;

public sealed record ThreadSummary(
  string Id,
  string Title,
  string? ProviderId,
  string? ModelId,
  string? Cwd,
  string? AcpSessionId,
  DateTimeOffset CreatedAt,
  DateTimeOffset UpdatedAt,
  string Preview,
  int MessageCount,
  [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool IsCustomTitle = false);

public sealed record PersistedThread(
  string Id,
  string Title,
  string? ProviderId,
  string? ModelId,
  string? Cwd,
  string? AcpSessionId,
  DateTimeOffset CreatedAt,
  DateTimeOffset UpdatedAt,
  string Preview,
  int MessageCount,
  IReadOnlyList<ThreadMessage> Messages,
  IReadOnlyDictionary<string, ChatWindow> Windows,
  [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool IsCustomTitle = false,
  [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool NeedsContextHydration = false)
{
  public ThreadSummary ToSummary() => new(
    Id,
    Title,
    ProviderId,
    ModelId,
    Cwd,
    AcpSessionId,
    CreatedAt,
    UpdatedAt,
    Preview,
    MessageCount,
    IsCustomTitle);
}

/// <summary>
/// Atomic JSON disk persistence for Quixote conversation threads.
/// </summary>
public sealed partial class ThreadStore
{
  private const string IndexFileName = "threads.index.json";
  private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
  {
    WriteIndented = false
  };

  private readonly string _directory;
  private readonly string _indexPath;
  private readonly object _gate = new();
  private List<ThreadSummary>? _cachedIndex;

  public ThreadStore(string quixoteDataDirectory)
  {
    if (string.IsNullOrWhiteSpace(quixoteDataDirectory))
    {
      throw new ArgumentException("Data directory is required.", nameof(quixoteDataDirectory));
    }

    _directory = Path.Combine(Path.GetFullPath(quixoteDataDirectory), "threads");
    _indexPath = Path.Combine(_directory, IndexFileName);
  }

  public static void ValidateId(string id)
  {
    if (string.IsNullOrWhiteSpace(id) || !ThreadIdPattern().IsMatch(id))
    {
      throw new ArgumentException("Thread 'id' must be 1-64 alphanumeric, '-', or '_' characters.", nameof(id));
    }
  }

  public IReadOnlyList<ThreadSummary> List()
  {
    lock (_gate)
    {
      return [.. EnsureIndexLocked()];
    }
  }

  public PersistedThread? Load(string id)
  {
    ValidateId(id);
    lock (_gate)
    {
      return TryReadThreadLocked(GetThreadPath(id));
    }
  }

  public void Save(PersistedThread thread)
  {
    ValidateId(thread.Id);
    lock (_gate)
    {
      SaveLocked(thread);
    }
  }

  public ThreadSummary Rename(string id, string title)
  {
    ValidateId(id);
    var normalized = NormalizeTitle(title);

    lock (_gate)
    {
      var existing = TryReadThreadLocked(GetThreadPath(id))
        ?? throw new KeyNotFoundException($"Thread '{id}' not found.");

      var updated = existing with
      {
        Title = normalized,
        IsCustomTitle = true,
        UpdatedAt = DateTimeOffset.UtcNow
      };
      SaveLocked(updated);
      return updated.ToSummary();
    }
  }

  public bool Delete(string id)
  {
    ValidateId(id);
    lock (_gate)
    {
      var nextIndex = new List<ThreadSummary>(EnsureIndexLocked());
      var path = GetThreadPath(id);
      var removedFromIndex = nextIndex.RemoveAll(t => string.Equals(t.Id, id, StringComparison.Ordinal)) > 0;
      var fileExists = File.Exists(path);
      if (!removedFromIndex && !fileExists)
      {
        return false;
      }

      if (Directory.Exists(_directory))
      {
        SortIndexDesc(nextIndex);
        WriteAtomicJsonLocked(_indexPath, nextIndex);
        _cachedIndex = nextIndex;
        if (fileExists)
        {
          File.Delete(path);
        }
      }
      else
      {
        _cachedIndex = nextIndex;
      }

      return true;
    }
  }

  private void SaveLocked(PersistedThread thread)
  {
    Directory.CreateDirectory(_directory);
    WriteAtomicJsonLocked(GetThreadPath(thread.Id), thread);

    var nextIndex = new List<ThreadSummary>(EnsureIndexLocked());
    var summary = thread.ToSummary();
    var existingIdx = nextIndex.FindIndex(t => string.Equals(t.Id, thread.Id, StringComparison.Ordinal));
    if (existingIdx >= 0)
    {
      nextIndex[existingIdx] = summary;
    }
    else
    {
      nextIndex.Add(summary);
    }

    SortIndexDesc(nextIndex);
    WriteAtomicJsonLocked(_indexPath, nextIndex);
    _cachedIndex = nextIndex;
  }

  public static string NormalizeTitle(string title)
  {
    if (string.IsNullOrWhiteSpace(title))
    {
      throw new ArgumentException("Thread title is required.", nameof(title));
    }

    var collapsed = WhitespaceRegex().Replace(title.Trim(), " ");
    return TruncateClean(collapsed, 120);
  }

  public static string BuildAutoTitle(string text)
  {
    var collapsed = WhitespaceRegex().Replace(text.Trim(), " ");
    if (string.IsNullOrEmpty(collapsed))
    {
      return "New chat";
    }
    return TruncateClean(collapsed, 60);
  }

  public static string BuildPreview(IReadOnlyList<ThreadMessage> messages)
  {
    for (var i = messages.Count - 1; i >= 0; i--)
    {
      var msg = messages[i];
      if (msg.Role is not ("user" or "assistant") || string.IsNullOrWhiteSpace(msg.Text))
      {
        continue;
      }

      var collapsed = WhitespaceRegex().Replace(msg.Text.Trim(), " ");
      if (!string.IsNullOrEmpty(collapsed))
      {
        return TruncateClean(collapsed, 100);
      }
    }

    return "";
  }

  private List<ThreadSummary> EnsureIndexLocked()
  {
    if (_cachedIndex is not null)
    {
      return _cachedIndex;
    }

    if (!Directory.Exists(_directory))
    {
      _cachedIndex = [];
      return _cachedIndex;
    }

    if (File.Exists(_indexPath))
    {
      try
      {
        var json = File.ReadAllText(_indexPath);
        var loaded = JsonSerializer.Deserialize<List<ThreadSummary>>(json, JsonOptions);
        if (loaded is not null &&
            loaded.All(t => t is not null && !string.IsNullOrWhiteSpace(t.Id) && ThreadIdPattern().IsMatch(t.Id)))
        {
          SortIndexDesc(loaded);
          _cachedIndex = loaded;
          return _cachedIndex;
        }
      }
      catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException)
      {
      }
    }

    _cachedIndex = RebuildIndexFromDiskLocked();
    return _cachedIndex;
  }

  private List<ThreadSummary> RebuildIndexFromDiskLocked()
  {
    var rebuilt = new List<ThreadSummary>();
    foreach (var file in Directory.EnumerateFiles(_directory, "*.json"))
    {
      var name = Path.GetFileName(file);
      if (string.Equals(name, IndexFileName, StringComparison.OrdinalIgnoreCase) ||
          name.StartsWith('.'))
      {
        continue;
      }

      var stem = Path.GetFileNameWithoutExtension(name);
      if (!ThreadIdPattern().IsMatch(stem))
      {
        continue;
      }

      var thread = TryReadThreadLocked(file);
      if (thread is not null)
      {
        rebuilt.Add(thread.ToSummary());
      }
    }

    SortIndexDesc(rebuilt);
    try
    {
      WriteAtomicJsonLocked(_indexPath, rebuilt);
    }
    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
    {
    }

    return rebuilt;
  }

  private static PersistedThread? TryReadThreadLocked(string path)
  {
    if (!File.Exists(path))
    {
      return null;
    }

    try
    {
      var json = File.ReadAllText(path);
      var parsed = JsonSerializer.Deserialize<PersistedThread>(json, JsonOptions);
      if (parsed is null ||
          string.IsNullOrWhiteSpace(parsed.Id) ||
          !ThreadIdPattern().IsMatch(parsed.Id))
      {
        return null;
      }
      return parsed;
    }
    catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException)
    {
      return null;
    }
  }

  private string GetThreadPath(string id) => Path.Combine(_directory, $"{id}.json");

  private void WriteAtomicJsonLocked<T>(string targetPath, T value)
  {
    var fileName = Path.GetFileName(targetPath);
    var tmpPath = Path.Combine(_directory, $".{fileName}.{Guid.NewGuid():N}.tmp");
    try
    {
      var json = JsonSerializer.Serialize(value, JsonOptions);
      File.WriteAllText(tmpPath, json);
      File.Move(tmpPath, targetPath, overwrite: true);
    }
    catch
    {
      try
      {
        if (File.Exists(tmpPath))
        {
          File.Delete(tmpPath);
        }
      }
      catch
      {
      }
      throw;
    }
  }

  private static void SortIndexDesc(List<ThreadSummary> items) =>
    items.Sort((a, b) => b.UpdatedAt.CompareTo(a.UpdatedAt));

  internal static string TruncateClean(string value, int maxLength)
  {
    if (value.Length <= maxLength)
    {
      return value;
    }

    var end = maxLength;
    if (end > 0 && char.IsHighSurrogate(value[end - 1]))
    {
      end--;
    }

    return value[..end].TrimEnd();
  }

  [GeneratedRegex(@"^[A-Za-z0-9_-]{1,64}$", RegexOptions.CultureInvariant)]
  private static partial Regex ThreadIdPattern();

  [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
  private static partial Regex WhitespaceRegex();
}
