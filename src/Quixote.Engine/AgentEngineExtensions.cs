namespace Quixote.Engine;

public static class AgentEngineExtensions
{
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
