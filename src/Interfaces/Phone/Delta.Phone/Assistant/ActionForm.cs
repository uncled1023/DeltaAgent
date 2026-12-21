using System.Text.Json.Nodes;

namespace Delta.Phone.Assistant;

/// <summary>Something a place sent, and which: Delta itself ("") or a workspace.</summary>
public sealed record Placed(string Place, JsonObject Item);

/// <summary>One thing Delta may do by itself, wherever it's done.</summary>
/// <param name="Tier">How far it may go; null when the places differ.</param>
public sealed record AutonomyRow(string Pattern, string Title, string? Tier, IReadOnlyList<Placed> At)
{
    /// <summary>The places that have learned something about it (it can start over there).</summary>
    public IReadOnlyList<Placed> Used => [.. At.Where(p => (bool?)p.Item["used"] == true)];
}

/// <summary>
/// What the Actions screens work out for themselves, apart from drawing: the order of the queue, one row for the same thing in
/// several places, how a message's minute reads, and what a playbook's form sends. The same rules as the website's actions.js.
/// </summary>
public static class ActionForm
{
    public static readonly (string Key, string Title)[] Tiers =
        [("inform", "Only tell me"), ("stage", "Ask first"), ("actAndNotify", "Do it, then tell me"), ("autonomous", "Just do it")];

    public static readonly string[] Week = ["monday", "tuesday", "wednesday", "thursday", "friday", "saturday", "sunday"];

    public static string TierSays(string? tier) => tier switch
    {
        "inform" => "You hear about it. Nothing is prepared.",
        "stage" => "It's ready, and waits for your tap.",
        "actAndNotify" => "It's done, and you get a notification.",
        "autonomous" => "It's done quietly. You can see it here.",
        _ => "",
    };

    public static string StatusOf(string? status) => status switch
    {
        "executed" => "Done", "undone" => "Undone", "dismissed" => "Not done", "expired" => "Expired",
        "sent" => "Sent", "cancelled" => "Stopped", "failed" => "Failed", "unsure" => "May have been sent", _ => status ?? "",
    };

    public static string PlaceName(string place) => place.Length == 0 ? "Delta itself" : Workspaces.Name(place);

    /// <summary>A list each place sent, as one.</summary>
    public static List<Placed> All(IEnumerable<Placed> places, string list) =>
        [.. places.SelectMany(p => GoalForm.Items(p.Item[list]).Select(i => new Placed(p.Place, i)))];

    public static DateTimeOffset? Time(JsonNode? node) => DateTimeOffset.TryParse((string?)node, System.Globalization.CultureInfo.InvariantCulture, out var at) ? at : null;

    public static bool Going(JsonObject action) => (string?)action["status"] == "pendingSend";

    /// <summary>What's about to go first, soonest first; then what waits, newest first.</summary>
    public static List<Placed> Queue(IEnumerable<Placed> places) =>
    [
        .. All(places, "active").OrderBy(a => Going(a.Item) ? 0 : 1)
            .ThenBy(a => Going(a.Item) ? Time(a.Item["executeAt"]) : DateTimeOffset.MaxValue)
            .ThenByDescending(a => Time(a.Item["created"])),
    ];

    /// <summary>What was decided lately, newest first.</summary>
    public static List<Placed> Lately(IEnumerable<Placed> places) =>
        [.. All(places, "recent").OrderByDescending(a => Time(a.Item["decidedAt"]) ?? Time(a.Item["created"])).Take(40)];

    /// <summary>How long a message has before it goes.</summary>
    public static string Countdown(DateTimeOffset goes, DateTimeOffset now) =>
        Math.Ceiling((goes - now).TotalSeconds) is > 0 and var left ? $"Goes in {left} s" : "Going now…";

    /// <summary>One row for each thing: those that have come up first, then by name.</summary>
    public static List<AutonomyRow> Autonomy(IEnumerable<Placed> places) =>
    [
        .. All(places, "autonomy").GroupBy(p => (string?)p.Item["pattern"] ?? "").Select(g =>
            {
                var tiers = g.Select(p => (string?)p.Item["tier"]).Distinct().ToList();
                var named = g.FirstOrDefault(p => (bool?)p.Item["used"] == true) ?? g.First();
                return new AutonomyRow(g.Key, (string?)named.Item["title"] ?? g.Key, tiers.Count == 1 ? tiers[0] : null, [.. g]);
            })
            .OrderByDescending(r => r.Used.Count > 0).ThenBy(r => r.Title, StringComparer.CurrentCulture),
    ];

    /// <summary>What a row says under its name: how far, and how it's gone.</summary>
    public static string Says(AutonomyRow row)
    {
        var approvals = row.At.Max(p => (int?)p.Item["approvals"] ?? 0);
        var undos = row.At.Sum(p => (int?)p.Item["undos"] ?? 0);
        return string.Join(" · ", new[]
        {
            row.Tier is { } tier ? TierSays(tier) : string.Join(" · ", row.At.Select(p => $"{PlaceName(p.Place)}: {GoalForm.TitleOf(Tiers, (string?)p.Item["tier"])}")),
            approvals > 0 ? $"approved {approvals} in a row" : null,
            undos > 0 ? $"undone {(undos == 1 ? "once" : $"{undos} times")}" : null,
        }.OfType<string>());
    }

    /// <summary>
    /// A field's value as the form shows it: what's there. What the server says it starts as is for a new one (no
    /// <paramref name="given"/>): something left empty in one that's kept stays empty.
    /// </summary>
    public static string Value(JsonObject field, JsonObject? given) =>
        given is null ? (string?)field["default"] ?? "" : given[(string?)field["name"] ?? ""] is JsonValue v ? v.ToString() : "";

    /// <summary>What a trigger or a step takes, from the form; whatever else was there is kept.</summary>
    public static JsonObject Filled(JsonObject? given, IEnumerable<(string Name, string Value)> typed)
    {
        var all = given?.DeepClone() as JsonObject ?? [];
        foreach (var (name, value) in typed)
        {
            all[name] = value.Trim();
        }
        return all;
    }

    /// <summary>The days a playbook keeps to, as days ("weekdays" and "weekends", as the chat may have made it, are theirs).</summary>
    public static List<string> Days(JsonNode? days) =>
    [
        .. (days as JsonArray ?? []).Select(d => ((string?)d ?? "").ToLowerInvariant()).SelectMany(d => d switch
        {
            "weekdays" => Week[..5], "weekends" => Week[5..], "daily" => Week, _ => [d],
        }).Where(Week.Contains).Distinct().OrderBy(d => Array.IndexOf(Week, d)),
    ];

    public static string Capital(string s) => s.Length > 0 ? char.ToUpperInvariant(s[0]) + s[1..] : s;
}
