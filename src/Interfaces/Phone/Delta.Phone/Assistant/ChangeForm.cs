using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Delta.Phone.Assistant;

/// <summary>What one request, chat or pass changed in one place (Delta's own database: "", or a workspace's).</summary>
public sealed record ChangePart(string Place, JsonObject Group)
{
    public string Id => (string?)Group["group"] ?? "";

    public DateTimeOffset At => ChangeForm.Instant((string?)Group["at"]);
}

/// <summary>What it changed everywhere: one card on the History screen.</summary>
public sealed record ChangeCard(string Id, DateTimeOffset At, IReadOnlyList<ChangePart> Parts)
{
    /// <summary>Who and when: the same in every part.</summary>
    public JsonObject Said => Parts[0].Group;

    public string Why => Parts.Select(p => (string?)p.Group["why"] ?? "").FirstOrDefault(w => w.Length > 0) ?? "";

    public int More => Parts.Sum(p => (int?)p.Group["more"] ?? 0);

    public IEnumerable<(string Place, JsonObject Change)> Changes => Parts.SelectMany(p => GoalForm.Items(p.Group["changes"]).Select(c => (p.Place, c)));
}

/// <summary>
/// What the History screen works out for itself, apart from drawing: the logs of Delta and each workspace as one, and how a
/// change reads. The same rules as the website's history.js.
/// </summary>
public static class ChangeForm
{
    public static readonly (string Key, string Title)[] By = [("", "Everyone"), ("you", "You"), ("asked", "You asked Delta"), ("delta", "Delta by itself")];

    /// <summary>What a job does, for the ones whose name doesn't say.</summary>
    private static readonly Dictionary<string, string> Jobs = new(StringComparer.OrdinalIgnoreCase)
    {
        ["MailTriage"] = "reading your mail", ["Texts"] = "reading your texts", ["Captures"] = "reading your notes",
        ["Curation"] = "tidying what it remembers", ["Reflection"] = "learning from how things went", ["SelfTuning"] = "tuning itself",
        ["People"] = "learning about people", ["Specialists"] = "one of its desks", ["LoopReview"] = "checking open items",
        ["LoopMerge"] = "joining the same items", ["Upkeep"] = "clearing out old ones", ["LoopQuotes"] = "finding where items came from", ["PlaybookRunner"] = "running a playbook",
        ["ActionDispatcher"] = "doing an action", ["RoutineRunner"] = "running a routine", ["Watchtower"] = "watching for things",
        ["LifeProfile"] = "updating your life profile", ["TopicManager"] = "packing up a conversation", ["DetailIntake"] = "learning your details",
        ["DetailLearner"] = "learning your details", ["CrossRules"] = "matching up workspaces", ["CrossRechecks"] = "matching up workspaces",
        ["TripPlanner"] = "planning a trip", ["CalendarPlans"] = "reading your calendar",
    };

    public static DateTimeOffset Instant(string? iso) =>
        DateTimeOffset.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at : DateTimeOffset.MinValue;

    /// <summary>
    /// How far back a page of answers goes, each place asked for <paramref name="take"/>: where the first of those with more
    /// stops (past that, it may have something in between). Null when none has more.
    /// </summary>
    public static string? Edge(IEnumerable<IReadOnlyList<ChangePart>> pages, int take) =>
        pages.Where(p => p.Count >= take).Select(p => p[^1]).MaxBy(p => p.At) is { } last ? (string?)last.Group["at"] : null;

    /// <summary>One card for each id, newest first; a part given twice (at a page's edge) counts once.</summary>
    public static List<ChangeCard> Cards(IEnumerable<ChangePart> parts, string? edge = null)
    {
        var from = edge is null ? DateTimeOffset.MinValue : Instant(edge);
        return
        [
            .. parts.Where(p => p.At >= from).GroupBy(p => p.Id)
                .Select(g => new ChangeCard(g.Key, g.Max(p => p.At), [.. g.DistinctBy(p => p.Place)])).OrderByDescending(c => c.At),
        ];
    }

    public static string Who(JsonObject group)
    {
        var via = (string?)group["via"] ?? "";
        var device = (string?)group["device"] ?? "";
        var on = device.Length > 0 ? $" ({device})" : "";
        switch ((string?)group["by"])
        {
            case "you":
                var where = via switch
                {
                    "web" => " on the website", "phone" => " on the phone", "desktop" => " on a computer", "room" => " at a shared device", "bridge" => " from the bridge", _ => "",
                };
                return $"You{where}{on}";
            case "asked":
                return "Delta, because you asked";
            case "guest":
                return $"Delta, for a guest{on}";
            default:
                return via.Length == 0 ? "Delta" : $"Delta, {(Jobs.TryGetValue(via, out var doing) ? doing : Words(via))}";
        }
    }

    /// <summary>"Goal changed", "Milestone added", "Message sent".</summary>
    public static string Did(JsonObject change)
    {
        var action = (string?)change["action"];
        var did = change["undoes"] is not null ? "put back"
            : (string?)change["kind"] == "sentMessage" && action == "created" ? ""
            : action switch { "created" => "added", "deleted" => "deleted", "erased" => "erased for good", _ => "changed" };
        return $"{(string?)change["title"]} {did}".Trim();
    }

    /// <summary>The item's name, when it has one (some have only a number).</summary>
    public static string Name(JsonObject change) =>
        (string?)change["name"] is { } name && name != (string?)change["itemId"] ? name : "";

    /// <summary>Whether it can be put back: it wasn't already, and it's a kind that can be.</summary>
    public static bool Undoable(JsonObject change) => (bool?)change["undone"] != true && change["fixed"] is null;

    /// <summary>A field as it reads: "Title: Run a half → Run a spring half"; only the new, or the old, when it was added or deleted.</summary>
    public static string Field(JsonObject field, string? action, DateOnly today)
    {
        var type = (string?)field["type"];
        var (before, after) = (Shown(field["before"], type, today), Shown(field["after"], type, today));
        return $"{(string?)field["field"]}: {(action == "created" ? after : action == "deleted" ? before : $"{before} → {after}")}";
    }

    public static string Shown(JsonNode? value, string? type, DateOnly today)
    {
        switch (value)
        {
            case null:
                return "empty";
            case JsonArray list:
                return list.Count == 0 ? "empty" : string.Join(", ", list.Select(x => x is JsonObject o
                    ? string.Join(" ", o.Select(p => p.Value).OfType<JsonValue>().Select(v => v.ToString())) : x?.ToString() ?? ""));
            case JsonObject o:
                return o.Count == 0 ? "empty" : string.Join(", ", o.Select(p => $"{Words(p.Key)}: {p.Value?.ToString()}"));
        }
        if (type == "yesNo" && value.GetValueKind() is JsonValueKind.True or JsonValueKind.False)
        {
            return value.GetValueKind() == JsonValueKind.True ? "yes" : "no";
        }
        var text = value.ToString();
        if (text.Length == 0)
        {
            return "empty";
        }
        if (type == "date" && GoalForm.Day(JsonValue.Create(text)) is { } day)
        {
            return GoalForm.Words(day, today);
        }
        // A time as booked has no offset, and no zone to move it to.
        if (type == "time" && text.Contains('T') && DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var at))
        {
            return at.ToString("MMM d, yyyy h:mm tt", CultureInfo.CurrentCulture);
        }
        return text;
    }

    /// <summary>"loopReview" as "loop review".</summary>
    private static string Words(string name) =>
        string.Concat(name.Select((c, i) => char.IsUpper(c) ? $"{(i > 0 ? " " : "")}{char.ToLowerInvariant(c)}" : c.ToString()));
}
