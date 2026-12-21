using System.Globalization;
using System.Text.Json.Nodes;

namespace Delta.Phone.Assistant;

/// <summary>
/// What the Goals screens work out for themselves, apart from drawing: which fields of a goal were changed (only those are
/// sent, so a screen that was open doesn't put back what changed meanwhile), and how dates, progress and links read. The same
/// rules as the website's goals.js.
/// </summary>
public static class GoalForm
{
    public static readonly (string Key, string Title)[] Statuses = [("active", "Active"), ("paused", "Paused"), ("completed", "Done"), ("dropped", "Dropped")];

    public static readonly (string Key, string Title)[] Priorities = [("high", "High"), ("normal", "Normal"), ("low", "Low")];

    public static string TitleOf((string Key, string Title)[] choices, string? key) => choices.FirstOrDefault(c => c.Key == key).Title ?? key ?? "";

    /// <summary>The fields that differ from the goal as Delta sent it. A date taken away is "" (null would mean "unchanged").</summary>
    public static JsonObject Changes(JsonObject goal, string title, string why, DateOnly? target, string priority, string status, string notes)
    {
        var changes = new JsonObject();
        void Keep(string key, string now)
        {
            if (now != ((string?)goal[key] ?? ""))
            {
                changes[key] = now;
            }
        }
        Keep("title", title.Trim());
        Keep("why", why.Trim());
        Keep("targetDate", Iso(target));
        Keep("priority", priority);
        Keep("status", status);
        Keep("notes", notes.Trim());
        return changes;
    }

    public static string Iso(DateOnly? day) => day?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "";

    public static DateOnly? Day(JsonNode? node) =>
        DateOnly.TryParseExact((string?)node, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ? day : null;

    /// <summary>"Thu, Dec 10", with the year when it isn't this one.</summary>
    public static string Words(DateOnly day, DateOnly today) =>
        day.ToString(day.Year == today.Year ? "ddd, MMM d" : "MMM d, yyyy", CultureInfo.CurrentCulture);

    /// <summary>How far off a target date is: "today", "in 3 weeks", "2 days ago".</summary>
    public static string HowFar(DateOnly day, DateOnly today)
    {
        var days = day.DayNumber - today.DayNumber;
        if (days == 0)
        {
            return "today";
        }
        var n = Math.Abs(days);
        var span = n < 14 ? $"{n} day{(n == 1 ? "" : "s")}" : n < 60 ? $"{Math.Round(n / 7.0)} weeks" : $"{Math.Round(n / 30.0)} months";
        return days > 0 ? $"in {span}" : $"{span} ago";
    }

    /// <summary>Milestones done, of those that count (a skipped one doesn't).</summary>
    public static (int Done, int Total) Progress(JsonObject goal)
    {
        var all = Items(goal["milestones"]);
        return (all.Count(m => (string?)m["status"] == "done"), all.Count(m => (string?)m["status"] != "skipped"));
    }

    /// <summary>Open ones first, soonest due first; then the finished and skipped ones.</summary>
    public static List<JsonObject> Milestones(JsonObject goal) =>
    [
        .. Items(goal["milestones"])
            .OrderBy(m => (string?)m["status"] == "open" ? 0 : 1)
            .ThenBy(m => Day(m["due"]) ?? DateOnly.MaxValue)
            .ThenBy(m => (long?)m["id"] ?? 0),
    ];

    public static List<JsonObject> Items(JsonNode? list) => [.. (list as JsonArray ?? []).OfType<JsonObject>()];

    /// <summary>Where a linked item opens in the app, by its global id ("hgc:note:9"); null when no screen shows its kind.</summary>
    public static string? LinkOf(string? gid)
    {
        var parts = (gid ?? "").Split(':', 3);
        if (parts is not [var owner, var kind, { Length: > 0 } id])
        {
            return null;
        }
        return kind switch
        {
            "loop" => "delta://loops",
            "note" => $"delta://notes/{Uri.EscapeDataString(id)}/{Uri.EscapeDataString(owner)}",
            "booking" => "delta://trips",
            "person" => "delta://notebook",
            "package" => "delta://packages",
            _ => null,
        };
    }
}
