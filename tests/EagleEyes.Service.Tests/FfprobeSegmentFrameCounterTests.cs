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

    private static string? FindOnPath(string name) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(dir => Path.Combine(dir, name))
            .FirstOrDefault(File.Exists);
}
