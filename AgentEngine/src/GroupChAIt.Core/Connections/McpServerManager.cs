using System.Text.Json;
using System.Text.RegularExpressions;

namespace GroupChAIt.Core.Connections;

public sealed partial class McpServerManager : IDisposable
{
  private readonly string _storagePath;
  private readonly CopilotConnectionConfigWriter _configWriter;
  private readonly SemaphoreSlim _gate = new(1, 1);
  private Dictionary<string, StoredMcpServer>? _servers;

  public McpServerManager(string storagePath, CopilotConnectionConfigWriter configWriter)
  {
    _storagePath = storagePath ?? throw new ArgumentNullException(nameof(storagePath));
    _configWriter = configWriter ?? throw new ArgumentNullException(nameof(configWriter));
  }

  public async Task<IReadOnlyList<McpServerInfo>> ListAsync(
    CancellationToken cancellationToken = default)
  {
    await _gate.WaitAsync(cancellationToken);
    try
    {
      var servers = await LoadAsync(cancellationToken);
      return servers.Values
        .OrderBy(server => server.Name, StringComparer.OrdinalIgnoreCase)
        .Select(ToInfo)
        .ToList();
    }
    finally
    {
      _gate.Release();
    }
  }

  public async Task<McpServerInfo> UpsertAsync(
    McpServerInput input,
    CancellationToken cancellationToken = default)
  {
    await _gate.WaitAsync(cancellationToken);
    try
    {
      var servers = await LoadAsync(cancellationToken);
      var existing = servers.GetValueOrDefault(input.Id.Trim());
      var server = Validate(input, existing);
      servers[server.Id] = server;
      await SaveAsync(servers, cancellationToken);
      await _configWriter.SyncManagedServersAsync(
        servers,
        servers.Select(pair => pair.Key),
        cancellationToken);
      return ToInfo(server);
    }
    finally
    {
      _gate.Release();
    }
  }

  public async Task<bool> DeleteAsync(
    string id,
    CancellationToken cancellationToken = default)
  {
    await _gate.WaitAsync(cancellationToken);
    try
    {
      var servers = await LoadAsync(cancellationToken);
      if (!servers.TryGetValue(id, out _))
      {
        return false;
      }

      var knownIds = servers.Keys.ToArray();
      servers.Remove(id);
      await SaveAsync(servers, cancellationToken);
      await _configWriter.SyncManagedServersAsync(
        servers,
        knownIds,
        cancellationToken);
      return true;
    }
    finally
    {
      _gate.Release();
    }
  }

  public async Task SyncProfileAsync(
    string profileId,
    CancellationToken cancellationToken = default)
  {
    await _gate.WaitAsync(cancellationToken);
    try
    {
      var servers = await LoadAsync(cancellationToken);
      await _configWriter.SyncManagedServersAsync(
        profileId,
        servers,
        servers.Keys,
        cancellationToken);
    }
    finally
    {
      _gate.Release();
    }
  }

  private async Task<Dictionary<string, StoredMcpServer>> LoadAsync(
    CancellationToken cancellationToken)
  {
    if (_servers is not null)
    {
      return _servers;
    }

    if (!File.Exists(_storagePath))
    {
      _servers = new(StringComparer.Ordinal);
      return _servers;
    }

    try
    {
      await using var stream = File.OpenRead(_storagePath);
      var stored = await JsonSerializer.DeserializeAsync<List<StoredMcpServer>>(
        stream,
        new JsonSerializerOptions(JsonSerializerDefaults.Web),
        cancellationToken);
      _servers = (stored ?? [])
        .ToDictionary(server => server.Id, StringComparer.Ordinal);
    }
    catch (JsonException error)
    {
      QuarantineCorruptFile(_storagePath, error);
      _servers = new(StringComparer.Ordinal);
    }

    return _servers;
  }

  public void Dispose() => _gate.Dispose();

  private static void QuarantineCorruptFile(string path, JsonException error)
  {
    Console.Error.WriteLine($"Recovering corrupt MCP servers file '{path}': {error.Message}");
    try
    {
      if (File.Exists(path))
      {
        File.Move(path, path + ".corrupt", overwrite: true);
      }
    }
    catch (Exception moveError) when (moveError is IOException or UnauthorizedAccessException)
    {
      Console.Error.WriteLine($"Could not quarantine corrupt MCP servers file '{path}': {moveError.Message}");
    }
  }

  private async Task SaveAsync(
    IReadOnlyDictionary<string, StoredMcpServer> servers,
    CancellationToken cancellationToken)
  {
    var directory = Path.GetDirectoryName(_storagePath);
    if (!string.IsNullOrEmpty(directory))
    {
      Directory.CreateDirectory(directory);
    }

    var temp = _storagePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
    try
    {
      await File.WriteAllTextAsync(
        temp,
        JsonSerializer.Serialize(
          servers.Values,
          new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }),
        cancellationToken);
      File.Move(temp, _storagePath, true);
    }
    finally
    {
      File.Delete(temp);
    }
  }

  private static StoredMcpServer Validate(
    McpServerInput input,
    StoredMcpServer? existing = null)
  {
    ArgumentNullException.ThrowIfNull(input);
    var id = input.Id.Trim();
    var name = input.Name.Trim();
    var description = input.Description.Trim();
    if (!IdPattern().IsMatch(id))
    {
      throw new ArgumentException("MCP server ID must use letters, digits, '-' or '_'.", nameof(input));
    }

    if (name.Length is < 1 or > 120 || description.Length is < 1 or > 1000)
    {
      throw new ArgumentException("MCP server name or description is invalid.", nameof(input));
    }

    var type = input.Type.Trim().ToLowerInvariant();
    if (type is not ("local" or "http"))
    {
      throw new ArgumentException("MCP server type must be local or http.", nameof(input));
    }

    if (type == "local" && string.IsNullOrWhiteSpace(input.Command) ||
      type == "http" && !IsHttpUrl(input.Url))
    {
      throw new ArgumentException("MCP server connection settings are invalid.", nameof(input));
    }

    if (!string.IsNullOrWhiteSpace(input.LogoUrl) && !IsHttpUrl(input.LogoUrl))
    {
      throw new ArgumentException("MCP logo URL must be HTTP or HTTPS.", nameof(input));
    }

    return new StoredMcpServer(
      id,
      name,
      description,
      string.IsNullOrWhiteSpace(input.LogoUrl) ? null : input.LogoUrl.Trim(),
      type,
      input.Enabled,
      input.AgentIds?.Distinct(StringComparer.Ordinal).ToArray() ?? [],
      string.IsNullOrWhiteSpace(input.Command) ? null : input.Command.Trim(),
      string.IsNullOrWhiteSpace(input.Url) ? null : input.Url.Trim(),
      input.Args?.ToArray() ?? existing?.Args ?? [],
      new(input.Environment ?? existing?.Environment ?? new Dictionary<string, string>(), StringComparer.Ordinal),
      new(input.Headers ?? existing?.Headers ?? new Dictionary<string, string>(), StringComparer.Ordinal));
  }

  private static McpServerInfo ToInfo(StoredMcpServer server) =>
    new(
      server.Id,
      server.Name,
      server.Description,
      server.LogoUrl,
      server.Type,
      server.Enabled,
      server.AgentIds,
      server.Command,
      server.Url,
      server.Args.Length,
      server.Environment.Keys.OrderBy(key => key, StringComparer.Ordinal).ToArray(),
      server.Headers.Keys.OrderBy(key => key, StringComparer.Ordinal).ToArray());

  private static bool IsHttpUrl(string? url) =>
    Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
    (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

  [GeneratedRegex("^[A-Za-z0-9_-]{1,80}$", RegexOptions.CultureInvariant)]
  private static partial Regex IdPattern();
}
