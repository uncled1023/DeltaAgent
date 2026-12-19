using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Delta.Agent.Data.Conversion;

/// <summary>What a conversion did: each old table's rows read and entities written, and where the old file was kept.</summary>
public sealed record ConversionReport(IReadOnlyList<(string Table, int Read, int Added)> Tables, IReadOnlyList<string> Dropped, string Backup)
{
    /// <summary>What it did, a line for each table: kept next to the backup, and logged.</summary>
    public string Describe(string file) => string.Join("\n",
        [
            $"{file}: converted to EF Core; the old file is {Backup}",
            .. Tables.Select(t => $"  {t.Table}: {t.Read} rows read, {t.Added} written"),
            .. Dropped.Select(t => $"  {t}: not carried"),
        ]);
}

/// <summary>
/// Rebuilds a database from before EF Core, once (docs/data.md, "Converting each existing database, once"): a new file is
/// made from the migrations, exactly what a new install gets; every row is copied across through its table's mapping; the
/// counts are checked; then the files are swapped and the old one kept in <c>backups\</c>. Anything that can't be converted
/// (an old table nobody maps, a value that doesn't parse, a count that doesn't add up) stops it before the swap: the old
/// file is left exactly as it was.
/// </summary>
public static class Converter
{
    /// <summary>SQLite's own tables, and the topic search's index (made again by the migration, filled from the topics).</summary>
    private static readonly HashSet<string> Internal = new(StringComparer.OrdinalIgnoreCase)
    {
        "sqlite_sequence", "sqlite_stat1", "sqlite_stat4",
        "topic_search", "topic_search_data", "topic_search_idx", "topic_search_content", "topic_search_docsize", "topic_search_config",
    };

    /// <summary>Whether <paramref name="path"/> is a database from before EF Core: there, with tables, but no migration history.</summary>
    public static bool IsOld(string path)
    {
        if (!File.Exists(path))
        {
            return false;
        }
        using var db = Open(path);
        var tables = Tables(db);
        return tables.Count > 0 && !tables.Contains("__EFMigrationsHistory");
    }

    /// <summary>
    /// Converts <paramref name="path"/> with <paramref name="tables"/>, the mapping of every old table, into the context
    /// <paramref name="context"/> makes for a file. <paramref name="dropped"/>: old tables that are deliberately not carried
    /// (each with why), checked by <paramref name="mayDrop"/> first, which throws if one still holds rows that matter.
    /// </summary>
    public static ConversionReport Convert(string path, Func<string, DataContext> context, IReadOnlyList<OldTable> tables,
        IReadOnlyDictionary<string, string>? dropped = null, Action<SqliteConnection>? mayDrop = null)
    {
        var folder = Path.GetDirectoryName(Path.GetFullPath(path))!;
        var fresh = path + ".converting";
        Delete(fresh);

        var report = new List<(string, int, int)>();
        var left = new List<string>();
        try
        {
            Copy(path, fresh, context, tables, dropped, mayDrop, report, left);
        }
        catch
        {
            SqliteConnection.ClearAllPools();
            foreach (var file in new[] { fresh, fresh + "-wal", fresh + "-shm" })
            {
                Delete(file);
            }
            throw;
        }
        SqliteConnection.ClearAllPools();  // nothing holds either file now: the old one's WAL is folded back in on close

        var backups = Path.Combine(folder, DataContext.BackupFolder);
        Directory.CreateDirectory(backups);
        var stamp = Path.Combine(backups, $"{Path.GetFileName(path)}.before-ef-{DateTime.Now:yyyyMMdd-HHmmss}");
        var backup = stamp;
        for (var n = 2; File.Exists(backup); n++)
        {
            backup = $"{stamp}-{n}";  // never over an earlier one
        }
        try
        {
            File.Move(path, backup);
        }
        catch
        {
            // The old file stays as it was; the new one goes, so nothing half-done is left beside it.
            foreach (var file in new[] { fresh, fresh + "-wal", fresh + "-shm" })
            {
                Delete(file);
            }
            throw;
        }
        foreach (var side in new[] { "-wal", "-shm" })
        {
            Delete(path + side);
        }
        File.Move(fresh, path);
        foreach (var side in new[] { "-wal", "-shm" })
        {
            Delete(fresh + side);
        }
        var done = new ConversionReport(report, left, backup);
        File.WriteAllText(backup + ".txt", done.Describe(Path.GetFileName(path)) + "\n");
        return done;
    }

    private static void Copy(string path, string fresh, Func<string, DataContext> context, IReadOnlyList<OldTable> tables,
        IReadOnlyDictionary<string, string>? dropped, Action<SqliteConnection>? mayDrop, List<(string, int, int)> report, List<string> left)
    {
        using var old = Open(path);
        var present = Tables(old);
        var known = tables.Select(t => t.Name).Concat(dropped?.Keys ?? []).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (present.Where(t => !Internal.Contains(t) && !known.Contains(t)).Order(StringComparer.Ordinal).ToList() is { Count: > 0 } unknown)
        {
            throw new ConversionException(unknown[0], "*", $"no mapping for {unknown.Count} table(s): {string.Join(", ", unknown)}");
        }
        mayDrop?.Invoke(old);

        using var db = context(fresh);
        db.Database.Migrate();
        foreach (var table in tables.Where(t => present.Contains(t.Name)))
        {
            var (read, added) = table.CopyInto(old, db);
            if (!table.Accounts(read, added))
            {
                throw new ConversionException(table.Name, "*", $"{read} rows read but {added} written");
            }
            report.Add((table.Name, read, added));
        }
        using var transaction = db.Database.BeginTransaction();
        db.SaveChanges();
        CarrySequences(old, db, tables.Where(t => present.Contains(t.Name)));
        transaction.Commit();
        left.AddRange(present.Where(t => dropped?.ContainsKey(t) == true));
    }

    /// <summary>
    /// Each old AUTOINCREMENT table's counter, onto the table its rows went to (never below what the copied rows took):
    /// SQLite never gives an id twice, and what points at one that was deleted (a picture record, a sync id) must not find a
    /// new row there.
    /// </summary>
    private static void CarrySequences(SqliteConnection old, DataContext db, IEnumerable<OldTable> tables)
    {
        if (!Tables(old).Contains("sqlite_sequence"))
        {
            return;
        }
        var counters = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        using (var cmd = old.CreateCommand())
        {
            cmd.CommandText = "SELECT name, seq FROM sqlite_sequence";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                counters[reader.GetString(0)] = reader.GetInt64(1);
            }
        }
        foreach (var table in tables)
        {
            if (!counters.TryGetValue(table.Name, out var seq) || table.Entity is not { } type
                || db.Model.FindEntityType(type) is not { } entity || entity.GetTableName() is not { } name
                || entity.FindPrimaryKey()?.Properties is not [{ ValueGenerated: Microsoft.EntityFrameworkCore.Metadata.ValueGenerated.OnAdd } key]
                || key.ClrType != typeof(long))
            {
                continue;
            }
            db.Database.ExecuteSql($"UPDATE sqlite_sequence SET seq = MAX(seq, {seq}) WHERE name = {name}");
            db.Database.ExecuteSql($"INSERT INTO sqlite_sequence (name, seq) SELECT {name}, {seq} WHERE NOT EXISTS (SELECT 1 FROM sqlite_sequence WHERE name = {name})");
        }
    }

    /// <summary>
    /// The old file, read only by what the conversion asks, but opened to write: reading a WAL database needs its shared
    /// memory file, and closing folds the WAL back into the file, so the backup is one file.
    /// </summary>
    private static SqliteConnection Open(string path)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString());
        db.Open();
        return db;
    }

    internal static HashSet<string> Tables(SqliteConnection db)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table'";
        using var reader = cmd.ExecuteReader();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (reader.Read())
        {
            names.Add(reader.GetString(0));
        }
        return names;
    }

    private static void Delete(string file)
    {
        if (File.Exists(file))
        {
            File.Delete(file);
        }
    }
}
