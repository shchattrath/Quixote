using System.Text.Json;

namespace Quixote.Host;

internal sealed class RoomNotesService : IDisposable
{
  private readonly AtomicJsonFile<Dictionary<string, NoteDto>> _store;
  private Dictionary<string, NoteDto> _notes = new(StringComparer.Ordinal);

  public RoomNotesService(string dataDirectory)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
    _store = new AtomicJsonFile<Dictionary<string, NoteDto>>(Path.Combine(dataDirectory, "notes.json"));
  }

  public async Task LoadAsync(CancellationToken token)
  {
    try
    {
      _notes = await _store.LoadAsync(token) ?? new(StringComparer.Ordinal);
    }
    catch (JsonException error)
    {
      QuarantineCorruptFile(_store.FilePath, error);
      _notes = new(StringComparer.Ordinal);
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

  private Task UpdateAsync(Action<Dictionary<string, NoteDto>> update, CancellationToken token) =>
    _store.UpdateAsync(
      () =>
      {
        var next = new Dictionary<string, NoteDto>(_notes, StringComparer.Ordinal);
        update(next);
        return next;
      },
      next => _notes = next,
      token);

  public void Dispose() => _store.Dispose();

  private static void QuarantineCorruptFile(string path, JsonException error)
  {
    Console.Error.WriteLine($"Recovering corrupt notes file '{path}': {error.Message}");
    try
    {
      if (File.Exists(path))
      {
        File.Move(path, path + ".corrupt", overwrite: true);
      }
    }
    catch (Exception moveError) when (moveError is IOException or UnauthorizedAccessException)
    {
      Console.Error.WriteLine($"Could not quarantine corrupt notes file '{path}': {moveError.Message}");
    }
  }
}

internal sealed record NoteDto(
  string Key,
  string Content,
  string AuthorName,
  DateTimeOffset UpdatedAt);
