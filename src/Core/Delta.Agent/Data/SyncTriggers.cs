using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Delta.Agent.Data;

/// <summary>
/// The triggers that stamp each field the phone can change (<see cref="SyncsAttribute"/>) with when it changed, made by each
/// context's migration for the synced tables it has. Triggers rather than code in <c>SaveChanges</c>: a bulk
/// <c>ExecuteUpdate</c> or <c>ExecuteDelete</c> changes them too, and a merge must see every change (docs/data.md).
/// </summary>
public static class SyncTriggers
{
    /// <summary>
    /// Now, as every time is kept (UTC, seven decimals, "+00:00": <see cref="DataContext"/>), so a trigger's stamps and Delta's
    /// compare as text too.
    /// </summary>
    private const string Now = "strftime('%Y-%m-%dT%H:%M:%f', 'now') || '0000+00:00'";

    /// <summary>Each synced table of <paramref name="context"/>: its name, entity and fields.</summary>
    public static IEnumerable<(string Table, SyncsAttribute Syncs)> Tables(Type context) =>
        context.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.PropertyType.IsGenericType && p.PropertyType.GetGenericTypeDefinition() == typeof(DbSet<>))
            .Select(p => (p.Name, p.PropertyType.GetGenericArguments()[0].GetCustomAttribute<SyncsAttribute>()))
            .Where(t => t.Item2 is not null)
            .Select(t => (t.Name, t.Item2!));

    public static void Create(MigrationBuilder migration, Migration of)
    {
        foreach (var (table, syncs) in Tables(Context(of)))
        {
            var entity = syncs.Entity.ToString();
            foreach (var field in syncs.Fields)
            {
                migration.Sql($"""
                    CREATE TRIGGER "Sync_{table}_{field}" AFTER UPDATE OF "{field}" ON "{table}"
                    WHEN OLD."{field}" IS NOT NEW."{field}"
                    BEGIN
                        INSERT OR REPLACE INTO "FieldChanges" ("Entity", "ItemId", "Field", "Modified") VALUES ('{entity}', NEW."Id", '{field}', {Now});
                    END;
                    """);
            }
            migration.Sql($"""
                CREATE TRIGGER "Sync_{table}_Deleted" AFTER DELETE ON "{table}"
                BEGIN
                    DELETE FROM "FieldChanges" WHERE "Entity" = '{entity}' AND "ItemId" = OLD."Id";
                END;
                """);
        }
    }

    public static void Drop(MigrationBuilder migration, Migration of)
    {
        foreach (var (table, syncs) in Tables(Context(of)))
        {
            foreach (var field in syncs.Fields)
            {
                migration.Sql($"""DROP TRIGGER IF EXISTS "Sync_{table}_{field}";""");
            }
            migration.Sql($"""DROP TRIGGER IF EXISTS "Sync_{table}_Deleted";""");
        }
    }

    private static Type Context(Migration migration) =>
        migration.GetType().GetCustomAttribute<DbContextAttribute>()?.ContextType
        ?? throw new InvalidOperationException($"{migration.GetType().Name} names no context.");
}
