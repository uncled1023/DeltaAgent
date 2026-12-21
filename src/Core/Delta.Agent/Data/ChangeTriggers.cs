using System.Reflection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Delta.Agent.Data;

/// <summary>A logged table as the database has it: what the triggers record and the log puts back.</summary>
public sealed record LoggedTable(string Table, Type Entity, LoggedAttribute Logged, IReadOnlyList<LoggedColumn> Keys, IReadOnlyList<LoggedColumn> Columns)
{
    /// <summary>An item's key as text, from <paramref name="row"/> ("NEW", "OLD", or the table).</summary>
    public string KeySql(string row) => Keys.Count == 1 ? $"CAST({row}.\"{Keys[0].Name}\" AS TEXT)"
        : $"json_array({string.Join(", ", Keys.Select(k => $"{row}.\"{k.Name}\""))})";

    /// <summary>Every column the log keeps, as one JSON object.</summary>
    public string AllSql(string row) => $"json_object({string.Join(", ", Columns.Select(c => $"'{c.Name}', {row}.\"{c.Name}\""))})";
}

/// <param name="Quiet">Changes on its own: not a change worth keeping by itself, nor shown.</param>
public sealed record LoggedColumn(string Name, Type Type, bool Quiet);

/// <summary>
/// The triggers that write the change log (<see cref="StoredChange"/>) for every <see cref="LoggedAttribute"/> table, whatever
/// changed it: a bulk <c>ExecuteUpdate</c> or a cascade never reaches <c>SaveChanges</c>. They ask who is changing it with
/// <c>change_scope()</c>, a function every connection of Delta's has (<see cref="Register"/>).
/// <para>
/// Made from the model as it is now each time a process readies its database, not by a migration: a new column is logged from
/// its first day, and a table EF Core rebuilds in a migration (which drops its triggers) gets them back.
/// </para>
/// </summary>
public static class ChangeTriggers
{
    private const string Prefix = "Log_";
    private const string Now = "strftime('%Y-%m-%dT%H:%M:%f', 'now') || '0000+00:00'";

    /// <summary>Gives a connection the function the triggers call. Without a scope, what one opened connection changes is one group.</summary>
    public static void Register(SqliteConnection connection)
    {
        string? alone = null;
        connection.CreateFunction<string, string?>("change_scope", what =>
        {
            var scope = ChangeScope.Current;
            return what switch
            {
                "silent" => scope?.Silent == true ? "1" : null,
                "group" => scope?.Group ?? (alone ??= ChangeScope.NewGroup()),
                "by" => (scope?.By ?? ChangeBy.Delta).ToString(),
                "via" => scope?.Via ?? "",
                "device" => scope?.Device ?? "",
                "why" => scope?.Why ?? "",
                "undoes" => scope?.Undoes?.ToString(System.Globalization.CultureInfo.InvariantCulture),
                _ => null,
            };
        });
    }

    /// <summary>The logged tables of a context.</summary>
    public static IReadOnlyList<LoggedTable> Tables(DbContext db) =>
        [.. db.Model.GetEntityTypes().Where(e => e.ClrType.GetCustomAttribute<LoggedAttribute>() is not null).Select(Table).OrderBy(t => t.Table, StringComparer.Ordinal)];

    private static LoggedTable Table(IEntityType entity)
    {
        var logged = entity.ClrType.GetCustomAttribute<LoggedAttribute>()!;
        var table = entity.GetTableName()!;
        var store = StoreObjectIdentifier.Table(table);
        LoggedColumn Column(IProperty p) => new(p.GetColumnName(store)!, Nullable.GetUnderlyingType(p.ClrType) ?? p.ClrType,
            logged.Quiet.Contains(p.Name));
        return new LoggedTable(table, entity.ClrType, logged,
            [.. entity.FindPrimaryKey()!.Properties.Select(Column)],
            // An embedding is worked out again from the words when it's missing: bytes are never logged.
            [.. entity.GetFlattenedProperties().Where(p => !logged.Omit.Contains(p.Name) && p.GetColumnType() != "BLOB").Select(Column)]);
    }

    /// <summary>Makes the triggers what the model says they should be. Does nothing when they are.</summary>
    public static void Install(DbContext db)
    {
        var wanted = Tables(db).SelectMany(Triggers).ToDictionary(t => t.Name, t => t.Sql, StringComparer.Ordinal);
        db.Database.OpenConnection();
        try
        {
            var connection = (SqliteConnection)db.Database.GetDbConnection();
            var present = Present(connection);
            var stale = present.Where(p => !wanted.TryGetValue(p.Key, out var sql) || sql != p.Value).Select(p => p.Key).ToList();
            var missing = wanted.Where(w => !present.TryGetValue(w.Key, out var sql) || sql != w.Value).Select(w => w.Value).ToList();
            if (stale.Count + missing.Count == 0)
            {
                return;
            }
            using var transaction = connection.BeginTransaction();
            foreach (var sql in stale.Select(name => $"DROP TRIGGER \"{name}\"").Concat(missing))
            {
                Execute(connection, transaction, sql);
            }
            transaction.Commit();
        }
        finally
        {
            db.Database.CloseConnection();
        }
    }

    /// <summary>Takes them away while a migration runs: it may change or rebuild the tables they're on.</summary>
    public static void Remove(DbContext db)
    {
        db.Database.OpenConnection();
        try
        {
            var connection = (SqliteConnection)db.Database.GetDbConnection();
            foreach (var name in Present(connection).Keys)
            {
                Execute(connection, null, $"DROP TRIGGER \"{name}\"");
            }
        }
        finally
        {
            db.Database.CloseConnection();
        }
    }

    private static Dictionary<string, string> Present(SqliteConnection connection)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = $"SELECT name, sql FROM sqlite_master WHERE type = 'trigger' AND substr(name, 1, {Prefix.Length}) = '{Prefix}'";
        using var reader = cmd.ExecuteReader();
        var found = new Dictionary<string, string>(StringComparer.Ordinal);
        while (reader.Read())
        {
            found[reader.GetString(0)] = reader.GetString(1);
        }
        return found;
    }

    private static void Execute(SqliteConnection connection, SqliteTransaction? transaction, string sql)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static IEnumerable<(string Name, string Sql)> Triggers(LoggedTable t)
    {
        const string Logging = "change_scope('silent') IS NULL";
        var loud = string.Join(" OR ", t.Columns.Where(c => !c.Quiet).Select(c => $"OLD.\"{c.Name}\" IS NOT NEW.\"{c.Name}\""));

        yield return Trigger("Created", "INSERT", Logging, "NEW", ChangeAction.Created, "NULL", t.AllSql("NEW"));
        yield return Trigger("Changed", "UPDATE", $"{Logging} AND ({loud})", "NEW", ChangeAction.Changed, Changed("OLD"), Changed("NEW"));
        yield return Trigger("Deleted", "DELETE", Logging, "OLD", ChangeAction.Deleted, t.AllSql("OLD"), "NULL");

        // The columns that differ, each with its value: a null is kept as null, not left out.
        string Changed(string row) => "(SELECT json_group_object(k, v) FROM ("
            + string.Join(" UNION ALL ", t.Columns.Select(c => $"SELECT '{c.Name}' AS k, {row}.\"{c.Name}\" AS v WHERE OLD.\"{c.Name}\" IS NOT NEW.\"{c.Name}\"")) + "))";

        (string, string) Trigger(string name, string on, string when, string row, ChangeAction action, string before, string after)
        {
            var parent = t.Logged is { Parent: { } p, ParentId: { } id } ? $"'{p}', CAST({row}.\"{id}\" AS TEXT)" : "NULL, NULL";
            var label = t.Logged.Label is { } l ? $"{row}.\"{l}\"" : "NULL";
            var full = $"{Prefix}{t.Table}_{name}";
            return (full, $"""
                CREATE TRIGGER "{full}" AFTER {on} ON "{t.Table}" WHEN {when}
                BEGIN
                    INSERT INTO "Changes" ("At", "Group", "By", "Via", "Device", "Why", "Undoes", "Kind", "ItemId", "ParentKind", "ParentId", "Name", "Action", "Before", "After", "Label")
                    VALUES ({Now}, change_scope('group'), change_scope('by'), change_scope('via'), change_scope('device'), change_scope('why'), CAST(change_scope('undoes') AS INTEGER),
                        '{t.Logged.Kind}', {t.KeySql(row)}, {parent}, substr(COALESCE({row}."{t.Logged.Name}", ''), 1, 200), '{action}', {before}, {after}, {label});
                END
                """);
        }
    }
}
