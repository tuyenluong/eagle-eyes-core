namespace EagleEyes.Service.Recording;

/// <summary>
/// How long the recorder waits before restarting a camera's FFmpeg process after it died.
/// </summary>
/// <remarks>
/// The delay doubles on every consecutive failure up to <see cref="Max"/>, so a camera that is
/// unplugged does not spin a process every second, and it falls back to <see cref="Initial"/> once a
/// run has lasted <see cref="StableAfter"/>, so one crash after a day of recording is not punished as
/// the tenth crash in a row. Every second spent waiting is a second of footage that does not exist,
/// which is why the first retry is fast and the cap is a minute, not ten.
/// </remarks>
public sealed class RestartBackoff
{
    private int _consecutiveFailures;

    /// <summary>Creates a policy.</summary>
    /// <param name="initial">Delay after the first failure. Must be positive.</param>
    /// <param name="max">Largest delay ever returned. Must be at least <paramref name="initial"/>.</param>
    /// <param name="stableAfter">A run at least this long resets the failure count. Must be positive.</param>
    public RestartBackoff(TimeSpan initial, TimeSpan max, TimeSpan stableAfter)
    {
        if (initial <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(initial));
        if (max < initial) throw new ArgumentOutOfRangeException(nameof(max));
        if (stableAfter <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(stableAfter));
        Initial = initial;
        Max = max;
        StableAfter = stableAfter;
    }

    /// <summary>The defaults: 1 s, doubling to 60 s, reset after 2 minutes of recording.</summary>
    public static RestartBackoff CreateDefault() =>
        new(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(60), TimeSpan.FromMinutes(2));

    /// <summary>Delay after the first failure.</summary>
    public TimeSpan Initial { get; }

    /// <summary>Largest delay ever returned.</summary>
    public TimeSpan Max { get; }

    /// <summary>A run at least this long counts as healthy and resets the failure count.</summary>
    public TimeSpan StableAfter { get; }

    /// <summary>Failures in a row since the last healthy run.</summary>
    public int ConsecutiveFailures => _consecutiveFailures;

    /// <summary>Records that the process exited and returns how long to wait before restarting it.</summary>
    /// <param name="ranFor">How long the process that just exited had been running.</param>
    /// <returns>The delay before the next start.</returns>
    public TimeSpan NextDelay(TimeSpan ranFor)
    {
        if (ranFor >= StableAfter) _consecutiveFailures = 0;
        _consecutiveFailures++;

        // Stop doubling at the cap, so a failure streak of any length cannot overflow TimeSpan.
        var delay = Initial;
        for (var i = 1; i < _consecutiveFailures && delay < Max; i++)
            delay = delay > Max - delay ? Max : delay + delay;
        return delay;
    }
}
