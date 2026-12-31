using System.Globalization;
using System.Text.Json.Nodes;

namespace Delta.Phone.Assistant;

/// <summary>What the People pages say about people shared at home, from what Delta answers (/api/people, /api/person-shares).</summary>
public static class PersonSharing
{
    /// <summary>What someone at home may see of a person, from nothing to most, as it's picked.</summary>
    public static readonly IReadOnlyList<(string Level, string Text)> Levels = [("", "Nothing"), ("birthday", "Their birthday"), ("contact", "How to reach them too")];

    /// <summary>Where Delta keeps who sees one person (their global id), or the list of all of them (null).</summary>
    public static string Page(string? gid) => gid is null ? "/api/person-shares" : $"/api/person-shares/{Uri.EscapeDataString(gid)}";

    /// <summary>Who at home could see them, what they see now, and what they're told besides.</summary>
    public static List<(string Id, string Name, string Level, List<string> Facts)> With(JsonObject? state) =>
        [.. Objects(state?["with"]).Select(p => ((string?)p["id"] ?? "", (string?)p["name"] ?? "", (string?)p["level"] ?? "", Texts(p["facts"])))];

    /// <summary>What Delta keeps about them, that could be told too.</summary>
    public static List<string> Facts(JsonObject? state) => [.. Objects(state?["facts"]).Select(f => (string?)f["text"]).OfType<string>()];

    /// <summary>Who sees them from now on: whoever is left at nothing isn't in it.</summary>
    public static JsonObject Request(IEnumerable<(string Person, string Level, IEnumerable<string> Facts)> picked) => new()
    {
        ["people"] = new JsonObject(picked.Where(p => p.Level.Length > 0).Select(p => KeyValuePair.Create(p.Person, (JsonNode?)new JsonObject
        {
            ["level"] = p.Level, ["facts"] = new JsonArray([.. p.Facts.Select(f => (JsonNode)f)]),
        }))),
    };

    /// <summary>What to know before sharing them, below the choices.</summary>
    public static string Hint(JsonObject state) => $"Their birthday comes with their name{((string?)state["relation"] is { Length: > 0 } r ? $" and that they're your {r.Replace('_', ' ')}" : "")}. "
        + "\"How to reach them\" adds phone numbers, email addresses, nicknames, city and work. Your notes on their card, and what Delta only noticed, are never shared.";

    /// <summary>"Shared with Jordan and Sam"; null when nobody else sees them.</summary>
    public static string? Seen(JsonObject? state) => With(state).Where(p => p.Level.Length > 0).Select(p => p.Name).ToList() is { Count: > 0 } names
        ? $"Shared with {(names.Count == 1 ? names[0] : $"{string.Join(", ", names[..^1])} and {names[^1]}")}" : null;

    // ---- several at once -------------------------------------------------------------------------------------------------

    /// <summary>One of the user's people in the list of all of them.</summary>
    /// <param name="Level">What the one it's for sees of them now.</param>
    /// <param name="Shown">Whether they're in sight without a search: they have a birthday, or are shared already.</param>
    public sealed record Listed(string Gid, string Name, string Sub, string Level, bool Shown);

    /// <summary>All of the user's people, as <paramref name="person"/> at home sees them.</summary>
    public static List<Listed> All(JsonObject? state, string person) => [.. Objects(state?["people"]).Select(p =>
    {
        var level = (string?)(p["to"] as JsonObject)?[person] ?? "";
        var birthday = Birthday((string?)p["birthday"]);
        var sub = string.Join(" · ", new[] { ((string?)p["relation"])?.Replace('_', ' '), birthday }.Where(t => t is { Length: > 0 }));
        return new Listed((string?)p["gid"] ?? "", (string?)p["name"] ?? "", sub, level, birthday is not null || level.Length > 0);
    })];

    /// <summary>Those in sight: what's searched for, or without a search those with a birthday and those picked.</summary>
    public static bool InSight(Listed p, string search, string level) => search.Split(' ', StringSplitOptions.RemoveEmptyEntries) is { Length: > 0 } words
        ? words.All(w => $"{p.Name} {p.Sub}".Contains(w, StringComparison.OrdinalIgnoreCase)) : p.Shown || level.Length > 0;

    /// <summary>What changes for one at home, a request for each level; none when nothing does.</summary>
    public static List<JsonObject> Changes(string person, IEnumerable<(Listed Of, string Level)> picked) =>
    [
        .. picked.Where(p => p.Level != p.Of.Level).GroupBy(p => p.Level).OrderBy(g => g.Key, StringComparer.Ordinal).Select(g =>
        {
            var gids = new JsonArray([.. g.Select(p => (JsonNode)p.Of.Gid)]);
            return g.Key.Length == 0 ? new JsonObject { ["person"] = person, ["remove"] = gids } : new JsonObject { ["person"] = person, ["level"] = g.Key, ["add"] = gids };
        }),
    ];

    // ---- what others share with the user ---------------------------------------------------------------------------------

    /// <summary>Everyone the others share: their name, and a line for each thing that's told of them.</summary>
    public static List<(string Name, List<string> Lines)> Theirs(JsonObject? people) => [.. Objects(people?["theirs"]).Select(p =>
        ((string?)p["name"] ?? "", new[]
        {
            string.Join(" · ", new[] { (string?)p["who"], Birthday((string?)p["birthday"]) is { } b ? $"birthday {b}" : null, (string?)p["organization"], (string?)p["city"] }.Where(t => t is { Length: > 0 })),
            string.Join(" · ", Texts(p["phones"]).Concat(Texts(p["emails"]))),
        }.Concat(Texts(p["facts"])).Where(t => t.Length > 0).ToList()))];

    /// <summary>"02-25" as "Feb 25"; null when it isn't a day.</summary>
    public static string? Birthday(string? mmdd) => DateTime.TryParseExact($"2024-{mmdd}", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
        ? d.ToString("MMM d", CultureInfo.InvariantCulture) : null;

    private static IEnumerable<JsonObject> Objects(JsonNode? list) => (list as JsonArray ?? []).OfType<JsonObject>();

    private static List<string> Texts(JsonNode? list) => [.. (list as JsonArray ?? []).Select(t => (string?)t).OfType<string>()];
}
