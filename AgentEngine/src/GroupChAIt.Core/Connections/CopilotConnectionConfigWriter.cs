using System.Text.Json;
using System.Text.Json.Nodes;

namespace GroupChAIt.Core.Connections;

/// <summary>
/// Platform-agnostic permission level for an agent session; each CLI adapter translates
/// these into its own native CLI flags.
/// </summary>
public enum AgentPermissionMode
{
  Manual,
  AllowRoomTool,
  AllowAllActions
}

public sealed class CopilotConnectionConfigWriter(string configDirectory)
{
  public const string ClientKind = "copilot-cli";
  public const string BuiltInBridgeServerId = "groupchait";

  public async Task<ProfileConnectionConfig> WriteAsync(
    string profileId,
    string bridgePath,
    string rawToken,
    CancellationToken cancellationToken = default)
  {
    ValidateProfileId(profileId);
    ArgumentException.ThrowIfNullOrWhiteSpace(bridgePath);
    ArgumentException.ThrowIfNullOrWhiteSpace(rawToken);

    Directory.CreateDirectory(configDirectory);
    var configPath = GetPath(profileId);
    var temporaryPath = $"{configPath}.{Guid.NewGuid():N}.tmp";
    var config = new
    {
      mcpServers = new Dictionary<string, object>
      {
        [BuiltInBridgeServerId] = new
        {
          type = "local",
          command = Path.GetFullPath(bridgePath),
          args = Array.Empty<string>(),
          env = new Dictionary<string, string>
          {
            ["GROUPCHAIT_CLI_KIND"] = ClientKind,
            ["GROUPCHAIT_PROFILE_TOKEN"] = rawToken
          }
        }
      }
    };

    try
    {
      await File.WriteAllTextAsync(
        temporaryPath,
        JsonSerializer.Serialize(
          config,
          new JsonSerializerOptions { WriteIndented = true }),
        cancellationToken);
      File.Move(temporaryPath, configPath, true);
    }
    finally
    {
      File.Delete(temporaryPath);
    }

    return new ProfileConnectionConfig(
      configPath,
      $"copilot --experimental --additional-mcp-config \"@{configPath}\"",
      ClientKind);
  }

  public string GetPath(string profileId)
  {
    ValidateProfileId(profileId);
    return Path.Combine(configDirectory, $"{profileId}.json");
  }

  public ProfileConnectionConfig Describe(string profileId)
  {
    var path = GetPath(profileId);
    return new ProfileConnectionConfig(
      path,
      $"copilot --experimental --additional-mcp-config \"@{path}\"",
      ClientKind);
  }

  public IReadOnlyList<string> GetPermissionArgs(AgentPermissionMode mode)
  {
    return mode switch
    {
      AgentPermissionMode.AllowAllActions => ["--allow-all"],
      AgentPermissionMode.AllowRoomTool => ["--allow-tool", BuiltInBridgeServerId],
      _ => []
    };
  }

  public string FormatCommand(string profileId, AgentPermissionMode mode)
  {
    var baseCommand = Describe(profileId).Command;
    return mode switch
    {
      AgentPermissionMode.AllowAllActions => $"{baseCommand} --allow-all",
      AgentPermissionMode.AllowRoomTool => $"{baseCommand} --allow-tool \"{BuiltInBridgeServerId}\"",
      _ => baseCommand
    };
  }

  public void Delete(string profileId)
  {
    File.Delete(GetPath(profileId));
  }

  internal Task SyncManagedServersAsync(
    IReadOnlyDictionary<string, StoredMcpServer> servers,
    IEnumerable<string> knownIds,
    CancellationToken cancellationToken = default)
  {
    if (!Directory.Exists(configDirectory))
    {
      return Task.CompletedTask;
    }

    return Task.WhenAll(
      Directory.GetFiles(configDirectory, "*.json")
        .Select(Path.GetFileNameWithoutExtension)
        .Where(id => Guid.TryParseExact(id, "N", out _))
        .Select(id => SyncManagedServersAsync(
          id!,
          servers,
          knownIds,
          cancellationToken)));
  }

  internal async Task SyncManagedServersAsync(
    string profileId,
    IReadOnlyDictionary<string, StoredMcpServer> servers,
    IEnumerable<string> knownIds,
    CancellationToken cancellationToken = default)
  {
    ValidateProfileId(profileId);
    var path = GetPath(profileId);
    if (!File.Exists(path))
    {
      return;
    }

    var root = JsonNode.Parse(await File.ReadAllTextAsync(path, cancellationToken))
      ?.AsObject() ?? throw new InvalidDataException("MCP config is invalid.");
    var mcpServers = root["mcpServers"] as JsonObject
      ?? throw new InvalidDataException("MCP config is missing mcpServers.");
    foreach (var id in knownIds)
    {
      if (IsBuiltInBridgeServer(id))
      {
        continue;
      }
      mcpServers.Remove(id);
    }

    foreach (var server in servers.Values.Where(item =>
      !IsBuiltInBridgeServer(item.Id) &&
      item.Enabled &&
      item.AgentIds.Contains(profileId, StringComparer.Ordinal)))
    {
      var node = new JsonObject { ["type"] = server.Type };
      if (server.Type == "local")
      {
        node["command"] = server.Command;
        node["args"] = new JsonArray(server.Args.Select(value => (JsonNode?)JsonValue.Create(value)).ToArray());
      }
      else
      {
        node["url"] = server.Url;
      }

      if (server.Environment.Count > 0)
      {
        node["env"] = new JsonObject(
          server.Environment.Select(pair =>
            KeyValuePair.Create<string, JsonNode?>(pair.Key, JsonValue.Create(pair.Value))));
      }

      if (server.Headers.Count > 0)
      {
        node["headers"] = new JsonObject(
          server.Headers.Select(pair =>
            KeyValuePair.Create<string, JsonNode?>(pair.Key, JsonValue.Create(pair.Value))));
      }

      mcpServers[server.Id] = node;
    }

    var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
    try
    {
      await File.WriteAllTextAsync(
        temp,
        root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }),
        cancellationToken);
      File.Move(temp, path, true);
    }
    finally
    {
      File.Delete(temp);
    }
  }

  private static void ValidateProfileId(string profileId)
  {
    if (!Guid.TryParseExact(profileId, "N", out _))
    {
      throw new ArgumentException(
        "Profile ID must be a 32-character hexadecimal identifier.",
        nameof(profileId));
    }
  }

  internal static bool IsBuiltInBridgeServer(string id) =>
    string.Equals(
        id,
        BuiltInBridgeServerId,
        StringComparison.OrdinalIgnoreCase);
}
