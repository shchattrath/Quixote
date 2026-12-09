using System.Text.Json;
using System.Text.Json.Nodes;
using GroupChAIt.Core.Protocol;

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
    CancellationToken cancellationToken = default,
    string? pipeName = null,
    string? signalPath = null)
  {
    ValidateProfileId(profileId);
    ArgumentException.ThrowIfNullOrWhiteSpace(bridgePath);
    ArgumentException.ThrowIfNullOrWhiteSpace(rawToken);

    Directory.CreateDirectory(configDirectory);
    var configPath = GetPath(profileId);
    var env = new Dictionary<string, string>
    {
      [GroupChAItProtocol.ClientKindEnvironmentVariable] = ClientKind,
      [GroupChAItProtocol.ProfileTokenEnvironmentVariable] = rawToken
    };
    if (!string.IsNullOrWhiteSpace(pipeName))
    {
      env[GroupChAItProtocol.PipeNameEnvironmentVariable] = pipeName;
    }
    if (!string.IsNullOrWhiteSpace(signalPath))
    {
      env[GroupChAItProtocol.SignalPathEnvironmentVariable] = signalPath;
    }

    var config = new
    {
      mcpServers = new Dictionary<string, object>
      {
        [BuiltInBridgeServerId] = new
        {
          type = "local",
          command = Path.GetFullPath(bridgePath),
          args = Array.Empty<string>(),
          env
        }
      }
    };

    await SecretFile.WriteAllTextAsync(
      configPath,
      JsonSerializer.Serialize(
        config,
        new JsonSerializerOptions { WriteIndented = true }),
      cancellationToken);

    return new ProfileConnectionConfig(
      configPath,
      $"copilot --experimental --additional-mcp-config \"@{configPath}\"",
      ClientKind);
  }

  /// <summary>
  /// Refreshes only app-managed bridge executable/endpoint settings in an existing profile config
  /// (e.g. after moving an app bundle) while preserving the profile token and user-owned MCP servers.
  /// </summary>
  public async Task RefreshBridgeConfigAsync(
    string profileId,
    string bridgePath,
    string? pipeName = null,
    string? signalPath = null,
    CancellationToken cancellationToken = default)
  {
    ValidateProfileId(profileId);
    ArgumentException.ThrowIfNullOrWhiteSpace(bridgePath);

    var path = GetPath(profileId);
    if (!File.Exists(path))
    {
      return;
    }

    SecretFile.RestrictExisting(path);
    var root = JsonNode.Parse(await File.ReadAllTextAsync(path, cancellationToken))?.AsObject();
    if (root?["mcpServers"] is not JsonObject mcpServers ||
        mcpServers[BuiltInBridgeServerId] is not JsonObject bridge)
    {
      return;
    }

    var changed = false;
    var fullBridgePath = Path.GetFullPath(bridgePath);
    if (!string.Equals(bridge["command"]?.GetValue<string>(), fullBridgePath, StringComparison.Ordinal))
    {
      bridge["command"] = fullBridgePath;
      changed = true;
    }

    if (bridge["env"] is not JsonObject env)
    {
      env = new JsonObject();
      bridge["env"] = env;
      changed = true;
    }

    changed |= UpdateOptionalEnv(env, GroupChAItProtocol.PipeNameEnvironmentVariable, pipeName);
    changed |= UpdateOptionalEnv(env, GroupChAItProtocol.SignalPathEnvironmentVariable, signalPath);

    if (!changed)
    {
      return;
    }

    await SecretFile.WriteAllTextAsync(
      path,
      root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }),
      cancellationToken);
  }

  private static bool UpdateOptionalEnv(JsonObject env, string key, string? value)
  {
    if (string.IsNullOrWhiteSpace(value))
    {
      return false;
    }

    if (string.Equals(env[key]?.GetValue<string>(), value, StringComparison.Ordinal))
    {
      return false;
    }

    env[key] = value;
    return true;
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

    SecretFile.RestrictExisting(path);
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

    await SecretFile.WriteAllTextAsync(
      path,
      root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }),
      cancellationToken);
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
