using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace EagleEyes.Service.Tests;

/// <summary>Locates repo files and external tools; skips (with the reason) when a prerequisite is missing.</summary>
internal static class Prereq
{
    public static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "EagleEyes.sln"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("EagleEyes.sln not found above " + AppContext.BaseDirectory);
    }

    /// <summary>
    /// The pinned MediaMTX binary for the platform the tests are running on.
    /// </summary>
    /// <remarks>
    /// The download scripts lay the release out per platform under <c>.tools/mediamtx/&lt;version&gt;/</c>,
    /// so the folder and the file name must follow the running platform. A hard-coded
    /// <c>darwin_arm64</c> path made every test in this file skip on the Windows CI job, which is the
    /// one platform the product ships on, and a skip reads as green.
    /// </remarks>
    public static string MediaMtxBinary()
    {
        var platform = OperatingSystem.IsWindows() ? "windows_amd64"
            : OperatingSystem.IsMacOS() ? "darwin_arm64"
            : "linux_amd64";
        var exe = OperatingSystem.IsWindows() ? "mediamtx.exe" : "mediamtx";
        var path = Environment.GetEnvironmentVariable("EAGLEEYES_MEDIAMTX_BIN")
            ?? Path.Combine(RepoRoot(), ".tools", "mediamtx", "v1.22.1", platform, exe);
        if (!File.Exists(path)) Assert.Skip($"MediaMTX binary not found at {path}; run tools/Bench/stream-rig/download-mediamtx.sh (or .ps1 on Windows) or set EAGLEEYES_MEDIAMTX_BIN.");
        return path;
    }

    public static string Ffmpeg()
    {
        foreach (var dir in new[] { "/opt/homebrew/bin", "/usr/local/bin", "/usr/bin" }
                     .Concat((Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)))
        {
            var p = Path.Combine(dir, OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg");
            if (File.Exists(p)) return p;
        }
        Assert.Skip("ffmpeg not found on PATH.");
        return "";
    }

    public static string Sample()
    {
        var p = Path.Combine(RepoRoot(), ".tools", "media", "cam01.mp4");
        if (!File.Exists(p)) Assert.Skip($"Sample media {p} missing; run tools/Bench/stream-rig/make-sample.sh.");
        return p;
    }

    public static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }
}

/// <summary>A real MediaMTX process on free loopback ports, working directory a temp dir.</summary>
internal sealed class MediaMtxProcess : IAsyncDisposable
{
    private readonly Process _process;
    private readonly string _dir;
    public int ApiPort { get; }
    public int RtspPort { get; }
    public Uri ApiBase => new($"http://127.0.0.1:{ApiPort}/");
    public string RtspBase => $"rtsp://127.0.0.1:{RtspPort}";
    /// <summary>
    /// The captured output so far. The writer below keeps its handle open for the life of the test, and on
    /// Windows a request that does not share write access is refused, which is what <see cref="File.ReadAllText(string)"/>
    /// asks for. So open it explicitly with shared access: on Unix the share flags are a no-op, on Windows
    /// they are the difference between reading the log and an IOException in the middle of an assertion.
    /// </summary>
    public string Log
    {
        get
        {
            var path = Path.Combine(_dir, "mtx.log");
            if (!File.Exists(path)) return "";
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
    }

    private MediaMtxProcess(Process p, string dir, int api, int rtsp) { _process = p; _dir = dir; ApiPort = api; RtspPort = rtsp; }

    public static async Task<MediaMtxProcess> StartAsync(string configPath, int? apiPort = null, int? rtspPort = null)
    {
        var bin = Prereq.MediaMtxBinary();
        var api = apiPort ?? Prereq.FreePort();
        var rtsp = rtspPort ?? Prereq.FreePort();
        var dir = Directory.CreateTempSubdirectory("mtx-test-").FullName;
        // Redirect output to a file via a shell-free wrapper: use the process streams and copy.
        var psi = new ProcessStartInfo(bin, $"\"{configPath}\"")
        {
            WorkingDirectory = dir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.Environment["MTX_APIADDRESS"] = $"127.0.0.1:{api}";
        psi.Environment["MTX_RTSPADDRESS"] = $"127.0.0.1:{rtsp}";
        var proc = Process.Start(psi)!;
        var logPath = Path.Combine(dir, "mtx.log");
        var writer = new StreamWriter(logPath) { AutoFlush = true };
        proc.OutputDataReceived += (_, e) => { lock (writer) writer.WriteLine(e.Data); };
        proc.ErrorDataReceived += (_, e) => { lock (writer) writer.WriteLine(e.Data); };
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();
        var instance = new MediaMtxProcess(proc, dir, api, rtsp);
        using var http = new HttpClient();
        for (var i = 0; i < 100; i++)
        {
            try { (await http.GetAsync(new Uri(instance.ApiBase, "v3/config/global/get"))).EnsureSuccessStatusCode(); return instance; }
            catch (HttpRequestException) { await Task.Delay(100); }
        }
        throw new TimeoutException("MediaMTX did not start. Log:\n" + instance.Log);
    }

    public async ValueTask DisposeAsync()
    {
        if (!_process.HasExited) { _process.Kill(true); await _process.WaitForExitAsync(); }
        _process.Dispose();
    }
}

/// <summary>A long-lived ffmpeg child, killed on dispose.</summary>
internal sealed class FfmpegProcess : IDisposable
{
    private readonly Process _p;
    public FfmpegProcess(params string[] args)
    {
        var psi = new ProcessStartInfo(Prereq.Ffmpeg()) { RedirectStandardError = true, RedirectStandardOutput = true, RedirectStandardInput = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        _p = Process.Start(psi)!;
        _p.OutputDataReceived += (_, _) => { };
        _p.ErrorDataReceived += (_, _) => { };
        _p.BeginOutputReadLine();
        _p.BeginErrorReadLine();
    }
    public bool HasExited => _p.HasExited;
    public void Kill() { if (!_p.HasExited) { _p.Kill(true); _p.WaitForExit(); } }
    public void Dispose() { Kill(); _p.Dispose(); }

    /// <summary>Loops the sample into an RTSP URL, as the stream rig does.</summary>
    public static FfmpegProcess Publish(string rtspUrl) => new(
        "-hide_banner", "-loglevel", "error", "-nostdin", "-stream_loop", "-1", "-re",
        "-i", Prereq.Sample(), "-c", "copy", "-f", "rtsp", "-rtsp_transport", "tcp", rtspUrl);

    /// <summary>Reads a stream for a while and discards it (a stand-in for a recorder or viewer).</summary>
    public static FfmpegProcess Read(string rtspUrl, int seconds) => new(
        "-hide_banner", "-loglevel", "error", "-nostdin", "-rtsp_transport", "tcp",
        "-i", rtspUrl, "-t", seconds.ToString(), "-c", "copy", "-f", "null", "-");
}
