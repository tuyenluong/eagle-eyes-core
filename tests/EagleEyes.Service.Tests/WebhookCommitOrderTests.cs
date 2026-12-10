using System.Diagnostics;
using System.Net;
using System.Text;
using EagleEyes.Contracts;
using EagleEyes.Contracts.V1;
using EagleEyes.Data;
using EagleEyes.Service.Events;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace EagleEyes.Service.Tests;

/// <summary>
/// Proves "POST /events/webhook answers 2xx only after the event row is committed, so the AI's retry is the
/// delivery guarantee", by watching the real EF Core save through an interceptor on a real host and a real
/// SQLite file. Every wait is bounded by 10 s.
/// </summary>
public sealed class WebhookCommitOrderTests : IAsyncLifetime
{
    private const string Cam = "cam01";
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(8);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("eagleeyes-commitorder-");
    private readonly string _key = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
    private readonly List<TestHost> _hosts = [];
    private string _dbPath = "";

    public async ValueTask InitializeAsync()
    {
        _dbPath = Path.Combine(_temp.FullName, "vms.db");
        await using var db = new EagleEyesDbContext(EagleEyesDb.Options(_dbPath));
        await db.Database.MigrateAsync(Ct);
        db.Sites.Add(new Site { SiteId = "site-test", Name = "Test Site", CreatedAt = DateTimeOffset.UtcNow });
        db.Cameras.Add(new Data.Camera { CameraId = Cam, SiteId = "site-test", Name = Cam, CreatedAt = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync(Ct);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var h in _hosts)
        {
            h.Gate.TrySetException(new OperationCanceledException("test over"));
            await h.DisposeAsync();
        }

        // Pooled SQLite connections would keep the file locked on some platforms.
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { _temp.Delete(recursive: true); } catch (IOException) { }
    }

    /// <summary>Records and optionally holds the save, either before the write or after the commit.</summary>
    private sealed class CommitProbe(bool holdBeforeWrite, bool holdAfterCommit, int delayAfterCommitMs) : SaveChangesInterceptor
    {
        public TaskCompletionSource Gate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public long SavedAt;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (holdBeforeWrite)
            {
                Reached.TrySetResult();
                await Gate.Task; // deliberately ignores the request's token: a crashed process does not cancel politely
            }

            return result;
        }

        public override async ValueTask<int> SavedChangesAsync(
            SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            // EF raises SavedChanges after the transaction has committed.
            Interlocked.Exchange(ref SavedAt, Stopwatch.GetTimestamp());
            if (delayAfterCommitMs > 0)
            {
                await Task.Delay(delayAfterCommitMs, CancellationToken.None);
            }

            if (holdAfterCommit)
            {
                Reached.TrySetResult();
                await Gate.Task;
            }

            return result;
        }
    }

    private sealed class TestHost(WebApplication app, HttpClient http, CommitProbe probe) : IAsyncDisposable
    {
        public HttpClient Http { get; } = http;
        public CommitProbe Probe { get; } = probe;
        public TaskCompletionSource Gate => Probe.Gate;

        /// <summary>Non-graceful stop: the token is already cancelled, so in-flight requests are not drained.</summary>
        public async Task CrashAsync()
        {
            try { await app.StopAsync(new CancellationToken(true)); } catch (OperationCanceledException) { }
            await app.DisposeAsync();
        }

        public async ValueTask DisposeAsync()
        {
            Http.Dispose();
            try { await app.DisposeAsync(); } catch (ObjectDisposedException) { }
        }
    }

    private async Task<TestHost> StartHostAsync(CommitProbe probe)
    {
        var port = PlaybackEndpointTests.FreePort();
        var app = EagleEyesHost.Build(
            [
                "--Kestrel:Endpoints:Grpc:Url=http://127.0.0.1:0",
                $"--Kestrel:Endpoints:Health:Url=http://127.0.0.1:{port}",
                "--MediaServer:ReconcileEnabled=false",
                $"--EventBus:DatabasePath={_dbPath}",
                "--EventWebhook:Enabled=true",
                "--EventWebhook:AllowInsecureHttp=true",
                $"--EventWebhook:Servers:ai-test:KeyHash={WebhookAuth.HashKey(_key)}",
                "--EventBus:Host=127.0.0.1",
                $"--EventBus:Port={PlaybackEndpointTests.FreePort()}",
                "--EventBus:UseTls=false",
            ],
            services =>
            {
                // Same settings as production (EagleEyesDb.Options), plus the probe.
                var options = new DbContextOptionsBuilder<EagleEyesDbContext>(EagleEyesDb.Options(_dbPath))
                    .AddInterceptors(probe)
                    .Options;
                services.RemoveAll<DbContextOptions<EagleEyesDbContext>>();
                services.AddSingleton(options);
            });
        await app.StartAsync(Ct);
        var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}"), Timeout = Limit };
        http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _key);
        var host = new TestHost(app, http, probe);
        _hosts.Add(host);
        return host;
    }

    private static string Body(string id) => JsonFormatter.Default.Format(new AiEvent
    {
        SchemaVersion = EventSchema.CurrentVersion,
        EventId = id,
        CameraId = Cam,
        ModuleIdVersion = "fake-detector@0.0.1",
        Class = "person",
        TsUtc = Timestamp.FromDateTimeOffset(new DateTimeOffset(2026, 12, 8, 4, 0, 0, TimeSpan.Zero)),
        Pts = Duration.FromTimeSpan(TimeSpan.FromSeconds(12)),
        Confidence = 0.9,
        Bbox = new BoundingBox { Left = 0.1, Top = 0.1, Right = 0.4, Bottom = 0.5 },
    });

    private static Task<HttpResponseMessage> Post(TestHost h, string body) =>
        h.Http.PostAsync("/events/webhook", new StringContent(body, Encoding.UTF8, "application/json"), Ct);

    /// <summary>Counts through a fresh context on its own connection.</summary>
    private async Task<int> RowCount(string id)
    {
        await using var db = new EagleEyesDbContext(EagleEyesDb.Options(_dbPath));
        return await db.Events.CountAsync(e => e.EventId == id, Ct);
    }

    private static async Task WithinAsync(Task t, string what)
    {
        var done = await Task.WhenAny(t, Task.Delay(Limit, Ct));
        Assert.True(done == t, $"timed out waiting for: {what}");
        await t;
    }

    [Fact]
    public async Task The_2xx_arrives_only_after_SavedChanges_and_the_row_is_readable_then()
    {
        // The probe holds the save open 400 ms after the commit; a handler that answered early would beat it.
        var probe = new CommitProbe(false, false, 400);
        var host = await StartHostAsync(probe);

        using var r = await Post(host, Body("co-order"));
        var answeredAt = Stopwatch.GetTimestamp();

        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var savedAt = Interlocked.Read(ref probe.SavedAt);
        Assert.NotEqual(0, savedAt);
        var gap = Stopwatch.GetElapsedTime(savedAt, answeredAt);
        Assert.True(gap >= TimeSpan.FromMilliseconds(350), $"answer came {gap.TotalMilliseconds:F0} ms after SavedChanges; expected at least the 400 ms hold");
        Assert.Equal(1, await RowCount("co-order"));
    }

    [Fact]
    public async Task A_crash_before_the_commit_gives_no_2xx_and_no_row_and_the_retry_delivers()
    {
        var id = "co-crash";
        var probe = new CommitProbe(true, false, 0);
        var first = await StartHostAsync(probe);

        var inflight = Post(first, Body(id));
        await WithinAsync(probe.Reached.Task, "the save to reach the interceptor");
        Assert.Equal(0, await RowCount(id)); // blocked before the write: nothing stored

        await first.CrashAsync();
        probe.Gate.TrySetException(new OperationCanceledException("process died")); // a dead process never writes

        HttpStatusCode? seen = null;
        try
        {
            using var r = await inflight.WaitAsync(Limit, Ct);
            seen = r.StatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or TimeoutException) { }

        Assert.True(seen is null || (int)seen.Value >= 300, $"client saw {seen}; a 2xx before the commit would be a lost event");
        Assert.Equal(0, await RowCount(id));

        // The AI retries the same event against a fresh host on the same file.
        var second = await StartHostAsync(new CommitProbe(false, false, 0));
        using var retry = await Post(second, Body(id));
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        Assert.Equal(1, await RowCount(id));
    }

    [Fact]
    public async Task A_commit_whose_answer_is_lost_is_answered_duplicate_on_the_retry_with_one_row()
    {
        var id = "co-lost";
        // The probe lets the commit through and then holds the handler, so the host can die before it answers.
        var probe = new CommitProbe(false, true, 0);
        var first = await StartHostAsync(probe);

        var inflight = Post(first, Body(id));
        await WithinAsync(probe.Reached.Task, "SavedChanges to be reached");
        Assert.Equal(1, await RowCount(id)); // committed, the client has seen nothing

        await first.CrashAsync();
        probe.Gate.TrySetException(new OperationCanceledException("process died"));

        HttpStatusCode? seen = null;
        try
        {
            using var r = await inflight.WaitAsync(Limit, Ct);
            seen = r.StatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or TimeoutException) { }

        Assert.True(seen is null || (int)seen.Value >= 300, $"client saw {seen}; the answer was held until the host died");
        Assert.Equal(1, await RowCount(id));

        var second = await StartHostAsync(new CommitProbe(false, false, 0));
        using var retry = await Post(second, Body(id));
        var text = await retry.Content.ReadAsStringAsync(Ct);
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        Assert.Contains("duplicate", text);
        Assert.Equal(1, await RowCount(id));
    }
}
