using System.Text.Json.Nodes;

namespace Delta.Phone.Assistant;

/// <summary>What the Trips pages say about trips and plans shared at home, from what Delta answers (/api/trips, /api/trip-shares).</summary>
public static class TripSharing
{
    /// <summary>What someone may see of a trip, from nothing to most, as it's picked.</summary>
    public static readonly IReadOnlyList<(string Level, string Text)> Levels =
        [("", "Nothing"), ("plan", "What, when and where"), ("details", "All of it, with confirmation numbers"), ("change", "All of it, and may change it")];

    /// <summary>Who could see it, and what they see now.</summary>
    public static List<(string Id, string Name, string Level, bool Going)> With(JsonObject? state) =>
        [.. (state?["with"] as JsonArray ?? []).OfType<JsonObject>().Select(p => ((string?)p["id"] ?? "", (string?)p["name"] ?? "", (string?)p["level"] ?? "", (bool?)p["going"] == true))];

    /// <summary>What sharing it means, above the choices.</summary>
    public static string About(JsonObject state)
    {
        var bookings = (int?)state["bookings"] ?? 0;
        var others = (int?)state["others"] ?? 0;
        return (bool?)state["trip"] == true
            ? $"{(bookings == 1 ? "Your one booking" : $"All {bookings} of your bookings")} on it, and what you add to it later. What they see follows yours, and stops when you stop it."
                + (others == 0 ? "" : others == 1 ? " One booking on it isn't yours to share from here, and stays as it is." : $" {others} bookings on it aren't yours to share from here, and stay as they are.")
            : "What they see follows yours, and stops when you stop it.";
    }

    public static string Button(JsonObject item) => ((string?)item["seen"])?.StartsWith("Shared", StringComparison.Ordinal) == true ? "Change who sees it" : "Share at home";

    /// <summary>Who sees it from now on: whoever is left at nothing isn't in it.</summary>
    public static JsonObject Request(IEnumerable<(string Person, string Level, bool Going)> picked) => new()
    {
        ["people"] = new JsonObject(picked.Where(p => p.Level.Length > 0).Select(p => KeyValuePair.Create(p.Person, (JsonNode?)new JsonObject { ["level"] = p.Level, ["going"] = p.Going }))),
    };

    /// <summary>What others at home share that the user isn't going on, by whose it is.</summary>
    public static List<(string Whose, List<JsonObject> Trips)> Theirs(JsonObject? list) =>
        [.. (list?["theirs"] as JsonArray ?? []).OfType<JsonObject>().GroupBy(t => (string?)t["whose"] ?? "").Select(g => (g.Key, g.ToList()))];

    /// <summary>Whose a booking is, or who sees it: "Robin's", "Shared with Robin"; "" when there's nothing to say.</summary>
    public static string Of(JsonObject b) => (string?)b["whose"] is { Length: > 0 } whose ? $"{whose}'s" : (string?)b["seen"] ?? "";
}
