using System.Globalization;
using System.Text.Json.Nodes;

namespace Delta.Phone;

/// <summary>
/// Brings a Today answer (Delta's /api/today) up to the phone's clock. Delta words it for the moment it's asked ("Good
/// night", "Tomorrow", "in 20 min", "Due tomorrow"), and the app and the widget can show a copy hours later: Delta
/// unreachable, or the widget drawing between fetches. Without this, last night's copy said "Good night" at 9 AM, kept
/// "Tomorrow" on what's now today, and showed last night's wrap-up as today's brief.
/// </summary>
/// <remarks>
/// It works from the absolute times Delta includes (each event's start and end, each forecast hour, a loop's due date, a
/// trip's dates, the brief's day). The same rules as Delta's TodaySummary: words for an answer that is current come
/// out unchanged. An answer from a Delta too old to send those times keeps its words, except the greeting and date.
/// </remarks>
public static class TodayAging
{
    /// <summary>A copy of <paramref name="today"/> worded for <paramref name="now"/> (the phone's local time).</summary>
    public static JsonObject At(JsonObject today, DateTime now)
    {
        var t = (JsonObject)today.DeepClone();
        var date = now.Date;
        var dateText = now.ToString("dddd, MMMM d", CultureInfo.InvariantCulture);
        var newDay = (string?)t["date"] is { } was && was != dateText;

        // The header: date and greeting by the clock now; a birthday greeting only on that day.
        t["date"] = dateText;
        if (newDay || (bool?)t["birthday"] != true)
        {
            t["greeting"] = now.Hour switch { < 5 => "Good night", < 12 => "Good morning", < 17 => "Good afternoon", _ => "Good evening" };
            t.Remove("birthday");
        }

        if (t["weather"] is JsonObject weather)
        {
            // Hours already gone come off the forecast; yesterday's high and low aren't today's.
            if (weather["hourly"] is JsonArray hourly)
            {
                var left = hourly.OfType<JsonObject>().Where(h => Instant(h["at"]) is not { } at || at > now).Select(h => h.DeepClone()).ToArray();
                weather["hourly"] = new JsonArray(left);
            }
            if (newDay)
            {
                weather.Remove("high");
                weather.Remove("low");
            }
        }

        if (t["events"] is JsonArray events)
        {
            var kept = new JsonArray();
            foreach (var e in events.OfType<JsonObject>())
            {
                if (Instant(e["start"]) is not { } start)
                {
                    kept.Add(e.DeepClone());  // no times to work from: as Delta said it
                    continue;
                }
                var allDay = (bool?)e["allDay"] == true;
                var end = Instant(e["endsAt"]) ?? (allDay ? start.Date.AddDays(1) : start.AddHours(1));
                if (end <= now)
                {
                    continue;  // over
                }
                var item = (JsonObject)e.DeepClone();
                item["day"] = start.Date <= date ? "Today" : start.Date == date.AddDays(1) ? "Tomorrow" : start.ToString("dddd", CultureInfo.InvariantCulture);
                var until = start - now;
                item["relative"] = allDay ? "" : until <= TimeSpan.Zero ? "Now"
                    : until < TimeSpan.FromHours(1) ? $"in {until.Minutes} min"
                    : until < TimeSpan.FromHours(12) ? $"in {(int)until.TotalHours}h {until.Minutes}m"
                    : "";
                kept.Add(item);
            }
            t["events"] = kept;
        }

        foreach (var n in (t["needsYou"] as JsonArray ?? []).OfType<JsonObject>())
        {
            if (Day(n["due"]) is { } due)
            {
                // Its day passed since Delta wrote this: a later deadline takes over (it rolls on, not overdue yet).
                var word = "Due";
                if (due < date && Day(n["deadline"]) is { } deadline && deadline >= date)
                {
                    (due, word) = (deadline, "Deadline");
                }
                else if (Day(n["deadline"]) is { } same && same == due)
                {
                    word = "Deadline";
                }
                var overdue = due < date;
                n["note"] = overdue ? $"Overdue since {due.ToString("MMM d", CultureInfo.InvariantCulture)}"
                    : due == date ? $"{word} today" : due == date.AddDays(1) ? $"{word} tomorrow" : $"{word} {due.ToString("ddd MMM d", CultureInfo.InvariantCulture)}";
                n["urgent"] = overdue;
            }
        }

        // What Delta noticed: a dated chip ("Tomorrow") from its date.
        foreach (var n in (t["noticed"] as JsonArray ?? []).OfType<JsonObject>())
        {
            if (Day(n["whenDate"]) is { } on)
            {
                n["when"] = (on - date).Days switch
                {
                    0 => "Today",
                    1 => "Tomorrow",
                    -1 => "Yesterday",
                    _ => on.ToString(on.Year == date.Year ? "ddd MMM d" : "MMM d, yyyy", CultureInfo.InvariantCulture),
                };
            }
        }

        if (t["trip"] is JsonObject trip)
        {
            if (Day(trip["endDate"]) is { } tripEnd && tripEnd < date)
            {
                t["trip"] = null;  // it's over
            }
            else if (Day(trip["startDate"]) is { } tripStart)
            {
                var days = (tripStart - date).Days;
                trip["when"] = days <= 0 ? "Now" : days == 1 ? "Tomorrow" : $"In {days} days";
            }
        }

        // How you recovered is that day's.
        if (t["wellness"] is JsonObject wellness && Day(wellness["day"]) != date)
        {
            t["wellness"] = null;
        }

        // The brief is today's: last night's wrap-up isn't this morning's brief.
        if (t["brief"] is JsonObject brief && (Day(brief["date"]) ?? (Instant(t["at"])?.Date)) is { } briefDay && briefDay != date)
        {
            t["brief"] = null;
        }
        return t;
    }

    /// <summary>An instant Delta sent ("2026-11-30T16:00:00-07:00"), in the phone's local time.</summary>
    private static DateTime? Instant(JsonNode? node) =>
        (string?)node is { Length: > 0 } text && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var at)
            ? at.ToLocalTime().DateTime
            : null;

    /// <summary>A day Delta sent ("2026-11-30").</summary>
    private static DateTime? Day(JsonNode? node) =>
        (string?)node is { Length: > 0 } text && DateTime.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
            ? day
            : null;
}
