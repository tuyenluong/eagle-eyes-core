using EagleEyes.Core;
using EagleEyes.Service.Cameras;
using EagleEyes.Service.Health;
using EagleEyes.Service.Recording;

namespace EagleEyes.Service.Tests.Health;

public sealed class RecordingHealthTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Cams(params CameraInfo[] items) : ICameraSource
    {
        public Task<IReadOnlyList<CameraInfo>> ListAsync(CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<CameraInfo>>(items);
    }

    private sealed class Diag(params RecordingDiagnostics[] items) : IRecordingDiagnostics
    {
        public IReadOnlyList<RecordingDiagnostics> GetDiagnostics() => items;
    }

    private static RecordingDiagnostics Up(string id) => new(new CameraId(id), true, DateTimeOffset.UnixEpoch, 0, null, null);

    private static readonly CameraInfo[] Two = [new("cam01", "One", "p1", true), new("cam02", "Two", "p2", true), new("cam03", "Three", "p3", false)];

    [Fact]
    public async Task AllEnabledCamerasRecording_Is200()
    {
        var report = await new RecordingHealth(true, () => new Diag(Up("cam01"), Up("cam02")), new Cams(Two)).CheckAsync(Ct);

        Assert.True(report.AllRecording);
        Assert.Equal(200, report.StatusCode);
        Assert.Equal("disabled", report.Cameras.Single(c => c.Camera == "cam03").State);
    }

    [Fact]
    public async Task OneCameraDown_Is503AndNamesIt()
    {
        var down = new RecordingDiagnostics(new CameraId("cam02"), false, null, 3, "exit code 1: boom", null);
        var report = await new RecordingHealth(true, () => new Diag(Up("cam01"), down), new Cams(Two)).CheckAsync(Ct);

        Assert.False(report.AllRecording);
        Assert.Equal(503, report.StatusCode);
        var bad = Assert.Single(report.Cameras, c => c.State != RecordingHealth.RecordingState && c.State != "disabled");
        Assert.Equal("cam02", bad.Camera);
        Assert.Equal(3, bad.RestartCount);
        Assert.Equal("exit code 1: boom", bad.LastFailure);
    }

    [Fact]
    public async Task CameraWithoutSupervisor_Is503NotStarted()
    {
        var report = await new RecordingHealth(true, () => new Diag(Up("cam01")), new Cams(Two)).CheckAsync(Ct);

        Assert.Equal(503, report.StatusCode);
        Assert.Equal("not started", report.Cameras.Single(c => c.Camera == "cam02").State);
    }

    [Fact]
    public async Task RecordingDisabled_SaysSoAndDoesNotResolveTheRecorder()
    {
        var report = await new RecordingHealth(false, () => throw new InvalidOperationException("must not resolve"), new Cams(Two)).CheckAsync(Ct);

        Assert.False(report.RecordingEnabled);
        Assert.Equal(200, report.StatusCode);
        Assert.Contains("switched off", report.Message);
    }
}
