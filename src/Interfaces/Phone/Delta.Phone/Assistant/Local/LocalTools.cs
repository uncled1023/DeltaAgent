using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Delta.Phone.Assistant.Local;

/// <summary>Things only the phone itself can do (Clock alarms and timers, notifications).</summary>
public interface IPhoneActions
{
    /// <summary>A labelled alarm in the Clock app at the next <paramref name="time"/>.</summary>
    Task SetAlarmAsync(TimeOnly time, string label);

    Task SetTimerAsync(TimeSpan length, string label);

    /// <summary>
    /// Reminds the user at <paramref name="when"/> without Delta or Home Assistant: a labelled
    /// alarm if it's within a day (as Home Assistant's phone_remind does), else a notification
    /// the phone schedules itself. Returns how ("alarm" or "notification").
    /// </summary>
    Task<string> ScheduleReminderAsync(string task, DateTime when);
}

/// <summary>Changes the local tools make; they go through Delta's journal (see DeltaClient.Offline).</summary>
public interface IDeltaChanges
{
    Task<long?> AddFactAsync(string text, long? topicId = null, CancellationToken ct = default);

    Task<long> AddLoopAsync(string direction, string person, string what, string? due = null, CancellationToken ct = default, string? deadline = null);

    Task SetLoopStatusAsync(LoopRef id, string status, CancellationToken ct = default);

    /// <summary>A journal entry with no screen of its own (list items, reminders, exchanges, usage).</summary>
    Task RecordAsync(string kind, JsonObject data, CancellationToken ct = default);
}

/// <param name="Type">JSON schema type: string, integer or number.</param>
public sealed record ToolParam(string Name, string Type, string Description, bool Required);

/// <param name="Action">Changes something (as opposed to looking something up).</param>
public sealed record LocalTool(string Name, string Description, IReadOnlyList<ToolParam> Parameters, bool Action)
{
    /// <summary>The JSON schema of the parameters (Claude's input_schema, LiteRT-LM's OpenAPI parameters).</summary>
    public JsonObject Schema()
    {
        var properties = new JsonObject();
        foreach (var p in Parameters)
        {
            properties[p.Name] = new JsonObject { ["type"] = p.Type, ["description"] = p.Description };
        }
        return new JsonObject
        {
            ["type"] = "object",
            ["properties"] = properties,
            ["required"] = new JsonArray(Parameters.Where(p => p.Required).Select(p => (JsonNode)p.Name).ToArray()),
        };
    }
}

/// <summary>
/// What Delta can still do on the phone without Delta: look things up in the offline snapshot
/// (schedule, lists, Notebook, loops, people, trips) and make changes (lists, Notebook, loops,
/// reminders, alarms, timers) that sync later. Shared by every way the phone answers on its own
/// (Claude called directly, Gemini Nano, Gemma, the rule-based fallback), so each behaves the same.
/// Tool results are short plain text, written so a small model can't misread them.
/// </summary>
public sealed partial class LocalTools(Func<JsonObject?> snapshot, IDeltaChanges changes, IPhoneActions phone, Func<DateTime>? clock = null)
{
    private static readonly string[] Lists = ["notes", "reminders", "shopping"];

    public static readonly IReadOnlyList<LocalTool> All =
    [
        new("getSchedule", "The user's calendar, appointments, plans and trip bookings, by day.",
            [new("startDate", "string", "First day, YYYY-MM-DD (default today)", false),
             new("days", "integer", "Number of days, 1-21 (default 1)", false)], false),
        new("getList", "One of the user's plain lists: notes, reminders or shopping. Not their to-dos (getLoops).",
            [new("list", "string", "notes, reminders or shopping", true)], false),
        new("searchNotebook", "Search what Delta knows about the user (facts) and remembers from earlier conversations.",
            [new("query", "string", "Words to look for", true)], false),
        new("getLoops", "The user's to-dos, their to-do list: things the user owes people (mine) and is waiting on from people (theirs), newest first.",
            [new("direction", "string", "mine or theirs (default both)", false),
             new("person", "string", "Only to-dos with this person (a name)", false)], false),
        new("findPerson", "Look up someone in the user's contacts by name, nickname or relationship (wife, nephew...).",
            [new("query", "string", "A name, nickname or relationship word", true)], false),
        new("getTrips", "Upcoming trips and their bookings (flights, hotels, cars).", [], false),
        new("addToList", "Add an item to one of the user's plain lists: notes, reminders, shopping, or another list saved on the phone (by its name). Not to their to-dos (addLoop).",
            [new("list", "string", "notes, reminders, shopping, or another list's name", true), new("item", "string", "The item text", true)], true),
        new("gotShopping", "Check things off the shopping list as bought (the user says they got them).",
            [new("items", "string", "The items, separated by commas", true)], true),
        new("remember", "Save a lasting fact about the user to Memory. Only when the user asks to remember something.",
            [new("fact", "string", "The fact, in the third person with the user's name", true)], true),
        new("setReminder", "Remind the user to do something at a date and time.",
            [new("task", "string", "What to be reminded about", true), new("when", "string", "Local date and time, YYYY-MM-DD HH:MM", true)], true),
        new("setAlarm", "Set a one-time alarm in the Clock app at the next occurrence of a time.",
            [new("time", "string", "24-hour time, HH:MM", true), new("label", "string", "Optional label", false)], true),
        new("setTimer", "Start a countdown timer in the Clock app.",
            [new("minutes", "number", "Length in minutes (0.5 = 30 seconds)", true), new("label", "string", "Optional label", false)], true),
        new("addLoop", "Add to the user's to-dos: something they have to do (mine) or are waiting on from someone (theirs).",
            [new("direction", "string", "mine or theirs", true), new("person", "string", "Who it involves, if anyone", false),
             new("what", "string", "What it is", true),
             new("due", "string", "Optional: when it's meant to happen, YYYY-MM-DD (\"tonight\", \"on Friday\")", false),
             new("deadline", "string", "Optional: the latest it can be done, YYYY-MM-DD (\"by the 17th\"); a bare \"by Friday\" is a deadline only", false)], true),
        new("closeLoop", "Mark an open to-do done (the user says it's handled).",
            [new("match", "string", "Words from the to-do or the person's name", true)], true),
    ];

    private DateTime Now => clock?.Invoke() ?? DateTime.Now;

    /// <summary>Runs a tool; the result is text for the model. Bad arguments come back as an error sentence, not an exception.</summary>
    public async Task<string> RunAsync(string name, JsonObject args, CancellationToken ct = default)
    {
        try
        {
            return name switch
            {
                "getSchedule" => Schedule(DateArg(args, "startDate") ?? Now.Date, Math.Clamp(IntArg(args, "days") ?? 1, 1, 21)),
                "getList" => List(Str(args, "list")),
                "searchNotebook" => SearchNotebook(Str(args, "query") ?? ""),
                "getLoops" => Loops(Str(args, "direction"), Str(args, "person")),
                "findPerson" => FindPerson(Str(args, "query") ?? ""),
                "getTrips" => Trips(),
                "addToList" => await AddToListAsync(Str(args, "list"), Str(args, "item"), ct),
                "gotShopping" => await GotShoppingAsync(Str(args, "items"), ct),
                "remember" => await RememberAsync(Str(args, "fact"), ct),
                "setReminder" => await ReminderAsync(Str(args, "task"), Str(args, "when"), ct),
                "setAlarm" => await AlarmAsync(Str(args, "time"), Str(args, "label")),
                "setTimer" => await TimerAsync(NumArg(args, "minutes"), Str(args, "label")),
                "addLoop" => await AddLoopAsync(Str(args, "direction"), Str(args, "person"), Str(args, "what"), Str(args, "due"), Str(args, "deadline"), ct),
                "closeLoop" => await CloseLoopAsync(Str(args, "match"), ct),
                _ => $"There's no tool called {name}.",
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return $"That didn't work: {ex.Message}";
        }
    }

    // ---- looking things up ----------------------------------------------------------------

    public string Schedule(DateTime start, int days)
    {
        if (snapshot()?["schedule"]?["days"] is not JsonArray all)
        {
            return "The schedule isn't saved on the phone.";
        }
        var sb = new StringBuilder();
        for (var day = start.Date; day < start.Date.AddDays(days); day = day.AddDays(1))
        {
            var key = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var items = all.FirstOrDefault(d => (string?)d?["date"] == key)?["items"] as JsonArray ?? [];
            sb.Append(DayLabel(day)).Append(": ");
            if (items.Count == 0)
            {
                sb.AppendLine("nothing scheduled.");
                continue;
            }
            sb.AppendLine(string.Join("; ", items.Select(i =>
            {
                var time = (string?)i?["time"] ?? "";
                var end = (string?)i?["end"] is { Length: > 0 } e ? "-" + e : "";
                var where = (string?)i?["location"] is { Length: > 0 } l ? $" at {l}" : "";
                return $"{time}{end} {(string?)i?["title"]}{where}".Trim();
            })) + ".");
        }
        return sb.ToString().Trim();
    }

    private string DayLabel(DateTime day)
    {
        var today = Now.Date;
        var name = day.ToString("dddd MMM d", CultureInfo.InvariantCulture);
        return day == today ? $"Today ({name})" : day == today.AddDays(1) ? $"Tomorrow ({name})" : name;
    }

    public string List(string? list)
    {
        list = ListName(list);
        if (list is null)
        {
            return $"Lists are: {string.Join(", ", ListNames())}.";
        }
        var items = snapshot()?["lists"]?[list] as JsonArray;
        if (items is null)
        {
            return $"The {list} list isn't saved on the phone.";
        }
        if (items.Count == 0)
        {
            return $"The {list} list is empty.";
        }
        return $"The {list} list: " + string.Join("; ", items.Select(i =>
            (string?)i?["summary"] + ((string?)i?["due"] is { Length: > 0 } due ? $" (due {Friendly(due)})" : ""))) + ".";
    }

    /// <summary>Facts and memories by shared words (the phone has no embeddings), best first.</summary>
    public string SearchNotebook(string query)
    {
        var found = Relevant(query, 6);
        return found.Count == 0 ? "Nothing in Memory about that." : string.Join("\n", found);
    }

    /// <summary>Notebook lines most related to <paramref name="text"/> (also used to build the small models' context).</summary>
    public List<string> Relevant(string text, int max)
    {
        var words = Words(text);
        if (words.Count == 0)
        {
            return [];
        }
        var s = snapshot();
        var candidates = new List<(string Line, double Score)>();
        foreach (var f in s?["facts"] as JsonArray ?? [])
        {
            var line = (string?)f?["text"] ?? "";
            candidates.Add(($"Fact: {line}", Score(words, line)));
        }
        foreach (var m in s?["memories"] as JsonArray ?? [])
        {
            var facts = string.Join(" ", (m?["facts"] as JsonArray ?? []).Select(x => (string?)x));
            var open = string.Join(" ", (m?["openItems"] as JsonArray ?? []).Select(x => (string?)x));
            var body = $"{(string?)m?["title"]}: {(string?)m?["summary"]} {facts} {open}".Trim();
            var when = DateTimeOffset.TryParse((string?)m?["started"], out var t) ? t.ToString(" (MMM d)", CultureInfo.InvariantCulture) : "";
            candidates.Add(($"Memory{when}: {body}", Score(words, body) * 0.9));
        }
        return candidates.Where(c => c.Score > 0).OrderByDescending(c => c.Score).Take(max).Select(c => c.Line).ToList();
    }

    private const int MaxLoopsListed = 12;

    /// <summary>Open loops for a model: newest first, optionally one direction and one person, capped so a small model's context holds them.</summary>
    public string Loops(string? direction, string? person = null)
    {
        if (SelectLoops(direction, person) is not { } selected)
        {
            return "To-dos aren't saved on the phone.";
        }
        if (selected.Count == 0)
        {
            return person is { Length: > 0 } ? $"No open to-dos with {person}." : "No open to-dos.";
        }
        var parts = new List<string>();
        foreach (var (dir, label) in new[] { ("mine", "The user owes"), ("theirs", "The user is waiting on") })
        {
            var items = selected.Where(l => (string?)l["direction"] == dir).ToList();
            if (items.Count > 0)
            {
                parts.Add($"{label} ({items.Count}): " + string.Join("; ", items.Take(MaxLoopsListed).Select(Line))
                    + (items.Count > MaxLoopsListed ? $"; and {items.Count - MaxLoopsListed} more." : "."));
            }
        }
        return string.Join("\n", parts);

        static string Line(JsonObject l) =>
            $"{(string?)l["person"]}: {What(l)}" + ((string?)l["due"] is { Length: > 0 } d ? $" (due {d})" : "")
            + ((string?)l["deadline"] is { Length: > 0 } x ? $" (deadline {x})" : "");
    }

    /// <summary>
    /// The same, worded for the user (the rule layer answers with it directly): "You owe Greta two things: …".
    /// Long lists name the newest few and point to the Loops tab.
    /// </summary>
    public string LoopsAnswer(string? direction, string? person)
    {
        if (SelectLoops(direction, person) is not { } selected)
        {
            return "Your to-dos aren't saved on the phone yet.";
        }
        var mine = selected.Where(l => (string?)l["direction"] == "mine").ToList();
        var theirs = selected.Where(l => (string?)l["direction"] == "theirs").ToList();
        var parts = new List<string>();
        if (direction != "theirs")
        {
            parts.Add(Sentence(mine, "You owe", "You don't owe", person));
        }
        if (direction != "mine")
        {
            parts.Add(Sentence(theirs, "You're waiting on", "You're not waiting on", person));
        }
        return string.Join(" ", parts.Where(p => p.Length > 0));

        static string Sentence(List<JsonObject> items, string verb, string none, string? person)
        {
            var named = person is { Length: > 0 } && items.Count > 0 ? (string?)items[0]["person"] ?? person : person;
            if (items.Count == 0)
            {
                return person is { Length: > 0 } ? $"{none} {person} anything." : $"{none} anyone anything.";
            }
            const int Spoken = 3;
            if (person is { Length: > 0 })
            {
                var things = items.Take(Spoken).Select(What).ToList();
                var count = items.Count == 1 ? "one thing" : $"{items.Count} things";
                return $"{verb} {named} {count}: {Join(things)}" + (items.Count > Spoken ? $", and {items.Count - Spoken} more on the To-dos tab." : ".");
            }
            var latest = items.Take(Spoken).Select(l => $"{(string?)l["person"]}: {What(l)}").ToList();
            return $"{verb} {items.Count} {(items.Count == 1 ? "thing" : "things")}. Newest: {string.Join("; ", latest)}"
                + (items.Count > Spoken ? ". The rest are on the To-dos tab." : ".");
        }

        static string Join(List<string> things) =>
            things.Count <= 1 ? string.Concat(things) : string.Join(", ", things[..^1]) + " and " + things[^1];
    }

    /// <summary>Open loops, newest first, filtered by direction and by person (any of the person's words); null if none are saved.</summary>
    private List<JsonObject>? SelectLoops(string? direction, string? person)
    {
        if (snapshot()?["loops"] is not JsonArray loops)
        {
            return null;
        }
        var who = Words(person ?? "");
        return loops.OfType<JsonObject>()
            .Where(l => direction is not ("mine" or "theirs") || (string?)l["direction"] == direction)
            .Where(l => who.Count == 0 || Words((string?)l["person"] ?? "").Overlaps(who))
            .OrderByDescending(l => (string?)l["since"] ?? "", StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>A loop's text as a phrase: no trailing period, and "Reply: …" summaries kept as they are.</summary>
    private static string What(JsonObject l) => ((string?)l["what"] ?? "").Trim().TrimEnd('.');

    public string FindPerson(string query)
    {
        var words = Words(query);
        var people = (snapshot()?["people"] as JsonArray ?? []).OfType<JsonObject>()
            .Select(p => (p, Score: Score(words, $"{(string?)p["name"]} {string.Join(" ", (p["nicknames"] as JsonArray ?? []).Select(n => (string?)n))} {(string?)p["relation"]}")))
            .Where(x => x.Score > 0).OrderByDescending(x => x.Score).Take(3).ToList();
        if (people.Count == 0)
        {
            return "No one by that name or relationship in the contacts saved on the phone.";
        }
        return string.Join("\n", people.Select(x =>
        {
            var p = x.p;
            var bits = new List<string> { (string?)p["name"] ?? "" };
            if ((string?)p["relation"] is { Length: > 0 } r) bits.Add($"the user's {r}");
            if ((string?)p["birthday"] is { Length: > 0 } b) bits.Add($"birthday {b}" + ((int?)p["nextBirthdayDays"] is { } days ? $" (in {days} days)" : ""));
            if ((string?)p["city"] is { Length: > 0 } c) bits.Add($"lives in {c}");
            if ((string?)p["notes"] is { Length: > 0 } n) bits.Add($"notes: {n}");
            return string.Join(", ", bits);
        }));
    }

    public string Trips()
    {
        var trips = snapshot()?["trips"]?["trips"] as JsonArray;
        if (trips is null || trips.Count == 0)
        {
            return "No upcoming trips saved on the phone.";
        }
        return string.Join("\n", trips.Select(t =>
        {
            var bookings = (t?["bookings"] as JsonArray ?? []).Select(b => (string?)b?["title"]).Where(b => b is { Length: > 0 });
            return $"{(string?)t?["destination"]}, {(string?)t?["dates"]}: {string.Join("; ", bookings)}";
        }));
    }

    // ---- changes --------------------------------------------------------------------------

    private async Task<string> AddToListAsync(string? list, string? item, CancellationToken ct)
    {
        list = ListName(list);
        if (list is null || string.IsNullOrWhiteSpace(item))
        {
            return $"Say which list ({string.Join(", ", ListNames())}) and the item.";
        }
        // The shopping list is Delta's own (its Shopping screen shows this right away); the others are Home Assistant's.
        await changes.RecordAsync(list == "shopping" ? "shopping.add" : "todo.add",
            list == "shopping" ? new JsonObject { ["name"] = item.Trim() } : new JsonObject { ["list"] = list, ["item"] = item.Trim() }, ct);
        return $"Added \"{item.Trim()}\" to the {list} list.";
    }

    /// <summary>Checked off the shopping list by name ("got the milk"); Delta finds each one when it syncs.</summary>
    private async Task<string> GotShoppingAsync(string? items, CancellationToken ct)
    {
        var open = (snapshot()?["lists"]?["shopping"] as JsonArray ?? []).Select(i => (string?)i?["summary"] ?? "").Where(s => s.Length > 0).ToList();
        var done = new List<string>();
        var missing = new List<string>();
        foreach (var want in (items ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (open.FirstOrDefault(o => Offline.Overlay.SameThing(o, want)) is { } hit)
            {
                await changes.RecordAsync("shopping.got", new JsonObject { ["name"] = want }, ct);
                open.Remove(hit);
                done.Add(hit);
            }
            else
            {
                missing.Add(want);
            }
        }
        var result = done.Count > 0 ? $"Checked off: {string.Join(", ", done)}." : "";
        if (missing.Count > 0)
        {
            result += $" Not on the shopping list: {string.Join(", ", missing)}.";
        }
        return result.Length > 0 ? result.Trim() : "Say which items.";
    }

    private async Task<string> RememberAsync(string? fact, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(fact))
        {
            return "Nothing to remember.";
        }
        await changes.AddFactAsync(fact.Trim(), ct: ct);
        return $"Saved to Memory: {fact.Trim()}";
    }

    private async Task<string> ReminderAsync(string? task, string? when, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(task) || ParseLocal(when) is not { } at)
        {
            return "Need the task and a time as YYYY-MM-DD HH:MM.";
        }
        if (at <= Now)
        {
            return "That time has already passed.";
        }
        var how = await phone.ScheduleReminderAsync(task.Trim(), at);
        await changes.RecordAsync("reminder.add", new JsonObject
        {
            ["task"] = task.Trim(), ["when"] = at.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture), ["onPhone"] = how,
        }, ct);
        return $"Reminder set ({(how == "alarm" ? "a labelled alarm" : "a notification")}) for {Friendly(at)}: {task.Trim()}.";
    }

    private async Task<string> AlarmAsync(string? time, string? label)
    {
        if (!TimeOnly.TryParseExact(time?.Trim() ?? "", ["H:mm", "HH:mm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var t))
        {
            return "Need the time as HH:MM (24-hour).";
        }
        await phone.SetAlarmAsync(t, label?.Trim() ?? "");
        return $"Alarm set for {t.ToString("h:mm tt", CultureInfo.InvariantCulture)}" + (string.IsNullOrWhiteSpace(label) ? "." : $": {label.Trim()}.");
    }

    private async Task<string> TimerAsync(double? minutes, string? label)
    {
        if (minutes is not { } m || m <= 0 || m > 24 * 60)
        {
            return "Need the length in minutes.";
        }
        var length = TimeSpan.FromMinutes(m);
        await phone.SetTimerAsync(length, label?.Trim() ?? "");
        return $"Timer started for {Length(length)}" + (string.IsNullOrWhiteSpace(label) ? "." : $": {label.Trim()}.");
    }

    private async Task<string> AddLoopAsync(string? direction, string? person, string? what, string? due, string? deadline, CancellationToken ct)
    {
        if (direction is not ("mine" or "theirs") || string.IsNullOrWhiteSpace(what))
        {
            return "Need the direction (mine or theirs) and what it is.";
        }
        await changes.AddLoopAsync(direction, person?.Trim() ?? "", what.Trim(), DateArg(due)?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), ct,
            DateArg(deadline)?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        if (string.IsNullOrWhiteSpace(person))
        {
            return $"Added to your to-dos: {what.Trim()}.";
        }
        return direction == "mine" ? $"Tracking that you owe {person}: {what.Trim()}." : $"Tracking that you're waiting on {person}: {what.Trim()}.";
    }

    private async Task<string> CloseLoopAsync(string? match, CancellationToken ct)
    {
        var words = Words(match ?? "");
        var best = (snapshot()?["loops"] as JsonArray ?? []).OfType<JsonObject>()
            .Select(l => (l, Score: Score(words, $"{(string?)l["person"]} {(string?)l["what"]} {(string?)l["context"]}")))
            .Where(x => x.Score > 0).OrderByDescending(x => x.Score).ToList();
        if (best.Count == 0)
        {
            return "No open to-do matches that.";
        }
        if (best.Count > 1 && best[1].Score >= best[0].Score)
        {
            return "More than one to-do matches: " + string.Join("; ", best.Take(3).Select(x => $"{(string?)x.l["person"]}: {(string?)x.l["what"]}")) + ". Which one?";
        }
        var loop = best[0].l;
        await changes.SetLoopStatusAsync(new LoopRef((long?)loop["id"] ?? 0, (string?)loop["gid"]), "done", ct);
        return $"Marked done: {(string?)loop["person"]}: {(string?)loop["what"]}.";
    }

    // ---- helpers --------------------------------------------------------------------------

    /// <summary>The lists there are: the usual three, and any other saved on the phone.</summary>
    private List<string> ListNames() =>
        [.. new[] { "notes", "reminders", "shopping" }.Concat((snapshot()?["lists"] as JsonObject ?? []).Select(l => l.Key))
            .Distinct(StringComparer.OrdinalIgnoreCase)];

    /// <summary>
    /// A list as the snapshot names it: the usual three by what the user calls them, and any other list saved on the phone by
    /// its name (another workspace's: "errands", "notes (hgc)"), which Delta sends to the workspace that has it.
    /// </summary>
    private string? ListName(string? list) => list?.Trim().ToLowerInvariant() switch
    {
        "notes" or "note" => "notes",
        "reminders" or "reminder" => "reminders",
        "shopping" or "shopping list" or "groceries" or "grocery" or "grocery list" => "shopping",
        { Length: > 0 } name => (snapshot()?["lists"] as JsonObject ?? []).Select(l => l.Key)
            .FirstOrDefault(k => k.Equals(name, StringComparison.OrdinalIgnoreCase) || k.Equals(name + " list", StringComparison.OrdinalIgnoreCase)
                || name.Equals(k + " list", StringComparison.OrdinalIgnoreCase)),
        _ => null,
    };

    private string Friendly(string due) =>
        DateTimeOffset.TryParse(due, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? Friendly(d.LocalDateTime, due.Length > 10) : due;

    public string Friendly(DateTime at, bool withTime = true)
    {
        var day = at.Date == Now.Date ? "today" : at.Date == Now.Date.AddDays(1) ? "tomorrow"
            : at.Date < Now.Date.AddDays(7) && at.Date > Now.Date ? at.ToString("dddd", CultureInfo.InvariantCulture)
            : at.ToString("MMM d", CultureInfo.InvariantCulture);
        return withTime ? $"{day} at {at.ToString("h:mm tt", CultureInfo.InvariantCulture)}" : day;
    }

    private static string Length(TimeSpan t) =>
        t.TotalMinutes < 1 ? $"{(int)t.TotalSeconds} seconds"
        : t.TotalHours >= 1 ? $"{(int)t.TotalHours} h {t.Minutes} min"
        : t.Seconds == 0 ? $"{(int)t.TotalMinutes} minutes" : $"{(int)t.TotalMinutes} min {t.Seconds} s";

    public static DateTime? ParseLocal(string? value) =>
        DateTime.TryParseExact((value ?? "").Trim().Replace('T', ' '), ["yyyy-MM-dd HH:mm", "yyyy-MM-dd H:mm", "yyyy-MM-dd HH:mm:ss"],
            CultureInfo.InvariantCulture, DateTimeStyles.None, out var at) ? at : null;

    private static DateTime? DateArg(JsonObject args, string key) => DateArg(Str(args, key));

    private static DateTime? DateArg(string? value) =>
        DateTime.TryParseExact((value ?? "").Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;

    private static int? IntArg(JsonObject args, string key) => NumArg(args, key) is { } n ? (int)Math.Round(n) : null;

    private static double? NumArg(JsonObject args, string key) => args[key] switch
    {
        JsonValue v when v.TryGetValue<double>(out var d) => d,
        JsonValue v when v.TryGetValue<string>(out var s) && double.TryParse(s, CultureInfo.InvariantCulture, out var d) => d,
        _ => null,
    };

    private static string? Str(JsonObject args, string key) => args[key] switch
    {
        JsonValue v when v.TryGetValue<string>(out var s) => s,
        JsonValue v => v.ToJsonString(),
        _ => null,
    };

    public static HashSet<string> Words(string text) =>
        WordRegex().Matches(text.ToLowerInvariant()).Select(m => Stem(m.Value)).Where(w => w.Length > 2 && !StopWords.Contains(w)).ToHashSet();

    private static double Score(HashSet<string> words, string text)
    {
        if (words.Count == 0)
        {
            return 0;
        }
        var other = Words(text);
        return other.Count == 0 ? 0 : words.Count(other.Contains) / Math.Sqrt(words.Count * (double)Math.Max(other.Count, 4));
    }

    /// <summary>Very light stemming so "birthdays" finds "birthday" and "allergic" finds "allergies".</summary>
    private static string Stem(string w) =>
        w.Length > 5 && w.EndsWith("ies", StringComparison.Ordinal) ? w[..^3] + "y"
        : w.Length > 4 && w.EndsWith('s') && !w.EndsWith("ss", StringComparison.Ordinal) ? w[..^1]
        : w.Length > 6 && w.EndsWith("ing", StringComparison.Ordinal) ? w[..^3]
        : w.Length > 6 && w.EndsWith("ic", StringComparison.Ordinal) ? w[..^2] + "y"
        : w;

    [GeneratedRegex(@"[a-z0-9']+")]
    private static partial Regex WordRegex();

    private static readonly HashSet<string> StopWords =
    [
        "the", "and", "for", "are", "but", "not", "you", "your", "all", "any", "can", "had", "her", "was", "one", "our",
        "out", "has", "have", "him", "his", "how", "its", "may", "new", "now", "see", "two", "who", "did", "get", "got",
        "let", "say", "she", "too", "use", "what", "when", "where", "which", "why", "with", "that", "this", "from",
        "they", "them", "then", "there", "these", "those", "about", "would", "could", "should", "will", "just", "like",
        "want", "need", "tell", "know", "please", "delta", "does", "doing", "into", "my", "me", "is", "it", "do", "i",
    ];
}

/// <summary>Recent conversation turns for a model.</summary>
public static class ConversationHistory
{
    /// <summary>
    /// The recent conversation in the shape the API takes: starting with the user, roles alternating,
    /// ending with Delta (the new question follows). The thread can start mid-exchange or have two user
    /// turns in a row (a brief's placeholder, an unanswered question), which the API would reject.
    /// </summary>
    public static List<(string Role, string Text)> Alternating(IReadOnlyList<(string Role, string Text)> history)
    {
        var turns = new List<(string Role, string Text)>();
        foreach (var (role, text) in history.Where(h => h.Role is "user" or "assistant" && !string.IsNullOrWhiteSpace(h.Text)))
        {
            if (turns.Count == 0 && role != "user")
            {
                continue;
            }
            if (turns.Count > 0 && turns[^1].Role == role)
            {
                turns[^1] = (role, turns[^1].Text + "\n\n" + text);
            }
            else
            {
                turns.Add((role, text));
            }
        }
        if (turns.Count > 0 && turns[^1].Role == "user")
        {
            turns.RemoveAt(turns.Count - 1);
        }
        return turns;
    }
}
