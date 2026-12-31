using System.Text.Json.Nodes;

namespace Delta.Phone.Assistant;

/// <summary>What the Packages pages say about packages shared at home, from what Delta answers (/api/packages, /api/delivery-shares).</summary>
public static class DeliverySharing
{
    /// <summary>What someone may see of a package, from nothing to most, as it's picked.</summary>
    public static readonly IReadOnlyList<(string Level, string Text)> Levels = [("", "Nothing"), ("coming", "Only that something's coming"), ("details", "What it is too")];

    /// <summary>Where Delta keeps who sees one package (its global id), or all of them (null).</summary>
    public static string Page(string? gid) => gid is null ? "/api/delivery-shares" : $"/api/delivery-shares/{Uri.EscapeDataString(gid)}";

    /// <summary>Who could see it, and what they see now.</summary>
    public static List<(string Id, string Name, string Level)> With(JsonObject? state) =>
        [.. (state?["with"] as JsonArray ?? []).OfType<JsonObject>().Select(p => ((string?)p["id"] ?? "", (string?)p["name"] ?? "", (string?)p["level"] ?? ""))];

    /// <summary>Who sees it from now on: whoever is left at nothing isn't in it.</summary>
    public static JsonObject Request(IEnumerable<(string Person, string Level)> picked) => new()
    {
        ["people"] = new JsonObject(picked.Where(p => p.Level.Length > 0).Select(p => KeyValuePair.Create(p.Person, (JsonNode?)p.Level))),
    };

    /// <summary>What sharing it means, above the choices.</summary>
    public static string About(bool all) => all ? "All the packages in your own email, and those to come. What you picked for one package stays as it is."
        : "What they see follows yours, and stops when you stop it.";

    /// <summary>What to think of, below them.</summary>
    public static string Hint(bool all) => all
        ? "A new package is shared as soon as Delta reads about it. For someone you buy surprises for, pick \"Only that something's coming\": it doesn't give the store or what's in it."
        : "\"Only that something's coming\" gives the carrier and the day, not the store or what's in it. Whoever sees it can say they have it.";

    public static string Button(JsonObject card) => Shared(card) ? "Change who sees it" : "Share at home";

    /// <summary>Whose a package is, or who sees it, on its page; null when there's nothing to say.</summary>
    public static string? Note(JsonObject card) => (string?)card["whose"] is { Length: > 0 } whose
        ? $"{whose} shares this with you.{((string?)card["state"] == "active" && (string?)card["status"] != "delivered" ? " If you have it, say so here: it's marked for them too." : "")}"
        : Shared(card) ? $"{(string?)card["seen"]}." : null;

    private static bool Shared(JsonObject card) => ((string?)card["seen"])?.StartsWith("Shared", StringComparison.Ordinal) == true;
}
