using System.Diagnostics;
using FakeAiPublisher;

namespace EagleEyes.FakeAiPublisher.Tests;

/// <summary>
/// The timing proof for <c>--rate</c>. The pacing was implemented and never measured, so a run at a
/// stated rate was a claim and not a fact. The last two tests here run a real loop against a real
/// clock; the tolerances are wide on purpose, because the point is the shape of the drift and not a
/// precise interval, and because the Windows CI runner's timer is coarser than this host's.
/// </summary>
public sealed class PacingTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void Burst_never_waits()
    {
        var p = new Pacer(0);
        Assert.False(p.Paced);
        Assert.Equal(TimeSpan.Zero, p.WaitBefore(0, TimeSpan.Zero));
        Assert.Equal(TimeSpan.Zero, p.WaitBefore(1000, TimeSpan.Zero));
    }

    [Fact]
    public void A_negative_rate_is_treated_as_burst_rather_than_waiting_backwards()
    {
        var p = new Pacer(-5);
        Assert.False(p.Paced);
        Assert.Equal(TimeSpan.Zero, p.WaitBefore(3, TimeSpan.Zero));
    }

    [Fact]
    public void The_first_message_is_never_delayed()
    {
        Assert.Equal(TimeSpan.Zero, new Pacer(5).WaitBefore(0, TimeSpan.Zero));
    }

    [Fact]
    public void Deadlines_are_absolute_so_five_per_second_means_two_hundred_milliseconds_apart()
    {
        var p = new Pacer(5);
        Assert.Equal(TimeSpan.FromMilliseconds(200), p.WaitBefore(1, TimeSpan.Zero));
        Assert.Equal(TimeSpan.FromMilliseconds(400), p.WaitBefore(2, TimeSpan.Zero));
        // Half the interval already spent on the publish: only the remainder is waited.
        Assert.Equal(TimeSpan.FromMilliseconds(100), p.WaitBefore(1, TimeSpan.FromMilliseconds(100)));
    }

    [Fact]
    public void A_late_loop_does_not_wait_and_carries_no_debt_into_the_next_message()
    {
        var p = new Pacer(5);
        // Message 5 is due at 1.0 s and the loop is at 2.0 s: it publishes at once.
        Assert.Equal(TimeSpan.Zero, p.WaitBefore(5, TimeSpan.FromSeconds(2)));
        // And the lost second is not owed back: message 6 is still due at 1.2 s, not at 2.2 s.
        Assert.Equal(TimeSpan.FromMilliseconds(200), p.WaitBefore(6, TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public async Task A_real_loop_at_twenty_per_second_holds_the_rate_it_was_asked_for()
    {
        const double rate = 20;
        const int count = 20;
        var (elapsed, _) = await RunPaced(rate, count, workPerMessage: TimeSpan.Zero);

        // The loop waits before each message and not after the last, so the floor is (count-1)/rate.
        var floor = TimeSpan.FromSeconds((count - 1) / rate);
        Assert.InRange(elapsed, floor * 0.9, floor * 1.6);

        var measured = (count - 1) / elapsed.TotalSeconds;
        Assert.InRange(measured, rate * 0.6, rate * 1.1);
    }

    [Fact]
    public async Task Work_inside_the_loop_does_not_push_the_rate_down()
    {
        const double rate = 20;              // one message every 50 ms
        const int count = 20;
        var work = TimeSpan.FromMilliseconds(20);
        var (elapsed, _) = await RunPaced(rate, count, work);

        var floor = TimeSpan.FromSeconds((count - 1) / rate);
        // Sleeping a fixed interval after each publish instead would cost (count-1)*(50+20) ms, which is
        // 1.4x this floor. The ceiling sits below that, so this test fails if the drift comes back.
        Assert.InRange(elapsed, floor * 0.9, floor * 1.25);
    }

    /// <summary>Runs the pacing loop with the real clock, spinning instead of sleeping for the simulated
    /// work so the measurement is not two timers deep.</summary>
    private static async Task<(TimeSpan Elapsed, int Sent)> RunPaced(double rate, int count, TimeSpan workPerMessage)
    {
        var pacer = new Pacer(rate);
        var clock = Stopwatch.StartNew();
        var sent = 0;
        for (var i = 0; i < count; i++)
        {
            var wait = pacer.WaitBefore(i, clock.Elapsed);
            if (wait > TimeSpan.Zero) await Task.Delay(wait, Ct);
            if (workPerMessage > TimeSpan.Zero)
            {
                var until = clock.Elapsed + workPerMessage;
                while (clock.Elapsed < until) { }
            }
            sent++;
        }
        clock.Stop();
        return (clock.Elapsed, sent);
    }
}
