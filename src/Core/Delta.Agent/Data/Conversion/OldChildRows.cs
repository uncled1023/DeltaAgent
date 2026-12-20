using Microsoft.Data.Sqlite;

namespace Delta.Agent.Data.Conversion;

/// <summary>
/// A table of rows that belong to rows of another (a loop's label, a package's history): one whose parent is gone (removed,
/// with nothing then cleaning up after it) is left behind, as the new table's foreign key would refuse it. What's added
/// accounts for what was read less those.
/// </summary>
/// <param name="parent">The old table its rows belong to, by its <c>id</c>.</param>
/// <param name="parentColumns">The columns that name a parent (both of a merge's loops).</param>
internal sealed class OldChildRows<T>(string name, string parent, Func<OldRow, T> map, params string[] parentColumns) : OldTable(name) where T : class
{
    private int _left;

    public override Type? Entity => typeof(T);

    public override (int Read, int Added) CopyInto(SqliteConnection old, DataContext db)
    {
        var parents = Converter.Tables(old).Contains(parent) ? OldRow.All(old, parent).Select(r => r.Long("id")).ToHashSet() : [];
        var rows = OldRow.All(old, Name);
        var kept = rows.Where(r => parentColumns.All(c => parents.Contains(r.Long(c)))).ToList();
        _left = rows.Count - kept.Count;
        var entities = kept.Select(map).ToList();
        db.AddRange(entities);
        return (rows.Count, entities.Count);
    }

    public override bool Accounts(int read, int added) => added + _left == read;
}
