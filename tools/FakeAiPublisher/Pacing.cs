namespace FakeAiPublisher;

/// <summary>
/// Paces a publish loop to a requested rate.
/// </summary>
/// <remarks>
/// The due time of message <c>i</c> is <c>start + i / rate</c>, an absolute deadline measured from the
/// start of the loop. Sleeping a fixed <c>1 / rate</c> after each publish reads the same on paper and
/// is not: the publish itself, and the timer's own overshoot, are added to every interval, so the
/// measured rate falls below the requested one and the error grows with the message count. With
/// deadlines the loop catches up after a slow publish instead of carrying the debt forward.
/// </remarks>
public sealed class Pacer(double ratePerSecond)
{
    /// <summary>False when the loop runs flat out: burst mode, or a rate of zero or less.</summary>
    public bool Paced => ratePerSecond > 0;

    /// <summary>
    /// How long to wait before publishing message <paramref name="index"/>, counted from zero, given how
    /// long the loop has been running. Never negative: a loop that is already late does not wait, and it
    /// does not owe the time back later either, because the next deadline is absolute.
    /// </summary>
    public TimeSpan WaitBefore(int index, TimeSpan elapsed)
    {
        if (!Paced) return TimeSpan.Zero;
        var due = TimeSpan.FromSeconds(index / ratePerSecond);
        var wait = due - elapsed;
        return wait > TimeSpan.Zero ? wait : TimeSpan.Zero;
    }
}
