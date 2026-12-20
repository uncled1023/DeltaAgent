using Microsoft.Data.Sqlite;

namespace Delta.Agent.Data.Conversion;

/// <summary>One table of a database from before EF Core, and how its rows become the new entities.</summary>
public abstract class OldTable(string name)
{
    /// <summary>The table's old name.</summary>
    public string Name { get; } = name;

    /// <summary>Reads every old row into <paramref name="db"/> (not saved yet). Returns (rows read, entities added).</summary>
    public abstract (int Read, int Added) CopyInto(SqliteConnection old, DataContext db);

    /// <summary>Whether what was added accounts for what was read: by default one entity for each row.</summary>
    public virtual bool Accounts(int read, int added) => read == added;

    /// <summary>
    /// The entity its rows become, when that's one type: where an old AUTOINCREMENT table's counter carries on, so an id
    /// once given (and deleted since) is never given again.
    /// </summary>
    public virtual Type? Entity => null;

    /// <summary>Whether the old database has <paramref name="table"/>: one a table's rows are read alongside.</summary>
    protected internal static bool Has(SqliteConnection old, string table)
    {
        using var cmd = old.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = $t";
        cmd.Parameters.AddWithValue("$t", table);
        return cmd.ExecuteScalar() is not null;
    }
}

/// <summary>A table whose rows each become one entity.</summary>
public sealed class OldTable<T>(string name, Func<OldRow, T> map) : OldTable(name) where T : class
{
    public override Type? Entity => typeof(T) == typeof(object) ? null : typeof(T);

    public override (int Read, int Added) CopyInto(SqliteConnection old, DataContext db)
    {
        var entities = OldRow.All(old, Name).Select(map).ToList();
        db.AddRange(entities);  // by each entity's own type: one table may become more than one
        return (entities.Count, entities.Count);
    }
}

/// <summary>
/// A table read as a whole into its new form: key-value state into one typed row, or rows that merge. What it adds is
/// accounted for by its own rule (<paramref name="accounts"/>: rows read, entities added), not one for one.
/// </summary>
public sealed class OldTableAsAWhole<T>(string name, Func<IReadOnlyList<OldRow>, IEnumerable<T>> map, Func<int, int, bool> accounts)
    : OldTable(name) where T : class
{
    public override (int Read, int Added) CopyInto(SqliteConnection old, DataContext db)
    {
        var rows = OldRow.All(old, Name);
        var entities = map(rows).ToList();
        db.AddRange(entities);  // by each entity's own type: one table may become more than one
        return (rows.Count, entities.Count);
    }

    public override bool Accounts(int read, int added) => accounts(read, added);

    public override Type? Entity => typeof(T) == typeof(object) ? null : typeof(T);
}
