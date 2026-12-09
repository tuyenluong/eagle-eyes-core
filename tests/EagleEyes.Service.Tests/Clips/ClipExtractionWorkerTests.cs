using EagleEyes.Core;
using EagleEyes.Service.Clips;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace EagleEyes.Service.Tests.Clips;

public sealed class ClipExtractionWorkerTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset T0 = new(2026, 12, 8, 4, 0, 0, TimeSpan.Zero);
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "eagleeyes-clipworker-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    [Theory]
    [InlineData(ClipUnavailableReason.NoFootage)]
    [InlineData(ClipUnavailableReason.PartialFootage)]
    [InlineData(ClipUnavailableReason.FileMissing)]
    public void Planner_refusals_are_permanent(ClipUnavailableReason reason) =>
        Assert.Equal(ClipRetryDecision.GiveUpPermanent, ClipRetryPolicy.AfterPlannerRefusal(reason));

    [Theory]
    [InlineData(1, 3, ClipRetryDecision.Retry)]
    [InlineData(2, 3, ClipRetryDecision.Retry)]
    [InlineData(3, 3, ClipRetryDecision.GiveUpExhausted)]
    [InlineData(1, 1, ClipRetryDecision.GiveUpExhausted)]
    public void Transient_failures_retry_until_attempts_run_out(int made, int max, ClipRetryDecision expected) =>
        Assert.Equal(expected, ClipRetryPolicy.AfterTransientFailure(made, max));

    private sealed class FakeEvents : IClipEventStore
    {
        public List<ClipSegment> Segments { get; } = [];
        public string? ClipRef { get; set; }
        public Task<IReadOnlyList<ClipSegment>> LoadSegmentsAsync(string cameraId, CancellationToken ct) => Task.FromResult<IReadOnlyList<ClipSegment>>(Segments);
        public Task<string?> GetClipRefAsync(long id, CancellationToken ct) => Task.FromResult(ClipRef);
        public Task<bool> SetClipRefIfEmptyAsync(long id, string clipRef, CancellationToken ct)
        {
            if (ClipRef is not null) return Task.FromResult(false);
            ClipRef = clipRef;
            return Task.FromResult(true);
        }
    }

    private sealed class FakeMaker : IClipMaker
    {
        public int Calls;
        public int FailFirst;
        public Task MakeAsync(ClipPlanResult plan, DateTimeOffset eventTime, string clipPath, string snapshotPath, CancellationToken ct)
        {
            Calls++;
            if (Calls <= FailFirst) throw new InvalidOperationException("ffmpeg exited with 1");
            File.WriteAllText(clipPath, "clip");
            File.WriteAllText(snapshotPath, "jpg");
            return Task.CompletedTask;
        }
    }

    private sealed class FakeStore : IObjectStore
    {
        public Dictionary<string, string> Objects { get; } = [];
        public SeamVersion Version => new(IObjectStore.CurrentVersion);
        public async Task<string> PutAsync(string key, Stream content, string contentType, CancellationToken ct)
        {
            using var r = new StreamReader(content);
            Objects[key] = await r.ReadToEndAsync(ct);
            return key;
        }

        public Task<Stream?> OpenReadAsync(string key, CancellationToken ct) => Task.FromResult<Stream?>(null);
    }

    private sealed class ListLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Text)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));
    }

    private (ClipExtractionWorker Worker, FakeEvents Events, FakeMaker Maker, FakeStore Store, ListLogger<ClipExtractionWorker> Log) Make(int maxAttempts = 3)
    {
        Directory.CreateDirectory(_dir);
        var events = new FakeEvents();
        var maker = new FakeMaker();
        var store = new FakeStore();
        var log = new ListLogger<ClipExtractionWorker>();
        var options = Options.Create(new ClipExtractionOptions { Enabled = true, MaxAttempts = maxAttempts, RetryDelaySeconds = 0, PreSeconds = 1, PostSeconds = 1 });
        var worker = new ClipExtractionWorker(new ClipExtractionQueue(4, new ListLogger<ClipExtractionQueue>()), events, maker, store, options, TimeProvider.System, log);
        return (worker, events, maker, store, log);
    }

    private ClipSegment RealSegment()
    {
        var path = Path.Combine(_dir, "seg.ts");
        File.WriteAllText(path, "x");
        return new ClipSegment(path, T0, T0.AddSeconds(10));
    }

    private static readonly ClipExtractionRequest Request = new(7, "cam-1", T0.AddSeconds(5));

    [Fact]
    public async Task No_footage_is_not_retried_and_logs_one_warning_with_the_event_id()
    {
        var t = Make();
        Assert.False(await t.Worker.ProcessAsync(Request, Ct));
        Assert.Equal(0, t.Maker.Calls);
        Assert.Null(t.Events.ClipRef);
        var warning = Assert.Single(t.Log.Entries);
        Assert.Equal(LogLevel.Warning, warning.Level);
        Assert.Contains("7", warning.Text, StringComparison.Ordinal);
        Assert.Contains("NoFootage", warning.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Missing_file_is_permanent()
    {
        var t = Make();
        t.Events.Segments.Add(new ClipSegment(Path.Combine(_dir, "gone.ts"), T0, T0.AddSeconds(10)));
        Assert.False(await t.Worker.ProcessAsync(Request, Ct));
        Assert.Equal(0, t.Maker.Calls);
        Assert.Contains("FileMissing", Assert.Single(t.Log.Entries).Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Transient_failure_is_retried_then_gives_up_with_one_error()
    {
        var t = Make(maxAttempts: 3);
        t.Events.Segments.Add(RealSegment());
        t.Maker.FailFirst = int.MaxValue;
        Assert.False(await t.Worker.ProcessAsync(Request, Ct));
        Assert.Equal(3, t.Maker.Calls);
        Assert.Null(t.Events.ClipRef);
        var error = Assert.Single(t.Log.Entries);
        Assert.Equal(LogLevel.Error, error.Level);
        Assert.Contains("7", error.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Transient_failure_then_success_sets_clip_ref_and_stores_both_objects()
    {
        var t = Make();
        t.Events.Segments.Add(RealSegment());
        t.Maker.FailFirst = 1;
        Assert.True(await t.Worker.ProcessAsync(Request, Ct));
        Assert.Equal(2, t.Maker.Calls);
        Assert.Equal("cam-1/7/clip.mp4", t.Events.ClipRef);
        Assert.Equal("clip", t.Store.Objects["cam-1/7/clip.mp4"]);
        Assert.Equal("jpg", t.Store.Objects["cam-1/7/snapshot.jpg"]);
        Assert.Empty(t.Log.Entries);
    }

    [Fact]
    public async Task Existing_clip_ref_is_not_overwritten()
    {
        var t = Make();
        t.Events.Segments.Add(RealSegment());
        t.Events.ClipRef = "other/key.mp4";
        Assert.False(await t.Worker.ProcessAsync(Request, Ct));
        Assert.Equal("other/key.mp4", t.Events.ClipRef);
        Assert.Equal(0, t.Maker.Calls);
        Assert.Empty(t.Store.Objects);
    }

    [Fact]
    public void Full_queue_drops_without_waiting_and_logs_a_warning_with_the_event_id()
    {
        var log = new ListLogger<ClipExtractionQueue>();
        var queue = new ClipExtractionQueue(2, log);
        Assert.True(queue.TryEnqueue(new ClipExtractionRequest(1, "cam-1", T0)));
        Assert.True(queue.TryEnqueue(new ClipExtractionRequest(2, "cam-1", T0)));
        Assert.False(queue.TryEnqueue(new ClipExtractionRequest(99, "cam-1", T0)));
        var warning = Assert.Single(log.Entries);
        Assert.Equal(LogLevel.Warning, warning.Level);
        Assert.Contains("99", warning.Text, StringComparison.Ordinal);
        Assert.True(queue.Reader.TryRead(out var first));
        Assert.Equal(1, first!.EventRowId);
    }
}
