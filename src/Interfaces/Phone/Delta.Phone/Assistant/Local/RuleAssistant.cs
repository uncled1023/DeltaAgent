using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Delta.Phone.Assistant.Local;

/// <summary>What the phone answered without Delta. Tools: what it used (for the chat's "checked with").</summary>
public sealed record LocalAnswer(string Text, IReadOnlyList<string> Tools);

/// <summary>
/// The always-there layer for answering without Delta: the common requests recognised by pattern
/// (no model, so it works in the background, instantly, and never misreads a time). Anything it
/// doesn't recognise is left to the on-device models. Reminders use the same parser the watch uses.
/// </summary>
public static partial class RuleAssistant
{
    public static async Task<LocalAnswer?> TryAnswerAsync(string text, LocalTools tools, string userName, DateTime now, CancellationToken ct)
    {
        var s = Clean(text);
        if (s.Length == 0)
        {
            return null;
        }

        // ---- changes ----
        if (RemindRegex().IsMatch(s))
        {
            if (ReminderParser.Parse(s, now) is not { } reminder)
            {
                return new LocalAnswer("I didn't get a time. Try \"remind me to call mom at 5 PM\".", []);
            }
            return await Run("setReminder", new JsonObject
            {
                ["task"] = reminder.Task, ["when"] = reminder.When.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
            });
        }
        if (RememberRegex().Match(s) is { Success: true } remember)
        {
            return await Run("remember", new JsonObject { ["fact"] = ThirdPerson(remember.Groups["fact"].Value, userName) });
        }
        if (NoteRegex().Match(s) is { Success: true } note && note.Groups["note"].Value.Trim().Length > 0)
        {
            return await Run("addToList", new JsonObject { ["list"] = "notes", ["item"] = Capitalize(note.Groups["note"].Value.Trim()) });
        }
        if (AddToListRegex().Match(s) is { Success: true } add)
        {
            return await Run("addToList", new JsonObject { ["list"] = add.Groups["list"].Value, ["item"] = add.Groups["item"].Value.Trim() });
        }
        if (TimerRegex().Match(s) is { Success: true } timer && Minutes(timer) is { } minutes)
        {
            return await Run("setTimer", new JsonObject { ["minutes"] = minutes });
        }
        if (AlarmRegex().Match(s) is { Success: true } alarm && Clock(alarm.Groups["time"].Value, now) is { } at)
        {
            return await Run("setAlarm", new JsonObject
            {
                ["time"] = at.ToString("HH:mm", CultureInfo.InvariantCulture), ["label"] = alarm.Groups["label"].Value.Trim(),
            });
        }

        // ---- looking things up ----
        if (TimeRegex().IsMatch(s))
        {
            return new LocalAnswer($"It's {now.ToString("h:mm tt", CultureInfo.InvariantCulture)}.", []);
        }
        if (DateRegex().IsMatch(s))
        {
            return new LocalAnswer($"It's {now.ToString("dddd, MMMM d", CultureInfo.InvariantCulture)}.", []);
        }
        if (ListRegex().Match(s) is { Success: true } list)
        {
            return Answer(tools.List(list.Groups["list"].Value), "getList");
        }
        if (DayLooksRegex().Match(s) is { Success: true } looks)
        {
            var (start, days) = Span(looks.Groups["when"].Value, now);
            return Answer(tools.Schedule(start, days), "getSchedule");
        }
        if (ScheduleRegex().Match(s) is { Success: true } schedule)
        {
            var (start, days) = Span(s, now);  // the whole sentence: "my week" is in the question part
            return Answer(tools.Schedule(start, days), "getSchedule");
        }
        if (LoopsRegex().Match(s) is { Success: true } loops)
        {
            var direction = loops.Groups["theirs"].Success ? "theirs" : loops.Groups["mine"].Success ? "mine" : null;
            var person = loops.Groups["person"].Success ? loops.Groups["person"].Value.Trim() : null;
            if (person?.ToLowerInvariant() is "people" or "anyone" or "anybody" or "everyone" or "everybody" or "them")
            {
                person = null;
            }
            return Answer(tools.LoopsAnswer(direction, person), "getLoops");
        }
        return null;

        async Task<LocalAnswer> Run(string tool, JsonObject args) => new(await tools.RunAsync(tool, args, ct), [tool]);

        static LocalAnswer Answer(string result, string tool) => new(result, [tool]);
    }

    /// <summary>"my nephew Milo loves Lego" → "Jordan's nephew Milo loves Lego" (Notebook facts are third person).</summary>
    public static string ThirdPerson(string fact, string userName)
    {
        var name = string.IsNullOrWhiteSpace(userName) ? "The user" : userName.Trim();
        var s = fact.Trim().TrimEnd('.', '!');
        s = Regex.Replace(s, @"\bI am\b|\bI'm\b", $"{name} is", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"\bI have\b|\bI've\b", $"{name} has", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"\bI\b", name);
        s = Regex.Replace(s, @"\bmy\b", $"{name}'s", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"\b(me|myself)\b", name, RegexOptions.IgnoreCase);
        return Capitalize(s) + ".";
    }

    /// <summary>A clock time from speech ("7", "7:30", "6:45 am", "noon"): the next one after <paramref name="now"/>.</summary>
    public static TimeOnly? Clock(string value, DateTime now)
    {
        var v = value.Trim().ToLowerInvariant().Replace(".", "");
        if (v is "noon" or "midday")
        {
            return new TimeOnly(12, 0);
        }
        if (v == "midnight")
        {
            return new TimeOnly(0, 0);
        }
        var m = ClockRegex().Match(v);
        if (!m.Success || !int.TryParse(m.Groups["h"].Value, CultureInfo.InvariantCulture, out var h) || h > 23)
        {
            return null;
        }
        var minute = m.Groups["m"].Success ? int.Parse(m.Groups["m"].Value, CultureInfo.InvariantCulture) : 0;
        if (minute > 59)
        {
            return null;
        }
        var ampm = m.Groups["ampm"].Value.Replace(" ", "");
        if (ampm.StartsWith('p') && h < 12) h += 12;
        if (ampm.StartsWith('a') && h == 12) h = 0;
        if (ampm.Length == 0 && h is >= 1 and <= 11)
        {
            // "7" means whichever 7 comes next, as a person would.
            var morning = now.Date.AddHours(h).AddMinutes(minute);
            if (morning <= now && morning.AddHours(12) > now)
            {
                h += 12;
            }
        }
        return new TimeOnly(h, minute);
    }

    private static double? Minutes(Match m)
    {
        var n = Number(m.Groups["n"].Value);
        if (n is null)
        {
            return null;
        }
        var unit = m.Groups["unit"].Value.ToLowerInvariant();
        var minutes = unit.StartsWith('s') ? n.Value / 60 : unit.StartsWith('h') ? n.Value * 60 : n.Value;
        if (m.Groups["half"].Success)
        {
            minutes += unit.StartsWith('h') ? 30 : 0.5;
        }
        return minutes;
    }

    private static double? Number(string value)
    {
        var v = value.Trim().ToLowerInvariant();
        if (double.TryParse(v, CultureInfo.InvariantCulture, out var d))
        {
            return d;
        }
        return v switch
        {
            "a" or "an" or "one" => 1, "two" => 2, "three" => 3, "four" => 4, "five" => 5, "six" => 6, "seven" => 7,
            "eight" => 8, "nine" => 9, "ten" => 10, "fifteen" => 15, "twenty" => 20, "thirty" => 30, "forty" => 40,
            "forty five" or "forty-five" => 45, "sixty" => 60, "ninety" => 90, "half an" or "half a" => 0.5,
            _ => null,
        };
    }

    private static (DateTime Start, int Days) Span(string when, DateTime now)
    {
        var w = when.Trim().ToLowerInvariant();
        if (w.Contains("tomorrow")) return (now.Date.AddDays(1), 1);
        if (w.Contains("weekend"))
        {
            var saturday = now.Date.AddDays(((int)DayOfWeek.Saturday - (int)now.DayOfWeek + 7) % 7);
            return (saturday, 2);
        }
        if (w.Contains("week")) return (now.Date, 7);
        foreach (var day in Enum.GetValues<DayOfWeek>())
        {
            if (w.Contains(day.ToString().ToLowerInvariant()))
            {
                var ahead = ((int)day - (int)now.DayOfWeek + 7) % 7;
                return (now.Date.AddDays(ahead == 0 && w.Contains("next") ? 7 : ahead), 1);
            }
        }
        return (now.Date, 1);
    }

    private static string Clean(string text) => Regex.Replace(text.Trim(), @"^(hey |ok |okay )?delta[,\s]+", "", RegexOptions.IgnoreCase).Trim();

    private static string Capitalize(string s) => s.Length == 0 ? s : char.ToUpper(s[0], CultureInfo.CurrentCulture) + s[1..];

    [GeneratedRegex(@"^\s*(please\s+)?(remind me|set a reminder)\b", RegexOptions.IgnoreCase)]
    private static partial Regex RemindRegex();

    [GeneratedRegex(@"^\s*(please\s+)?remember\s+(that\s+)?(?<fact>.{3,})$", RegexOptions.IgnoreCase)]
    private static partial Regex RememberRegex();

    [GeneratedRegex(@"^\s*(please\s+)?((take|make|add|write)(\s+down)?(\s+a)?\s+note(\s+that|\s+to self)?|note to self|note that|new note)\s*[:,]?\s*(?<note>.*)$", RegexOptions.IgnoreCase)]
    private static partial Regex NoteRegex();

    [GeneratedRegex(@"^\s*(please\s+)?(add|put)\s+(?<item>.+?)\s+(to|on)\s+(my|the)\s+(?<list>shopping|grocery|groceries|notes?|reminders?)(\s+list)?\s*[.!]?$", RegexOptions.IgnoreCase)]
    private static partial Regex AddToListRegex();

    [GeneratedRegex(@"^\s*(please\s+)?((set|start)\s+(a|an|the)?\s*(?<n>\d+(\.\d+)?|an?|one|two|three|four|five|six|seven|eight|nine|ten|fifteen|twenty|thirty|forty[ -]five|forty|sixty|ninety|half an?)\s*[- ]?(?<unit>seconds?|secs?|minutes?|mins?|hours?|hrs?)(?<half>\s+and\s+a\s+half)?\s+timer|(set|start)\s+(a\s+)?timer\s+for\s+(?<n>\d+(\.\d+)?|an?|one|two|three|four|five|six|seven|eight|nine|ten|fifteen|twenty|thirty|forty[ -]five|forty|sixty|ninety|half an?)\s*(?<unit>seconds?|secs?|minutes?|mins?|hours?|hrs?)(?<half>\s+and\s+a\s+half)?|timer\s+(for\s+)?(?<n>\d+(\.\d+)?|an?|one|two|three|four|five|six|seven|eight|nine|ten|fifteen|twenty|thirty|forty[ -]five|forty|sixty|ninety|half an?)\s*(?<unit>seconds?|secs?|minutes?|mins?|hours?|hrs?)(?<half>\s+and\s+a\s+half)?)\s*[.!]?$", RegexOptions.IgnoreCase)]
    private static partial Regex TimerRegex();

    [GeneratedRegex(@"^\s*(please\s+)?((set|make)\s+(an?\s+|my\s+)?alarm\s+(for|at)|wake\s+me(\s+up)?\s+at|alarm\s+(for|at))\s+(?<time>noon|midnight|\d{1,2}(:\d{2})?(\s*[ap]\.?\s?m\.?)?)(\s+(called|labell?ed|for|to)\s+(?<label>.+?))?\s*[.!]?$", RegexOptions.IgnoreCase)]
    private static partial Regex AlarmRegex();

    [GeneratedRegex(@"^(?<h>\d{1,2})(:(?<m>\d{2}))?\s*(?<ampm>[ap]\s?m)?$")]
    private static partial Regex ClockRegex();

    // Every lookup pattern matches the whole sentence: anything it doesn't fully understand ("what do I have
    // going on tomorrow with Sam") goes to the models instead of a half-right answer.
    [GeneratedRegex(@"^\s*(what('s|\s+is)\s+the\s+time|what\s+time\s+is\s+it)(\s+(now|right\s+now))?\s*[?.!]*\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex TimeRegex();

    [GeneratedRegex(@"^\s*(what('s|\s+is)\s+(the\s+date|today'?s\s+date)(\s+today)?|what\s+day\s+is\s+(it|today))\s*[?.!]*\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex DateRegex();

    [GeneratedRegex(@"^\s*(what('s|\s+is)\s+(on\s+)?(my\s+)?(calendar|schedule|agenda|planned|happening|on)|what\s+do\s+i\s+have(\s+(on|going\s+on|planned))?|what('s|\s+is)\s+next|(do\s+i\s+have\s+)?anything\s+(on|planned)|(what('s|\s+does|\s+is)|how('s|\s+does|\s+is))\s+(my\s+day|my\s+week|the\s+week)(\s+look(ing)?(\s+like)?)?)(?<when>\s+(for\s+|on\s+)?(today|tonight|tomorrow|this\s+week(end)?|the\s+weekend|next\s+week|(next\s+|this\s+)?(monday|tuesday|wednesday|thursday|friday|saturday|sunday)))?\s*[?.!]*\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex ScheduleRegex();

    [GeneratedRegex(@"^\s*(what('s|\s+does|\s+is)|how('s|\s+does|\s+is))\s+(?<when>today|tonight|tomorrow|this\s+week(end)?|next\s+week|(this\s+|next\s+)?(monday|tuesday|wednesday|thursday|friday|saturday|sunday))\s+look(ing)?(\s+like)?\s*[?.!]*\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex DayLooksRegex();

    [GeneratedRegex(@"^\s*(what('s|\s+is)\s+on|read(\s+me)?)\s+(my|the)\s+(?<list>shopping|grocery|notes?|reminders?)(\s+list)?\s*[?.!]*\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex ListRegex();

    [GeneratedRegex(@"^\s*((?<mine>what\s+do\s+i\s+owe)(\s+(to\s+)?(?<person>[a-z][a-z'\-]*(\s+[a-z][a-z'\-]*){0,2}))?|(?<theirs>who\s+owes\s+me(\s+anything)?)|(?<theirs>what\s+am\s+i\s+waiting\s+(on|for))(\s+from\s+(?<person>[a-z][a-z'\-]*(\s+[a-z][a-z'\-]*){0,2}))?|(?<theirs>what\s+does)\s+(?<person>[a-z][a-z'\-]*(\s+[a-z][a-z'\-]*){0,2})\s+owe\s+me|(what\s+are\s+)?my\s+(open\s+)?loops)\s*[?.!]*\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex LoopsRegex();
}
