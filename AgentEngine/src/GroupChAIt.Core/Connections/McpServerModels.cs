namespace GroupChAIt.Core.Connections;

public sealed record McpServerInfo(
  string Id,
  string Name,
  string Description,
  string? LogoUrl,
  string Type,
  bool Enabled,
  IReadOnlyList<string> AgentIds,
  string? Command,
  string? Url,
  int ArgumentCount,
  IReadOnlyList<string> EnvironmentVariableNames,
  IReadOnlyList<string> HeaderNames);

public sealed record McpServerInput(
  string Id,
  string Name,
  string Description,
  string? LogoUrl,
  string Type,
  bool Enabled,
  IReadOnlyList<string>? AgentIds,
  string? Command = null,
  string? Url = null,
  IReadOnlyList<string>? Args = null,
  IReadOnlyDictionary<string, string>? Environment = null,
  IReadOnlyDictionary<string, string>? Headers = null);

internal sealed record StoredMcpServer(
  string Id,
  string Name,
  string Description,
  string? LogoUrl,
  string Type,
  bool Enabled,
  string[] AgentIds,
  string? Command,
  string? Url,
  string[] Args,
  Dictionary<string, string> Environment,
  Dictionary<string, string> Headers);
