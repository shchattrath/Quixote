using System.Text.Json.Serialization;

namespace Quixote.Engine;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum RuntimeConnectionState
{
  Offline,
  Starting,
  AuthRequired,
  Ready,
  Working,
  WaitingPermission,
  Stalled,
  Error
}

/// <summary>A "text" block, or an "image" block with base64 <see cref="Data"/>.</summary>
public sealed record PromptBlock(
  string Type,
  string Text,
  string? Data = null,
  string? MimeType = null);

public sealed record McpServerConfig(
  string Name,
  string Command,
  IReadOnlyList<string>? Args = null,
  IReadOnlyDictionary<string, string>? Env = null);

public sealed record RuntimeStartOptions(
  string ProviderId,
  string? Model = null,
  string? ReasoningEffort = null,
  bool AllowAllActions = false,
  TimeSpan? InactivityTimeout = null,
  IReadOnlyDictionary<string, string>? Environment = null,
  string? PrependPathDirectory = null,
  string? ResumeSessionId = null);

public sealed record TurnResult(
  string StopReason,
  string? Error = null,
  int? ErrorCode = null);

public sealed record ToolUpdate(
  string Id,
  string? Title,
  string? Status,
  string? Kind);

public sealed record PermissionOption(
  string OptionId,
  string Name,
  string Kind);

public sealed record PermissionRequest(
  string RequestId,
  string? ToolCallId,
  string Title,
  string? Detail,
  IReadOnlyList<PermissionOption> Options);

public sealed record ModelOption(
  string Id,
  string Name,
  string? Description = null);

public sealed record ProviderDescriptor(
  string Id,
  string DisplayName,
  string[] ExecutableNames,
  Func<RuntimeStartOptions, IReadOnlyList<string>> BuildArgs,
  string AuthHint,
  bool SupportsConfigOptions = true,
  string ModelConfigKey = "model",
  string ReasoningConfigKey = "thinking_level");

public static class ProviderCatalog
{
  public static IReadOnlyDictionary<string, ProviderDescriptor> BuiltIn { get; } =
    new Dictionary<string, ProviderDescriptor>(StringComparer.OrdinalIgnoreCase)
    {
      ["copilot"] = new ProviderDescriptor(
        Id: "copilot",
        DisplayName: "GitHub Copilot",
        ExecutableNames: OperatingSystem.IsWindows()
          ? ["copilot.exe", "copilot.cmd", "copilot.bat", "copilot"]
          : ["copilot"],
        BuildArgs: options =>
        {
          var args = new List<string> { "--acp", "--stdio" };
          if (!string.IsNullOrWhiteSpace(options.Model))
          {
            args.Add("--model");
            args.Add(options.Model);
          }
          if (!string.IsNullOrWhiteSpace(options.ReasoningEffort))
          {
            args.Add("--reasoning-effort");
            args.Add(options.ReasoningEffort);
          }
          if (options.AllowAllActions)
          {
            args.Add("--allow-all-tools");
          }
          return args;
        },
        AuthHint: "GitHub Copilot CLI is not signed in. Run 'copilot' or 'gh auth login' in a terminal, then retry.",
        SupportsConfigOptions: false),

      ["gemini"] = new ProviderDescriptor(
        Id: "gemini",
        DisplayName: "Gemini CLI",
        ExecutableNames: OperatingSystem.IsWindows()
          ? ["gemini.exe", "gemini.cmd", "gemini.bat", "gemini"]
          : ["gemini"],
        BuildArgs: options =>
        {
          var args = new List<string> { "--acp" };
          if (options.AllowAllActions)
          {
            args.Add("--yolo");
          }
          return args;
        },
        AuthHint: "Gemini CLI is not signed in. Run 'gemini' in a terminal to sign in, then retry."),

      ["antigravity"] = new ProviderDescriptor(
        Id: "antigravity",
        DisplayName: "Gemini",
        ExecutableNames: OperatingSystem.IsWindows()
          ? ["agy.exe", "agy.cmd", "agy.bat", "agy"]
          : ["agy"],
        BuildArgs: options =>
        {
          var args = new List<string> { "acp" };
          if (options.AllowAllActions)
          {
            args.Add("--dangerously-skip-permissions");
          }
          return args;
        },
        AuthHint: "Gemini is not signed in. Sign in from Chat Settings, or run 'agy acp --login' in a terminal."),

      ["claude"] = new ProviderDescriptor(
        Id: "claude",
        DisplayName: "Claude Code",
        ExecutableNames: OperatingSystem.IsWindows()
          ? ["claude-agent-acp.exe", "claude-agent-acp.cmd", "claude-code-acp.exe", "claude-code-acp.cmd"]
          : ["claude-agent-acp", "claude-code-acp"],
        BuildArgs: _ => [],
        AuthHint: "Claude is not signed in. Sign in from Chat Settings, or set ANTHROPIC_API_KEY."),

      ["codex"] = new ProviderDescriptor(
        Id: "codex",
        DisplayName: "Codex",
        ExecutableNames: OperatingSystem.IsWindows()
          ? ["codex-acp.exe", "codex-acp.cmd"]
          : ["codex-acp"],
        BuildArgs: _ => [],
        AuthHint: "Codex is not signed in. Sign in from Chat Settings, or run 'codex login' in a terminal.",
        ReasoningConfigKey: "reasoning_effort")
    };

  public static ProviderDescriptor GetRequired(
    string providerId,
    IReadOnlyDictionary<string, ProviderDescriptor>? providers = null)
  {
    var catalog = providers ?? BuiltIn;
    if (string.IsNullOrWhiteSpace(providerId) || !catalog.TryGetValue(providerId.Trim(), out var descriptor))
    {
      throw new ArgumentException(
        $"Unknown provider '{providerId}'. Supported: {string.Join(", ", catalog.Keys)}.");
    }
    return descriptor;
  }
}
