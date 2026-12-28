using System.Collections.Concurrent;
using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace BGPLite.Api;

/// <summary>
/// Applies connection-level SQLite PRAGMAs the moment EF Core opens a connection, so every
/// <see cref="BgpDbContext"/> (<c>IDbContextFactory</c> creates one per PeerStore operation) gets
/// them. Resilience + concurrency for the peer store:
/// <list type="bullet">
/// <item><c>busy_timeout=5000</c> — applied FIRST so subsequent statements (including the one-time
/// WAL check) never fail immediately with <c>SQLITE_BUSY</c> at 0 ms timeout.</item>
/// <item><c>synchronous=NORMAL</c> — the standard WAL companion: keeps durability for committed WAL
/// frames while cutting fsync cost vs FULL.</item>
/// <item><c>journal_mode=WAL</c> — applied once per database file (WAL persists in the DB header,
/// so re-running it on every open only adds unnecessary lock acquisition overhead).</item>
/// </list>
/// </summary>
public sealed class SqlitePragmasInterceptor : DbConnectionInterceptor
{
    private const int BusyTimeoutMs = 5000;
    private readonly ConcurrentDictionary<string, byte> _walInitialized = new(StringComparer.Ordinal);

    public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData)
        => ApplyPragmas(connection);

    public override async Task ConnectionOpenedAsync(
        DbConnection connection, ConnectionEndEventData eventData, CancellationToken cancellationToken = default)
        => await ApplyPragmasAsync(connection, cancellationToken);

    private void ApplyPragmas(DbConnection connection)
    {
        if (connection is not SqliteConnection sqlite) return;
        // Order matters: busy_timeout MUST be set BEFORE journal_mode=WAL, which acquires a DB lock.
        Execute(sqlite, $"PRAGMA busy_timeout={BusyTimeoutMs};");
        Execute(sqlite, "PRAGMA synchronous=NORMAL;");
        var key = sqlite.DataSource;
        if (!string.IsNullOrEmpty(key) && !_walInitialized.ContainsKey(key))
        {
            Execute(sqlite, "PRAGMA journal_mode=WAL;");
            _walInitialized.TryAdd(key, 0);
        }
    }

    private async Task ApplyPragmasAsync(DbConnection connection, CancellationToken cancellationToken)
    {
        if (connection is not SqliteConnection sqlite) return;
        await ExecuteAsync(sqlite, $"PRAGMA busy_timeout={BusyTimeoutMs};", cancellationToken);
        await ExecuteAsync(sqlite, "PRAGMA synchronous=NORMAL;", cancellationToken);
        var key = sqlite.DataSource;
        if (!string.IsNullOrEmpty(key) && !_walInitialized.ContainsKey(key))
        {
            await ExecuteAsync(sqlite, "PRAGMA journal_mode=WAL;", cancellationToken);
            _walInitialized.TryAdd(key, 0);
        }
    }

    private static void Execute(SqliteConnection sqlite, string pragma)
    {
        using var cmd = sqlite.CreateCommand();
        cmd.CommandText = pragma;
        cmd.ExecuteNonQuery();
    }

    private static async Task ExecuteAsync(SqliteConnection sqlite, string pragma, CancellationToken cancellationToken)
    {
        using var cmd = sqlite.CreateCommand();
        cmd.CommandText = pragma;
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }
}
