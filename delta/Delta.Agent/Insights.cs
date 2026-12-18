using System.ComponentModel.DataAnnotations.Schema;
using System.Text.Json.Serialization;
using Delta.Agent.Compartments;
using Delta.Agent.Data;
using Microsoft.EntityFrameworkCore;

namespace Delta.Agent;

/// <summary>Something Delta noticed, as a check produces it.</summary>
/// <param name="Key">
/// Identifies the thing itself, so seeing it again updates it rather than repeating it ("conflict:…" with both items and
/// the day). A new occurrence of the same kind of thing needs a new key.
/// </param>
/// <param name="Kind">The check it came from, for weighting by the user's reactions.</param>
/// <param name="Severity">How much it matters.</param>
/// <param name="When">When it matters, shown as a chip ("Thu 3:00 PM", "due Dec 3"), else null.</param>
/// <param name="Link">Where it came from (an email, a conversation, the calendar), else null.</param>
/// <param name="Expires">After this it's no longer shown even if nothing clears it (a daily review's notes).</param>
/// <param name="Card">A Sealed workspace's side of it (a job's sealed answer, by ref), which the user's devices open.</param>
public sealed record Insight(string Key, InsightKind Kind, InsightSeverity Severity, string Title, string Detail, string? When = null,
    string? Person = null, string? Link = null, DateTimeOffset? Expires = null, string? Card = null);

/// <summary>A finding as kept (<see cref="LocalDb.Insights"/>): what the check said, and what became of it.</summary>
[Index(nameof(Key), IsUnique = true)]
[Index(nameof(Status), nameof(Kind))]
public sealed class StoredInsight
{
    public long Id { get; set; }

    public required string Key { get; set; }

    public InsightKind Kind { get; set; }

    public InsightSeverity Severity { get; set; }

    public required string Title { get; set; }

    public required string Detail { get; set; }

    public string? When { get; set; }

    public string? Person { get; set; }

    public string? Link { get; set; }

    public DateTimeOffset? Expires { get; set; }

    public string? Card { get; set; }

    public InsightStatus Status { get; set; } = InsightStatus.Active;

    public DateTimeOffset Created { get; set; }

    /// <summary>When its title or detail last changed.</summary>
    public DateTimeOffset Updated { get; set; }

    /// <summary>When its check last reported it.</summary>
    public DateTimeOffset Seen { get; set; }

    public DateTimeOffset? NotifiedAt { get; set; }

    /// <summary>Whether the user found it useful, once they say.</summary>
    public InsightReaction? Reaction { get; set; }

    /// <summary>Hidden until this local time: the user put it off.</summary>
    public DateTime? SnoozedUntil { get; set; }

    /// <summary>What it was made from (<see cref="Withholding.Store"/>); null for what was kept before labels were.</summary>
    public string? MadeFrom { get; set; }

    /// <summary>What the check said.</summary>
    [NotMapped]
    public Insight Insight => new(Key, Kind, Severity, Title, Detail, When, Person, Link, Expires, Card);

    /// <summary>One as another process kept it (from its picture record): only what's shown and how it was taken.</summary>
    public static StoredInsight Of(long id, Insight insight, InsightStatus status, DateTimeOffset created, DateTimeOffset updated,
        DateTimeOffset? notifiedAt, InsightReaction? reaction) => new()
    {
        Id = id, Key = insight.Key, Kind = insight.Kind, Severity = insight.Severity, Title = insight.Title, Detail = insight.Detail,
        When = insight.When, Person = insight.Person, Link = insight.Link, Expires = insight.Expires, Card = insight.Card, Status = status,
        Created = created, Updated = updated, Seen = updated, NotifiedAt = notifiedAt, Reaction = reaction,
    };
}

/// <summary>The check a finding came from. Its name is how the user's reactions, mutes and limits refer to it.</summary>
[JsonConverter(typeof(CamelCaseEnum<InsightKind>))]
public enum InsightKind
{
    /// <summary>Two plans at once.</summary>
    ScheduleConflict,

    /// <summary>A plan at home while the user is away.</summary>
    AwayConflict,

    /// <summary>A trip with nights that have no place to stay.</summary>
    TripLodging,

    Birthday,

    /// <summary>A text waiting for the user's answer.</summary>
    UnansweredText,

    /// <summary>A bill due, a payment failed, a renewal.</summary>
    Money,

    /// <summary>A delivery while the user is away.</summary>
    DeliveryAway,

    HomeBattery,

    /// <summary>A home alarm.</summary>
    HomeSafety,

    /// <summary>A door or window open at night.</summary>
    HomeOpen,

    /// <summary>Lights left on while everyone's away.</summary>
    HomeAwayLights,

    /// <summary>The daily review's notes.</summary>
    Review,

    /// <summary>Something the user asked Delta to keep an eye out for showed up (<see cref="Watches"/>).</summary>
    Watch,

    /// <summary>From the user's patterns: something late or unusual, a habit about to miss a deadline, a habit worth automating.</summary>
    Pattern,

    /// <summary>A package or signature mail waiting at the post office, before it goes back (<see cref="Packages"/>).</summary>
    PackagePickup,

    /// <summary>A package delayed, failed or going back to the sender.</summary>
    PackageProblem,

    /// <summary>A package shipped by a carrier that can't deliver to the PO box.</summary>
    PackageAddress,

    /// <summary>Official or time-sensitive mail in today's Informed Delivery scans.</summary>
    MailPiece,

    /// <summary>An email waiting days for a reply from someone the user usually answers quickly.</summary>
    ColdThread,

    /// <summary>Something the user told a person they'd do, past its date.</summary>
    Promise,

    /// <summary>Back-to-back plans too far apart to make in time.</summary>
    TravelTime,

    /// <summary>Check-in is open for a flight in the next 24 hours.</summary>
    CheckIn,

    /// <summary>A plan with someone whose calendar is shared, while their calendar has something else.</summary>
    TheirClash,

    /// <summary>Someone usually needs something from the user around now (before their recurring event, or on their rhythm).</summary>
    TheirNeed,

    /// <summary>A budget category over, or on pace to go over, this month (Monarch).</summary>
    Budget,

    /// <summary>Payday: what's free for the cards after what has to stay (the cash plan, Monarch).</summary>
    CashPlan,

    /// <summary>The finance specialist's findings: good money moves, offers, promotions (<see cref="Specialists"/>).</summary>
    Finance,

    /// <summary>The travel specialist's findings: what to book or arrange, and in-trip help (<see cref="Specialists"/>).</summary>
    Travel,

    /// <summary>The people specialist's findings: check-ins, occasions, time together (<see cref="Specialists"/>).</summary>
    People,
}

/// <summary>How much a finding matters.</summary>
[JsonConverter(typeof(CamelCaseEnum<InsightSeverity>))]
public enum InsightSeverity
{
    /// <summary>Listed.</summary>
    Fyi,

    /// <summary>In the brief.</summary>
    Soon,

    /// <summary>Worth a notification.</summary>
    Urgent,
}

/// <summary>What became of a finding.</summary>
[JsonConverter(typeof(CamelCaseEnum<InsightStatus>))]
public enum InsightStatus
{
    Active,

    /// <summary>Its check no longer sees it.</summary>
    Resolved,

    /// <summary>Hidden by the user until its check stops seeing it.</summary>
    Dismissed,

    /// <summary>Handled by the user (counts as useful).</summary>
    Done,

    /// <summary>Never shown again.</summary>
    Muted,
}

/// <summary>Whether the user found a finding useful.</summary>
[JsonConverter(typeof(CamelCaseEnum<InsightReaction>))]
public enum InsightReaction
{
    Useful,
    NotUseful,
}

/// <summary>What the user does with a finding.</summary>
[JsonConverter(typeof(CamelCaseEnum<InsightAction>))]
public enum InsightAction
{
    /// <summary>Rates it useful.</summary>
    Useful,

    /// <summary>Rates it not useful: fewer like it.</summary>
    NotUseful,

    /// <summary>Hides it until it clears up.</summary>
    Dismiss,

    /// <summary>Handled; also counts as useful.</summary>
    Done,

    /// <summary>Never shows this one again.</summary>
    Mute,
}

/// <summary>Which findings may reach the user how.</summary>
public static class InsightKinds
{
    /// <summary>Home alarms and doors at night: shown at any hour and outside the daily nudge budget.</summary>
    public static bool AnyHour(this InsightKind kind) => kind is InsightKind.HomeSafety or InsightKind.HomeOpen;

    /// <summary>The user asked for these: pushed outside the daily nudge budget (not in quiet hours), and never quieted by ratings.</summary>
    public static bool Asked(this InsightKind kind) => kind == InsightKind.Watch;

    /// <summary>
    /// Worth interrupting the user for when urgent: missing it in the next few hours costs something. Home alarms, what
    /// they asked to hear about, being double-booked, money (a bill due or a payment failed), getting somewhere in time,
    /// a delivery while away, and a package on its last days at the post office. Everything else is on Today only.
    /// </summary>
    public static bool Interrupts(this Insight i) => i.Kind.AnyHour() || i.Kind.Asked()
        || i.Kind is InsightKind.ScheduleConflict or InsightKind.Money or InsightKind.TravelTime or InsightKind.CheckIn or InsightKind.DeliveryAway
        || (i.Kind == InsightKind.PackagePickup && i.Key.EndsWith(":last", StringComparison.Ordinal));
}

/// <summary>
/// What Delta noticed across sources (<see cref="LocalDb.Insights"/>): the watchtower's checks write here, the brief, Today and
/// notifications read from here, and the user's reactions come back here. Each check reports everything it sees on
/// every run; what it no longer sees is resolved. Dismissed and done ones stay hidden until their check stops seeing
/// them (so a battery that's replaced and later dies again is news again); muted ones never come back.
/// </summary>
public sealed class Insights(DeltaOptions options, Feedback feedback)
{
    /// <summary>
    /// Keeps the findings to what Delta's model may see now (<see cref="Compartments.Withholding"/>): set at Delta's start.
    /// Without it (a workspace's own engine, tests), nothing is withheld.
    /// </summary>
    public Withholding? Withholding { get; set; }

    private string? _sweptFor;

    /// <summary>
    /// Withholds the findings Delta's model may no longer see (made while a workspace that's Sealed now was Open): their
    /// title and detail become fixed words, and who and where they were about go; their status and the user's reactions
    /// stay. Those kept before labels were are given the label of everything it may see now, the first time. Runs before
    /// anything is read, and does nothing until what Delta's model may see changes. Returns how many it withheld.
    /// </summary>
    public int Withhold()
    {
        if (Withholding is not { } w)
        {
            return 0;
        }
        var clearance = w.Clearance();
        var key = Withholding.Key(clearance);
        if (key == _sweptFor)
        {
            return 0;
        }
        using var db = LocalDb.Open(options);
        var everything = Withholding.Store(w.Everything());
        db.Insights.Where(i => i.MadeFrom == null).ExecuteUpdate(set => set.SetProperty(i => i.MadeFrom, everything));
        var refused = db.Insights.Where(i => i.MadeFrom != null).Select(i => i.MadeFrom!).Distinct().AsEnumerable()
            .Where(made => !clearance.Allows(Withholding.Parse(made)!)).ToList();
        var withheld = db.Insights.Where(i => refused.Contains(i.MadeFrom!)).ExecuteUpdate(set => set
            .SetProperty(i => i.Title, "(withheld)").SetProperty(i => i.Detail, Withholding.Words)
            .SetProperty(i => i.Person, (string?)null).SetProperty(i => i.Link, (string?)null).SetProperty(i => i.MadeFrom, Label.DeltaPart));
        if (withheld > 0)
        {
            db.Database.ExecuteSqlRaw("PRAGMA wal_checkpoint(TRUNCATE)");  // what's withheld is overwritten where it was (secure_delete), WAL too
        }
        _sweptFor = key;
        return withheld;
    }

    /// <summary>Hidden until <paramref name="until"/> (local time): the user put it off.</summary>
    public bool Snooze(long id, DateTime until)
    {
        using var db = LocalDb.Open(options);
        return db.Insights.Where(i => i.Id == id).ExecuteUpdate(set => set.SetProperty(i => i.SnoozedUntil, until)) == 1;
    }

    /// <summary>
    /// One check's complete findings for this run: new ones are added, ones seen before are refreshed, and its earlier
    /// findings that aren't here any more are resolved. Returns the ones that are new (or back after being resolved).
    /// </summary>
    /// <param name="kinds">The kinds this check produces (what it may resolve).</param>
    /// <param name="label">What the findings were made from; by default everything Delta's model may see now.</param>
    public List<StoredInsight> Report(IReadOnlyCollection<InsightKind> kinds, IReadOnlyCollection<Insight> found, Label? label = null)
    {
        var now = DateTimeOffset.Now;
        var made = (label ?? Withholding?.Everything()) is { } l ? Withholding.Store(l) : null;
        if (made is not null && Withholding is { } w && !w.Clearance().Allows(label ?? Label.None))
        {
            _sweptFor = null;  // made from what it may no longer see: the next read withholds it
        }
        var fresh = new List<string>();
        using (var db = LocalDb.Open(options))
        {
            using var tx = db.Database.BeginTransaction();
            var reported = found.GroupBy(f => f.Key).Select(g => g.First()).ToList();
            var keys = reported.Select(i => i.Key).ToList();
            var stored = db.Insights.Where(i => keys.Contains(i.Key)).ToDictionary(i => i.Key);
            foreach (var i in reported)
            {
                var (title, detail) = (Quarantine.Clip(i.Title, 120), Quarantine.Clip(i.Detail, 400));
                if (!stored.TryGetValue(i.Key, out var s))
                {
                    s = db.Insights.Add(new StoredInsight { Key = i.Key, Kind = i.Kind, Title = title, Detail = detail, Created = now, Updated = now }).Entity;
                    fresh.Add(i.Key);
                }
                else if (s.Status == InsightStatus.Resolved)
                {
                    // Back after its check stopped seeing it: news again.
                    (s.Status, s.Created, s.Updated, s.NotifiedAt, s.Reaction) = (InsightStatus.Active, now, now, null, null);
                    fresh.Add(i.Key);
                }
                else if (s.Title != title || s.Detail != detail)
                {
                    s.Updated = now;
                }
                (s.Severity, s.Title, s.Detail, s.When, s.Person, s.Link, s.Expires, s.Card, s.MadeFrom, s.Seen) =
                    (i.Severity, title, detail, i.When, i.Person, i.Link, i.Expires, i.Card, made, now);
            }
            db.SaveChanges();
            // Whatever this check found before and not now has cleared up (muted ones stay muted). Checks that report events
            // rather than states (a watch's match) pass no kinds: theirs expire instead.
            if (kinds.Count > 0)
            {
                db.Insights.Where(i => kinds.Contains(i.Kind) && i.Seen < now && i.Status != InsightStatus.Muted && i.Status != InsightStatus.Resolved)
                    .ExecuteUpdate(set => set.SetProperty(i => i.Status, InsightStatus.Resolved).SetProperty(i => i.Updated, now));
            }
            tx.Commit();
        }
        return fresh.Count == 0 ? [] : Query(q => q.Where(i => fresh.Contains(i.Key)));
    }

    /// <summary>What to show: active, not expired, not put off till later, best first (see <see cref="Rank"/>).</summary>
    public List<StoredInsight> Active()
    {
        var scores = KindScores();
        var (now, local) = (DateTimeOffset.Now, DateTime.Now);
        return [.. Query(q => q.Where(i => i.Status == InsightStatus.Active && (i.Expires == null || i.Expires > now)
                && (i.SnoozedUntil == null || i.SnoozedUntil <= local)))
            .OrderByDescending(i => Rank(i, scores))];
    }

    public StoredInsight? Get(long id) => Query(q => q.Where(i => i.Id == id)).FirstOrDefault();

    /// <summary>One kind's insights touched in the last <paramref name="days"/> days, whatever became of them, newest first.</summary>
    public List<StoredInsight> Recent(InsightKind kind, int days)
    {
        var since = DateTimeOffset.Now.AddDays(-days);
        return [.. Query(q => q.Where(i => i.Kind == kind && i.Updated > since)).OrderByDescending(i => i.Updated)];
    }

    /// <summary>
    /// How much a kind has been worth the user's attention, from their reactions: (useful + 1) / (rated + 2), so a kind
    /// starts at 0.5 and moves with each rating. Done counts as useful.
    /// </summary>
    public Dictionary<InsightKind, (double Score, int Rated)> KindScores() => Scores(KindCounts());

    /// <summary>The same from counts (useful, rated) by kind: this engine's, or every workspace's added up.</summary>
    public static Dictionary<InsightKind, (double Score, int Rated)> Scores(IReadOnlyDictionary<InsightKind, (int Useful, int Rated)> counts) =>
        counts.ToDictionary(c => c.Key, c => ((c.Value.Useful + 1.0) / (c.Value.Rated + 2.0), c.Value.Rated));

    /// <summary>How many of each kind the user found useful (or handled), and how many they rated, ever.</summary>
    public Dictionary<InsightKind, (int Useful, int Rated)> KindCounts()
    {
        using var db = LocalDb.Open(options);
        return KindCounts(db);
    }

    /// <summary>The same, from <paramref name="db"/>.</summary>
    public static Dictionary<InsightKind, (int Useful, int Rated)> KindCounts(LocalDb db) =>
        db.Insights.GroupBy(i => i.Kind)
            .Select(g => new
            {
                g.Key,
                Useful = g.Count(i => i.Reaction == InsightReaction.Useful || i.Status == InsightStatus.Done),
                Rated = g.Count(i => i.Reaction != null || i.Status == InsightStatus.Done),
            })
            .AsEnumerable().ToDictionary(c => c.Key, c => (c.Useful, c.Rated));

    /// <summary>
    /// A kind the user keeps rating not useful (at least 3 ratings, under 30% useful) no longer interrupts: it's listed,
    /// but neither pushed nor put in the brief. Rating some useful brings it back.
    /// </summary>
    public static bool Demoted((double Score, int Rated) score) => score.Rated >= 3 && score.Score < 0.3;

    /// <summary>Severity, weighted by how useful the user finds the kind, with newer first among equals.</summary>
    public static double Rank(StoredInsight i, IReadOnlyDictionary<InsightKind, (double Score, int Rated)> scores)
    {
        var severity = i.Severity switch { InsightSeverity.Urgent => 3.0, InsightSeverity.Soon => 2.0, _ => 1.0 };
        var weight = scores.TryGetValue(i.Kind, out var s) ? 0.5 + s.Score : 1.0;
        var ageDays = (DateTimeOffset.Now - i.Created).TotalDays;
        return severity * weight - Math.Min(ageDays, 7) * 0.05;
    }

    /// <summary>The user's reaction (<see cref="InsightAction"/>). Returns false for an unknown id.</summary>
    public bool React(long id, InsightAction action, string via)
    {
        if (Get(id) is not { } insight)
        {
            return false;
        }
        using (var db = LocalDb.Open(options))
        {
            var found = db.Insights.Where(i => i.Id == id);
            _ = action switch
            {
                InsightAction.Useful => found.ExecuteUpdate(set => set.SetProperty(i => i.Reaction, InsightReaction.Useful)),
                InsightAction.NotUseful => found.ExecuteUpdate(set => set.SetProperty(i => i.Reaction, InsightReaction.NotUseful)),
                InsightAction.Dismiss => found.ExecuteUpdate(set => set.SetProperty(i => i.Status, InsightStatus.Dismissed)),
                InsightAction.Done => found.ExecuteUpdate(set => set.SetProperty(i => i.Status, InsightStatus.Done)),
                InsightAction.Mute => found.ExecuteUpdate(set => set.SetProperty(i => i.Status, InsightStatus.Muted)),
                _ => 0,
            };
        }
        feedback.Record(FeedbackKind.Insight, insight.Key, Feedback.Signal(action), insight.Title, via);
        return true;
    }

    public void MarkNotified(long id)
    {
        var now = DateTimeOffset.Now;
        using var db = LocalDb.Open(options);
        db.Insights.Where(i => i.Id == id).ExecuteUpdate(set => set.SetProperty(i => i.NotifiedAt, now));
    }

    private List<StoredInsight> Query(Func<IQueryable<StoredInsight>, IQueryable<StoredInsight>> where)
    {
        Withhold();
        using var db = LocalDb.Open(options);
        return [.. where(db.Insights.AsNoTracking())];
    }
}
