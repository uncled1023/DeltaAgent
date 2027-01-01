using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace Delta.Phone.Assistant;

/// <summary>
/// What the Learning screen works out for itself, apart from drawing: the weekly tidying's runs across places, how hard Delta
/// thinks in words, its budget, and the log. The same rules as the website's learning.js.
/// </summary>
public static class LearningForm
{
    public static readonly (string Key, string Title)[] Efforts = [("low", "Quick"), ("medium", "Some thought"), ("high", "Thinks it through")];

    public static readonly (string Key, string Title)[] Models = [("default", "Usual model"), ("strong", "Stronger model")];

    /// <summary>What an entry of the log was about.</summary>
    public static readonly (string Key, string Title)[] Kinds =
    [
        ("suggestion", "Suggestions"), ("insight", "What it noticed"), ("chat", "Answers"), ("loop", "Open to-dos"), ("notification", "Notifications"),
        ("action", "Actions"), ("change", "Changes undone"), ("tool", "Tools that failed"),
    ];

    private static readonly Dictionary<string, string> KindNames = new()
    {
        ["general"] = "Everything else", ["home"] = "The house", ["phone"] = "Your phone", ["memory"] = "What it remembers", ["loops"] = "Open to-dos",
        ["messages"] = "Email and texts", ["trips"] = "Trips and travel", ["travel"] = "Travel times", ["notes"] = "Notes and meetings", ["lists"] = "To-do lists",
        ["shopping"] = "The shopping list", ["places"] = "Reminders at places", ["specialists"] = "The desks",
    };

    private static readonly Dictionary<string, string> Signals = new()
    {
        ["wontDo"] = "Won't do", ["notMine"] = "Not yours", ["undo"] = "Undone", ["notUseful"] = "Not useful", ["autoKept"] = "Kept by itself",
        ["dismiss"] = "Dismissed", ["mute"] = "Muted", ["acted"] = "Used", ["correction"] = "Corrected", ["thumbsUp"] = "Marked right", ["thumbsDown"] = "Marked wrong",
        ["cutoff"] = "Cut off", ["error"] = "Broke", ["softError"] = "Failed", ["none"] = "Not opened", ["untracked"] = "Unknown",
    };

    /// <summary>"cashPlan" as "cash plan".</summary>
    public static string Words(string? name)
    {
        var words = new StringBuilder();
        foreach (var c in name ?? "")
        {
            if (char.IsUpper(c) && words.Length > 0)
            {
                words.Append(' ');
            }
            words.Append(char.ToLowerInvariant(c));
        }
        return words.ToString();
    }

    public static string KindTitle(string? kind) => KindNames.GetValueOrDefault(kind ?? "") ?? ActionForm.Capital(Words(kind));

    // ---- the weekly tidying ----------------------------------------------------------------------------------------

    /// <summary>The runs that did something, across places, newest first.</summary>
    public static List<Placed> Runs(IEnumerable<Placed> places) =>
        [.. ActionForm.All(places, "runs").Where(r => (int?)r.Item["items"] > 0).OrderByDescending(r => ActionForm.Time(r.Item["time"]))];

    /// <summary>How often it found nothing, and when last; null when it always did something.</summary>
    public static string? Quiet(IEnumerable<Placed> places)
    {
        var none = ActionForm.All(places, "runs").Where(r => (int?)r.Item["items"] is null or 0).Select(r => ActionForm.Time(r.Item["time"])).ToList();
        return none.Count == 0 ? null
            : $"It found nothing to tidy {(none.Count == 1 ? "once" : $"{none.Count} times")}, last on {none.Max()?.ToLocalTime().ToString("MMM d", CultureInfo.CurrentCulture)}.";
    }

    /// <summary>When each next tidies by itself; one line when it's the same everywhere.</summary>
    public static List<string> Nexts(IEnumerable<Placed> places)
    {
        var by = places.Where(p => ActionForm.Time(p.Item["next"]) is not null)
            .GroupBy(p => ActionForm.Time(p.Item["next"])!.Value.ToLocalTime().ToString("ddd MMM d, h:mm tt", CultureInfo.CurrentCulture)).ToList();
        return [.. by.Select(g => by.Count > 1 ? $"Next by itself, {string.Join(" and ", g.Select(p => ActionForm.PlaceName(p.Place)))}: {g.Key}." : $"Next by itself: {g.Key}.")];
    }

    public static string About(JsonObject item) => (string?)item["kind"] switch
    {
        "fact" => "About you",
        "note" => (string?)item["whose"] is { Length: > 0 } desk ? $"Told the {desk} desk" : "Told a desk",
        "person" => $"About {(string?)item["whose"] ?? "someone"}",
        _ => "Rules that say the same, as one",
    };

    public static string State(string? state) => state switch
    {
        "setAside" => "Set aside",
        "restored" => "Back in use",
        "waiting" => "Waiting for you",
        "kept" => "You kept it",
        "turnedDown" => "You turned it down",
        "removed" => "You kept it, then deleted it",
        "expired" => "Never answered",
        _ => "Deleted since",
    };

    // ---- the budget ------------------------------------------------------------------------------------------------

    /// <summary>How much of the day's budget is used (0 to 1), and whether learning waits for tomorrow.</summary>
    public static (double Share, bool Paused, string Says) Budget(JsonObject budget)
    {
        var (used, learning, all) = ((long?)budget["used"] ?? 0, (long?)budget["learning"] ?? 0, (long?)budget["all"] ?? 0);
        var says = string.Create(CultureInfo.CurrentCulture, $"{used:N0} of {all:N0} tokens used. ");
        return (all > 0 ? Math.Min(1, (double)used / all) : 1, used >= learning,
            says + (used >= all ? "All of it is paused until midnight." : used >= learning ? "Learning is paused until midnight."
                : string.Create(CultureInfo.CurrentCulture, $"Learning pauses at {learning:N0}.")));
    }

    // ---- how hard it thinks ----------------------------------------------------------------------------------------

    /// <summary>The kinds worth showing first: asked lately, chosen, or stepped up. All of them with <paramref name="all"/>.</summary>
    public static List<JsonObject> Asked(JsonObject routing, bool all) =>
        [.. GoalForm.Items(routing["kinds"]).Where(k => all || (int?)k["turns"] > 0 || (bool?)k["pinned"] == true || (bool?)k["learned"] == true)];

    /// <summary>"Thinks it through · stronger model · 22 answers in 30 days, 6 with trouble".</summary>
    /// <param name="effort">False with a model that can't be told how hard to think (one of the user's own).</param>
    public static string Says(JsonObject kind, bool effort = true)
    {
        var (turns, trouble) = ((int?)kind["turns"] ?? 0, (int?)kind["trouble"] ?? 0);
        return string.Join(" · ", new[]
        {
            effort ? GoalForm.TitleOf(Efforts, (string?)kind["effort"]) : null, (string?)kind["tier"] == "strong" ? "stronger model" : null,
            turns == 0 ? "not asked in 30 days" : $"{turns} answer{(turns == 1 ? "" : "s")} in 30 days, {(trouble == 0 ? "none" : $"{trouble}")} with trouble",
        }.OfType<string>());
    }

    /// <summary>Whose choice it is, when it isn't how Delta starts.</summary>
    public static string? Whose(JsonObject kind) => (bool?)kind["pinned"] == true ? "Your choice" : (bool?)kind["learned"] == true ? "Delta stepped up" : null;

    // ---- the log ---------------------------------------------------------------------------------------------------

    /// <summary>What an entry says: what it was about, then what happened, where and when.</summary>
    public static (string Title, string Sub, string Signal) Entry(Placed entry, bool places)
    {
        var e = entry.Item;
        var (kind, about, detail, signal) = ((string?)e["kind"], (string?)e["about"], (string?)e["detail"], (string?)e["signal"]);
        var kindTitle = GoalForm.TitleOf(Kinds, kind);
        return (about is null ? detail ?? kindTitle : kind == "tool" ? ActionForm.Capital(Words(about)) : about,
            string.Join(" · ", new[]
            {
                kindTitle, about is null ? null : detail, places ? ActionForm.PlaceName(entry.Place) : null,
                ActionForm.Time(e["time"])?.ToLocalTime().ToString("MMM d, h:mm tt", CultureInfo.CurrentCulture),
            }.OfType<string>()),
            Signals.GetValueOrDefault(signal ?? "") ?? ActionForm.Capital(Words(signal)));
    }
}

/// <summary>
/// The log across places, newest first: each place's own is read on only when what's been read of it is used up, so nothing is
/// skipped or shown out of order.
/// </summary>
/// <param name="read">A place's next entries, before an id (null: the newest). One that throws is <see cref="Lost"/>, and asked again next time.</param>
public sealed class LearningLog(IEnumerable<string> places, Func<string, long?, Task<List<JsonObject>>> read, int page = 20)
{
    private sealed class Queue
    {
        public Queue<JsonObject> Waiting { get; } = [];
        public long? Before { get; set; }
        public bool Done { get; set; }
    }

    private readonly Dictionary<string, Queue> _places = places.ToDictionary(p => p, _ => new Queue());

    /// <summary>The places that didn't answer the last time.</summary>
    public IReadOnlyCollection<string> Lost => _lost;

    private readonly HashSet<string> _lost = [];

    public bool More => _places.Values.Any(q => q.Waiting.Count > 0 || !q.Done);

    public async Task<List<Placed>> NextAsync()
    {
        var next = new List<Placed>();
        _lost.Clear();
        while (next.Count < page)
        {
            await Task.WhenAll(_places.Where(p => p.Value is { Done: false, Waiting.Count: 0 } && !_lost.Contains(p.Key)).ToList().Select(async p =>
            {
                List<JsonObject> found;
                try
                {
                    found = await read(p.Key, p.Value.Before);
                }
                catch (Exception)
                {
                    lock (_lost)
                    {
                        _lost.Add(p.Key);
                    }
                    return;
                }
                found.ForEach(p.Value.Waiting.Enqueue);
                p.Value.Before = found.Count > 0 ? (long?)found[^1]["id"] : p.Value.Before;
                p.Value.Done = found.Count < page;
            }));
            var first = _places.Where(p => p.Value.Waiting.Count > 0).OrderByDescending(p => ActionForm.Time(p.Value.Waiting.Peek()["time"])).FirstOrDefault();
            if (first.Value is null)
            {
                break;
            }
            next.Add(new Placed(first.Key, first.Value.Waiting.Dequeue()));
        }
        return next;
    }
}
