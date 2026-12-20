using Microsoft.Data.Sqlite;

namespace Delta.Agent.Data.Conversion;

/// <summary>
/// The shopping list (an engine's): its items with their status and who put them there as values, the buy-again ideas the
/// user said not now to, and the kinds of store a list item can be done at (every process's).
/// </summary>
internal static class OldShopping
{
    public static StoredShoppingItem Item(OldRow r) => new()
    {
        Id = r.Long("id"), Name = r.Text("name"), Key = r.Text("key"), Quantity = r.TextOrNull("quantity") ?? "", Note = r.TextOrNull("note") ?? "",
        Store = r.TextOrNull("store") ?? "", Added = r.Instant("added"), Source = r.Enum<ShoppingSource>("source"),
        Status = r.Enum<ShoppingStatus>("status"), DoneAt = r.InstantOrNull("done_at"), Ref = r.TextOrNull("ref"),
    };

    public static ShoppingDismissal Dismissal(OldRow r) => new() { Key = r.Text("key"), Until = r.Instant("until") };

    public static ErrandKind Kinds(OldRow r) => new()
    {
        Key = r.Text("key"),
        Kinds = [.. (r.TextOrNull("kinds")?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? [])
            .Select(k => EnumText.Parse<PlaceKind>(k) ?? throw new ConversionException("errand_kinds", "kinds", $"not a kind of store: {k}"))],
        Created = r.Instant("created"),
    };

    /// <summary>
    /// What the activity log saw come off Home Assistant's shopping list (bought), from before Delta kept the list: once,
    /// it becomes the list's history, so buy-again knows the habits. Done already where the list says so
    /// (<c>history_imported</c>), and nothing where there's no activity log.
    /// </summary>
    public static IEnumerable<StoredShoppingItem> History(SqliteConnection old, IReadOnlyList<OldRow> meta)
    {
        foreach (var row in meta)
        {
            if (row.Text("name") != "history_imported")
            {
                throw new ConversionException("shopping_meta", "name", $"not one Delta kept: {row.Text("name")}");
            }
        }
        if (meta.Count > 0 || !OldTable.Has(old, "activity"))
        {
            yield break;
        }
        var items = OldTable.Has(old, "shopping_items") ? OldRow.All(old, "shopping_items") : [];
        var carried = items.Select(r => r.TextOrNull("ref")).OfType<string>().ToHashSet();
        // Ids of their own, after every one the list gave (deleted ones too): the carried items keep theirs.
        var id = Math.Max(items.Select(r => r.Long("id")).DefaultIfEmpty().Max(), Counter(old, "shopping_items"));
        var bought = OldRow.All(old, "activity").Where(r => r.Text("stream") == "list" && r.Text("kind") == "bought" && r.TextOrNull("label") == "shopping")
            .OrderBy(r => r.Instant("time"));
        foreach (var r in bought)
        {
            var (name, quantity) = ShoppingText.Parse(r.Text("entity"));
            var reference = "activity:" + r.Text("ref");
            if (name.Length == 0 || !carried.Add(reference))
            {
                continue;
            }
            var at = r.Instant("time");
            yield return new StoredShoppingItem
            {
                Id = ++id, Name = name, Key = TodoMatch.Normalize(name), Quantity = quantity, Added = at, Source = ShoppingSource.History,
                Status = ShoppingStatus.Bought, DoneAt = at, Ref = reference,
            };
        }
    }

    /// <summary>The last id an old AUTOINCREMENT table gave, or 0.</summary>
    private static long Counter(SqliteConnection old, string table)
    {
        if (!OldTable.Has(old, "sqlite_sequence"))
        {
            return 0;
        }
        using var cmd = old.CreateCommand();
        cmd.CommandText = "SELECT seq FROM sqlite_sequence WHERE name = $t";
        cmd.Parameters.AddWithValue("$t", table);
        return cmd.ExecuteScalar() is long seq ? seq : 0;
    }
}

/// <summary><c>shopping_meta</c>: only whether the history was read; where it wasn't, it's read now (<see cref="OldShopping.History"/>).</summary>
internal sealed class OldShoppingMeta() : OldTable("shopping_meta")
{
    public override (int Read, int Added) CopyInto(SqliteConnection old, DataContext db)
    {
        var rows = OldRow.All(old, Name);
        var history = OldShopping.History(old, rows).ToList();
        db.AddRange(history);
        return (rows.Count, history.Count);
    }

    /// <summary>The marker becomes nothing; without it, the history read from the activity log is what's added.</summary>
    public override bool Accounts(int read, int added) => read == 0 || added == 0;
}
