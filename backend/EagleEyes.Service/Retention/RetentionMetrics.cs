using System.Diagnostics.Metrics;

namespace EagleEyes.Service.Retention;

/// <summary>
/// Publishes the disk held by Hybrid ring cameras as an observable gauge, one measurement per camera. The retention
/// pass replaces the snapshot after every run, so the gauge shows what the ring holds once the pass has trimmed it.
/// </summary>
public sealed class RetentionMetrics : IDisposable
{
    /// <summary>The meter name.</summary>
    public const string MeterName = "EagleEyes.Retention";

    /// <summary>The gauge name: bytes of segment files held by a ring camera, tagged by camera.</summary>
    public const string RingBytesName = "eagleeyes.retention.ring_bytes";

    private readonly Meter _meter;
    private readonly object _gate = new();
    private Dictionary<string, long> _bytes = new(StringComparer.Ordinal);

    /// <summary>Creates the metrics and registers the gauge.</summary>
    public RetentionMetrics()
    {
        _meter = new Meter(MeterName);
        _meter.CreateObservableGauge(RingBytesName, Observe, "By", "Bytes of segment files held by each Hybrid ring camera after the last retention pass");
    }

    /// <summary>Replaces the per-camera ring bytes. A camera that had a value and is absent from <paramref name="current"/> reads zero.</summary>
    /// <param name="current">Bytes still held, by camera.</param>
    public void Publish(IReadOnlyDictionary<string, long> current)
    {
        ArgumentNullException.ThrowIfNull(current);
        lock (_gate)
        {
            var next = new Dictionary<string, long>(current, StringComparer.Ordinal);
            foreach (var camera in _bytes.Keys) next.TryAdd(camera, 0);
            _bytes = next;
        }
    }

    /// <inheritdoc />
    public void Dispose() => _meter.Dispose();

    private IEnumerable<Measurement<long>> Observe()
    {
        KeyValuePair<string, long>[] snapshot;
        lock (_gate) snapshot = [.. _bytes];
        return snapshot.Select(p => new Measurement<long>(p.Value, new KeyValuePair<string, object?>("camera", p.Key)));
    }
}
