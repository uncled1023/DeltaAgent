using System.Text.Json.Nodes;

namespace Delta.Phone.Assistant;

/// <summary>What the Goals pages say about goals shared at home, from what Delta answers (/api/goals, /api/goal-shares).</summary>
public static class GoalSharing
{
    /// <summary>What someone at home may do with a goal, from nothing to most, as it's picked.</summary>
    public static readonly IReadOnlyList<(string Level, string Text)> Levels = [("", "Nothing"), ("see", "See it"), ("together", "Work on it too")];

    public const string Hint = "They see its title, date and milestones. \"Work on it too\" lets them mark milestones done and add some. "
        + "Why it matters, your notes and what's linked to it are never shared.";

    /// <summary>Who at home could see it, and what they may do now.</summary>
    public static List<(string Id, string Name, string Level)> With(JsonObject? state) =>
        [.. GoalForm.Items(state?["with"]).Select(p => ((string?)p["id"] ?? "", (string?)p["name"] ?? "", (string?)p["level"] ?? ""))];

    /// <summary>Who sees it from now on: whoever is left at nothing isn't in it.</summary>
    public static JsonObject Request(IEnumerable<(string Person, string Level)> picked) => new()
    {
        ["people"] = new JsonObject(picked.Where(p => p.Level.Length > 0).Select(p => KeyValuePair.Create(p.Person, (JsonNode?)p.Level))),
    };

    /// <summary>"Shared with Jordan" for one of the user's own goals; null when nobody else sees it, or from an older Delta.</summary>
    public static string? Seen(JsonObject goals, long id) => (string?)(goals["seen"] as JsonObject)?[$"{id}"];

    /// <summary>The goals others at home share with the user.</summary>
    public static List<JsonObject> Theirs(JsonObject goals) => GoalForm.Items(goals["theirs"]);

    /// <summary>Whether the user may mark its milestones and add to them.</summary>
    public static bool Together(JsonObject goal) => (bool?)goal["together"] == true;

    /// <summary>"Robin's goal · by Thu, Dec 10 · paused".</summary>
    public static string About(JsonObject goal, DateOnly today) => string.Join(" · ", new[]
    {
        $"{(string?)goal["whose"]}'s goal", GoalForm.Day(goal["targetDate"]) is { } by ? $"by {GoalForm.Words(by, today)}" : null,
        (string?)goal["status"] switch { "paused" => "paused", "completed" => "done", _ => null },
    }.OfType<string>());

    /// <summary>Its milestones: open ones first, soonest due first.</summary>
    public static List<JsonObject> Steps(JsonObject goal) =>
        [.. GoalForm.Items(goal["steps"]).OrderBy(s => (string?)s["status"] == "open" ? 0 : 1).ThenBy(s => GoalForm.Day(s["due"]) ?? DateOnly.MaxValue)];

    /// <summary>A milestone of someone else's goal done, or not done after all.</summary>
    public static JsonObject Mark(JsonObject goal, JsonObject step) =>
        new() { ["gid"] = (string?)goal["gid"], ["step"] = (string?)step["key"], ["done"] = (string?)step["status"] != "done" };

    /// <summary>A new milestone on someone else's goal.</summary>
    public static JsonObject Add(JsonObject goal, string title) => new() { ["gid"] = (string?)goal["gid"], ["title"] = title.Trim() };
}
