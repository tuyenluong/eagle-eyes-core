using System.Collections.Concurrent;
using EagleEyes.Core;
using EagleEyes.Data;
using EagleEyes.Service.Cameras;
using EagleEyes.Service.Recording;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace EagleEyes.Service.Tests;

/// <summary>The recorder follows a recording mode flip while it runs: VMS and Hybrid are recorded, NVR is not.</summary>
public sealed class RecordingModeFollowTests : IAsyncLifetime
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string _dir = null!;
    private DatabaseCameraSource _source = null!;
    private readonly ModeRecorder _recorder = new();

    public async ValueTask InitializeAsync()
    {
        _dir = Path.Combine(Path.GetTempPath(), "eagleeyes-mode-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_dir);
        var options = EagleEyesDb.Options(Path.Combine(_dir, "vms.db"));
        await using (var db = new EagleEyesDbContext(options))
        {
            await db.Database.MigrateAsync(Ct);
        }
        _source = new DatabaseCameraSource(options);
    }

    public ValueTask DisposeAsync()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, true); } catch (IOException) { }
        return ValueTask.CompletedTask;
    }

    private static CameraInfo Cam(string id) => new(id, id, id, true, new Uri($"rtsp://192.0.2.10:554/{id}"));

    private RecordingHostedService Recording() =>
        new(true, () => _recorder, _source, NullLogger<RecordingHostedService>.Instance, _source);

    private static async Task WaitUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + Timeout;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) Assert.Fail("Condition not met in time.");
            await Task.Delay(20, Ct);
        }
    }

    private bool IsRunning(string id) => _recorder.Running.Any(c => c.Value == id);

    [Fact]
    public async Task Cameras_start_by_mode_at_host_start()
    {
        await _source.AddAsync(Cam("vms"), Ct);
        await _source.AddAsync(Cam("nvr"), Ct);
        await _source.AddAsync(Cam("hyb"), Ct);
        await _source.SetModeOverrideAsync("nvr", RecordingMode.NVR, Ct);
        await _source.SetModeOverrideAsync("hyb", RecordingMode.Hybrid, Ct);

        using var service = Recording();
        await service.StartAsync(Ct);
        await service.Starting;

        Assert.Equal(["hyb", "vms"], _recorder.Running.Select(c => c.Value).Order());
        await service.StopAsync(Ct);
    }

    [Fact]
    public async Task Flipping_a_camera_to_nvr_stops_it_and_flipping_back_or_to_hybrid_starts_it()
    {
        await _source.AddAsync(Cam("cam01"), Ct);
        await _source.AddAsync(Cam("cam02"), Ct);
        using var service = Recording();
        await service.StartAsync(Ct);
        await service.Starting;
        Assert.True(IsRunning("cam01"));

        await _source.SetModeOverrideAsync("cam01", RecordingMode.NVR, Ct);
        await WaitUntil(() => !IsRunning("cam01"));
        Assert.True(IsRunning("cam02"));

        await _source.SetModeOverrideAsync("cam01", RecordingMode.Hybrid, Ct);
        await WaitUntil(() => IsRunning("cam01"));

        await _source.SetModeOverrideAsync("cam01", RecordingMode.NVR, Ct);
        await WaitUntil(() => !IsRunning("cam01"));

        // Clearing the override falls back to the site default (VMS).
        await _source.SetModeOverrideAsync("cam01", null, Ct);
        await WaitUntil(() => IsRunning("cam01"));
        await service.StopAsync(Ct);
    }

    [Fact]
    public async Task Flipping_the_site_default_to_nvr_stops_cameras_that_have_no_override()
    {
        await _source.AddAsync(Cam("cam01"), Ct);
        await _source.AddAsync(Cam("cam02"), Ct);
        await _source.SetModeOverrideAsync("cam02", RecordingMode.VMS, Ct);
        using var service = Recording();
        await service.StartAsync(Ct);
        await service.Starting;

        Assert.Equal(CameraWriteResult.Ok, await _source.SetSiteModeAsync(DatabaseCameraSource.DefaultSiteId, RecordingMode.NVR, Ct));
        await WaitUntil(() => !IsRunning("cam01"));

        Assert.True(IsRunning("cam02"));
        await service.StopAsync(Ct);
    }

    private sealed class ModeRecorder : IRecorder
    {
        private readonly ConcurrentDictionary<CameraId, bool> _running = new();
        public IEnumerable<CameraId> Running => _running.Keys;
        public SeamVersion Version => new(IRecorder.CurrentVersion);

        public Task StartAsync(CameraId camera, CancellationToken cancellationToken)
        {
            _running[camera] = true;
            return Task.CompletedTask;
        }

        public Task StopAsync(CameraId camera, CancellationToken cancellationToken)
        {
            _running.TryRemove(camera, out _);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<RecorderStatus>> GetStatusAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<RecorderStatus>>(
                [.. _running.Keys.Select(c => new RecorderStatus(c, true, DateTimeOffset.UnixEpoch))]);
    }
}
