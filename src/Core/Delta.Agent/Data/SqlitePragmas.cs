using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Delta.Agent.Data;

/// <summary>
/// SQLite settings every connection gets as it opens, in one place (docs/data.md, "What EF Core doesn't model"):
/// <list type="bullet">
/// <item>WAL: readers never wait on a writer and a writer never waits on readers. In SQLite's default mode a commit waits
/// for open reads and blocks new ones, and two loops once deadlocked that way until both gave up ("database is locked").
/// It stays set in the file; asking again is a no-op.</item>
/// <item>Secure delete: what's deleted (a purge, something withheld) is overwritten where it was, not left in free pages.</item>
/// </list>
/// And the function the change log's triggers ask who is changing something with (<see cref="ChangeTriggers.Register"/>): a
/// connection without it can't write a logged table.
/// A read-only connection (EF opens one to see whether the file is there) gets none: setting WAL is a write.
/// </summary>
public sealed class SqlitePragmas : DbConnectionInterceptor
{
    public static readonly SqlitePragmas Instance = new();

    private const string Pragmas = "PRAGMA journal_mode = WAL; PRAGMA secure_delete = ON;";

    public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData) => Apply(connection);

    public override async Task ConnectionOpenedAsync(DbConnection connection, ConnectionEndEventData eventData, CancellationToken ct = default)
    {
        if (ReadOnly(connection))
        {
            return;
        }
        ChangeTriggers.Register((SqliteConnection)connection);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = Pragmas;
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static void Apply(DbConnection connection)
    {
        if (ReadOnly(connection))
        {
            return;
        }
        ChangeTriggers.Register((SqliteConnection)connection);
        using var cmd = connection.CreateCommand();
        cmd.CommandText = Pragmas;
        cmd.ExecuteNonQuery();
    }

    private static bool ReadOnly(DbConnection connection) =>
        new SqliteConnectionStringBuilder(connection.ConnectionString).Mode == SqliteOpenMode.ReadOnly;
}
