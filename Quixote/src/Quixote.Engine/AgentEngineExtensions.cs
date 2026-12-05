namespace Quixote.Engine;

public static class AgentEngineExtensions
{
  /// <summary>
  /// Reads one refresh snapshot when the provider supports it, falling back to the baseline methods.
  /// </summary>
  public static async Task<EngineStateSnapshot> GetStateSnapshotAsync(
    this IAgentEngine engine,
    CancellationToken cancellationToken = default)
  {
    ArgumentNullException.ThrowIfNull(engine);
    if (engine is IEngineStateSnapshotProvider provider)
    {
      return await provider.GetStateSnapshotAsync(cancellationToken).ConfigureAwait(false);
    }

    var status = await engine.GetStatusAsync(cancellationToken).ConfigureAwait(false);
    if (!status.IsAvailable)
    {
      return new EngineStateSnapshot(status, [], []);
    }

    var details = engine.Capabilities.HasFlag(EngineCapabilities.AgentLifecycle) &&
      engine is IAgentLifecycleEngine lifecycle
        ? await lifecycle.ListAgentDetailsAsync(cancellationToken).ConfigureAwait(false)
        : [];
    var agents = await engine.ListAgentsAsync(cancellationToken).ConfigureAwait(false);
    return new EngineStateSnapshot(status, agents, details);
  }

  /// <summary>
  /// Polls a delivery until it ends. Cancelling <paramref name="cancellationToken"/> stops only the wait,
  /// never the agent's work.
  /// </summary>
  public static async Task<DeliveryState> WaitForDeliveryAsync(
    this IAgentEngine engine,
    string agentId,
    string deliveryId,
    TimeSpan pollInterval,
    CancellationToken cancellationToken = default)
  {
    ArgumentNullException.ThrowIfNull(engine);
    if (pollInterval <= TimeSpan.Zero)
    {
      throw new ArgumentOutOfRangeException(nameof(pollInterval));
    }

    while (true)
    {
      var state = await engine.GetDeliveryAsync(agentId, deliveryId, cancellationToken).ConfigureAwait(false);
      if (state.Status.IsTerminal())
      {
        return state;
      }

      await Task.Delay(pollInterval, cancellationToken).ConfigureAwait(false);
    }
  }
}
