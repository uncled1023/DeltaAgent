namespace Delta.Agent;

/// <summary>A group on the shopping screen: a store the user named, or a kind of store.</summary>
/// <param name="Key">"store:costco", or a kind of store by name ("grocery", "hardware"…), or "other".</param>
public sealed record ShoppingGroup(string Key, string Title, string Kind, IReadOnlyList<ShoppingItem> Items);

/// <summary>
/// The list in groups, worked out here so the app, the website and chat say the same thing: items pinned to a store ("from
/// Costco") under that store first, then the rest by the kind of store that sells them (the tags the store nudges already
/// use), most specific kind first (grocery before big-box: you're likelier to be at a grocery store for cheese than at
/// Target), and anything not tagged yet under Other.
/// </summary>
public static class ShoppingView
{
    /// <summary>Kinds of store in the order an item is placed: the first one that sells it.</summary>
    public static readonly PlaceKind[] KindOrder =
    [
        PlaceKind.Grocery, PlaceKind.Pharmacy, PlaceKind.Hardware, PlaceKind.Pet, PlaceKind.Garden, PlaceKind.Craft, PlaceKind.Office,
        PlaceKind.Electronics, PlaceKind.Sports, PlaceKind.Toys, PlaceKind.Books, PlaceKind.General,
    ];

    /// <summary>A group's title: the kind of store, or "Other" for what isn't tagged yet (none).</summary>
    public static string KindTitle(PlaceKind? kind) => kind switch
    {
        PlaceKind.Grocery => "Grocery",
        PlaceKind.General => "Target, Walmart, Costco…",
        PlaceKind.Hardware => "Hardware store",
        PlaceKind.Pharmacy => "Pharmacy",
        PlaceKind.Pet => "Pet store",
        PlaceKind.Electronics => "Electronics",
        PlaceKind.Sports => "Sporting goods",
        PlaceKind.Toys => "Toy store",
        PlaceKind.Books => "Bookstore",
        PlaceKind.Garden => "Garden center",
        PlaceKind.Craft => "Craft store",
        PlaceKind.Office => "Office supplies",
        _ => "Other",
    };

    /// <summary>The kind an item goes under: the first of <see cref="KindOrder"/> that sells it, or none (Other).</summary>
    public static PlaceKind? PrimaryKind(IReadOnlyCollection<PlaceKind>? kinds) =>
        kinds is { Count: > 0 } ? KindOrder.Cast<PlaceKind?>().FirstOrDefault(k => kinds.Contains(k!.Value)) : null;

    /// <param name="kindsOf">The kinds of store that sell an item, by its name (lower case); missing = not tagged yet.</param>
    public static List<ShoppingGroup> Group(IReadOnlyList<ShoppingItem> items, IReadOnlyDictionary<string, List<PlaceKind>> kindsOf)
    {
        var groups = new List<ShoppingGroup>();
        foreach (var store in items.Where(i => i.Store.Length > 0).GroupBy(i => i.Store.ToLowerInvariant()).OrderBy(g => g.First().Store))
        {
            groups.Add(new ShoppingGroup($"store:{store.Key}", store.First().Store, "store", [.. store]));
        }
        var byKind = items.Where(i => i.Store.Length == 0)
            .GroupBy(i => PrimaryKind(kindsOf.GetValueOrDefault(i.Name.ToLowerInvariant())))
            .OrderBy(g => g.Key is { } kind ? Array.IndexOf(KindOrder, kind) : int.MaxValue);
        foreach (var kind in byKind)
        {
            var name = kind.Key?.Name() ?? "other";
            groups.Add(new ShoppingGroup(name, KindTitle(kind.Key), name, [.. kind]));
        }
        return groups;
    }

    /// <summary>The list as text for chat: each group, then what's about due again.</summary>
    public static string Describe(IReadOnlyList<ShoppingGroup> groups, IReadOnlyList<BuyAgainIdea> again)
    {
        var lines = new List<string>();
        if (groups.Count == 0)
        {
            lines.Add("The shopping list is empty.");
        }
        foreach (var g in groups)
        {
            lines.Add($"{g.Title}: " + string.Join(", ", g.Items.Select(i => i.Note.Length > 0 ? $"{i.Text} [{i.Note}]" : i.Text)));
        }
        if (again.Count > 0)
        {
            lines.Add("Usually bought by now (not on the list; suggest, don't add): " +
                string.Join(", ", again.Select(a => $"{a.Name} (about every {a.EveryDays} days, last {a.DaysSince} days ago)")));
        }
        return string.Join("\n", lines);
    }
}
