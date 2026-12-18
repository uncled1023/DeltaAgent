using System.Globalization;
using Delta.Agent.Data;
using Microsoft.EntityFrameworkCore;

namespace Delta.Agent;

/// <summary>The numbers behind a pattern (whichever apply).</summary>
/// <param name="Day">Monthly: the day of the month.</param>
/// <param name="Weekday">Weekly: the day of the week.</param>
/// <param name="Weekdays">Monday to Friday.</param>
/// <param name="Daily">Most days.</param>
/// <param name="Minutes">The usual time of day, in minutes after midnight.</param>
/// <param name="EveryDays">Every so many days.</param>
/// <param name="Median">Amount: the usual one (before the latest). Reply: hours. Lag: days after the due date.</param>
/// <param name="Spread">Amount: the median absolute deviation.</param>
/// <param name="LastValue">Amount: the latest one.</param>
/// <param name="After">For a "follows" pattern: the series it follows (its key), when it last happened, and how long after it B
/// usually comes (90% of the time), in hours.</param>
public sealed record PatternParams(int? Day = null, DayOfWeek? Weekday = null, bool Weekdays = false, bool Daily = false, int? Minutes = null,
    double? EveryDays = null, double? Median = null, double? Spread = null, double? LastValue = null, string? After = null,
    DateTimeOffset? AfterLast = null, double? Window = null, string? AfterName = null);

/// <summary>Something the user (or a company, or a person) does regularly, found in the activity log.</summary>
/// <param name="Text">The pattern in one sentence ("You usually pay CPL on about the 2nd of the month").</param>
/// <param name="Confidence">0–1: how regular it is, and how much history there is (at least 0.8 once the user says it's right).</param>
/// <param name="Support">How many times it was seen.</param>
/// <param name="Next">When it should happen next (cadence), if it's regular enough to say.</param>
/// <param name="Right">The user's answer to "is this right?": yes, no (then it's hidden and never used), or none yet.</param>
public sealed record Pattern(string Key, ActivityStream Stream, string Entity, string Kind, PatternType Type, string Text, double Confidence, int Support,
    DateTimeOffset Last, DateTimeOffset? Next, PatternParams P, bool Hidden = false, bool? Right = null)
{
    /// <summary>Thin: regular enough to be a pattern, not enough to act on. Worth asking the user about.</summary>
    public bool Thin => !Hidden && Right is null && Confidence < 0.55 && Support >= 3 && Type is PatternType.Cadence or PatternType.Lag or PatternType.Follows;
}

/// <summary>
/// Patterns in the activity log (<see cref="Activity"/>), found by generic detectors over every series (one entity's one
/// kind of event in one stream: CPL's payments, Paige's texts, the alarm, milk on the list, Robin leaving home):
/// <list type="bullet">
/// <item>cadence: the same day of the month, the same weekday, weekdays, most days, or every N days, and the usual time of day
/// for things where the time means something (alarms, home, calls, things asked of Delta);</item>
/// <item>amount: the usual amount and how much it varies (bills, charges);</item>
/// <item>lag: when the user pays a company relative to its due date;</item>
/// <item>reply: how long the user usually takes to answer someone's text.</item>
/// </list>
/// Plain statistics, no model: each pattern has its numbers and a sentence. They're kept (<see cref="StoredPattern"/>, every
/// process's own); the user can
/// hide one (it's still used as a baseline, never mentioned). The watchtower uses them for what's late, unusual, about to
/// collide with a deadline, or worth automating; the daily review and the agent can read them.
/// </summary>
public sealed class Patterns(DeltaOptions options, Activity activity, IOtherActivity? others = null)
{
    private const int HistoryDays = 200;

    private readonly TimeZoneInfo _zone = TimeZoneInfo.FindSystemTimeZoneById(options.You.TimeZone);

    /// <summary>
    /// The user's answer to "is this right?". Yes: trusted from now on (at least 0.8 confident). No: hidden, and never used as
    /// a baseline. False if there's no such pattern.
    /// </summary>
    public bool SetVerdict(string key, bool right) => Change(key, p =>
    {
        p.Right = right;
        p.Hidden |= !right;
    });

    /// <summary>
    /// Finds the patterns in the last ~6 months of activity and stores them (hidden ones stay hidden, and what the user said
    /// stays said). Returns them. In Delta, the activity is every workspace's (<see cref="IOtherActivity"/>): what follows what
    /// across them, a Sealed one's only as its structure ("after a late Work meeting, you skip the gym").
    /// </summary>
    public List<Pattern> Recompute()
    {
        var now = TimeZoneInfo.ConvertTime(DateTimeOffset.Now, _zone);
        var since = now.AddDays(-HistoryDays);
        var found = Detect([.. activity.Since(since), .. others?.Activity(since) ?? []], now);
        using (var db = LocalDb.Open(options))
        {
            var kept = db.Patterns.ToDictionary(p => p.Key);
            foreach (var p in found.DistinctBy(p => p.Key))
            {
                if (!kept.TryGetValue(p.Key, out var row))
                {
                    row = db.Patterns.Add(new StoredPattern
                    {
                        Key = p.Key, Stream = p.Stream, Entity = p.Entity, Kind = p.Kind, Type = p.Type, Text = "", Params = p.P,
                    }).Entity;
                }
                (row.Text, row.Confidence, row.Support, row.Last, row.Next, row.Params, row.Updated, row.Active) =
                    (p.Text, Math.Round(p.Confidence, 3), p.Support, p.Last, p.Next, p.P, now, true);
            }
            var seen = found.Select(p => p.Key).ToHashSet();
            foreach (var stale in kept.Values.Where(r => r.Active && !seen.Contains(r.Key)))
            {
                stale.Active = false;
            }
            db.SaveChanges();
        }
        return All();
    }

    /// <summary>Active patterns, most confident first (hidden ones included, marked).</summary>
    public List<Pattern> All()
    {
        using var db = LocalDb.Open(options);
        return [.. db.Patterns.AsNoTracking().Where(p => p.Active).AsEnumerable().Select(p => p.ToPattern()).OrderByDescending(p => p.Confidence)];
    }

    /// <summary>Hides a pattern from the user's view (or shows it again). It still serves as a baseline.</summary>
    public bool SetHidden(string key, bool hidden) => Change(key, p => p.Hidden = hidden);

    private bool Change(string key, Action<StoredPattern> change)
    {
        using var db = LocalDb.Open(options);
        if (db.Patterns.Find(key) is not { } pattern)
        {
            return false;
        }
        change(pattern);
        db.SaveChanges();
        return true;
    }

    // ---- detection (pure: tested on its own) ------------------------------------------------------------

    /// <summary>Every pattern in <paramref name="events"/>, as of <paramref name="now"/> (whose offset is the home time zone's).</summary>
    public static List<Pattern> Detect(IReadOnlyList<ActivityEvent> events, DateTimeOffset now)
    {
        var found = new List<Pattern>();
        foreach (var group in events.GroupBy(e => (e.Stream, Entity: MailNotices.Key(e.Entity), e.Kind)))
        {
            // Several notices about one bill (ready, reminder) are one bill: the first of each due date.
            var series = group.Where(e => e.Due is null).Concat(group.Where(e => e.Due is not null).GroupBy(e => e.Due)
                .Select(g => g.OrderBy(e => e.Time).First() with { Value = g.Select(e => e.Value).FirstOrDefault(v => v is > 0) }))
                .OrderBy(e => e.Time).ToList();
            var entity = series.GroupBy(e => e.Entity).OrderByDescending(g => g.Count()).First().Key;  // its most common spelling
            if (Cadence(group.Key.Stream, entity, group.Key.Kind, series, now) is { } cadence)
            {
                found.Add(cadence);
            }
            if (Amount(group.Key.Stream, entity, group.Key.Kind, series) is { } amount)
            {
                found.Add(amount);
            }
        }
        found.AddRange(PaymentLags(events));
        found.AddRange(ReplyTimes(events));
        found.AddRange(Follows(events, now));
        return found.Where(p => p.Confidence >= MinConfidence).ToList();
    }

    /// <summary>Below this a "pattern" is mostly noise (on real data: a card's payments varying by ±$725).</summary>
    public const double MinConfidence = 0.3;

    /// <summary>
    /// When it happens: monthly on a day (at least 3 different months, 75% within 2 days of it), weekly on a weekday, on
    /// weekdays, most days, or every N days (at least 4 gaps, varying under 45%). The time of day joins in where it means
    /// something, if it's within 45 minutes either way.
    /// </summary>
    private static Pattern? Cadence(ActivityStream stream, string entity, string kind, List<ActivityEvent> series, DateTimeOffset now)
    {
        var local = series.Select(e => e.Time.ToOffset(now.Offset)).ToList();
        var days = local.Select(t => t.Date).Distinct().OrderBy(d => d).ToList();
        if (days.Count < 3)
        {
            return null;
        }
        var last = local[^1];
        var timed = stream is ActivityStream.Action or ActivityStream.Home or ActivityStream.Call or ActivityStream.Device
            or ActivityStream.Delta || (stream == ActivityStream.Calendar && kind == "event");
        int? minutes = timed ? TypicalMinutes(local) : null;

        // Monthly.
        var months = days.GroupBy(d => (d.Year, d.Month)).Select(g => g.First()).ToList();
        if (months.Count >= 3 && months.Count >= days.Count * 0.7)
        {
            var dayOfMonth = Enumerable.Range(1, 31).MinBy(c => months.Sum(m => MonthDistance(m.Day, c)));
            var near = months.Count(m => MonthDistance(m.Day, dayOfMonth) <= 2) / (double)months.Count;
            if (near >= 0.75)
            {
                var next = NextMonthDay(last.Date, dayOfMonth, now.Offset);
                return Make(PatternType.Cadence, near * Math.Min(1, months.Count / 4.0), months.Count, new PatternParams(Day: dayOfMonth, Minutes: minutes), next,
                    $"on about the {Ordinal(dayOfMonth)} of the month");
            }
        }

        var weeks = days.Select(d => ISOWeek.GetYear(d) * 100 + ISOWeek.GetWeekOfYear(d)).Distinct().Count();
        var span = (days[^1] - days[0]).TotalDays + 1;

        // Most days (needs a time of day to say anything useful). Not when it's only ever weekdays: that's said next.
        var onlyWeekdays = days.All(d => d.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday)) && weeks >= 2;
        if (minutes is { } m0 && days.Count >= 7 && days.Count >= span * 0.7 && !onlyWeekdays)
        {
            return Make(PatternType.Cadence, days.Count / span * Math.Min(1, days.Count / 10.0), days.Count, new PatternParams(Daily: true, Minutes: m0),
                last.Date.AddDays(1).Add(TimeSpan.FromMinutes(m0)), $"most days around {Clock(m0)}");
        }

        // Weekdays.
        var weekdayShare = days.Count(d => d.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday)) / (double)days.Count;
        if (days.Count >= 5 && weeks >= 2 && weekdayShare >= 0.9 && days.Count >= span * 5 / 7 * 0.5)
        {
            var next = last.Date.AddDays(1);
            while (next.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
            {
                next = next.AddDays(1);
            }
            return Make(PatternType.Cadence, weekdayShare * Math.Min(1, days.Count / 10.0), days.Count, new PatternParams(Weekdays: true, Minutes: minutes),
                minutes is { } mw ? next.Add(TimeSpan.FromMinutes(mw)) : next, "on weekdays" + (minutes is { } x ? $" around {Clock(x)}" : ""));
        }

        // Weekly.
        var byWeekday = days.GroupBy(d => d.DayOfWeek).OrderByDescending(g => g.Count()).First();
        if (weeks >= 3 && byWeekday.Count() >= 3 && byWeekday.Count() / (double)days.Count >= 0.6)
        {
            // Every other week (a board meeting every other Tuesday): the same weekday, about two weeks apart.
            var sameDay = byWeekday.OrderBy(d => d).ToList();
            var apart = Median(sameDay.Zip(sameDay.Skip(1), (a, b) => (b - a).TotalDays).ToList());
            if (apart is >= 12 and <= 16)
            {
                var due = sameDay[^1].AddDays(14);
                return Make(PatternType.Cadence, byWeekday.Count() / (double)days.Count * Math.Min(1, byWeekday.Count() / 4.0), byWeekday.Count(),
                    new PatternParams(Weekday: byWeekday.Key, EveryDays: 14, Minutes: minutes), minutes is { } mb ? due.Add(TimeSpan.FromMinutes(mb)) : due,
                    $"every other {byWeekday.Key}" + (minutes is { } z ? $" around {Clock(z)}" : ""));
            }
            var next = last.Date.AddDays(1);
            while (next.DayOfWeek != byWeekday.Key)
            {
                next = next.AddDays(1);
            }
            return Make(PatternType.Cadence, byWeekday.Count() / (double)days.Count * Math.Min(1, weeks / 4.0), byWeekday.Count(),
                new PatternParams(Weekday: byWeekday.Key, Minutes: minutes), minutes is { } mk ? next.Add(TimeSpan.FromMinutes(mk)) : next,
                $"on {byWeekday.Key}s" + (minutes is { } y ? $" around {Clock(y)}" : ""));
        }

        // Every N days.
        if (days.Count >= 5)
        {
            var gaps = days.Zip(days.Skip(1), (a, b) => (b - a).TotalDays).ToList();
            var mean = gaps.Average();
            var cv = Math.Sqrt(gaps.Sum(g => (g - mean) * (g - mean)) / gaps.Count) / mean;
            var median = Median(gaps);
            if (median >= 2 && cv <= 0.45)
            {
                return Make(PatternType.Cadence, (1 - cv) * Math.Min(1, gaps.Count / 6.0), days.Count, new PatternParams(EveryDays: Math.Round(median, 1), Minutes: minutes),
                    last.Date.AddDays(median), $"every {Math.Round(median):0} days or so");
            }
        }
        return null;

        Pattern Make(PatternType type, double confidence, int support, PatternParams p, DateTime next, string when) =>
            new($"{stream.Name()}|{MailNotices.Key(entity)}|{kind}|{type.Name()}", stream, entity, kind, type, $"{Subject(stream, kind, entity)} {when}",
                Math.Clamp(confidence, 0, 1), support, series[^1].Time, new DateTimeOffset(next, now.Offset), p);
    }

    /// <summary>The usual amount (at least 3 before the latest), and the latest one, for spotting an unusual bill or charge.</summary>
    private static Pattern? Amount(ActivityStream stream, string entity, string kind, List<ActivityEvent> series)
    {
        var values = series.Where(e => e.Value is > 0).ToList();
        if (stream != ActivityStream.Money || values.Count < 4)
        {
            return null;
        }
        var before = values.Take(values.Count - 1).Select(e => e.Value!.Value).ToList();
        var median = Median(before);
        var spread = Median(before.Select(v => Math.Abs(v - median)).ToList());
        var steady = median > 0 ? Math.Clamp(1 - spread / median, 0, 1) : 0;
        return new Pattern($"{stream.Name()}|{MailNotices.Key(entity)}|{kind}|amount", stream, entity, kind, PatternType.Amount,
            $"{Possessive(entity)} {Noun(kind)} is usually about {Money(median)}" + (spread >= median * 0.05 ? $" (give or take {Money(spread)})" : ""),
            steady * Math.Min(1, before.Count / 4.0), before.Count, values[^1].Time, null,
            new PatternParams(Median: median, Spread: spread, LastValue: values[^1].Value));
    }

    /// <summary>
    /// When the user pays each company relative to its bills' due dates: each payment against the latest bill due within 45
    /// days before or 20 days after it. Two or more payments make a pattern.
    /// </summary>
    private static IEnumerable<Pattern> PaymentLags(IReadOnlyList<ActivityEvent> events)
    {
        var money = events.Where(e => e.Stream == ActivityStream.Money).ToList();
        foreach (var payee in money.GroupBy(e => MailNotices.Key(e.Entity)))
        {
            var bills = payee.Where(e => e.Kind is "billDue" or "pastDue" && e.Due is not null).ToList();
            var lags = new List<double>();
            foreach (var paid in payee.Where(e => e.Kind == "paymentReceived"))
            {
                var day = DateOnly.FromDateTime(paid.Time.DateTime);
                var due = bills.Select(b => b.Due!.Value)
                    .Where(d => d.DayNumber >= day.DayNumber - 45 && d.DayNumber <= day.DayNumber + 20)
                    .Select(d => (DateOnly?)d).OrderByDescending(d => d!.Value.DayNumber <= day.DayNumber).ThenBy(d => Math.Abs(d!.Value.DayNumber - day.DayNumber)).FirstOrDefault();
                if (due is { } d)
                {
                    lags.Add(day.DayNumber - d.DayNumber);
                }
            }
            if (lags.Count < 2)
            {
                continue;
            }
            var lag = Median(lags);
            var entity = payee.First().Entity;
            var when = lag switch
            {
                >= 1 => $"{lag:0} day{(Math.Abs(lag - 1) < 0.5 ? "" : "s")} after it's due",
                <= -1 => $"{-lag:0} day{(Math.Abs(lag + 1) < 0.5 ? "" : "s")} before it's due",
                _ => "on the day it's due",
            };
            var steady = lags.Count(l => Math.Abs(l - lag) <= 2) / (double)lags.Count;
            yield return new Pattern($"money|{payee.Key}|paymentReceived|lag", ActivityStream.Money, entity, "paymentReceived", PatternType.Lag,
                $"You usually pay {entity} {when}", steady * Math.Min(1, lags.Count / 3.0), lags.Count,
                payee.Where(e => e.Kind == "paymentReceived").Max(e => e.Time), null, new PatternParams(Median: lag));
        }
    }

    /// <summary>How long the user usually takes to answer each person's texts (their message after the user's last, to the user's next; within 3 days).</summary>
    private static IEnumerable<Pattern> ReplyTimes(IReadOnlyList<ActivityEvent> events)
    {
        foreach (var person in events.Where(e => e.Stream == ActivityStream.Text).GroupBy(e => MailNotices.Key(e.Entity)))
        {
            var replies = new List<double>();
            DateTimeOffset? waiting = null;
            foreach (var e in person.OrderBy(e => e.Time))
            {
                if (e.Kind == "in")
                {
                    waiting ??= e.Time;
                }
                else if (waiting is { } since)
                {
                    var hours = (e.Time - since).TotalHours;
                    if (hours <= 72)
                    {
                        replies.Add(hours);
                    }
                    waiting = null;
                }
            }
            if (replies.Count < 5)
            {
                continue;
            }
            var median = Median(replies);
            var entity = person.First().Entity;
            yield return new Pattern($"text|{person.Key}|out|reply", ActivityStream.Text, entity, "out", PatternType.Reply,
                $"You usually answer {entity}'s texts within {Duration(median)}", Math.Min(1, replies.Count / 10.0), replies.Count,
                person.Max(e => e.Time), null, new PatternParams(Median: Math.Round(median, 2)));
        }
    }

    /// <summary>
    /// Across sources: B usually comes within two days after A, where A and B are from different sources (a calendar event
    /// and an email, a delivery and a list item, a bill and a text...). Each needs 5 to 60 occurrences. A pattern when at least
    /// 80% of A's are followed by a B (well above chance for how often B happens anyway), and most of B's (60%) come after an
    /// A. "Ray Mercer emails you within 5 hours after \"Planning Meeting\"".
    /// </summary>
    public static IEnumerable<Pattern> Follows(IReadOnlyList<ActivityEvent> events, DateTimeOffset now)
    {
        var series = events.GroupBy(e => (e.Stream, Entity: MailNotices.Key(e.Entity), e.Kind))
            .Select(g => (g.Key, Name: g.GroupBy(e => e.Entity).OrderByDescending(x => x.Count()).First().Key,
                Times: g.Select(e => e.Time).Distinct().Order().ToList()))
            .Where(s => s.Times.Count is >= 5 and <= 60 && s.Key.Stream != ActivityStream.Delta)
            .ToList();
        static double Gap(List<DateTimeOffset> times) => times.Count < 2 ? double.MaxValue
            : Median(times.Zip(times.Skip(1), (x, y) => (y - x).TotalHours).ToList());
        foreach (var a in series)
        {
            // Within half of A's own rhythm (something daily gets 12 hours), and never more than two days.
            var window = TimeSpan.FromHours(Math.Clamp(Gap(a.Times) / 2, 1, 48));
            foreach (var b in series)
            {
                if (a.Key.Stream == b.Key.Stream || Gap(b.Times) < 2 * window.TotalHours)
                {
                    continue;  // one source: the same thing twice, or bills on nearby days; B as often as the window: always "after" something
                }
                // Only the time both were being recorded counts (home history goes back ten days, mail six months).
                var from = a.Times[0] > b.Times[0] ? a.Times[0] : b.Times[0];
                var to = a.Times[^1] < b.Times[^1] ? a.Times[^1] : b.Times[^1];
                var aIn = a.Times.Where(t => t >= from && t <= to).ToList();
                var bIn = b.Times.Where(t => t >= from && t <= to + window).ToList();
                var overlap = (to - from).TotalDays;
                if (overlap < 14 || aIn.Count < 5 || bIn.Count < 5)
                {
                    continue;
                }
                var lags = new List<double>();
                foreach (var t in aIn)
                {
                    var i = bIn.BinarySearch(t);
                    i = i < 0 ? ~i : i + 1;
                    if (i < bIn.Count && bIn[i] - t <= window)
                    {
                        lags.Add((bIn[i] - t).TotalHours);
                    }
                }
                var hit = lags.Count / (double)aIn.Count;
                var chance = Math.Min(1, bIn.Count * window.TotalDays / overlap);
                var tied = bIn.Count(t => aIn.Any(x => t > x && t - x <= window)) / (double)bIn.Count;
                if (lags.Count < 5 || hit < 0.8 || hit < chance + 0.4 || tied < 0.6)
                {
                    continue;
                }
                var median = Median(lags);
                var p90 = lags.Order().ElementAt((int)Math.Floor(0.9 * (lags.Count - 1)));
                var aKey = $"{a.Key.Stream.Name()}|{a.Key.Entity}|{a.Key.Kind}";
                var after = Thing(a.Key.Stream, a.Key.Kind, a.Name);
                yield return new Pattern($"follows|{aKey}|{b.Key.Stream.Name()}|{b.Key.Entity}|{b.Key.Kind}", b.Key.Stream, b.Name, b.Key.Kind, PatternType.Follows,
                    $"{Subject(b.Key.Stream, b.Key.Kind, b.Name)} within {Duration(Math.Max(median, 0.02))} after {after}",
                    Math.Min(1, (hit - chance) * Math.Min(1, lags.Count / 6.0) * 1.5), lags.Count, b.Times[^1], null,
                    new PatternParams(Median: Math.Round(median, 2), After: aKey, AfterLast: a.Times[^1], Window: Math.Round(Math.Max(p90, 1) * 1.25, 1),
                        AfterName: after));
            }
        }
    }

    /// <summary>One occurrence of a series, as a noun phrase ("\"Planning Meeting\"", "CPL's bill", "a text from Robin").</summary>
    public static string Thing(ActivityStream stream, string kind, string entity) => (stream, kind) switch
    {
        (ActivityStream.Calendar, _) => $"\"{entity}\"",
        (ActivityStream.Money, "paymentReceived") => $"you pay {entity}",
        (ActivityStream.Money, _) => $"{Possessive(entity)} {Noun(kind)}",
        (ActivityStream.Delivery, "delivered") => $"a {entity} delivery",
        (ActivityStream.Delivery, _) => $"{entity} ships",
        (ActivityStream.Text, "in") => $"a text from {entity}",
        (ActivityStream.Text, _) => $"you text {entity}",
        (ActivityStream.Email, _) => $"an email from {entity}",
        (ActivityStream.Call, _) => $"a call with {entity}",
        (ActivityStream.Home, "left") => $"{entity} leaves home",
        (ActivityStream.Home, "arrived") => $"{entity} gets home",
        (ActivityStream.List, "added") => $"\"{entity}\" goes on the list",
        (ActivityStream.List, _) => $"\"{entity}\" comes off the list",
        (ActivityStream.Device, _) => $"{entity} {(kind is "on" or "off" ? $"turns {kind}" : kind)}",
        (ActivityStream.Action, _) => $"you ask Delta to {kind.Replace('_', ' ')} ({entity})",
        _ => $"{entity} ({kind})",
    };

    // ---- wording ------------------------------------------------------------------------------------------

    public static string Subject(ActivityStream stream, string kind, string entity) => (stream, kind) switch
    {
        (ActivityStream.Money, "paymentReceived") => $"You pay {entity}",
        (ActivityStream.Money, "paymentScheduled") => $"Payments to {entity} are scheduled",
        (ActivityStream.Money, "billDue") => $"{Possessive(entity)} bill comes",
        (ActivityStream.Money, "autopay") => $"{entity} takes its payment automatically",
        (ActivityStream.Money, "receipt") => $"{entity} charges you",
        (ActivityStream.Money, "renewal") => $"{entity} renews",
        (ActivityStream.Money, "pastDue") => $"{entity} sends past-due notices",
        (ActivityStream.Money, _) => $"{entity} writes about money",
        (ActivityStream.Delivery, "delivered") => $"{entity} deliveries arrive",
        (ActivityStream.Delivery, _) => $"{entity} ships to you",
        (ActivityStream.Text, "in") => $"{entity} texts you",
        (ActivityStream.Text, _) => $"You text {entity}",
        (ActivityStream.Email, _) => $"{entity} emails you",
        (ActivityStream.Call, _) => $"You talk to {entity} on the phone",
        (ActivityStream.Action, "setAlarm") => "Your alarm goes off",
        (ActivityStream.Action, "addTodo") => $"\"{entity}\" goes on your list",
        (ActivityStream.Action, "homeControl") => $"You ask Delta to \"{entity}\"",
        (ActivityStream.Action, "createCalendarEvent") => $"\"{entity}\" goes on your calendar",
        (ActivityStream.Action, "setTimer") => $"You set a {entity}",
        (ActivityStream.Action, "phoneSetting") => $"You turn {entity}",
        (ActivityStream.Action, "setReminder") => $"You ask to be reminded to {entity}",
        (ActivityStream.Home, "left") => $"{entity} leaves home",
        (ActivityStream.Home, "arrived") => $"{entity} gets home",
        (ActivityStream.List, "added") => $"\"{entity}\" goes on the list",
        (ActivityStream.List, _) => $"\"{entity}\" comes off the list",
        (ActivityStream.Device, "on") => $"{entity} turns on",
        (ActivityStream.Device, "off") => $"{entity} turns off",
        (ActivityStream.Device, "locked") => $"{entity} gets locked",
        (ActivityStream.Device, "unlocked") => $"{entity} gets unlocked",
        (ActivityStream.Device, "opened") => $"{entity} opens",
        (ActivityStream.Device, _) => $"{entity} closes",
        (ActivityStream.Calendar, _) => $"\"{entity}\" is on your calendar",
        (ActivityStream.Delta, "opened") => $"You open the {entity}",
        _ => $"{entity} ({kind})",
    };

    private static string Noun(string kind) => kind switch
    {
        "paymentReceived" or "paymentScheduled" => "payment",
        "receipt" or "renewal" => "charge",
        _ => "bill",
    };

    public static string Possessive(string name) => name.EndsWith('s') ? name + "'" : name + "'s";

    public static string Money(double v) => v >= 100 ? $"${v:0}" : $"${v:0.00}";

    public static string Clock(int minutes) => DateTime.Today.AddMinutes(minutes).ToString("h:mm tt", CultureInfo.InvariantCulture);

    public static string Ordinal(int n) => n + (n % 100 is 11 or 12 or 13 ? "th" : (n % 10) switch { 1 => "st", 2 => "nd", 3 => "rd", _ => "th" });

    private static string Duration(double hours) =>
        hours < 1 ? (Math.Max(1, Math.Round(hours * 60)) is var m && m == 1 ? "a minute" : $"{m:0} minutes")
            : hours < 36 ? (Math.Round(hours) == 1 ? "an hour" : $"{Math.Round(hours):0} hours") : $"{Math.Round(hours / 24):0} days";

    // ---- statistics ----------------------------------------------------------------------------------------

    public static double Median(IReadOnlyList<double> values)
    {
        var sorted = values.Order().ToList();
        return sorted.Count == 0 ? 0 : sorted.Count % 2 == 1 ? sorted[sorted.Count / 2] : (sorted[sorted.Count / 2 - 1] + sorted[sorted.Count / 2]) / 2;
    }

    /// <summary>Days apart on a month's day numbers, wrapping around the month's end (the 30th and the 1st are close).</summary>
    public static int MonthDistance(int a, int b) => Math.Min(Math.Abs(a - b), 30 - Math.Min(30, Math.Abs(a - b)));

    /// <summary>The usual time of day (the day's first event), if within 45 minutes either way; minutes after midnight.</summary>
    private static int? TypicalMinutes(List<DateTimeOffset> local)
    {
        var firsts = local.GroupBy(t => t.Date).Select(g => g.Min().TimeOfDay.TotalMinutes).ToList();
        if (firsts.Count < 4)
        {
            return null;
        }
        var angles = firsts.Select(m => m / 1440 * 2 * Math.PI).ToList();
        var (s, c) = (angles.Average(Math.Sin), angles.Average(Math.Cos));
        var r = Math.Sqrt(s * s + c * c);
        var spreadMinutes = Math.Sqrt(-2 * Math.Log(Math.Max(r, 1e-9))) / (2 * Math.PI) * 1440;
        if (spreadMinutes > 45)
        {
            return null;
        }
        var mean = (Math.Atan2(s, c) / (2 * Math.PI) * 1440 + 1440) % 1440;
        return (int)Math.Round(mean / 5) * 5 % 1440;  // to 5 minutes
    }

    private static DateTime NextMonthDay(DateTime after, int day, TimeSpan offset)
    {
        var month = new DateTime(after.Year, after.Month, 1);
        for (var i = 0; i < 3; i++)
        {
            var candidate = month.AddDays(Math.Min(day, DateTime.DaysInMonth(month.Year, month.Month)) - 1);
            if ((candidate - after).TotalDays > 7)
            {
                return candidate;
            }
            month = month.AddMonths(1);
        }
        return month;
    }
}
