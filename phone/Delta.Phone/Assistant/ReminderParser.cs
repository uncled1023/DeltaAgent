using System.Globalization;
using System.Text.RegularExpressions;

namespace Delta.Phone.Assistant;

public sealed record ParsedReminder(string Task, DateTime When);

/// <summary>
/// Turns "remind me to call mom at 5 p.m." / "in 20 minutes take the bread out" /
/// "tomorrow at 9 dentist" into a task and a local time. Deterministic (no LLM)
/// so reminders are reliable; covers the forms speech-to-text produces.
/// Returns null when no time is found.
/// </summary>
public static partial class ReminderParser
{
    private static readonly Dictionary<string, int> Numbers = new(StringComparer.OrdinalIgnoreCase)
    {
        ["a"] = 1, ["an"] = 1, ["one"] = 1, ["two"] = 2, ["three"] = 3, ["four"] = 4, ["five"] = 5,
        ["six"] = 6, ["seven"] = 7, ["eight"] = 8, ["nine"] = 9, ["ten"] = 10, ["eleven"] = 11,
        ["twelve"] = 12, ["fifteen"] = 15, ["twenty"] = 20, ["thirty"] = 30, ["forty"] = 40,
        ["forty five"] = 45, ["forty-five"] = 45, ["sixty"] = 60, ["ninety"] = 90,
    };

    public static ParsedReminder? Parse(string text, DateTime now)
    {
        var s = " " + text.Trim() + " ";
        s = LeadInRegex().Replace(s, " ");
        s = HalfHourRegex().Replace(s, "in 30 minutes");

        // 1) Relative: "in 20 minutes", "in an hour and a half", "in 1 hour 30 minutes".
        var rel = RelativeRegex().Match(s);  // "in half an hour" was normalized to "in 30 minutes" above
        if (rel.Success)
        {
            var amount = ParseNumber(rel.Groups["n"].Value);
            if (amount is null)
            {
                return null;
            }
            var minutes = rel.Groups["unit"].Value.StartsWith('h') ? amount.Value * 60 : amount.Value;
            if (rel.Groups["half"].Success)
            {
                minutes += 30;
            }
            if (rel.Groups["n2"].Success && ParseNumber(rel.Groups["n2"].Value) is { } extra)
            {
                minutes += extra;
            }
            return Build(s.Remove(rel.Index, rel.Length), now.AddMinutes(minutes));
        }

        // 2) Absolute: optional day + optional clock time / part of day.
        DateTime? day = null;
        int? partHour = null;
        var explicitDay = false;

        var dayMatch = DayRegex().Match(s);
        if (dayMatch.Success)
        {
            var d = dayMatch.Value.Trim().ToLowerInvariant();
            if (d.StartsWith("tomorrow"))
            {
                day = now.Date.AddDays(1);
            }
            else if (d is "today" or "tonight" || d.StartsWith("this "))
            {
                day = now.Date;
            }
            else
            {
                var name = d.Replace("on ", string.Empty).Replace("next ", string.Empty).Trim();
                var target = Enum.Parse<DayOfWeek>(name, ignoreCase: true);
                var delta = ((int)target - (int)now.DayOfWeek + 7) % 7;
                day = now.Date.AddDays(delta == 0 ? 7 : delta);
            }
            explicitDay = true;
            if (d.Contains("morning")) partHour = 9;
            else if (d.Contains("afternoon")) partHour = 15;
            else if (d.Contains("evening")) partHour = 19;
            else if (d.Contains("night") || d == "tonight") partHour = 20;
            s = s.Remove(dayMatch.Index, dayMatch.Length).Insert(dayMatch.Index, " ");
        }

        int? hour = null;
        var minute = 0;
        bool? pm = null;

        var noon = NoonRegex().Match(s);
        var clock = ClockRegex().Match(s);
        if (noon.Success)
        {
            hour = noon.Groups["w"].Value.Equals("noon", StringComparison.OrdinalIgnoreCase) ? 12 : 0;
            pm = hour == 12;
            s = s.Remove(noon.Index, noon.Length).Insert(noon.Index, " ");
        }
        else if (clock.Success)
        {
            hour = int.Parse(clock.Groups["h"].Value, CultureInfo.InvariantCulture);
            minute = clock.Groups["m"].Success ? int.Parse(clock.Groups["m"].Value, CultureInfo.InvariantCulture) : 0;
            if (clock.Groups["ampm"].Success)
            {
                pm = clock.Groups["ampm"].Value.StartsWith('p') || clock.Groups["ampm"].Value.StartsWith('P');
            }
            if (hour > 23 || minute > 59)
            {
                return null;
            }
            s = s.Remove(clock.Index, clock.Length).Insert(clock.Index, " ");
        }

        if (hour is null && partHour is null && day is null)
        {
            return null;  // no time information at all
        }

        var baseDay = day ?? now.Date;
        DateTime when;
        if (hour is { } h)
        {
            if (pm == true && h < 12) h += 12;
            if (pm == false && h == 12) h = 0;
            if (pm is null && h is >= 1 and <= 12)
            {
                if (partHour is >= 12)
                {
                    // "this evening at 7", "tomorrow afternoon at 3"
                    if (h < 12) h += 12;
                }
                else if (partHour is null)
                {
                    // Candidates: h o'clock and 12 hours later (12 → noon, then midnight).
                    var first = h == 12 ? 12 : h;
                    var second = h == 12 ? 24 : h + 12;
                    if (baseDay > now.Date)
                    {
                        // A future day ("tomorrow at 9"): daytime reading; 1–6 means afternoon.
                        h = h is >= 1 and <= 6 ? second : first;
                    }
                    else
                    {
                        // Today: the next time that matches; if both passed, tomorrow's first.
                        var t1 = baseDay.AddHours(first).AddMinutes(minute);
                        var t2 = baseDay.AddHours(second).AddMinutes(minute);
                        h = t1 > now ? first : t2 > now ? second : first;
                    }
                }
            }
            when = baseDay.AddHours(h).AddMinutes(minute);
        }
        else
        {
            when = baseDay.AddHours(partHour ?? 9);
        }

        if (when <= now && !explicitDay)
        {
            when = when.AddDays(1);
        }
        if (when <= now)
        {
            return null;  // e.g. "this morning" said in the evening
        }
        return Build(s, when);
    }

    private static ParsedReminder Build(string rest, DateTime when)
    {
        var task = WhitespaceRegex().Replace(rest, " ").Trim();
        task = LeadingFillerRegex().Replace(task, string.Empty);
        task = TrailingFillerRegex().Replace(task, string.Empty).Trim(' ', ',', '.', '!', '?');
        if (task.Length == 0)
        {
            task = "Reminder";
        }
        task = char.ToUpper(task[0], CultureInfo.CurrentCulture) + task[1..];
        return new ParsedReminder(task, when);
    }

    private static int? ParseNumber(string value)
    {
        value = value.Trim();
        if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n))
        {
            return n;
        }
        if (value.StartsWith("half", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        return Numbers.TryGetValue(value, out var w) ? w : null;
    }

    [GeneratedRegex(@"^\s*(please\s+)?(remind me|set a reminder|reminder|remember)(\s+(to|that|about))?\b", RegexOptions.IgnoreCase)]
    private static partial Regex LeadInRegex();

    [GeneratedRegex(@"\b(in|after)\s+(?<n>\d+|an?|one|two|three|four|five|six|seven|eight|nine|ten|eleven|twelve|fifteen|twenty|thirty|forty[ -]five|forty|sixty|ninety)\s+(?<unit>h(?:ou)?rs?|minutes?|mins?)(?:\s+and\s+(?:(?<half>a\s+half)|(?<n2>\d+|fifteen|thirty|forty[ -]five)\s+minutes?)|\s+(?<n2>\d+)\s+minutes?)?\b", RegexOptions.IgnoreCase)]
    private static partial Regex RelativeRegex();

    [GeneratedRegex(@"\bin\s+half\s+an?\s+hour\b", RegexOptions.IgnoreCase)]
    private static partial Regex HalfHourRegex();

    [GeneratedRegex(@"\b(tomorrow(\s+(morning|afternoon|evening|night))?|tonight|today|this\s+(morning|afternoon|evening)|(on\s+|next\s+)?(monday|tuesday|wednesday|thursday|friday|saturday|sunday))\b", RegexOptions.IgnoreCase)]
    private static partial Regex DayRegex();

    [GeneratedRegex(@"\b(at\s+)?(?<w>noon|midnight)\b", RegexOptions.IgnoreCase)]
    private static partial Regex NoonRegex();

    // Needs "at", a colon, or am/pm so plain numbers in the task ("buy 2 eggs") aren't times.
    [GeneratedRegex(@"(\bat\s+(?<h>\d{1,2})(:(?<m>\d{2}))?(\s*(?<ampm>[ap]\.?\s?m\.?))?|\b(?<h>\d{1,2}):(?<m>\d{2})(\s*(?<ampm>[ap]\.?\s?m\.?))?|\b(?<h>\d{1,2})\s*(?<ampm>[ap]\.?\s?m\.?))(?=\W|$)", RegexOptions.IgnoreCase)]
    private static partial Regex ClockRegex();

    [GeneratedRegex(@"^(to|that|about|and)\s+", RegexOptions.IgnoreCase)]
    private static partial Regex LeadingFillerRegex();

    [GeneratedRegex(@"\s+(at|on|in|by)$", RegexOptions.IgnoreCase)]
    private static partial Regex TrailingFillerRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();
}
