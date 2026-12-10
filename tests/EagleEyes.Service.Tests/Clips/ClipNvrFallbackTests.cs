using EagleEyes.Core;
using EagleEyes.Core.Nvr;
using EagleEyes.Service.Clips;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace EagleEyes.Service.Tests.Clips;

public sealed class ClipNvrFallbackTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset T0 = new(2026, 12, 8, 4, 0, 0, TimeSpan.Zero);
    private static readonly ClipExtractionRequest Request = new(7, "cam-1", T0.AddSeconds(5));
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "eagleeyes-clipnvr-" + Guid.NewGuid().ToString("N")[..8]);

    public ClipNvrFallbackTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private sealed class Events : IClipEventStore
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

    private sealed class Maker : IClipMaker
    {
        public int Calls;
        public Task MakeAsync(ClipPlanResult plan, DateTimeOffset eventTime, string clipPath, string snapshotPath, CancellationToken ct)
        {
            Calls++;
            File.WriteAllText(clipPath, "segment-clip");
            File.WriteAllText(snapshotPath, "jpg");
            return Task.CompletedTask;
        }
    }

    private sealed class Store : IObjectStore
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

    private sealed class Cameras(RecordingMode mode) : IClipCameraDirectory
    {
        public Task<ClipCameraInfo?> GetAsync(string cameraId, CancellationToken ct) => Task.FromResult<ClipCameraInfo?>(new ClipCameraInfo(mode, "chan-9"));
    }

    private sealed class Nvr(string dir) : INvrAdapter
    {
        public List<(NvrChannelId Channel, NvrTimeRange Range)> Fetches { get; } = [];
        public bool Unavailable { get; set; }
        public SeamVersion Version => new(INvrAdapter.CurrentVersion);
        public Task<IReadOnlyList<NvrChannel>> ListChannelsAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<Uri> GetLiveUriAsync(NvrChannelId channel, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<NvrRecording>> FindRecordingsAsync(NvrChannelId channel, NvrTimeRange range, CancellationToken ct) => throw new NotSupportedException();
        public Task<NvrHealth> GetHealthAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<NvrFetchedWindow> FetchWindowAsync(NvrChannelId channel, NvrTimeRange range, CancellationToken ct)
        {
            Fetches.Add((channel, range));
            if (Unavailable) throw new NvrWindowUnavailableException(channel, range);
            var path = Path.Combine(dir, "nvr-" + Fetches.Count + ".mp4");
            File.WriteAllText(path, "nvr-clip");
            return Task.FromResult(new NvrFetchedWindow(channel, range, path));
        }
    }

    private sealed class ListLog<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Text)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));
    }

    private (ClipExtractionWorker Worker, Events Events, Maker Maker, Store Store, ListLog<ClipExtractionWorker> Log) Make(RecordingMode? mode, INvrAdapter? nvr)
    {
        var events = new Events();
        var maker = new Maker();
        var store = new Store();
        var log = new ListLog<ClipExtractionWorker>();
        var options = Options.Create(new ClipExtractionOptions { Enabled = true, MaxAttempts = 3, RetryDelaySeconds = 0, PreSeconds = 2, PostSeconds = 3 });
        var worker = new ClipExtractionWorker(new ClipExtractionQueue(4, new ListLog<ClipExtractionQueue>()), events, maker, store, options, TimeProvider.System, log,
            mode is null ? null : new Cameras(mode.Value), nvr);
        return (worker, events, maker, store, log);
    }

    private ClipSegment RealSegment()
    {
        var path = Path.Combine(_dir, "seg.ts");
        File.WriteAllText(path, "x");
        return new ClipSegment(path, T0, T0.AddSeconds(10));
    }

    [Fact]
    public async Task Nvr_mode_camera_clip_is_fetched_by_time_and_lands_under_the_segment_cut_key()
    {
        var nvr = new Nvr(_dir);
        var t = Make(RecordingMode.NVR, nvr);

        Assert.True(await t.Worker.ProcessAsync(Request, Ct));

        var fetch = Assert.Single(nvr.Fetches);
        Assert.Equal("chan-9", fetch.Channel.Value);
        Assert.Equal(T0.AddSeconds(3), fetch.Range.From);
        Assert.Equal(T0.AddSeconds(8), fetch.Range.To);
        Assert.Equal(0, t.Maker.Calls);
        Assert.Equal("cam-1/7/clip.mp4", t.Events.ClipRef);
        Assert.Equal("nvr-clip", t.Store.Objects["cam-1/7/clip.mp4"]);
    }

    [Fact]
    public async Task Segment_cut_clip_uses_the_same_key_as_the_nvr_clip()
    {
        var t = Make(RecordingMode.Hybrid, new Nvr(_dir));
        t.Events.Segments.Add(RealSegment());

        Assert.True(await t.Worker.ProcessAsync(Request, Ct));

        Assert.Equal("cam-1/7/clip.mp4", t.Events.ClipRef);
        Assert.Equal("segment-clip", t.Store.Objects["cam-1/7/clip.mp4"]);
    }

    [Fact]
    public async Task Hybrid_camera_with_segments_covering_the_window_does_not_touch_the_nvr()
    {
        var nvr = new Nvr(_dir);
        var t = Make(RecordingMode.Hybrid, nvr);
        t.Events.Segments.Add(RealSegment());

        Assert.True(await t.Worker.ProcessAsync(Request, Ct));

        Assert.Empty(nvr.Fetches);
        Assert.Equal(1, t.Maker.Calls);
    }

    [Fact]
    public async Task Hybrid_camera_whose_segments_do_not_cover_the_window_falls_back_to_the_nvr()
    {
        var nvr = new Nvr(_dir);
        var t = Make(RecordingMode.Hybrid, nvr);

        Assert.True(await t.Worker.ProcessAsync(Request, Ct));

        Assert.Single(nvr.Fetches);
        Assert.Equal("nvr-clip", t.Store.Objects["cam-1/7/clip.mp4"]);
    }

    [Fact]
    public async Task Vms_camera_without_footage_never_asks_the_nvr()
    {
        var nvr = new Nvr(_dir);
        var t = Make(RecordingMode.VMS, nvr);

        Assert.False(await t.Worker.ProcessAsync(Request, Ct));

        Assert.Empty(nvr.Fetches);
        Assert.Null(t.Events.ClipRef);
    }

    [Fact]
    public async Task Nvr_mode_without_an_adapter_reports_a_clear_failure_once_and_does_not_crash()
    {
        var t = Make(RecordingMode.NVR, null);

        Assert.False(await t.Worker.ProcessAsync(Request, Ct));

        Assert.Null(t.Events.ClipRef);
        var entry = Assert.Single(t.Log.Entries, e => e.Level == LogLevel.Error);
        Assert.Contains("no NVR adapter", entry.Text);
        Assert.Contains("7", entry.Text);
    }

    [Fact]
    public async Task Hybrid_without_an_adapter_keeps_the_existing_refusal()
    {
        var t = Make(RecordingMode.Hybrid, null);

        Assert.False(await t.Worker.ProcessAsync(Request, Ct));

        Assert.Contains(t.Log.Entries, e => e.Level == LogLevel.Warning && e.Text.Contains("NoFootage"));
    }

    [Fact]
    public async Task Nvr_with_nothing_recorded_is_reported_and_leaves_the_reference_empty()
    {
        var nvr = new Nvr(_dir) { Unavailable = true };
        var t = Make(RecordingMode.NVR, nvr);

        Assert.False(await t.Worker.ProcessAsync(Request, Ct));

        Assert.Single(nvr.Fetches);
        Assert.Null(t.Events.ClipRef);
        Assert.Contains(t.Log.Entries, e => e.Level == LogLevel.Error && e.Text.Contains("NVR fallback failed"));
    }
}
