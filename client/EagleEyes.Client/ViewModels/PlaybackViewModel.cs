using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using EagleEyes.Client.Core.Playback;
using EagleEyes.Client.Services;
using Microsoft.Extensions.Logging;

namespace EagleEyes.Client.ViewModels;

/// <summary>A gap on the timeline, as fractions of the shown window.</summary>
public sealed record TimelineGapViewModel(string Text, double StartFraction, double WidthFraction);

/// <summary>
/// Playback page: alarm list (newest first, filterable), clip resolution for the selected alarm,
/// timeline gaps and the overlay inputs. The WPF project compiles on the Mac but does not run there.
/// Create on the UI thread; feed results are applied on the thread that created it.
/// </summary>
public sealed partial class PlaybackViewModel : ObservableObject, IDisposable
{
    public const string AllLabel = "All";

    private static readonly TimeSpan TimelineHalfWindow = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan JoinTolerance = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan ReconnectDelay = TimeSpan.FromSeconds(2);

    private readonly IAlarmFeed _feed;
    private readonly IPlaybackClipSource _clips;
    private readonly ILogger<PlaybackViewModel> _log;
    private readonly AlarmList _alarms = new(maxEntries: 5000);
    private readonly FramePtsWindow _frames = new();
    private readonly CancellationTokenSource _cts = new();
    private CancellationTokenSource? _openCts;
    private ulong _lastCursor;
    private IReadOnlyList<RecordedSegment> _openSegments = [];

    public PlaybackViewModel(ConnectionStatusViewModel status, IAlarmFeed feed, IPlaybackClipSource clips,
        ILogger<PlaybackViewModel> log)
    {
        Status = status;
        _feed = feed;
        _clips = clips;
        _log = log;
        _ = RunFeedAsync(_cts.Token);
    }

    public ConnectionStatusViewModel Status { get; }

    /// <summary>Alarms after the filters, newest first.</summary>
    public ObservableCollection<AlarmEntry> Alarms { get; } = [];
    public ObservableCollection<string> CameraOptions { get; } = [AllLabel];
    public ObservableCollection<string> ClassOptions { get; } = [AllLabel];
    public ObservableCollection<TimelineGapViewModel> TimelineGaps { get; } = [];

    /// <summary>Overlay boxes for the clip's camera; the overlay layer draws only those matching the shown frame.</summary>
    public IReadOnlyList<OverlayItem> OverlayItems { get; private set; } = [];

    /// <summary>Pts values of presented frames, input to FrameMatcher.</summary>
    public IReadOnlyList<long> FramePts => _frames.Values;

    public IReadOnlyList<VideoStretch> StretchModes { get; } = Enum.GetValues<VideoStretch>();

    [ObservableProperty] private string _cameraFilter = AllLabel;
    [ObservableProperty] private string _classFilter = AllLabel;
    [ObservableProperty] private AlarmEntry? _selectedAlarm;
    [ObservableProperty] private VideoStretch _stretch = VideoStretch.Uniform;
    [ObservableProperty] private string _clipStateText = "Select an alarm to open its clip.";
    [ObservableProperty] private bool _clipAvailable;
    [ObservableProperty] private TimeSpan _seekOffset;
    /// <summary>Segment id of the open clip. Placeholder until the media server exposes a playback path.</summary>
    [ObservableProperty] private string? _clipSegmentId;
    [ObservableProperty] private long _currentFramePts;
    [ObservableProperty] private int _videoPixelWidth;
    [ObservableProperty] private int _videoPixelHeight;

    /// <summary>For the video control: report each presented frame's pts and native size. Nothing calls this until a real decoder exists.</summary>
    public void OnFramePresented(long pts, int pixelWidth, int pixelHeight)
    {
        _frames.Add(pts);
        VideoPixelWidth = pixelWidth;
        VideoPixelHeight = pixelHeight;
        OnPropertyChanged(nameof(FramePts));
        CurrentFramePts = pts;
    }

    partial void OnCameraFilterChanged(string value) => RefreshAlarms();
    partial void OnClassFilterChanged(string value) => RefreshAlarms();

    partial void OnSelectedAlarmChanged(AlarmEntry? value)
    {
        _ = OpenClipAsync(value);
    }

    /// <summary>Adds alarms (also used by tests/feeds); duplicates by cursor are ignored.</summary>
    public void AddAlarm(AlarmEntry entry)
    {
        _lastCursor = Math.Max(_lastCursor, entry.Cursor);
        if (_alarms.Add(entry))
        {
            AddOption(CameraOptions, entry.CameraId);
            AddOption(ClassOptions, entry.ClassLabel);
            RefreshAlarms();
        }
    }

    private async Task RunFeedAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await foreach (var entry in _feed.StreamAsync(_lastCursor, ct))
                {
                    AddAlarm(entry);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Alarm feed interrupted; reconnecting");
            }

            try { await Task.Delay(ReconnectDelay, ct); } catch (OperationCanceledException) { return; }
        }
    }

    private static void AddOption(ObservableCollection<string> options, string value)
    {
        if (!options.Contains(value))
        {
            options.Add(value);
        }
    }

    private void RefreshAlarms()
    {
        var cameras = CameraFilter is AllLabel or "" ? null : new HashSet<string> { CameraFilter };
        var classes = ClassFilter is AllLabel or "" ? null : new HashSet<string> { ClassFilter };
        var rows = _alarms.Filter(cameras, classes);
        Alarms.Clear();
        foreach (var row in rows)
        {
            Alarms.Add(row);
        }
    }

    private async Task OpenClipAsync(AlarmEntry? alarm)
    {
        _openCts?.Cancel();
        _openCts = new CancellationTokenSource();
        var ct = _openCts.Token;

        ClipAvailable = false;
        ClipSegmentId = null;
        SeekOffset = TimeSpan.Zero;
        _frames.Clear();
        OnPropertyChanged(nameof(FramePts));
        SetOverlays([]);
        TimelineGaps.Clear();
        if (alarm is null)
        {
            ClipStateText = "Select an alarm to open its clip.";
            return;
        }

        ClipStateText = "Opening clip...";
        var window = new TimeRange(alarm.TsUtc - TimelineHalfWindow, alarm.TsUtc + TimelineHalfWindow);
        ClipLookup lookup;
        try
        {
            lookup = await _clips.GetSegmentsAsync(alarm.CameraId, window, ct);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Clip lookup failed");
            ClipStateText = "The clip could not be looked up. Check the connection and try again.";
            return;
        }

        if (ct.IsCancellationRequested)
        {
            return; // a newer selection owns the state
        }

        var result = SegmentPicker.ApplyServerReason(SegmentPicker.Pick(lookup.Segments, alarm.TsUtc), lookup.ServerReason);
        _openSegments = lookup.Segments;
        ClipStateText = ClipOpenText.Describe(result);
        if (result is ClipOpenResult.Available available)
        {
            ClipAvailable = true;
            SeekOffset = available.SeekOffset;
            ClipSegmentId = available.Segment.Id;
            SetOverlays(_alarms.Entries
                .Where(a => a.CameraId == alarm.CameraId && available.Segment.Range.Start <= a.TsUtc && a.TsUtc < available.Segment.Range.End)
                .Select(a => new OverlayItem(a.Box, a.Pts, a.ClassLabel))
                .ToList());
        }

        foreach (var gap in TimelineGapModel.Build(_openSegments, window, JoinTolerance))
        {
            TimelineGaps.Add(new TimelineGapViewModel(
                $"No footage {gap.Range.Start:HH:mm:ss} to {gap.Range.End:HH:mm:ss} UTC", gap.StartFraction, gap.WidthFraction));
        }
    }

    private void SetOverlays(IReadOnlyList<OverlayItem> items)
    {
        OverlayItems = items;
        OnPropertyChanged(nameof(OverlayItems));
    }

    public void Dispose()
    {
        _cts.Cancel();
        _openCts?.Cancel();
        _cts.Dispose();
    }
}
