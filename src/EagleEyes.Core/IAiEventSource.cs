using EagleEyes.Contracts.V1;

namespace EagleEyes.Core;

/// <summary>
/// Seam S9, the AI adapter: a stream of analytics events coming from the bought AI server,
/// independent of how they arrive (MQTT today, a fake publisher in tests).
/// </summary>
/// <remarks>
/// <para>
/// This is the boundary the Integration Contract exists to protect: "The adapter keeps the provider
/// replaceable. Their vocabulary stops at the adapter." An implementation translates the provider's
/// payload into <see cref="AiEvent"/>, and nothing downstream learns the provider's name.
/// </para>
/// <para>
/// The events are untrusted. An implementation hands over what it received and lets the consumer
/// screen it with <see cref="Contracts.AiEventValidator"/>, rather than dropping an event quietly:
/// "Every integration failure is visible, not silent."
/// </para>
/// <para>
/// Delivery is at-least-once (D6), so the same <c>event_id</c> may arrive twice. Deduplication is the
/// consumer's job and is not promised here.
/// </para>
/// </remarks>
public interface IAiEventSource : ISeam
{
    /// <summary>The version of this seam contract that this build speaks.</summary>
    public const int CurrentVersion = 1;

    /// <summary>
    /// Yields events as they arrive, until the token is cancelled. The sequence does not end on a
    /// transport failure: an implementation reconnects, because the broker queues while we are away.
    /// </summary>
    /// <param name="cancellationToken">Stops the subscription.</param>
    /// <returns>The events, in arrival order.</returns>
    IAsyncEnumerable<AiEvent> ReadEventsAsync(CancellationToken cancellationToken);
}
