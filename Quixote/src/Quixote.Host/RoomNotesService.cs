using System.Text.Json;

namespace Quixote.Host;

internal sealed class RoomNotesService
{
  private readonly string _filePath;
  private readonly SemaphoreSlim _gate = new(1, 1);
  private Dictionary<string, NoteDto> _notes = new(StringComparer.Ordinal);

  public RoomNotesService(string dataDirectory)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
    _filePath = Path.Combine(dataDirectory, "notes.json");
  }

  public async Task LoadAsync(CancellationToken token)
  {
    if (!File.Exists(_filePath))
    {
      return;
    }

    try
    {
      await using var stream = File.OpenRead(_filePath);
      _notes = await JsonSerializer.DeserializeAsync<Dictionary<string, NoteDto>>(
        stream,
        new JsonSerializerOptions(JsonSerializerDefaults.Web),
        token) ?? throw new InvalidDataException($"Quixote notes file is invalid: {_filePath}");
    }
    catch (JsonException error)
    {
      throw new InvalidDataException($"Quixote notes file is invalid: {_filePath}", error);
    }
  }

  public IReadOnlyList<NoteDto> List() =>
    _notes.Values.OrderBy(note => note.UpdatedAt).ToList();

  public async Task SetAsync(string key, string content, CancellationToken token)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(key);
    ArgumentException.ThrowIfNullOrWhiteSpace(content);
    if (key.Length > 64 || content.Length > 2048)
    {
      throw new ArgumentException("A note key must be 64 characters or fewer and content 2048 characters or fewer.");
    }

    await UpdateAsync(notes =>
      notes[key] = new NoteDto(key, content, "You", DateTimeOffset.UtcNow), token);
  }

  public Task DeleteAsync(string key, CancellationToken token) =>
    UpdateAsync(notes => notes.Remove(key), token);

  private async Task UpdateAsync(Action<Dictionary<string, NoteDto>> update, CancellationToken token)
  {
    await _gate.WaitAsync(token);
    try
    {
      var next = new Dictionary<string, NoteDto>(_notes, StringComparer.Ordinal);
      update(next);
      var directory = Path.GetDirectoryName(_filePath)!;
      Directory.CreateDirectory(directory);
      var tempPath = _filePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
      try
      {
        await using (var stream = new FileStream(
          tempPath,
          FileMode.CreateNew,
          FileAccess.Write,
          FileShare.None,
          16 * 1024,
          FileOptions.Asynchronous | FileOptions.WriteThrough))
        {
          await JsonSerializer.SerializeAsync(
            stream,
            next,
            new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true },
            token);
        }
        File.Move(tempPath, _filePath, overwrite: true);
        _notes = next;
      }
      finally
      {
        if (File.Exists(tempPath))
        {
          File.Delete(tempPath);
        }
      }
    }
    finally
    {
      _gate.Release();
    }
  }
}

internal sealed record NoteDto(
  string Key,
  string Content,
  string AuthorName,
  DateTimeOffset UpdatedAt);
