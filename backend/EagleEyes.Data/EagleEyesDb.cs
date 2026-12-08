using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace EagleEyes.Data;

/// <summary>How the service opens the SQLite database: WAL, a busy timeout and enforced foreign keys.</summary>
public static class EagleEyesDb
{
    /// <summary>
    /// Milliseconds a writer waits for another writer before "database is locked". WAL lets readers and
    /// one writer run together, but two writers still take turns, so a busy timeout is still needed.
    /// </summary>
    public const int BusyTimeoutMs = 5000;

    /// <summary>Builds options for a database file, applying the pragmas on every connection.</summary>
    public static DbContextOptions<EagleEyesDbContext> Options(string path, int busyTimeoutMs = BusyTimeoutMs) =>
        new DbContextOptionsBuilder<EagleEyesDbContext>()
            .UseSqlite($"Data Source={path}")
            .AddInterceptors(new SqlitePragmaInterceptor(busyTimeoutMs))
            .Options;

    /// <summary>Sets the per-connection pragmas. journal_mode=WAL is persisted in the file, the others are not.</summary>
    public sealed class SqlitePragmaInterceptor(int busyTimeoutMs) : DbConnectionInterceptor
    {
        public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData) =>
            Apply(connection);

        public override Task ConnectionOpenedAsync(DbConnection connection, ConnectionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            Apply(connection);
            return Task.CompletedTask;
        }

        private void Apply(DbConnection connection)
        {
            using var cmd = connection.CreateCommand();
            cmd.CommandText = $"PRAGMA busy_timeout={busyTimeoutMs}; PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA foreign_keys=ON;";
            cmd.ExecuteNonQuery();
        }
    }
}
