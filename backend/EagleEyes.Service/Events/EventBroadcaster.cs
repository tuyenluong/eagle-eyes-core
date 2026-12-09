using System.Threading.Channels;
using EagleEyes.Contracts.V1;

namespace EagleEyes.Service.Events;

/// <summary>Options for the gRPC event stream.</summary>
public sealed class EventStreamOptions
{
    /// <summary>Configuration section name.</summary>
    public const string SectionName = "EventStream";

    /// <summary>
    /// Events buffered per stream subscriber. When a subscriber falls this far behind, its stream is
    /// ended with <c>RESOURCE_EXHAUSTED</c> and the client catches up from the store by cursor.
    /// </summary>
    public int SubscriberBuffer { get; set; } = 1024;
}

/// <summary>
/// In-process live fan-out of stored events to gRPC stream subscribers. The ingestor publishes after
/// the row is committed. Publishing never waits: each subscriber has a bounded buffer, and a
/// subscriber whose buffer is full is cut off (<see cref="EventSubscription.Overflowed"/>) instead of
/// slowing ingestion or losing events silently. A cut-off client reconnects with its last cursor and
/// the store replays what it missed.
/// </summary>
public sealed class EventBroadcaster(int subscriberBuffer = 1024)
{
    private readonly object _gate = new();
    private readonly List<EventSubscription> _subscribers = [];

    /// <summary>How many live subscribers there are now.</summary>
    public int SubscriberCount
    {
        get
        {
            lock (_gate)
            {
                return _subscribers.Count;
            }
        }
    }

    /// <summary>Starts receiving every event published from now on. Dispose to stop.</summary>
    /// <returns>The subscription.</returns>
    public EventSubscription Subscribe()
    {
        var sub = new EventSubscription(this, Math.Max(1, subscriberBuffer));
        lock (_gate)
        {
            _subscribers.Add(sub);
        }

        return sub;
    }

    /// <summary>Hands one stored event to every subscriber. Never blocks.</summary>
    /// <param name="item">The event with its cursor.</param>
    public void Publish(StreamedEvent item)
    {
        EventSubscription[] snapshot;
        lock (_gate)
        {
            snapshot = [.. _subscribers];
        }

        foreach (var sub in snapshot)
        {
            if (!sub.TryWrite(item))
            {
                sub.MarkOverflowed();
                Remove(sub);
            }
        }
    }

    internal void Remove(EventSubscription sub)
    {
        lock (_gate)
        {
            _subscribers.Remove(sub);
        }
    }
}

/// <summary>One subscriber's bounded buffer of live events.</summary>
public sealed class EventSubscription : IDisposable
{
    private readonly EventBroadcaster _owner;
    private readonly Channel<StreamedEvent> _channel;
    private volatile bool _overflowed;

    internal EventSubscription(EventBroadcaster owner, int capacity)
    {
        _owner = owner;
        _channel = Channel.CreateBounded<StreamedEvent>(new BoundedChannelOptions(capacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false,
        });
    }

    /// <summary>The live events, in publish (cursor) order.</summary>
    public ChannelReader<StreamedEvent> Reader => _channel.Reader;

    /// <summary>True once the buffer filled up and this subscription was cut off.</summary>
    public bool Overflowed => _overflowed;

    internal bool TryWrite(StreamedEvent item) => _channel.Writer.TryWrite(item);

    internal void MarkOverflowed()
    {
        _overflowed = true;
        _channel.Writer.TryComplete(new SubscriberOverflowException());
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _owner.Remove(this);
        _channel.Writer.TryComplete();
    }
}

/// <summary>A subscriber fell further behind than its buffer allows.</summary>
public sealed class SubscriberOverflowException() : Exception("The event stream subscriber fell behind its buffer.");
