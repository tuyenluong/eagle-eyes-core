namespace EagleEyes.Contracts;

/// <summary>
/// Shared schema of an event published by an AI analytics source (for example over MQTT).
/// </summary>
/// <param name="EventId">Unique id of the event.</param>
/// <param name="CameraId">Id of the camera that produced the detection.</param>
/// <param name="Type">Event type label, for example "person" or "vehicle".</param>
/// <param name="Timestamp">When the detection occurred, in UTC.</param>
/// <param name="Confidence">Detection confidence in the range 0 to 1.</param>
public sealed record AiEvent(
    string EventId,
    string CameraId,
    string Type,
    DateTimeOffset Timestamp,
    double Confidence);
