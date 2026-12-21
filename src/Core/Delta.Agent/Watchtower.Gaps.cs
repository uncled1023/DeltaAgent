using System.Globalization;
using System.Text.RegularExpressions;

namespace Delta.Agent;

/// <summary>
/// More things the watchtower checks (docs/backlog.md, "Watchtower: what it doesn't check yet"): a passport or license
/// expiring with time to renew it, an email from someone the user answers quickly that's been left, a promise to someone
/// that's slipped its date, the same charge twice, back-to-back plans too far apart to make in time, and flight check-in.
/// </summary>
public sealed partial class Watchtower
{
    /// <summary>Identity papers take weeks to renew, so they're raised months ahead, not 3 weeks.</summary>
    public const int IdentityLeadDays = 120;

    /// <summary>Whether a notice is about an identity document (passport, license, ID, registration, Global Entry...).</summary>
    public static bool IsIdentity(MailNotice n) => IdentityRegex().IsMatch($"{n.Service} {n.Subject} {n.Summary}");

    [GeneratedRegex(@"\b(passport|driver'?s? licen[cs]e|driving licen[cs]e|state id|real ?id|identification card|vehicle registration|" +
        @"registration renewal|smog|global entry|tsa pre ?check|precheck|nexus|green card|visa)\b", RegexOptions.IgnoreCase)]
    private static partial Regex IdentityRegex();

    /// <summary>
    /// The same company charging the same amount twice within 3 days (two receipts or payments, separate emails): possibly a
    /// double charge. Reminders about one bill don't count (they aren't charges).
    /// </summary>
    public static List<Insight> DoubleCharges(IReadOnlyList<MailNotice> notices, DateTimeOffset now)
    {
        var found = new List<Insight>();
        var charges = notices.Where(n => n.Kind is NoticeKind.Receipt or NoticeKind.PaymentReceived && n.Value is > 0 && now - n.Received <= TimeSpan.FromDays(30))
            .OrderBy(n => n.Received).ToList();
        for (var i = 0; i < charges.Count; i++)
        {
            var a = charges[i];
            var b = charges.Skip(i + 1).FirstOrDefault(o => o.PayeeKey == a.PayeeKey && o.Value == a.Value && o.MessageId != a.MessageId
                && o.Received - a.Received <= TimeSpan.FromDays(3));
            if (b is null)
            {
                continue;
            }
            var service = a.Payee.Length > 0 ? a.Payee : a.Service.Length > 0 ? a.Service : a.Sender;
            found.Add(new Insight($"double:{a.MessageId}|{b.MessageId}", InsightKind.Money, InsightSeverity.Soon, $"{service}: charged {a.Amount} twice?",
                $"Two {a.Kind.Words()}s for {a.Amount}, {Day(a.Received, now)} and {Day(b.Received, now)}. Worth checking it isn't a double charge.",
                Day(b.Received, now)));
        }
        return found;
    }

    /// <summary>
    /// An email still waiting for the user's reply after 2 days (and up to 2 weeks), from someone the user usually answers
    /// within the hour (their reply-time pattern): unusual for them, so likely forgotten.
    /// </summary>
    public static List<Insight> ColdThreads(IReadOnlyList<TriagedEmail> needingReply, IReadOnlyList<Pattern> patterns, DateTimeOffset now,
        Func<TriagedEmail, string?>? link = null)
    {
        var quick = patterns.Where(p => p.Type == PatternType.Reply && p.P.Median <= 1.0 && !p.Hidden)
            .ToDictionary(p => MailNotices.Key(p.Entity), p => p, StringComparer.Ordinal);
        var found = new List<Insight>();
        foreach (var e in needingReply.Where(e => !e.Replied && now - e.Date >= TimeSpan.FromDays(2) && now - e.Date <= TimeSpan.FromDays(14)))
        {
            if (!quick.TryGetValue(MailNotices.Key(e.Person), out var pattern) && !quick.TryGetValue(MailNotices.Key(e.FromName), out pattern))
            {
                continue;
            }
            var first = e.Person.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? e.Person;
            found.Add(new Insight($"cold:{e.MessageId}", InsightKind.ColdThread, InsightSeverity.Soon, $"{first}'s email is still waiting",
                $"\"{e.Subject}\" from {Day(e.Date, now)}{(e.Summary.Length > 0 ? $": {e.Summary}" : "")}. You usually get back to {first} quickly.",
                "since " + Day(e.Date, now), e.Person, link?.Invoke(e)));
        }
        return found;
    }

    /// <summary>
    /// Something the user told a person they'd do (from an email, a text or meeting notes), with a date that's passed and the
    /// item still open: "You told Ray you'd send the budget by Nov 20". Items the user added by hand, or next-time-you-talk
    /// reminders, are left to the due-date nudge.
    /// </summary>
    public static List<Insight> Promises(IReadOnlyList<Loop> open, DateTimeOffset now, Func<Loop, string?>? link = null)
    {
        var today = DateOnly.FromDateTime(now.Date);
        var found = new List<Insight>();
        foreach (var l in open.Where(l => l.Direction == Loops.Mine && l.Status == LoopStatus.Open && l.Source is LoopSource.Email or LoopSource.EmailSent or LoopSource.Text or LoopSource.Meeting or LoopSource.Voicemail
            && l.Person is { Length: > 0 } and not "someone"))
        {
            // Late only once the latest day has passed (a deadline after when means there's still time).
            if (l.Latest is not { } due || due >= today || due < today.AddDays(-21))
            {
                continue;
            }
            var first = l.Person.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0];
            var late = today.DayNumber - due.DayNumber;
            found.Add(new Insight($"promise:{l.Id}", InsightKind.Promise, late <= 2 ? InsightSeverity.Urgent : InsightSeverity.Soon, $"You owe {first}: {l.What}",
                $"It was due {due:ddd MMM d} ({(late == 1 ? "yesterday" : $"{late} days ago")}). A quick note to {first} with a new date helps if it'll be later.",
                due.ToString("MMM d", CultureInfo.InvariantCulture), l.Person, link?.Invoke(l)));
        }
        return found;
    }

    /// <summary>Two plans in a row at different places, and how long the drive between them takes.</summary>
    public sealed record Leg(Slot From, Slot To, string FromPlace, string ToPlace, int? DriveMinutes);

    /// <summary>
    /// Back-to-back plans (today and tomorrow) where getting from one to the next takes longer than the time between them.
    /// </summary>
    public static List<Insight> TooTight(IReadOnlyList<Leg> legs, DateTimeOffset now)
    {
        var found = new List<Insight>();
        foreach (var leg in legs)
        {
            var gap = (int)(leg.To.Start - leg.From.End).TotalMinutes;
            if (leg.DriveMinutes is not { } drive || drive <= gap + 5)
            {
                continue;
            }
            var local = leg.To.Start.ToOffset(now.Offset);
            found.Add(new Insight($"tight:{Norm(leg.From.Title)}@{leg.From.End.ToUnixTimeSeconds()}|{Norm(leg.To.Title)}", InsightKind.TravelTime,
                leg.From.Start - now < TimeSpan.FromHours(36) ? InsightSeverity.Urgent : InsightSeverity.Soon,
                $"Not enough time to get to {leg.To.Title}",
                $"{leg.From.Title} ends {leg.From.End.ToOffset(now.Offset):h:mm tt} and {leg.To.Title} starts {local:h:mm tt}" +
                $" ({(gap <= 0 ? "no time" : $"{gap} min")} between), but it's about {drive} min from {leg.FromPlace} to {leg.ToPlace}.",
                Day(local, now) + " " + local.ToString("h:mm tt", CultureInfo.InvariantCulture), Link: leg.To.Link ?? leg.From.Link));
        }
        return found;
    }

    /// <summary>The drive a <see cref="TooTight"/> finding is about, to put on the calendar: when the first plan ends, and how long it takes.</summary>
    public static (string Title, DateTimeOffset Start, int Minutes)? DriveOf(StoredInsight insight) =>
        TightKeyRegex().Match(insight.Key) is { Success: true } key && DriveRegex().Match(insight.Detail) is { Success: true } drive
        && long.TryParse(key.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var ends)
        && int.TryParse(drive.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var minutes)
            ? ($"Drive to {insight.Title.Replace("Not enough time to get to ", "", StringComparison.Ordinal)}", DateTimeOffset.FromUnixTimeSeconds(ends), minutes) : null;

    [GeneratedRegex(@"^tight:[^|]*@(\d+)\|")]
    private static partial Regex TightKeyRegex();

    [GeneratedRegex(@"it's about (\d+) min from ")]
    private static partial Regex DriveRegex();

    /// <summary>
    /// Someone's usual need coming up (<see cref="People.FindNeedsAsync"/>): from <c>lead + 2</c> days before the next date of the
    /// event it comes before, or 3 days either side of when it's due on its rhythm (the last ask plus the usual gap). Not when
    /// there's already an open loop for that person since (they've asked; the loop is the reminder).
    /// </summary>
    public static List<Insight> NeedsAhead(IReadOnlyList<PersonNeed> needs, IReadOnlyList<CalendarEvent> upcoming, IReadOnlyList<Loop> open, DateTimeOffset now) =>
        NeedsAhead([.. needs.Select(n => ((string?)null, n))], upcoming, open, now);

    /// <summary>
    /// With other workspaces' needs too (<see cref="Picture.Others.Needs"/>): one of theirs is raised here only before a
    /// meeting on a calendar that isn't theirs (their own checks raise it before their own), and its key names the workspace.
    /// </summary>
    public static List<Insight> NeedsAhead(IReadOnlyList<(string? Workspace, PersonNeed Need)> needs, IReadOnlyList<CalendarEvent> upcoming,
        IReadOnlyList<Loop> open, DateTimeOffset now)
    {
        var found = new List<Insight>();
        var today = now.Date;
        foreach (var (workspace, n) in needs)
        {
            var mine = workspace is null;
            var id = mine ? n.Id.ToString(CultureInfo.InvariantCulture) : $"{workspace}-{n.Id}";
            var first = n.Person.Split(' ')[0];
            DateTime? when = null;
            string title, detail, key;
            if (n.Before is { } before && n.LeadDays is { } lead)
            {
                if (upcoming.Where(e => MailNotices.Key(e.Title) == MailNotices.Key(before) && e.Start.Date >= today && (mine || !e.OnWorkspace(workspace!)))
                        .OrderBy(e => e.Start).FirstOrDefault() is not { } next
                    || (next.Start.Date - today).TotalDays > lead + 2)
                {
                    continue;
                }
                when = next.Start;
                title = $"{first} usually needs {n.Need} before {next.Title}";
                detail = $"{n.Person} has asked for it {n.Times} times, about {lead} day{(lead == 1 ? "" : "s")} before. {next.Title} is " +
                    $"{next.Start.ToString(next.AllDay ? "ddd MMM d" : "ddd MMM d h:mm tt", CultureInfo.InvariantCulture)}.";
                key = $"their-need:{id}:{next.Start:yyyyMMdd}";
            }
            else if (n.EveryDays is { } every && mine)  // on its rhythm: the workspace that found it raises it
            {
                var due = n.Last.Date.AddDays(every);
                if (Math.Abs((due - today).TotalDays) > 3)
                {
                    continue;
                }
                when = due;
                title = $"{first} usually needs {n.Need} about now";
                detail = $"{n.Person} has asked for it {n.Times} times, the last on {n.Last:MMM d}; it usually comes every {every} days.";
                key = $"their-need:{id}:{due:yyyyMMdd}";
            }
            else
            {
                continue;
            }
            var since = n.LeadDays is { } l ? when.Value.AddDays(-l - 10) : n.Last.DateTime.AddDays(1);
            if (open.Any(o => o.Person.Equals(n.Person, StringComparison.OrdinalIgnoreCase) && o.Direction == Loops.Mine && o.Since.DateTime >= since))
            {
                continue;
            }
            found.Add(new Insight(key, InsightKind.TheirNeed, InsightSeverity.Fyi, title, detail + " Worth getting it ready?",
                when.Value.ToString("ddd MMM d", CultureInfo.InvariantCulture),
                Expires: new DateTimeOffset(when.Value.Date.AddDays(1), now.Offset)));
        }
        return found;
    }

    /// <summary>How far ahead plans are checked against calendars shared with the user.</summary>
    public const int TheirClashDays = 30;

    /// <summary>
    /// The user's plans in the next <see cref="TheirClashDays"/> days that involve a shared calendar, where that calendar has
    /// something else then. <paramref name="involved"/> says whose calendars an event involves: ones it names ("Dinner with
    /// Robin": only their timed events count, since a person's all-day items are mostly reminders), and ones checked against the
    /// calendar it's on (Linked: the council's for an HGC meeting; a group's all-day items count too, that day). Not a clash:
    /// the same thing on both ("Movie with Robin" on hers too; the council's "HGC" on the board meeting's day).
    /// </summary>
    public static List<Insight> TheirClashes(IReadOnlyList<CalendarEvent> mine, Func<CalendarEvent, IEnumerable<(string Who, bool Linked)>> involved,
        IReadOnlyDictionary<string, List<CalendarEvent>> theirs, DateTimeOffset now)
    {
        var found = new List<Insight>();
        foreach (var e in mine.Where(e => !e.AllDay && e.Start >= now.DateTime && e.Start < now.DateTime.AddDays(TheirClashDays)))
        {
            // Anything of the user's that day accounts for the same thing on theirs.
            var sameDay = mine.Where(m => m.Start.Date <= e.Start.Date && e.Start.Date <= (m.End > m.Start ? m.End.AddMinutes(-1) : m.Start).Date).ToList();
            foreach (var (who, linked) in involved(e).GroupBy(x => x.Who, StringComparer.OrdinalIgnoreCase).Select(g => (g.Key, g.Any(x => x.Linked))))
            {
                if (!theirs.TryGetValue(who, out var list))
                {
                    continue;
                }
                var timed = list.Where(t => !t.AllDay && t.Start < e.End && t.End > e.Start && !sameDay.Any(m => Same(m, t))).ToList();
                var allDay = linked ? list.Where(t => t.AllDay && t.Start.Date <= e.Start.Date && e.Start.Date < (t.End > t.Start ? t.End : t.Start.AddDays(1)).Date
                    && !sameDay.Any(m => Same(m, t))).ToList() : [];
                if (timed.Count == 0 && allDay.Count == 0)
                {
                    continue;
                }
                var local = new DateTimeOffset(e.Start, now.Offset);
                var items = timed.Select(t => $"{t.Title} ({t.Start.ToString("h:mm tt", CultureInfo.InvariantCulture)}-{t.End.ToString("h:mm tt", CultureInfo.InvariantCulture)})")
                    .Concat(allDay.Select(t => $"{t.Title} (all day)"));
                found.Add(new Insight($"their-clash:{Norm(who)}:{Norm(e.Title)}@{local.ToUnixTimeSeconds()}", InsightKind.TheirClash,
                    e.Start - now.DateTime < TimeSpan.FromHours(36) ? InsightSeverity.Urgent : InsightSeverity.Soon,
                    timed.Count > 0 ? $"{Cap(who)} has something else during {e.Title}" : $"{Cap(who)} has {allDay[0].Title} the day of {e.Title}",
                    $"{e.Title} is {local:ddd MMM d h:mm tt}, and {who}'s calendar has {string.Join(", ", items)} {(timed.Count > 0 ? "then" : "that day")}.",
                    Day(local, now) + " " + local.ToString("h:mm tt", CultureInfo.InvariantCulture)));
            }
        }
        return found;

        // One title inside the other, as the same thing written twice ("HGC" and "HGC Board Meeting").
        static bool Same(CalendarEvent a, CalendarEvent b) =>
            MailNotices.Key(a.Title) is var x && MailNotices.Key(b.Title) is var y && x.Length > 0 && y.Length > 0 && (x.Contains(y) || y.Contains(x));
        static string Cap(string s) => s.Length > 0 ? char.ToUpperInvariant(s[0]) + s[1..] : s;
    }

    /// <summary>
    /// The shared calendars an event involves: ones its title names, by name or as the contacts know them ("my wife"), and
    /// ones checked against the calendar it's on (Linked).
    /// </summary>
    private IEnumerable<(string Who, bool Linked)> Involved(CalendarEvent e) =>
        contacts.Mentioned(e.Title).Select(m => calendar.Whose(m.Person.Name))
            .Concat(e.Title.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(w => calendar.Whose(Regex.Replace(w, @"('s|’s|[,.!?:;])+$", ""))))
            .OfType<string>().Select(w => (w, false))
            .Concat(calendar.Against(e).Select(w => (w, true)));

    /// <summary>The events on every shared calendar the coming plans involve.</summary>
    private async Task<Dictionary<string, List<CalendarEvent>>> TheirEventsAsync(List<CalendarEvent> mine, DateTimeOffset now, CancellationToken ct)
    {
        var who = mine.Where(e => !e.AllDay && e.Start >= now.DateTime && e.Start < now.DateTime.AddDays(TheirClashDays))
            .SelectMany(e => Involved(e).Select(x => x.Who)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var theirs = new Dictionary<string, List<CalendarEvent>>(StringComparer.OrdinalIgnoreCase);
        foreach (var w in who)
        {
            theirs[w] = await calendar.TheirEventsAsync(w, now.Date, now.Date.AddDays(TheirClashDays + 1), ct);
        }
        return theirs;
    }

    /// <summary>The consecutive plans today and tomorrow at different, real places (not online), with their drive times.</summary>
    private async Task<List<Leg>> LegsAsync(List<CalendarEvent> events, DateTimeOffset now, CancellationToken ct)
    {
        var located = events.Where(e => !e.AllDay && e.Location.Length > 0 && !OnlineRegex().IsMatch(e.Location))
            .Select(e => (Event: e, Slot: new Slot(e.Title, new DateTimeOffset(e.Start, now.Offset), new DateTimeOffset(e.End, now.Offset), "event", null)))
            .Where(x => x.Slot.Start >= now.AddHours(-1) && x.Slot.Start < new DateTimeOffset(now.Date.AddDays(2), now.Offset))
            .OrderBy(x => x.Slot.Start).ToList();
        var legs = new List<Leg>();
        for (var i = 0; i + 1 < located.Count; i++)
        {
            var (a, b) = (located[i], located[i + 1]);
            var gap = b.Slot.Start - a.Slot.End;
            if (gap < TimeSpan.Zero || gap > TimeSpan.FromHours(3) || Norm(a.Event.Location) == Norm(b.Event.Location))
            {
                continue;
            }
            int? minutes = null;
            if (await geo.FindAsync(a.Event.Location, ct) is { } from && await geo.FindAsync(b.Event.Location, ct) is { } to
                && await geo.BestRouteAsync(from, to, ct) is { } route)
            {
                minutes = route.Route.Minutes;
            }
            legs.Add(new Leg(a.Slot, b.Slot, ShortPlace(a.Event.Location), ShortPlace(b.Event.Location), minutes));
        }
        return legs;

        static string ShortPlace(string location) => location.Split(',')[0].Trim();
    }

    /// <summary>
    /// Flights leaving in the next 24 hours: check-in is open (airlines open it 24 hours before; some seat or board in check-in
    /// order). Listed (Today, the brief) until the flight leaves; the push itself is Proactive's "Check in" nudge, so it isn't
    /// sent twice.
    /// </summary>
    public static List<Insight> CheckIns(IReadOnlyList<Booking> bookings, DateTimeOffset now)
    {
        var found = new List<Insight>();
        foreach (var b in bookings.Where(b => b.Kind == BookingKind.Flight && b.Status != BookingStatus.Cancelled && b.StartsAt is not null))
        {
            var departs = b.StartsAt!.Value.ToOffset(now.Offset);
            if (departs <= now || departs - now > TimeSpan.FromHours(24))
            {
                continue;
            }
            var flight = b.FlightNumber ?? b.Title;
            found.Add(new Insight($"checkin:{b.Id}", InsightKind.CheckIn, InsightSeverity.Soon,
                $"Check in for {flight}{(b.ToPlace.Length > 0 ? $" to {b.ToPlace}" : "")}",
                $"It leaves {Day(departs, now)} at {departs:h:mm tt}; check-in is open." + (b.Confirmation.Length > 0 ? $" Confirmation {b.Confirmation}." : ""),
                $"{Day(departs, now)} {departs:h:mm tt}", Expires: departs));
        }
        return found;
    }
}
