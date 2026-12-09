using System.Threading.Channels;

namespace EagleEyes.Service.Clips;

/// <summary>A request to extract the clip and snapshot of one event.</summary>
/// <param name="EventRowId">The event row id.</param>
/// <param name="CameraId">The camera the event came from.</param>
/// <param name="EventTime">The event time, UTC.</param>
public sealed record ClipExtractionRequest(long EventRowId, string CameraId, DateTimeOffset EventTime);

/// <summary>
/// A bounded in-process queue of extraction requests.
/// Constraint: <see cref="TryEnqueue"/> never waits, because its caller is an MQTT handler that must never wait on ffmpeg.
/// When the queue is full the request is dropped and logged as a Warning with the event id; the event keeps an empty clip reference.
/// </summary>
public sealed class ClipExtractionQueue
{
    private readonly Channel<ClipExtractionRequest> _channel;
    private readonly ILogger<ClipExtractionQueue> _logger;

    /// <summary>Creates the queue.</summary>
    /// <param name="capacity">How many requests may wait.</param>
    /// <param name="logger">Where drops are logged.</param>
    public ClipExtractionQueue(int capacity, ILogger<ClipExtractionQueue> logger)
    {
        _logger = logger;
        _channel = Channel.CreateBounded<ClipExtractionRequest>(new BoundedChannelOptions(capacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
        });
    }

    /// <summary>The reading side, for the worker.</summary>
    public ChannelReader<ClipExtractionRequest> Reader => _channel.Reader;

    /// <summary>Queues a request without waiting.</summary>
    /// <param name="request">The request.</param>
    /// <returns>False when the queue was full and the request was dropped.</returns>
    public bool TryEnqueue(ClipExtractionRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (_channel.Writer.TryWrite(request)) return true;
        _logger.LogWarning("Clip extraction queue is full; dropped the request for event {EventId} of camera {CameraId}.", request.EventRowId, request.CameraId);
        return false;
    }
}
