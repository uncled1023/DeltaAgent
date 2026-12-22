using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Delta.Agent;

/// <summary>
/// Days in a brief's items. The model that writes a brief works out how far off a date is badly (a birthday on Mar 16 was
/// "tomorrow, Mar 16's neighbor" on Mar 9), so it never says: it gives each item's day as a date, and writes any day it
/// mentions as a date in braces ("order the gift by {2027-03-10}"), and the code says "today", "tomorrow" or "Tue Mar 16" for
/// each. One item can so speak of several days, each right. If it still says "tomorrow" itself where the item's date doesn't bear
/// it out, it's asked again; nothing it wrote is ever left out. A brief is shown only on the day it's written, so what's
/// worded here stays right for as long as it's seen.
/// </summary>
public static partial class BriefDays
{
    /// <summary>An item as the model wrote it: its day as a date ("2027-03-16", or "") apart from its time or how long it's been.</summary>
    public sealed record Draft(BriefItem Item, string Date);

    /// <summary>What the model wrote: the blurb and its items.</summary>
    public sealed record Written(string Blurb, List<Draft> Items);

    /// <summary>How many times the brief is asked for again when it words days itself.</summary>
    private const int Again = 2;

    /// <summary>
    /// Asks for the brief, again (up to twice) while an item words a day itself that its date doesn't bear out, and words the
    /// days from the dates. The answer with the fewest such items is used, whole. Null when the first couldn't be read.
    /// </summary>
    /// <param name="ask">Asks the model, with the facts (and after the first time, what to put right).</param>
    public static async Task<(string Blurb, List<BriefItem> Items)?> WriteAsync(Func<string, Task<Written?>> ask, string facts, DateOnly today)
    {
        if (await ask(facts) is not { } best)
        {
            return null;
        }
        for (var i = 0; i < Again && best.Items.Where(d => Unsure(d, today)).ToList() is { Count: > 0 } unsure; i++)
        {
            var again = new StringBuilder(facts).Append("\n\nYour answer before this one (its words, not facts) said today, tomorrow or how many days off ")
                .Append("in these items, instead of writing the day as a date in braces. Write the whole brief again with every item, each day in an ")
                .Append("item's title and detail as its date in braces, copied from the facts ({2026-12-08}):\n");
            foreach (var d in unsure)
            {
                again.Append(CultureInfo.InvariantCulture, $"- \"{d.Item.Title}\": {d.Item.Detail} (date \"{d.Date}\", when \"{d.Item.When}\")\n");
            }
            if (await ask(again.ToString()) is { } next && next.Items.Count >= best.Items.Count
                && next.Items.Count(d => Unsure(d, today)) < unsure.Count)
            {
                best = next;
            }
        }
        return (Say(best.Blurb, today), [.. best.Items.Select(d => Settle(d, today))]);
    }

    /// <summary>
    /// Whether an item says itself how far off a day is and its date isn't that day (or it has none to tell by). It may be
    /// right (another day than the item's), so it's a reason to ask again, never to take the words out.
    /// </summary>
    public static bool Unsure(Draft draft, DateOnly today)
    {
        var day = Day(draft);
        return Misfits(draft.Item.Title, day, today) || Misfits(draft.Item.Detail, day, today)
            || (day is null && Misfits(draft.Item.When, day, today));  // with a date, the code words when
    }

    /// <summary>The item as it's kept: when worded from its date, and each date in braces in its text said in words.</summary>
    public static BriefItem Settle(Draft draft, DateOnly today)
    {
        var item = draft.Item with { When = Say(draft.Item.When, today) };
        return item with { Title = Say(item.Title, today), Detail = Say(item.Detail, today), When = When(item, Day(draft), today) };
    }

    /// <summary>
    /// Text with each date in braces said in words: "today", "tomorrow", "yesterday" (without an "on" before it), else "Tue Mar
    /// 16". Braces around anything else are just taken off.
    /// </summary>
    public static string Say(string text, DateOnly today) => BracesRegex().Replace(text, m =>
    {
        var (on, said) = (m.Groups["on"].Value, m.Groups["day"].Value.Trim());
        if (InsightDays.Date(said) is not { } day)
        {
            return on + said;
        }
        var word = InsightDays.Word(day, today);
        if (Math.Abs(day.DayNumber - today.DayNumber) > 1)
        {
            return on + word;
        }
        var before = text[..m.Index].TrimEnd();
        return before.Length == 0 || before[^1] is '.' or '!' or '?' ? word : word.ToLowerInvariant();
    });

    private static DateOnly? Day(Draft draft) =>
        InsightDays.Date(InsightDays.CheckYear(draft.Date, $"{draft.Item.Title} {draft.Item.Detail} {draft.Item.When}"));

    private static string When(BriefItem item, DateOnly? day, DateOnly today)
    {
        if (day is not { } on)
        {
            return item.When;
        }
        if (SinceRegex().IsMatch(item.When))
        {
            return item.When;  // how long it's been, not when it is
        }
        if (TimeRegex().Match(item.When) is { Success: true } time)
        {
            return on == today ? time.Value : $"{InsightDays.Word(on, today)} {time.Value}";
        }
        var word = InsightDays.Word(on, today);
        return item.Category != "owe" ? word
            : on < today ? $"Overdue since {on.ToString("MMM d", CultureInfo.InvariantCulture)}"
            : $"Due {(on.DayNumber - today.DayNumber <= 1 ? word.ToLowerInvariant() : word)}";
    }

    private static bool Misfits(string text, DateOnly? day, DateOnly today) =>
        RelativeRegex().Matches(text).Any(m => day is not { } on || Offset(m) != on.DayNumber - today.DayNumber);

    /// <summary>How many days off a matched word says.</summary>
    private static int Offset(Match m) => m.Groups["days"] is { Success: true } days
        ? int.Parse(days.Value, CultureInfo.InvariantCulture)
        : m.Value.ToLowerInvariant() switch { "tomorrow" => 1, "yesterday" or "last night" => -1, _ => 0 };

    [GeneratedRegex(@"\b(today|tonight|tomorrow|yesterday|last night|this (morning|afternoon|evening)|in (?<days>\d{1,3}) days?)\b", RegexOptions.IgnoreCase)]
    private static partial Regex RelativeRegex();

    [GeneratedRegex(@"^\s*(overdue )?since\b", RegexOptions.IgnoreCase)]
    private static partial Regex SinceRegex();

    [GeneratedRegex(@"\b((by|before|after|until) )?\d{1,2}(:\d{2})?( ?[ap]m)?( ?[–-] ?\d{1,2}(:\d{2})?)? ?[ap]m\b", RegexOptions.IgnoreCase)]
    private static partial Regex TimeRegex();

    /// <summary>A date in braces, with an "on" before it; one cut off at the end of clipped text too.</summary>
    [GeneratedRegex(@"(?<on>\bon )?\{(?<day>[^{}]*)(\}|$)", RegexOptions.IgnoreCase)]
    private static partial Regex BracesRegex();
}
