using System.Text.Json.Nodes;

namespace Delta.Agent.Picture;

/// <summary>One item found by <see cref="ItemSearch"/>: its global id, what it is, and how to show it.</summary>
public sealed record FoundItem(string Gid, string Kind, string Owner, string Title, string Sub, bool Open);

/// <summary>
/// Finding an item in any workspace by its words, for pages that link to one (a goal's links, later a playbook's): over the
/// picture, so every item it finds has a real global id (<see cref="ItemId"/>), whichever workspace holds it. Only what an
/// item's owner lets out in plain is searched: a Sealed workspace's items with no plain content aren't found.
/// </summary>
public static class ItemSearch
{
    /// <summary>The kinds a person links to, when the caller names none.</summary>
    public static readonly IReadOnlyList<string> Linkable = [RecordKinds.Loop, RecordKinds.Note, RecordKinds.Booking, RecordKinds.Person, RecordKinds.Package];

    public const int MaxResults = 40;

    public static void Map(RouteGroupBuilder api) =>
        api.MapGet("/items/search", (string? q, string? kinds, PictureStore picture, ShareStore shares) =>
        {
            var wanted = (kinds ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (wanted.FirstOrDefault(k => !Linkable.Contains(k)) is { } unknown)
            {
                return Results.BadRequest(new { error = $"Items of kind \"{unknown}\" can't be searched." });
            }
            return Results.Ok(new { items = Search(picture, q, wanted.Length > 0 ? wanted : Linkable, except: shares.Copies().ContainsKey) });
        });

    /// <summary>
    /// Items of the given kinds whose title or detail has every word of <paramref name="query"/> (any case); open ones first,
    /// then by title. An empty query lists them all (up to <see cref="MaxResults"/>).
    /// </summary>
    public static List<FoundItem> Search(PictureStore picture, string? query, IEnumerable<string> kinds, int max = MaxResults,
        Func<string, bool>? except = null)
    {
        var words = (query ?? "").ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return [.. kinds.SelectMany(kind => picture.Records(kind))
            .Where(r => !r.Deleted && except?.Invoke(r.Id.ToString()) != true)
            .Select(Describe)
            .OfType<FoundItem>()
            .Where(f => words.All(w => $"{f.Title} {f.Sub}".Contains(w, StringComparison.OrdinalIgnoreCase)))
            .DistinctBy(f => f.Gid)
            .OrderByDescending(f => f.Open)
            .ThenBy(f => f.Title, StringComparer.OrdinalIgnoreCase)
            .Take(max)];
    }

    /// <summary>How an item shows in a list; null when its owner let nothing plain out to show.</summary>
    public static FoundItem? Describe(PictureRecord r)
    {
        if (r.Content is not { } c)
        {
            return null;
        }
        var s = r.Structure;
        var (title, sub, open) = r.Kind switch
        {
            RecordKinds.Loop => (Text(c, "what"), Text(c, "person"), Text(s, "status") is "" or "open"),
            RecordKinds.Note => (Text(c, "title"), Text(c, "summary"), true),
            RecordKinds.Booking when Text(s, "status") == BookingStatus.Removed.Name() => ("", "", false),  // the user took it off their trips
            RecordKinds.Booking => (Text(c, "title"), Join(Text(c, "provider"), Day(Text(s, "start"))),
                Text(s, "status") != BookingStatus.Cancelled.Name() && !Past(Text(s, "end"), Text(s, "start"))),
            RecordKinds.Person => (Text(c, "name"), "", true),
            RecordKinds.Package => (First(Text(c, "items"), Text(c, "store"), Text(c, "tracking")), Join(Text(c, "carrier"), Text(s, "status")),
                Text(s, "delivered").Length == 0),
            _ => ("", "", true),
        };
        return title.Length == 0 ? null : new FoundItem(r.Id.ToString(), r.Kind, r.Owner, Quarantine.Clip(title, 200), Quarantine.Clip(sub, 200), open);
    }

    private static string Text(JsonObject o, string key) => o[key] is JsonValue v && v.TryGetValue<string>(out var text) ? text.Trim() : "";

    private static string First(params string[] texts) => texts.FirstOrDefault(t => t.Length > 0) ?? "";

    private static string Join(params string[] texts) => string.Join(" · ", texts.Where(t => t.Length > 0));

    private static string Day(string iso) => iso.Length >= 10 ? iso[..10] : iso;

    /// <summary>A booking that's over: its end (or start) day is before today.</summary>
    private static bool Past(string end, string start) =>
        DateOnly.TryParse(Day(end.Length > 0 ? end : start), System.Globalization.CultureInfo.InvariantCulture, out var d)
        && d < DateOnly.FromDateTime(DateTime.Today);
}
