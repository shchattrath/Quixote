namespace Quixote.Engine;

public interface IProviderRuntime : IAsyncDisposable
{
  RuntimeConnectionState State { get; }
  string? SessionId { get; }
  string? ProviderId { get; }
  string? Cwd { get; }
  IReadOnlyList<ModelOption> AvailableModels { get; }
  string? CurrentModelId { get; }
  /// <summary>Whether the provider said it accepts image prompt blocks.</summary>
  bool SupportsImages => false;
  /// <summary>Whether the last start reloaded the provider's own memory of an earlier session.</summary>
  bool SessionResumed => false;

  event Action<RuntimeConnectionState, string?>? OnStateChanged;
  event Action<string>? OnTextChunk;
  event Action<string>? OnThoughtChunk;
  event Action<string?>? OnPlanUpdated;
  event Action<ToolUpdate>? OnToolUpdate;
  event Action<PermissionRequest>? OnPermissionRequested;
  event Action<TurnResult>? OnTurnCompleted;

  Task<string> StartAsync(
    string cwd,
    IReadOnlyList<McpServerConfig>? mcpServers,
    RuntimeStartOptions options,
    CancellationToken ct = default);

  Task<TurnResult> SendPromptAsync(
    IReadOnlyList<PromptBlock> blocks,
    CancellationToken ct = default);

  Task CancelTurnAsync(CancellationToken ct = default);

  Task RespondPermissionAsync(
    string requestId,
    string? optionId,
    CancellationToken ct = default);

  Task SetConfigOptionAsync(
    string key,
    string value,
    CancellationToken ct = default);

  Task SetModelAsync(
    string modelId,
    CancellationToken ct = default);

  Task StopAsync(CancellationToken ct = default);
}
