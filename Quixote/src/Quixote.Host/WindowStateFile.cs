using System.Text;
using System.Text.Json;

namespace Quixote.Host;

/// <summary>
/// Persists open windows one folder each under <c>windows/&lt;encoded-id&gt;/</c> with
/// <c>record.json</c>, <c>state.json</c>, and immutable <c>content-&lt;hash&gt;/</c> snapshots.
/// Migrates legacy <c>windows.json</c> once on load after copying <c>chats/</c> to <c>chats.v1.bak/</c>.
/// Frame tokens and internet approvals are never written.
/// </summary>
public sealed class WindowStateFile : IDisposable
{
  private const int FormatVersion = 1;
  private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
  {
    WriteIndented = true
  };

  private readonly string _directory;
  private readonly string _legacyPath;
  private readonly string _windowsRoot;
  private readonly FileStream? _lock;
  private readonly object _ioGate = new();
  private readonly HashSet<string> _protectedFolders = new(StringComparer.OrdinalIgnoreCase);
  private bool _canSave;

  private sealed record LegacyDocument(int Version, List<ChatWindow?>? Windows);

  private sealed record WindowRecordFile(
    int FormatVersion,
    string Id,
    string Type,
    string Title,
    string Status,
    JsonElement Payload,
    int Version,
    DateTimeOffset UpdatedAt,
    string? Error = null,
    string? Placement = null,
    bool KeepState = false,
    IReadOnlyList<string>? Libs = null,
    string? ContentHash = null,
    JsonElement? State = null,
    int Revision = 0,
    int StateSchemaVersion = 1);

  private sealed record WindowStatePayload(
    JsonElement? State,
    int Revision,
    int StateSchemaVersion);

  public WindowStateFile(string directory)
  {
    _directory = directory;
    _legacyPath = Path.Combine(directory, "windows.json");
    _windowsRoot = Path.Combine(directory, "windows");
    try
    {
      Directory.CreateDirectory(directory);
      _lock = new FileStream(_legacyPath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
      _canSave = true;
    }
    catch (Exception error)
    {
      Warn("windows will not be saved in this run", error);
    }
  }

  public static string EncodeId(string id) =>
    "w_" + Convert.ToHexString(Encoding.UTF8.GetBytes(id)).ToLowerInvariant();

  public static string? TryDecodeId(string folderName)
  {
    if (!folderName.StartsWith("w_", StringComparison.Ordinal) || folderName.Length <= 2 || (folderName.Length - 2) % 2 != 0)
    {
      return null;
    }

    try
    {
      var bytes = Convert.FromHexString(folderName[2..]);
      return Encoding.UTF8.GetString(bytes);
    }
    catch (Exception)
    {
      return null;
    }
  }

  public IReadOnlyDictionary<string, ChatWindow> Load()
  {
    var windows = new Dictionary<string, ChatWindow>(StringComparer.Ordinal);
    if (!_canSave)
    {
      return windows;
    }

    if (File.Exists(_legacyPath))
    {
      MigrateLegacyFile();
    }

    if (!Directory.Exists(_windowsRoot))
    {
      return windows;
    }

    foreach (var folder in Directory.EnumerateDirectories(_windowsRoot))
    {
      var folderName = Path.GetFileName(folder);
      if (ReservedWindows.IsReserved(folderName))
      {
        // Planted privileged folder: refuse and never delete.
        _protectedFolders.Add(folderName);
        continue;
      }

      var decodedId = TryDecodeId(folderName);
      if (decodedId is not null && ReservedWindows.IsReserved(decodedId))
      {
        _protectedFolders.Add(folderName);
        continue;
      }

      var loaded = LoadWindowFolder(folder, folderName, decodedId);
      if (loaded is not null)
      {
        windows[loaded.Id] = loaded;
      }
    }

    return windows;
  }

  private void MigrateLegacyFile()
  {
    try
    {
      var bytes = File.ReadAllBytes(_legacyPath);
      LegacyDocument? document = null;
      try
      {
        document = JsonSerializer.Deserialize<LegacyDocument>(bytes, Json);
      }
      catch (JsonException error)
      {
        Warn("saved windows are unreadable", error);
      }

      if (document is { Version: > FormatVersion })
      {
        // Written by a newer Quixote: keep it as it is.
        _canSave = false;
        return;
      }

      var damaged = document?.Windows is null;
      var migrated = new List<ChatWindow>();
      foreach (var window in document?.Windows ?? [])
      {
        if (window is null || string.IsNullOrEmpty(window.Id) || string.IsNullOrEmpty(window.Type) ||
            window.Payload.ValueKind == JsonValueKind.Undefined)
        {
          damaged = true;
          continue;
        }

        if (ReservedWindows.IsReserved(window.Id) || ReservedWindows.IsReserved(window.Type))
        {
          continue;
        }

        migrated.Add(window);
      }

      if (damaged)
      {
        File.Copy(_legacyPath, $"{_legacyPath}.{DateTime.UtcNow:yyyyMMddHHmmssfff}.corrupt");
      }

      // Copy (never move) chats/ to chats.v1.bak/ before the new build first saves any chat.
      BackupChatsDirectory();

      Directory.CreateDirectory(_windowsRoot);
      foreach (var window in migrated.Where(w => w.Status != "closed"))
      {
        var hash = window.ContentHash;
        if (string.IsNullOrEmpty(hash) &&
            string.Equals(window.Type, "html", StringComparison.Ordinal) &&
            window.Payload.ValueKind == JsonValueKind.Object &&
            window.Payload.TryGetProperty("html", out var htmlProp) &&
            htmlProp.ValueKind == JsonValueKind.String)
        {
          var html = htmlProp.GetString() ?? string.Empty;
          hash = WindowFolderBundle.ComputeContentHash(html);
          var manifest = new WindowManifest(1, window.Title, "index.html", [], [], window.Libs ?? [], window.KeepState, window.StateSchemaVersion);
          WriteBundleFiles(window.Id, hash, new Dictionary<string, byte[]>(StringComparer.Ordinal)
          {
            ["window.json"] = Encoding.UTF8.GetBytes(WindowFolderBundle.SerializeManifest(manifest)),
            ["index.html"] = Encoding.UTF8.GetBytes(html)
          });
        }

        WriteWindowFolder(window with { ContentHash = hash });
      }

      // Only after every folder is written, rename windows.json -> windows.v1.bak.
      var backupPath = Path.Combine(_directory, "windows.v1.bak");
      File.Move(_legacyPath, backupPath, overwrite: true);
    }
    catch (Exception error)
    {
      // Leave windows.json untouched so restart recovers cleanly.
      Warn("legacy windows.json migration failed and was left untouched", error);
      _canSave = false;
    }
  }

  public bool IsProtected(string id) => _protectedFolders.Contains(EncodeId(id));

  private void BackupChatsDirectory()
  {
    var chatsDir = Path.Combine(_directory, "chats");
    var backupDir = Path.Combine(_directory, "chats.v1.bak");
    if (!Directory.Exists(chatsDir) || Directory.Exists(backupDir))
    {
      return;
    }

    var tempBackup = Path.Combine(_directory, $"chats.v1.bak.{Guid.NewGuid():N}.tmp");
    try
    {
      CopyDirectoryRecursive(chatsDir, tempBackup);
      Directory.Move(tempBackup, backupDir);
    }
    catch (Exception)
    {
      try { if (Directory.Exists(tempBackup)) Directory.Delete(tempBackup, recursive: true); } catch { }
      throw;
    }
  }

  private static void CopyDirectoryRecursive(string sourceDir, string destDir)
  {
    Directory.CreateDirectory(destDir);
    foreach (var file in Directory.EnumerateFiles(sourceDir))
    {
      File.Copy(file, Path.Combine(destDir, Path.GetFileName(file)), overwrite: true);
    }

    foreach (var sub in Directory.EnumerateDirectories(sourceDir))
    {
      CopyDirectoryRecursive(sub, Path.Combine(destDir, Path.GetFileName(sub)));
    }
  }

  private ChatWindow? LoadWindowFolder(string folder, string folderName, string? decodedId)
  {
    var recordPath = Path.Combine(folder, "record.json");
    var fallbackId = decodedId ?? folderName;

    if (!File.Exists(recordPath))
    {
      _protectedFolders.Add(folderName);
      return MakeFailedWindow(fallbackId, $"Window folder '{folderName}' is missing record.json.");
    }

    try
    {
      var recordBytes = File.ReadAllBytes(recordPath);
      var record = JsonSerializer.Deserialize<WindowRecordFile>(recordBytes, Json);
      if (record is null || string.IsNullOrEmpty(record.Id) || string.IsNullOrEmpty(record.Type) ||
          record.Payload.ValueKind == JsonValueKind.Undefined)
      {
        _protectedFolders.Add(folderName);
        return MakeFailedWindow(fallbackId, $"record.json in '{folderName}' is malformed.");
      }

      if (record.FormatVersion > FormatVersion)
      {
        _protectedFolders.Add(folderName);
        return MakeFailedWindow(record.Id, $"record.json has unsupported formatVersion {record.FormatVersion}.");
      }

      if (ReservedWindows.IsReserved(record.Id) || ReservedWindows.IsReserved(record.Type))
      {
        _protectedFolders.Add(folderName);
        return null;
      }

      // If a content-<hash> snapshot exists, validate its manifest so corrupt/newer bundles surface an error.
      if (!string.IsNullOrEmpty(record.ContentHash))
      {
        var contentDir = Path.Combine(folder, $"content-{record.ContentHash}");
        var manifestFile = Path.Combine(contentDir, "window.json");
        if (File.Exists(manifestFile))
        {
          WindowFolderBundle.ParseManifest(File.ReadAllText(manifestFile), "window.json");
        }
      }

      // Prefer atomic state committed inside record.json; fall back to state.json for older records.
      JsonElement? state = record.State;
      var revision = record.Revision;
      var stateSchemaVersion = record.StateSchemaVersion > 0 ? record.StateSchemaVersion : 1;
      if (state is null && revision == 0)
      {
        var statePath = Path.Combine(folder, "state.json");
        if (File.Exists(statePath))
        {
          var stateDoc = JsonSerializer.Deserialize<WindowStatePayload>(File.ReadAllBytes(statePath), Json);
          if (stateDoc is not null)
          {
            state = stateDoc.State;
            revision = stateDoc.Revision;
            stateSchemaVersion = stateDoc.StateSchemaVersion > 0 ? stateDoc.StateSchemaVersion : 1;
          }
        }
      }

      return new ChatWindow(
        Id: record.Id,
        Type: record.Type,
        Title: record.Title,
        Status: record.Status,
        Payload: record.Payload,
        Version: record.Version,
        UpdatedAt: record.UpdatedAt,
        Error: record.Error,
        Placement: record.Placement,
        FrameToken: null,
        State: state,
        Revision: revision,
        StateSchemaVersion: stateSchemaVersion,
        InternetApproved: false,
        KeepState: record.KeepState,
        Libs: record.Libs,
        ContentHash: record.ContentHash);
    }
    catch (Exception error)
    {
      _protectedFolders.Add(folderName);
      return MakeFailedWindow(fallbackId, $"Window could not be loaded: {error.Message}");
    }
  }

  private static ChatWindow MakeFailedWindow(string id, string message)
  {
    using var empty = JsonDocument.Parse("{}");
    return new ChatWindow(
      Id: id,
      Type: "html",
      Title: id,
      Status: "error",
      Payload: empty.RootElement.Clone(),
      Version: 1,
      UpdatedAt: DateTimeOffset.UtcNow,
      Error: message,
      LoadError: message);
  }

  public void WriteBundleFiles(string id, string contentHash, IReadOnlyDictionary<string, byte[]> files)
  {
    if (!_canSave)
    {
      return;
    }

    var folderName = EncodeId(id);
    if (_protectedFolders.Contains(folderName))
    {
      return;
    }

    var windowDir = Path.Combine(_windowsRoot, folderName);
    var targetDir = Path.Combine(windowDir, $"content-{contentHash}");
    if (Directory.Exists(targetDir))
    {
      return;
    }

    Directory.CreateDirectory(windowDir);
    var tempDir = Path.Combine(windowDir, $"content-{contentHash}.{Guid.NewGuid():N}.tmp");
    try
    {
      Directory.CreateDirectory(tempDir);
      foreach (var (relPath, bytes) in files)
      {
        var dest = Path.Combine(tempDir, relPath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        File.WriteAllBytes(dest, bytes);
      }

      Directory.Move(tempDir, targetDir);
    }
    catch (Exception)
    {
      try
      {
        if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
      }
      catch (Exception)
      {
      }

      throw;
    }
  }

  public void ExportWindow(ChatWindow window, string destinationDir)
  {
    lock (_ioGate)
    {
      var folderName = EncodeId(window.Id);
      var contentDir = !string.IsNullOrEmpty(window.ContentHash)
        ? Path.Combine(_windowsRoot, folderName, $"content-{window.ContentHash}")
        : null;
      ExportWindowToDirectory(window, destinationDir, contentDir);
    }
  }

  public static void ExportWindowToDirectory(ChatWindow window, string destinationDir, string? contentDir = null)
  {
    if (window.LoadError is not null)
    {
      throw new ArgumentException($"Window '{window.Id}' failed to load and cannot be exported.");
    }

    if (!string.Equals(window.Type, "html", StringComparison.Ordinal))
    {
      throw new ArgumentException($"Window '{window.Id}' of type '{window.Type}' cannot be exported as an HTML folder.");
    }

    if (string.IsNullOrWhiteSpace(destinationDir))
    {
      throw new ArgumentException("Export destination directory is required.");
    }

    if (File.Exists(destinationDir))
    {
      throw new ArgumentException($"Export destination '{destinationDir}' is an existing file.");
    }

    var existedEmpty = Directory.Exists(destinationDir);
    if (existedEmpty && Directory.EnumerateFileSystemEntries(destinationDir).Any())
    {
      throw new ArgumentException($"Export destination '{destinationDir}' must be new or empty.");
    }

    var fullDest = Path.GetFullPath(destinationDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    var parentDir = Path.GetDirectoryName(fullDest) ?? ".";
    Directory.CreateDirectory(parentDir);
    var tempDir = Path.Combine(parentDir, $".qx-export-{Guid.NewGuid():N}.tmp");

    try
    {
      Directory.CreateDirectory(tempDir);
      if (contentDir is not null && Directory.Exists(contentDir))
      {
        CopyDirectoryRecursive(contentDir, tempDir);
      }
      else
      {
        var html = window.Payload.ValueKind == JsonValueKind.Object &&
                   window.Payload.TryGetProperty("html", out var htmlProp) &&
                   htmlProp.ValueKind == JsonValueKind.String
          ? htmlProp.GetString() ?? string.Empty
          : string.Empty;

        var manifest = new WindowManifest(
          FormatVersion: FormatVersion,
          Title: window.Title,
          Entry: "index.html",
          Styles: [],
          Scripts: [],
          Libs: window.Libs ?? [],
          KeepState: window.KeepState,
          StateSchemaVersion: window.StateSchemaVersion);

        File.WriteAllText(Path.Combine(tempDir, "window.json"), WindowFolderBundle.SerializeManifest(manifest));
        File.WriteAllText(Path.Combine(tempDir, "index.html"), html);
      }

      if (existedEmpty)
      {
        Directory.Delete(fullDest);
      }

      Directory.Move(tempDir, fullDest);
    }
    catch (Exception)
    {
      try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
      throw;
    }
  }

  public void DeleteWindowFolder(string id)
  {
    if (!_canSave) return;
    lock (_ioGate)
    {
      var folderName = EncodeId(id);
      if (_protectedFolders.Contains(folderName)) return;
      var dir = Path.Combine(_windowsRoot, folderName);
      if (Directory.Exists(dir))
      {
        try { Directory.Delete(dir, recursive: true); } catch (Exception error) { Warn($"window folder '{folderName}' could not be removed", error); }
      }
    }
  }

  public void SaveWindowStrict(ChatWindow window)
  {
    if (!_canSave) return;
    lock (_ioGate)
    {
      var folderName = EncodeId(window.Id);
      if (_protectedFolders.Contains(folderName))
      {
        throw new InvalidOperationException($"Window '{window.Id}' is protected on disk.");
      }

      Directory.CreateDirectory(_windowsRoot);
      WriteWindowFolder(window);
    }
  }

  public void Save(IEnumerable<ChatWindow> windows)
  {
    if (!_canSave)
    {
      return;
    }

    lock (_ioGate)
    {
      try
      {
        Directory.CreateDirectory(_windowsRoot);
        foreach (var window in windows)
        {
          var folderName = EncodeId(window.Id);
          if (_protectedFolders.Contains(folderName) || window.LoadError is not null)
          {
            continue;
          }

          if (window.Status == "closed")
          {
            DeleteWindowFolder(window.Id);
            continue;
          }

          WriteWindowFolder(window);
        }
      }
      catch (Exception error)
      {
        Warn("windows could not be saved", error);
      }
    }
  }

  private void WriteWindowFolder(ChatWindow window)
  {
    var folderName = EncodeId(window.Id);
    var windowDir = Path.Combine(_windowsRoot, folderName);
    Directory.CreateDirectory(windowDir);

    // 1. Atomic commit point: record.json carries both content metadata and state/revision together.
    var record = new WindowRecordFile(
      FormatVersion: FormatVersion,
      Id: window.Id,
      Type: window.Type,
      Title: window.Title,
      Status: window.Status,
      Payload: window.Payload,
      Version: window.Version,
      UpdatedAt: window.UpdatedAt,
      Error: window.Error,
      Placement: window.Placement,
      KeepState: window.KeepState,
      Libs: window.Libs,
      ContentHash: window.ContentHash,
      State: window.State,
      Revision: window.Revision,
      StateSchemaVersion: window.StateSchemaVersion);
    WriteJsonAtomic(Path.Combine(windowDir, "record.json"), record);

    // 2. Mirror state.json after the atomic record commit.
    var statePayload = new WindowStatePayload(window.State, window.Revision, window.StateSchemaVersion);
    WriteJsonAtomic(Path.Combine(windowDir, "state.json"), statePayload);

    // 3. Clean up superseded content-<hash> directories only after record.json is committed.
    if (!string.IsNullOrEmpty(window.ContentHash))
    {
      var activeContentDir = $"content-{window.ContentHash}";
      foreach (var dir in Directory.EnumerateDirectories(windowDir, "content-*"))
      {
        var name = Path.GetFileName(dir);
        if (!string.Equals(name, activeContentDir, StringComparison.OrdinalIgnoreCase))
        {
          try
          {
            Directory.Delete(dir, recursive: true);
          }
          catch (Exception)
          {
          }
        }
      }
    }
  }

  private static void WriteJsonAtomic<T>(string path, T value)
  {
    var temp = $"{path}.{Guid.NewGuid():N}.tmp";
    try
    {
      var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
      if (!OperatingSystem.IsWindows())
      {
        options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
      }

      using (var stream = new FileStream(temp, options))
      {
        JsonSerializer.Serialize(stream, value, Json);
        stream.Flush(flushToDisk: true);
      }

      File.Move(temp, path, overwrite: true);
    }
    catch (Exception)
    {
      try
      {
        File.Delete(temp);
      }
      catch (Exception)
      {
      }

      throw;
    }
  }

  public void Dispose()
  {
    _canSave = false;
    _lock?.Dispose();
  }

  private static void Warn(string what, Exception error) =>
    Console.Error.WriteLine($"Quixote: {what}: {error.Message}");
}
