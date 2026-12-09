using System.Diagnostics;
using EagleEyes.Service.Recording;
using Microsoft.Extensions.Logging.Abstractions;

namespace EagleEyes.Service.Tests;

/// <summary>The ffprobe frame counter: its output parser and how it fails.</summary>
public sealed class FfprobeSegmentFrameCounterTests
{
    [Theory]
    [InlineData("30\n", 30L)]
    [InlineData("30\n\n30\n", 30L)]
    [InlineData("30\r\n\r\n30\r\n", 30L)]
    [InlineData("  900  \n", 900L)]
    [InlineData("0\n", 0L)]
    public void Output_with_a_count_parses(string output, long expected) =>
        Assert.Equal(expected, FfprobeSegmentFrameCounter.ParseOutput(output));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("\n\n")]
    [InlineData("N/A\n")]
    [InlineData("30,\n")]
    [InlineData("-1\n")]
    [InlineData("30\n31\n")]
    [InlineData("3.5\n")]
    public void Output_without_one_clear_count_is_null(string? output) =>
        Assert.Null(FfprobeSegmentFrameCounter.ParseOutput(output));

    [Fact]
    public void The_arguments_are_a_list_with_the_path_as_one_entry()
    {
        var path = "/rec/cam 1/20261208T040000Z.ts";
        var arguments = FfprobeSegmentFrameCounter.Arguments(path);

        Assert.Equal(path, arguments[^1]);
        Assert.Contains("-count_packets", arguments);
        Assert.Equal("stream=nb_read_packets", arguments[arguments.ToList().IndexOf("-show_entries") + 1]);
    }

    [Fact]
    public async Task A_missing_ffprobe_gives_null()
    {
        var counter = new FfprobeSegmentFrameCounter(
            Path.Combine(Path.GetTempPath(), "no-such-ffprobe-" + Guid.NewGuid().ToString("N")),
            TimeSpan.FromSeconds(5),
            NullLogger<FfprobeSegmentFrameCounter>.Instance);

        Assert.Null(await counter.CountFramesAsync("/no/such/file.ts", TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task With_real_ffprobe_a_missing_file_gives_null()
    {
        if (OperatingSystem.IsWindows()) return;
        var ffprobe = FindOnPath("ffprobe");
        if (ffprobe is null) return;
        var counter = new FfprobeSegmentFrameCounter(ffprobe, TimeSpan.FromSeconds(5), NullLogger<FfprobeSegmentFrameCounter>.Instance);

        Assert.Null(await counter.CountFramesAsync(
            Path.Combine(Path.GetTempPath(), "no-such-segment-" + Guid.NewGuid().ToString("N") + ".ts"),
            TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task A_probe_that_runs_past_the_cap_is_killed_and_gives_null()
    {
        if (OperatingSystem.IsWindows()) return;
        var script = Path.Combine(Path.GetTempPath(), "eagleeyes-slowprobe-" + Guid.NewGuid().ToString("N") + ".sh");
        await File.WriteAllTextAsync(script, "#!/bin/sh\nsleep 30\necho 30\n", TestContext.Current.CancellationToken);
        try
        {
            File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var counter = new FfprobeSegmentFrameCounter(script, TimeSpan.FromMilliseconds(300), NullLogger<FfprobeSegmentFrameCounter>.Instance);

            var watch = Stopwatch.StartNew();
            Assert.Null(await counter.CountFramesAsync("/no/such/file.ts", TestContext.Current.CancellationToken));
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"took {watch.Elapsed}");
        }
        finally
        {
            File.Delete(script);
        }
    }

    // ffprobe on a cut-off segment whose last H.264 packet is incomplete: exit 0, both lines agree,
    // decoder errors on stderr. The count stands.
    [Fact]
    public async Task Decoder_errors_on_stderr_do_not_spoil_a_count()
    {
        if (OperatingSystem.IsWindows()) return;
        Assert.Equal(1L, await CountWithFakeProbeAsync(
            "#!/bin/sh\nprintf '1\\n\\n1\\n'\necho '[h264 @ 0x1] Invalid level prefix' >&2\necho '[h264 @ 0x1] error while decoding MB 5 0' >&2\nexit 0\n"));
    }

    // ffprobe on a segment that holds only the PAT/PMT or a part of the first packet: exit 1, no stdout.
    // The file holds no complete video packet, so there is no count.
    [Fact]
    public async Task A_probe_that_exits_non_zero_without_output_gives_null()
    {
        if (OperatingSystem.IsWindows()) return;
        Assert.Null(await CountWithFakeProbeAsync(
            "#!/bin/sh\necho 'seg.ts: Invalid data found when processing input' >&2\nexit 1\n"));
    }

    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    private static async Task<long?> CountWithFakeProbeAsync(string script)
    {
        var path = Path.Combine(Path.GetTempPath(), "eagleeyes-fakeprobe-" + Guid.NewGuid().ToString("N") + ".sh");
        await File.WriteAllTextAsync(path, script, TestContext.Current.CancellationToken);
        try
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var counter = new FfprobeSegmentFrameCounter(path, TimeSpan.FromSeconds(5), NullLogger<FfprobeSegmentFrameCounter>.Instance);
            return await counter.CountFramesAsync("/no/such/file.ts", TestContext.Current.CancellationToken);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static string? FindOnPath(string name) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(dir => Path.Combine(dir, name))
            .FirstOrDefault(File.Exists);
}
