using System.Globalization;
using System.Text.RegularExpressions;

namespace Delta.Agent;

/// <summary>
/// Days in what Delta noticed. A finding stays on screen for days and is reworded only when its desk looks again, so a
/// "tonight" or "tomorrow" in it is wrong the next day, and a model working out how far off a date is gets it wrong
/// anyway (the review called Thursday's board meeting "tonight" on Wednesday). So a desk names days by date ("Thu Dec 3") and
/// gives its <c>when</c> as a date ("2026-12-03"), and the screens say "Today" or "Tomorrow" from that date when they're shown.
/// </summary>
public static partial class InsightDays
{
    /// <summary>A <c>when</c> that is a plain date ("2026-12-01"), else null ("Thu 3:00 PM", "this month").</summary>
    public static DateOnly? Date(string? when) =>
        DateOnly.TryParseExact(when, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ? day : null;

    /// <summary>A <c>when</c> as the screens show it on <paramref name="today"/>: a date in words, anything else unchanged.</summary>
    public static string? Show(string? when, DateOnly today) => Date(when) is { } day ? Word(day, today) : when;

    /// <summary>"Today", "Tomorrow", "Yesterday", else the day and date ("Tue Dec 8"; with the year when it's another year).</summary>
    public static string Word(DateOnly day, DateOnly today) => (day.DayNumber - today.DayNumber) switch
    {
        0 => "Today",
        1 => "Tomorrow",
        -1 => "Yesterday",
        _ => day.ToString(day.Year == today.Year ? "ddd MMM d" : "MMM d, yyyy", CultureInfo.InvariantCulture),
    };

    /// <summary>
    /// A desk's <c>when</c> with its year checked against the day its own words give: a model writes "Fri May 21" right
    /// (copied from the dossier) and then "2026-05-21" for it, a year off (May 21 is a Friday in 2027). When the text names
    /// the weekday with that month and day, the year a year either side that makes it that weekday wins.
    /// </summary>
    public static string? CheckYear(string? when, string text)
    {
        if (Date(when) is not { } day)
        {
            return when;
        }
        foreach (Match m in WeekdayDateRegex().Matches(text))
        {
            if (!DateTime.TryParseExact($"{m.Groups["month"].Value} {m.Groups["day"].Value}", "MMM d", CultureInfo.InvariantCulture, DateTimeStyles.None, out var named)
                || named.Month != day.Month || named.Day != day.Day)
            {
                continue;
            }
            var weekday = m.Groups["weekday"].Value;
            bool Is(DateOnly d) => d.ToString("ddd", CultureInfo.InvariantCulture).Equals(weekday, StringComparison.OrdinalIgnoreCase);
            if (Is(day))
            {
                return when;
            }
            foreach (var other in new[] { day.AddYears(1), day.AddYears(-1) })
            {
                if (other.Month == day.Month && other.Day == day.Day && Is(other))
                {
                    return other.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                }
            }
        }
        return when;
    }

    [GeneratedRegex(@"\b(?<weekday>Mon|Tue|Wed|Thu|Fri|Sat|Sun)[a-z]*,? (?<month>Jan|Feb|Mar|Apr|May|Jun|Jul|Aug|Sep|Oct|Nov|Dec)[a-z]* (?<day>\d{1,2})\b")]
    private static partial Regex WeekdayDateRegex();

    /// <summary>Whether text names a day by how far it is from now ("tonight's board", "due tomorrow"), not by date.</summary>
    public static bool Relative(string? text) => text is { Length: > 0 } && RelativeRegex().IsMatch(text);

    [GeneratedRegex(@"\b(today|tonight|tomorrow|yesterday|last night|this (morning|afternoon|evening|weekend))('s)?\b", RegexOptions.IgnoreCase)]
    private static partial Regex RelativeRegex();
}
