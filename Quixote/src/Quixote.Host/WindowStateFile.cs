using System.Text.Json;

namespace Quixote.Host;

/// <summary>
/// Keeps the open windows in one JSON file so they survive an app restart. Frame tokens and internet
/// approvals are never written. One host owns the file at a time; a second host leaves it alone.
/// </summary>
public sealed class WindowStateFile : IDisposable
{
  private const int FormatVersion = 1;
  private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

  private readonly string _path;
  private readonly FileStream? _lock;
  private bool _canSave;

  private sealed record Document(int Version, List<ChatWindow?>? Windows);

  public WindowStateFile(string directory)
  {
    _path = Path.Combine(directory, "windows.json");
    try
    {
      Directory.CreateDirectory(directory);
      _lock = new FileStream(_path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
      _canSave = true;
    }
    catch (Exception error)
    {
      Warn("windows will not be saved in this run", error);
    }
  }

  public IReadOnlyDictionary<string, ChatWindow> Load()
  {
    var windows = new Dictionary<string, ChatWindow>(StringComparer.Ordinal);
    if (!_canSave || !File.Exists(_path))
    {
      return windows;
    }

    try
    {
      var bytes = File.ReadAllBytes(_path);
      Document? document = null;
      try
      {
        document = JsonSerializer.Deserialize<Document>(bytes, Json);
      }
      catch (JsonException error)
      {
        Warn("saved windows are unreadable", error);
      }

      if (document is { Version: > FormatVersion })
      {
        // Written by a newer Quixote: keep it as it is.
        _canSave = false;
        return windows;
      }

      var damaged = document?.Windows is null;
      foreach (var window in document?.Windows ?? [])
      {
        if (window is null || string.IsNullOrEmpty(window.Id) || string.IsNullOrEmpty(window.Type) ||
            window.Payload.ValueKind == JsonValueKind.Undefined)
        {
          damaged = true;
          continue;
        }

        windows[window.Id] = window;
      }

      if (damaged)
      {
        // The next save would drop what could not be read, so keep the original.
        File.Copy(_path, $"{_path}.{DateTime.UtcNow:yyyyMMddHHmmssfff}.corrupt");
      }
    }
    catch (Exception error)
    {
      _canSave = false;
      Warn("saved windows could not be read and are left untouched", error);
    }

    return windows;
  }

  // ponytail: rewrites the whole file on every change (at most 50 windows); batch writes if that gets slow.
  public void Save(IEnumerable<ChatWindow> windows)
  {
    if (!_canSave)
    {
      return;
    }

    var temp = $"{_path}.{Guid.NewGuid():N}.tmp";
    try
    {
      var kept = windows
        .Where(w => w.Status != "closed")
        .Select(w => (ChatWindow?)(w with { FrameToken = null, InternetApproved = false }))
        .ToList();
      var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
      if (!OperatingSystem.IsWindows())
      {
        options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
      }

      using (var stream = new FileStream(temp, options))
      {
        JsonSerializer.Serialize(stream, new Document(FormatVersion, kept), Json);
        stream.Flush(flushToDisk: true);
      }

      File.Move(temp, _path, overwrite: true);
    }
    catch (Exception error)
    {
      // Saving must never fail the window change itself.
      Warn("windows could not be saved", error);
      try
      {
        File.Delete(temp);
      }
      catch (Exception)
      {
      }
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
