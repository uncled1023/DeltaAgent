using System.Text.Json.Nodes;

namespace Delta.Phone.Assistant;

/// <summary>What the Connectors page says about the user's own calendars shared at home, from what Delta answers (/api/calendar-shares).</summary>
public static class CalendarSharing
{
    /// <summary>What someone may see of a calendar, from nothing to most, as it's picked.</summary>
    private static readonly (string Level, string Text, string Said)[] Levels =
        [("", "Nothing", ""), ("busy", "When you're busy", "busy times"), ("details", "All of it", "all of it"), ("change", "All of it, and may change it", "may change it")];

    /// <summary>Who else at home may see calendars.</summary>
    public static List<(string Id, string Name)> With(JsonObject? sharing) =>
        [.. (sharing?["with"] as JsonArray ?? []).OfType<JsonObject>().Select(p => ((string?)p["id"] ?? "", (string?)p["name"] ?? ""))];

    /// <summary>One workspace's calendars; none when it has none to share (the house's own aren't anyone's to share).</summary>
    public static List<JsonObject> Of(JsonObject? sharing, string workspace) =>
        [.. ((sharing?["workspaces"] as JsonArray ?? []).OfType<JsonObject>().FirstOrDefault(w => (string?)w["workspace"] == workspace)?["calendars"] as JsonArray ?? []).OfType<JsonObject>()];

    /// <summary>What's shared from one workspace, in words.</summary>
    public static string Said(JsonObject? sharing, string workspace)
    {
        var with = With(sharing);
        var shared = Of(sharing, workspace).Select(c => (Name: (string?)c["name"] ?? "", Who: with.Where(p => c["levels"]?[p.Id] is not null)
                .Select(p => $"{p.Name} ({Levels.FirstOrDefault(l => l.Level == (string?)c["levels"]![p.Id]).Said})").ToList()))
            .Where(c => c.Who.Count > 0).Select(c => $"{c.Name} with {Workspaces.And(c.Who)}").ToList();
        return shared.Count > 0
            ? $"{string.Join("; ", shared)}.{((string?)sharing!["problem"] is { Length: > 0 } problem ? $" Not up to date there: {problem}" : "")} Tap to change it"
            : with.Count > 0 ? $"None are shared. Tap to pick what {Workspaces.And([.. with.Select(p => p.Name)])} can see" : "None are shared";
    }

    /// <summary>What can be picked for someone: a calendar that's only read can't be changed by anyone, and one that can't be read now only stopped.</summary>
    public static List<(string Level, string Text)> Choices(JsonObject calendar, string now) =>
        [.. Levels.Where(l => l.Level.Length == 0 || l.Level == now || (bool?)calendar["missing"] != true && (l.Level != "change" || (bool?)calendar["adds"] == true)).Select(l => (l.Level, l.Text))];

    public static string? Hint(JsonObject calendar) => (bool?)calendar["missing"] == true ? "It can't be read right now, so it can only be stopped."
        : (bool?)calendar["edits"] == true ? null
        : (bool?)calendar["adds"] == true ? "\"May change it\" only adds events here: this calendar's can't be moved or removed through Home Assistant."
        : "Read only: nobody can change it from Delta.";

    /// <summary>All that's shared from one workspace from now on. Whoever isn't shown (they may not see calendars now) keeps what they were given.</summary>
    public static JsonObject Request(JsonObject? sharing, string workspace, IReadOnlyDictionary<(string Calendar, string Person), string> picked)
    {
        var calendars = new JsonArray();
        foreach (var c in Of(sharing, workspace))
        {
            var id = (string?)c["id"] ?? "";
            var levels = new JsonObject();
            foreach (var (person, level) in c["levels"] as JsonObject ?? [])
            {
                if (!picked.ContainsKey((id, person)))
                {
                    levels[person] = level?.DeepClone();
                }
            }
            foreach (var ((_, person), level) in picked.Where(p => p.Key.Calendar == id && p.Value.Length > 0))
            {
                levels[person] = level;
            }
            if (levels.Count > 0)
            {
                calendars.Add(new JsonObject { ["id"] = id, ["levels"] = levels });
            }
        }
        return new JsonObject { ["workspace"] = workspace, ["calendars"] = calendars };
    }
}
