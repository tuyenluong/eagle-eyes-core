using EagleEyes.Contracts.V1;
using Google.Protobuf;

namespace EagleEyes.Service.Events;

/// <summary>
/// The one place that knows how the provider puts an event on the wire. Part of the adapter: the
/// encoding, the proto field names and the topic layout stop here.
/// </summary>
/// <remarks>
/// <para>
/// Today's wire form, per the working proposal in the Event Bus note and what
/// <c>tools/FakeAiPublisher</c> actually sends: topic <c>eagleeyes/events/{camera_id}</c>, payload
/// protobuf canonical JSON of <c>AiEvent</c> with proto field names, QoS 1.
/// </para>
/// <para>
/// The provider's own field names never appear as literals even here: the names come from the
/// generated descriptor in <c>vms.proto</c>, so a change of the contract is a change in one file.
/// A real provider whose names differ gets its mapping added to this class and nowhere else.
/// </para>
/// </remarks>
public static class AiEventPayloadCodec
{
    // Tolerate fields we do not know: the Integration Contract's open question is how the schema
    // gains a field, and refusing an unknown field would make every addition a breaking change.
    // schema_version is what actually gates the read, in the validator.
    private static readonly JsonParser Parser =
        new(JsonParser.Settings.Default.WithIgnoreUnknownFields(true));

    /// <summary>
    /// Reads one payload. Never throws: an unreadable payload is an outcome to count, not an
    /// exception that stops the consumer.
    /// </summary>
    /// <param name="payload">Raw bytes as delivered.</param>
    /// <param name="aiEvent">The event, when it could be read.</param>
    /// <param name="error">Why it could not be read, for the log.</param>
    /// <returns>True when the payload became an event.</returns>
    public static bool TryRead(ReadOnlySpan<byte> payload, out AiEvent? aiEvent, out string? error)
    {
        aiEvent = null;
        error = null;
        if (payload.Length == 0)
        {
            error = "the payload was empty (0 bytes).";
            return false;
        }

        string json;
        try
        {
            json = System.Text.Encoding.UTF8.GetString(payload);
        }
        catch (Exception ex)
        {
            error = $"the payload is not UTF-8 text: {ex.GetType().Name}: {ex.Message}";
            return false;
        }

        try
        {
            aiEvent = Parser.Parse<AiEvent>(json);
            return true;
        }
        catch (InvalidProtocolBufferException ex)
        {
            error = $"the payload is not canonical JSON of {AiEvent.Descriptor.FullName}: {ex.Message}";
            return false;
        }
        catch (InvalidJsonException ex)
        {
            error = $"the payload is not JSON: {ex.Message}";
            return false;
        }
    }

    /// <summary>
    /// The camera the topic claims the event came from, or null when the topic is not ours. Only the
    /// adapter reads the topic; downstream code reads the camera off the event.
    /// </summary>
    /// <param name="topic">The topic the message arrived on.</param>
    /// <returns>The last topic level, which the layout says is the camera id.</returns>
    public static string? CameraFromTopic(string? topic)
    {
        if (string.IsNullOrWhiteSpace(topic))
        {
            return null;
        }

        var i = topic.LastIndexOf('/');
        var last = i < 0 ? topic : topic[(i + 1)..];
        return string.IsNullOrWhiteSpace(last) ? null : last;
    }

    /// <summary>
    /// A payload cut down to something safe to put in a log line. Untrusted third-party bytes, so
    /// control characters go and the length is capped, but enough survives to chase the message.
    /// </summary>
    /// <param name="payload">Raw bytes as delivered.</param>
    /// <param name="maxChars">How much to keep.</param>
    /// <returns>A printable, bounded excerpt.</returns>
    public static string Excerpt(ReadOnlySpan<byte> payload, int maxChars = 200)
    {
        var text = System.Text.Encoding.UTF8.GetString(payload);
        var chars = text.Take(maxChars).Select(c => char.IsControl(c) ? '.' : c).ToArray();
        var cut = new string(chars);
        return text.Length > maxChars ? cut + $"... ({payload.Length} bytes total)" : cut;
    }
}
