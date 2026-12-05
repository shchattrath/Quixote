using System.Text.Json;

namespace Quixote.Host;

internal sealed class AtomicJsonFile<T> : IDisposable
{
  private static readonly JsonSerializerOptions ReadOptions = new(JsonSerializerDefaults.Web);
  private static readonly JsonSerializerOptions WriteOptions = new(JsonSerializerDefaults.Web)
  {
    WriteIndented = true
  };

  private readonly SemaphoreSlim _gate = new(1, 1);

  public AtomicJsonFile(string filePath)
  {
    ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
    FilePath = filePath;
  }

  public string FilePath { get; }

  public async Task<T?> LoadAsync(CancellationToken token)
  {
    if (!File.Exists(FilePath))
    {
      return default;
    }

    await using var stream = File.OpenRead(FilePath);
    return await JsonSerializer.DeserializeAsync<T>(stream, ReadOptions, token).ConfigureAwait(false);
  }

  public async Task UpdateAsync(Func<T> produce, Action<T> commit, CancellationToken token)
  {
    token.ThrowIfCancellationRequested();
    await _gate.WaitAsync(token).ConfigureAwait(false);
    try
    {
      var next = produce();
      var directory = Path.GetDirectoryName(FilePath)!;
      Directory.CreateDirectory(directory);
      var tempPath = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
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
          await JsonSerializer.SerializeAsync(stream, next, WriteOptions, token).ConfigureAwait(false);
        }

        File.Move(tempPath, FilePath, overwrite: true);
        commit(next);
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

  public void Dispose() => _gate.Dispose();
}
