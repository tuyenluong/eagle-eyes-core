using EagleEyes.Contracts;

namespace EagleEyes.Core;

/// <summary>
/// The AI adapter seam: a source of analytics events, independent of the transport (MQTT, fake publisher, ...).
/// </summary>
public interface IAiEventSource
{
    /// <summary>Streams events as they arrive until cancelled.</summary>
    IAsyncEnumerable<AiEvent> ReadEventsAsync(CancellationToken cancellationToken);
}
