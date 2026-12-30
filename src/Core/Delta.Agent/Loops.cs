using System.Globalization;
using System.Text.Json.Serialization;
using Delta.Agent.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Delta.Agent;

/// <summary>Which way a loop goes: something the user owes someone, or is waiting on from someone.</summary>
[JsonConverter(typeof(CamelCaseEnum<LoopDirection>))]
public enum LoopDirection
{
    /// <summary>The user owes it.</summary>
    Mine,

    /// <summary>The user is waiting on it.</summary>
    Theirs,
}

/// <summary>Where a loop was found.</summary>
[JsonConverter(typeof(CamelCaseEnum<LoopSource>))]
public enum LoopSource
{
    Email,

    /// <summary>An email the user sent, waiting on an answer.</summary>
    EmailSent,

    Meeting, Text, Voicemail, Note,

    /// <summary>Added by hand (the app, the website, a tool).</summary>
    Manual,

    /// <summary>"Next time I talk to Robin, ask about..." (<see cref="PersonReminders"/>).</summary>
    WhenTalking,

    /// <summary>Another workspace's, which didn't say (a Sealed one's, or one linked across the line).</summary>
    Unknown,
}

/// <summary>Where a loop stands.</summary>
[JsonConverter(typeof(CamelCaseEnum<LoopStatus>))]
public enum LoopStatus
{
    Open,

    /// <summary>The user did it.</summary>
    Done,

    /// <summary>The user won't: closed, and nothing learned from it.</summary>
    WontDo,

    /// <summary>Not the user's (or not a thing at all): closed by the user or one of Delta's checks, with a <see cref="LoopReason"/>.</summary>
    NotMine,

    /// <summary>Closed by what happened: they answered, the user replied.</summary>
    Resolved,

    /// <summary>Someone else on the thread answered it.</summary>
    Handled,

    /// <summary>One of another loop's origins (<see cref="StoredLoop.MergedInto"/>): hidden, but kept.</summary>
    Merged,

    /// <summary>Deleted as never real: kept so its source isn't read into a loop again.</summary>
    Deleted,
}

/// <summary>Who closed a loop on purpose: the user, or one of Delta's checks (for the user to review).</summary>
[JsonConverter(typeof(CamelCaseEnum<LoopCloser>))]
public enum LoopCloser
{
    User,
    Delta,
}

/// <summary>
/// Why: what the app sends with a status, why a loop was closed as not the user's, and why the user judged an extracted loop
/// as they did (<see cref="LoopLabel"/>).
/// </summary>
[JsonConverter(typeof(CamelCaseEnum<LoopReason>))]
public enum LoopReason
{
    /// <summary>Not the user's: it was asked of someone else.</summary>
    SomeoneElse,

    /// <summary>Not a thing: nothing was really asked or promised.</summary>
    NoAsk,

    /// <summary>Mine and theirs the wrong way round.</summary>
    WrongDirection,

    /// <summary>A small thing asked in the moment, done then and there ("can you open the door"): real, but not worth tracking.</summary>
    InTheMoment,

    Other,

    /// <summary>Real: the user did it.</summary>
    Done,

    /// <summary>Real: the user reopened it after Delta closed it.</summary>
    Reopened,

    /// <summary>The user agrees with a closure Delta made (it stays closed, and teaches).</summary>
    Confirm,
}

/// <summary>Who does a to-do several people share (docs/architecture/household.md, "Who does what").</summary>
[JsonConverter(typeof(CamelCaseEnum<LoopDoing>))]
public enum LoopDoing
{
    /// <summary>Whoever gets to it: done when one of them says so.</summary>
    Either,

    /// <summary>One person (<see cref="Loop.Doer"/>): only they're reminded. Anyone can still mark it done.</summary>
    One,

    /// <summary>Everyone, each their own part: done when all have (<see cref="Loop.Did"/>).</summary>
    Both,
}

/// <summary>An open loop: something the user owes someone ("mine") or is waiting on from someone ("theirs").</summary>
/// <param name="Context">Where it came from, for display (meeting title, email subject...).</param>
/// <param name="Quote">The sentence in the source this loop came from (verbatim), once found.</param>
/// <param name="Due">When it's meant to happen: "tonight", "on Friday". With no <paramref name="Deadline"/>, also the latest.</param>
/// <param name="SnoozedUntil">Hidden until this day (from its start) or local time, if snoozed.</param>
/// <param name="Deadline">The latest it can happen, when that's later than <paramref name="Due"/> or there's no when:
/// "I have until the 17th". It's only overdue after this.</param>
public sealed record Loop(long Id, LoopDirection Direction, LoopSource Source, string Account, string Person, string What, DateOnly? Due,
    DateTimeOffset Since, LoopStatus Status, DateTimeOffset? ResolvedAt, string Context, string? SourceRef = null, string? ThreadId = null,
    string? Quote = null, WallTime? SnoozedUntil = null, DateOnly? Deadline = null)
{
    public LoopDoing Doing { get; init; }

    /// <summary>Who does it, when it's one person's: their id ("" is whoever runs the workspace).</summary>
    public string? Doer { get; init; }

    /// <summary>Who has done their part, or did it: their ids.</summary>
    public IReadOnlyList<string> Did { get; init; } = [];

    /// <summary>
    /// Whether it's <paramref name="person"/>'s to do (or, closed, theirs that was done): what someone else does, and what's
    /// left once a person's own part is done, isn't theirs to be reminded of.
    /// </summary>
    public bool IsFor(string person) => Status != LoopStatus.Open ? Did.Count == 0 || Did.Contains(person)
        : Doing switch
        {
            LoopDoing.One => (Doer ?? "") == person,
            LoopDoing.Both => !Did.Contains(person),
            _ => true,
        };

    /// <summary>The day after which it's overdue: the deadline, else when.</summary>
    public DateOnly? Latest => Deadline ?? Due;

    /// <summary>
    /// The day that matters on <paramref name="today"/>: when, until it has passed; then the deadline while that's still ahead
    /// (it rolls on); then the latest (overdue). IsDeadline says which it is.
    /// </summary>
    public (DateOnly? Day, bool IsDeadline) Next(DateOnly today) =>
        Due is { } d && d >= today ? (d, false)
        : Deadline is { } x ? (x, true)
        : (Due, false);

    /// <summary>Past the latest day it could happen.</summary>
    public bool Overdue(DateOnly today) => Latest is { } l && l < today;

    /// <summary>"due Wed Dec 2", "deadline Thu Dec 17", or "due Wed Dec 2, deadline Thu Dec 17" for the model and notices.</summary>
    public string DatesText() =>
        Loops.DayText(Due) is { } d ? (Loops.DayText(Deadline) is { } x ? $"due {d}, deadline {x}" : $"due {d}")
        : Loops.DayText(Deadline) is { } y ? $"deadline {y}" : "";
}

/// <summary>A loop plus what's needed to find its source again (for the quote).</summary>
public sealed record LoopSourceInfo(Loop Loop, bool QuoteChecked, long? SentUid, long? SentValidity);

/// <summary>
/// Loops other workspaces hold (Delta's picture; Id 0, a Sealed one's as "Something in Work"), so what's read across your
/// day (the brief, reflection, errands) sees every workspace's. Only in Delta's process.
/// </summary>
public interface IOtherLoops
{
    List<Loop> Loops(LoopDirection? direction, bool includeClosed);
}

/// <summary>A loop as an engine keeps it (<see cref="Loops"/>).</summary>
[EntityTypeConfiguration(typeof(StoredLoopConfiguration))]
[Syncs(SyncEntity.Loop, nameof(Status), nameof(Due), nameof(Deadline), nameof(SnoozedUntil), nameof(What), nameof(Person))]
[Logged("loop", "Open item", nameof(What), Quiet = [nameof(SourceRef), nameof(ThreadId), nameof(SubjectNorm), nameof(Context), nameof(SentUid), nameof(SentValidity), nameof(Labeled), nameof(Quote), nameof(QuoteChecked), nameof(QuoteVersion), nameof(Reviewed), nameof(ResolvedAt), nameof(Edited), nameof(DatesSet), nameof(ShareKey), nameof(AddedBy)],
    NotRestored = "The item comes back, but not what Delta worked out to check it.")]
public sealed class StoredLoop
{
    public long Id { get; set; }

    public LoopDirection Direction { get; set; }

    public LoopSource Source { get; set; }

    /// <summary>The mailbox an email's loop is from; "" for the rest.</summary>
    public string Account { get; set; } = "";

    public required string Person { get; set; }

    /// <summary>Their email address, when the loop came from email.</summary>
    public string? Address { get; set; }

    public required string What { get; set; }

    public DateOnly? Due { get; set; }

    /// <summary>The latest it can happen (<see cref="Loop.Deadline"/>).</summary>
    public DateOnly? Deadline { get; set; }

    /// <summary>When it was said (the source's time).</summary>
    public DateTimeOffset Created { get; set; }

    /// <summary>
    /// What it came from (an email's message id, "capture:12", "text:..."): with source, direction and wording, one loop per
    /// thing read, so reading the source again makes none twice. Null for one added by hand.
    /// </summary>
    public string? SourceRef { get; set; }

    /// <summary>The email thread, when there is one; "" otherwise.</summary>
    public string ThreadId { get; set; } = "";

    /// <summary>The email subject without Re:/Fwd: (<see cref="MailTriage.NormalizeSubject"/>); "" otherwise.</summary>
    public string SubjectNorm { get; set; } = "";

    public string Context { get; set; } = "";

    public LoopStatus Status { get; set; } = LoopStatus.Open;

    public DateTimeOffset? ResolvedAt { get; set; }

    /// <summary>The sent message waiting on an answer (an email-sent loop), for its Gmail label.</summary>
    public long? SentUid { get; set; }

    public long? SentValidity { get; set; }

    /// <summary>The sent message carries the "Awaiting Reply" label.</summary>
    public bool Labeled { get; set; }

    public string? Quote { get; set; }

    /// <summary>The quote was looked for (found or not), under <see cref="QuoteVersion"/>.</summary>
    public bool QuoteChecked { get; set; }

    public int QuoteVersion { get; set; } = 1;

    public WallTime? SnoozedUntil { get; set; }

    /// <summary>Who closed it on purpose; null for a closure that followed from what happened (a reply).</summary>
    public LoopCloser? ClosedBy { get; set; }

    /// <summary>Why it was closed as not the user's.</summary>
    public LoopReason? CloseReason { get; set; }

    /// <summary>Delta's own explanation of a closure, shown when the user reviews it.</summary>
    public string? CloseNote { get; set; }

    /// <summary>The user has looked at Delta's closure.</summary>
    public bool Reviewed { get; set; }

    /// <summary>The loop this one is an origin of (status <see cref="LoopStatus.Merged"/>).</summary>
    public long? MergedInto { get; set; }

    /// <summary>The user rewrote it: a merge doesn't change its wording or person.</summary>
    public bool Edited { get; set; }

    /// <summary>The user set a day by hand: a re-check doesn't change them.</summary>
    public bool DatesSet { get; set; }

    /// <summary>Who does it, where several people share it (<see cref="Loop.Doing"/>).</summary>
    public LoopDoing Doing { get; set; }

    public string? Doer { get; set; }

    public List<string> Did { get; set; } = [];

    /// <summary>What it's known by to the Delta that brought it here from another workspace (<see cref="Handover"/>); null: it wasn't.</summary>
    public string? ShareKey { get; set; }

    /// <summary>Who added it by hand (<see cref="Viewer"/>): a member's id, "" for whoever runs the workspace; null: not known, or nobody did.</summary>
    public string? AddedBy { get; set; }
}

internal sealed class StoredLoopConfiguration : IEntityTypeConfiguration<StoredLoop>
{
    public void Configure(EntityTypeBuilder<StoredLoop> loop)
    {
        loop.HasIndex(l => new { l.Source, l.SourceRef, l.Direction, l.What }).IsUnique();
        loop.HasIndex(l => new { l.Status, l.Direction });
        loop.HasIndex(l => l.SourceRef);
        loop.HasIndex(l => l.ShareKey).IsUnique();
    }
}

/// <summary>The text of a source Delta doesn't otherwise keep (a voicemail transcript, a note), for its loops' quotes.</summary>
public sealed class LoopSourceText
{
    [System.ComponentModel.DataAnnotations.Key]
    public required string SourceRef { get; set; }

    public required string Text { get; set; }

    public DateTimeOffset Created { get; set; }
}

/// <summary>
/// One store for open loops from every source. Each source adapter extracts items with the quarantined model and adds them
/// here; items close when the person responds through any channel (for "theirs"), when the user replies (for "mine" from
/// email), or by hand. An engine's: Delta's process keeps no loops of its own (every workspace's come through the picture), so
/// there its reads find none. Resolution looks at the engine's stored emails.
/// </summary>
public sealed class Loops
{
    public const LoopDirection Mine = LoopDirection.Mine;
    public const LoopDirection Theirs = LoopDirection.Theirs;

    private readonly DeltaOptions _options;
    private readonly ILogger<Loops> _log;

    public Loops(DeltaOptions options, ILogger<Loops> log)
    {
        _options = options;
        _log = log;
    }

    private EngineDb Db() => EngineDb.Open(_options);

    /// <summary>What a read finds: the engine's, or <paramref name="none"/> in Delta's process.</summary>
    private T Read<T>(Func<EngineDb, T> read, T none)
    {
        if (!_options.Engine)  // read now: Delta's process is told it isn't one as it starts
        {
            return none;
        }
        using var db = Db();
        return read(db);
    }

    // ---- adding ---------------------------------------------------------------

    /// <summary>
    /// A loop's two days, made consistent: a deadline only counts when it's after when (one on or before it is the same day,
    /// so the earlier of the two is when and there's no separate deadline).
    /// </summary>
    public static (DateOnly? Due, DateOnly? Deadline) Dates(DateOnly? due, DateOnly? deadline) =>
        due is { } d && deadline is { } x && x <= d ? (x, null) : (due, deadline);

    /// <summary>A day a reader worked out ("2026-12-02", else "" or anything): the day, or null.</summary>
    public static DateOnly? Day(string? text) => Days.Parse(Quarantine.DateOrNull(text));

    /// <summary>"Wed Dec 2" for a day, else null.</summary>
    public static string? DayText(DateOnly? day) => day?.ToString("ddd MMM d", CultureInfo.InvariantCulture);

    /// <summary>
    /// What every reader is told about a loop's two days (its schema has <c>due</c> and <c>deadline</c>, both YYYY-MM-DD or "").
    /// </summary>
    public const string DatesInstructions =
        "due = when it's meant to happen, if said or plain (\"tonight\", \"on Friday\", \"tomorrow morning\"); deadline = the latest " +
        "it can be done, if said (\"by the 17th\", \"I have until Friday\", \"before the end of the month\"). A bare \"by Friday\" is a " +
        "deadline only. Both can be given (\"help me with it tonight; it's due the 17th\": due today, deadline the 17th). Work each " +
        "out from the date of the message it's in, YYYY-MM-DD, else \"\". ";

    /// <summary>Adds a loop; returns its id, or null if this source item was already recorded.</summary>
    /// <param name="due">When it's meant to happen; <paramref name="deadline"/>: the latest (see <see cref="Loop"/>).</param>
    public long? Add(LoopDirection direction, LoopSource source, string account, string person, string? address, string what, DateOnly? due,
        DateTimeOffset since, string? sourceRef, string? threadId = null, string? subjectNorm = null, string? context = null,
        (uint Uid, uint Validity)? sent = null, LoopStatus status = LoopStatus.Open, DateOnly? deadline = null)
    {
        (due, deadline) = Dates(due, deadline);
        sourceRef = string.IsNullOrEmpty(sourceRef) ? null : sourceRef;
        using var db = Db();
        // The same meeting notes often arrive in both accounts (or twice): skip a near-identical item for the same person from
        // the same day. One you deleted still counts against a source (it isn't made again) but not against adding it yourself.
        // One that's hidden from whoever adds this isn't there for them: theirs is another.
        var hidden = Hidden();
        if (SameDay(db, direction, person, what, since).Where(l => hidden.Sees(l.Id)).Any(l => source != LoopSource.Manual || l.Status != LoopStatus.Deleted)
            || (sourceRef is not null && db.Loops.Any(l => l.Source == source && l.SourceRef == sourceRef && l.Direction == direction && l.What == what)))
        {
            return null;
        }
        var loop = new StoredLoop
        {
            Direction = direction, Source = source, Account = account, Person = person, Address = address, What = what, Due = due, Deadline = deadline,
            Created = since, SourceRef = sourceRef, ThreadId = threadId ?? "", SubjectNorm = subjectNorm ?? "", Context = context ?? "", Status = status,
            AddedBy = source == LoopSource.Manual ? Viewer.Current : null,
            ResolvedAt = status == LoopStatus.Open ? null : since, SentUid = sent?.Uid, SentValidity = sent?.Validity,
        };
        db.Loops.Add(loop);
        try
        {
            db.SaveChanges();
        }
        catch (DbUpdateException) when (sourceRef is not null)
        {
            return null;  // the same source item, added meanwhile
        }
        if (status == LoopStatus.Open)
        {
            Added?.Invoke();  // LoopMerge looks for the same task from elsewhere
        }
        return loop.Id;
    }

    /// <summary>Loops going this way for the same person, from the same day, that read the same (their first 40 letters).</summary>
    private static List<StoredLoop> SameDay(EngineDb db, LoopDirection direction, string person, string what, DateTimeOffset since)
    {
        var day = since.ToLocalTime().Date;
        var (from, to) = (new DateTimeOffset(day, TimeZoneInfo.Local.GetUtcOffset(day)), new DateTimeOffset(day.AddDays(1), TimeZoneInfo.Local.GetUtcOffset(day.AddDays(1))));
        var lower = person.ToLower(CultureInfo.InvariantCulture);
        return [.. db.Loops.Where(l => l.Direction == direction && l.Person.ToLower() == lower && l.Created >= from && l.Created < to).AsEnumerable()
            .Where(l => Start(l.What) == Start(what))];
    }

    private static string Start(string what) => what.ToLowerInvariant() is var w && w.Length > 40 ? w[..40] : w;

    /// <summary>The newest loop going this way for the same person that reads the same (the one an added duplicate is).</summary>
    public long? Like(LoopDirection direction, string person, string what) => Read(db =>
    {
        var lower = person.ToLower(CultureInfo.InvariantCulture);
        var hidden = Hidden();
        return db.Loops.Where(l => l.Direction == direction && l.Person.ToLower() == lower).OrderByDescending(l => l.Id)
            .Select(l => new { l.Id, l.What }).AsEnumerable().FirstOrDefault(l => Start(l.What) == Start(what) && hidden.Sees(l.Id))?.Id;
    }, null);

    /// <summary>A loop was added (from any source).</summary>
    public event Action? Added;

    /// <summary>
    /// Makes two loops for the same task one (<see cref="LoopMerge"/>). <paramref name="duplicateId"/> becomes an origin of
    /// <paramref name="keepId"/>: hidden from every list (status merged, merged into the kept one), but kept, so its source
    /// still counts as read and still closes the task when it's answered, and the loop shows where it came from. The kept one
    /// takes the combined wording, person and due date when given (not over what the user wrote themselves), else the
    /// duplicate's due date if it had none. False if either isn't open any more.
    /// </summary>
    public bool Merge(long duplicateId, long keepId, string? what = null, string? person = null, DateOnly? due = null, DateOnly? deadline = null)
    {
        (due, deadline) = Dates(due, deadline);
        using var db = Db();
        using var tx = db.Database.BeginTransaction();
        if (db.Loops.Find(duplicateId) is not { Status: LoopStatus.Open } dup || db.Loops.Find(keepId) is not { Status: LoopStatus.Open } keep)
        {
            return false;
        }
        (dup.Status, dup.MergedInto, dup.ResolvedAt, dup.ClosedBy, dup.CloseReason, dup.CloseNote) = (LoopStatus.Merged, keepId, null, null, null, null);
        keep.Due = due ?? keep.Due ?? dup.Due;
        keep.Deadline = deadline ?? keep.Deadline ?? dup.Deadline;
        if (!keep.Edited)
        {
            keep.What = what ?? keep.What;
            keep.Person = person ?? keep.Person;
        }
        keep.Quote ??= dup.Quote;
        db.SaveChanges();
        db.Loops.Where(l => l.MergedInto == duplicateId).ExecuteUpdate(s => s.SetProperty(l => l.MergedInto, keepId));
        tx.Commit();
        return true;
    }

    /// <summary>Takes an origin back out of the loop it was merged into: two tasks after all. False if it isn't merged.</summary>
    public bool Separate(long originId)
    {
        using var db = Db();
        return db.Loops.Where(l => l.Id == originId && l.Status == LoopStatus.Merged)
            .ExecuteUpdate(s => s.SetProperty(l => l.Status, LoopStatus.Open).SetProperty(l => l.MergedInto, (long?)null)) == 1;
    }

    /// <summary>The loop an origin was merged into (or itself when it wasn't), following merges of merges.</summary>
    public long MergedInto(long id) => Read(db =>
    {
        for (var hops = 0; hops < 10; hops++)
        {
            if (db.Loops.Where(l => l.Id == id && l.Status == LoopStatus.Merged).Select(l => l.MergedInto).FirstOrDefault() is not { } next)
            {
                break;
            }
            id = next;
        }
        return id;
    }, id);

    /// <summary>The loops merged into each loop (its other origins), by the loop they're in.</summary>
    public Dictionary<long, List<Loop>> Origins() => Read(db =>
        db.Loops.AsNoTracking().Where(l => l.Status == LoopStatus.Merged && l.MergedInto != null).OrderBy(l => l.Created).ToList()
            .GroupBy(l => l.MergedInto!.Value).ToDictionary(g => g.Key, g => g.Select(l => AsLoop(l)).ToList()), []);

    /// <summary>
    /// After a check closed some origins (a reply in their thread): the loops they're in close the same way, and the origins
    /// stay origins.
    /// </summary>
    private static void CloseThroughOrigins(EngineDb db)
    {
        var closed = db.Loops.Where(o => o.MergedInto != null && o.Status != LoopStatus.Merged && o.Status != LoopStatus.Open && o.Status != LoopStatus.Deleted)
            .ToList();
        foreach (var into in closed.GroupBy(o => o.MergedInto!.Value))
        {
            if (db.Loops.Find(into.Key) is { Status: LoopStatus.Open } loop)
            {
                (loop.Status, loop.ResolvedAt) = (into.First().Status, into.First().ResolvedAt);
            }
        }
        foreach (var origin in db.Loops.Where(o => o.MergedInto != null && o.Status != LoopStatus.Merged && o.Status != LoopStatus.Deleted))
        {
            (origin.Status, origin.ResolvedAt) = (LoopStatus.Merged, null);
        }
        db.SaveChanges();
    }

    public bool Exists(LoopSource source, string sourceRef) => Read(db => db.Loops.Any(l => l.Source == source && l.SourceRef == sourceRef), false);

    /// <summary>
    /// One-time: turn already-triaged emails into "mine" loops (needs a reply, or a request/commitment), closed if the user has
    /// replied since. Called by MailTriage once its emails are there.
    /// </summary>
    public void BackfillMineFromEmails()
    {
        using var db = Db();
        if (db.Loops.Any(l => l.Direction == Mine && l.Source == LoopSource.Email))
        {
            return;
        }
        var loops = db.Emails.AsNoTracking().Where(e => (e.NeedsReply || (e.Commitment ?? "") != "") && e.MessageId != "").ToList()
            .Select(e => new StoredLoop
            {
                Direction = Mine, Source = LoopSource.Email, Account = e.Account, Person = e.Person, Address = e.FromAddress,
                What = e.Commitment is { Length: > 0 } c ? c : "Reply: " + (e.Summary.Length > 0 ? e.Summary : e.Subject), Due = e.Due, Created = e.Date,
                SourceRef = e.MessageId, ThreadId = e.ThreadId, SubjectNorm = e.SubjectNorm, Context = e.Subject,
                Status = e.Replied ? LoopStatus.Resolved : LoopStatus.Open, ResolvedAt = e.Replied ? e.Date : null,
            })
            .DistinctBy(l => (l.SourceRef, l.What)).ToList();
        db.Loops.AddRange(loops);
        db.SaveChanges();
        _log.LogInformation("Added open loops for previously triaged emails.");
    }

    // ---- resolving --------------------------------------------------------------

    /// <summary>
    /// Someone wrote in (any account/channel): close what the user was waiting on from them — a reply referencing the original,
    /// the same thread, or the same person on the same subject.
    /// </summary>
    public int ResolveFromPerson(string account, string person, string threadId, string subjectNorm, string selfRef, string refs, DateTimeOffset date)
    {
        var ids = refs.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var lower = person.ToLower(CultureInfo.InvariantCulture);
        using var db = Db();
        var n = db.Loops
            .Where(l => (l.Status == LoopStatus.Open || l.Status == LoopStatus.Merged) && l.Direction == Theirs && l.Created < date
                && (l.SourceRef ?? "") != selfRef
                && (ids.Contains(l.SourceRef)
                    || (l.ThreadId != "" && l.Account == account && l.ThreadId == threadId && l.Person.ToLower() == lower)
                    || (l.Person.ToLower() == lower && l.SubjectNorm != "" && l.SubjectNorm == subjectNorm)))
            .ExecuteUpdate(s => s.SetProperty(l => l.Status, LoopStatus.Resolved).SetProperty(l => l.ResolvedAt, date));
        CloseThroughOrigins(db);
        if (n > 0)
        {
            _log.LogInformation("{Person} wrote back: closed {Count} waiting-on item(s).", person, n);
        }
        return n;
    }

    /// <summary>
    /// Their answer came in to another workspace (Delta matched a message there that references this loop's): a waiting-on
    /// loop is done, as when it comes in here. False when it isn't an open waiting-on loop.
    /// </summary>
    public bool ResolveAnsweredElsewhere(long id, DateTimeOffset at)
    {
        using var db = Db();
        var n = db.Loops.Where(l => l.Id == id && (l.Status == LoopStatus.Open || l.Status == LoopStatus.Merged) && l.Direction == Theirs)
            .ExecuteUpdate(s => s.SetProperty(l => l.Status, LoopStatus.Resolved).SetProperty(l => l.ResolvedAt, at));
        CloseThroughOrigins(db);
        return n > 0;
    }

    /// <summary>For a new "theirs" item from a backfill: is the answer already among stored emails?</summary>
    public bool ResolveIfAlreadyAnswered(long id)
    {
        using var db = Db();
        if (db.Loops.Find(id) is not { } loop)
        {
            return false;
        }
        var reference = $" {loop.SourceRef} ";
        var lower = loop.Person.ToLower(CultureInfo.InvariantCulture);
        var answered = db.Emails
            .Where(e => e.Date > loop.Created && ((loop.SourceRef != null && (" " + e.Refs + " ").Contains(reference))
                || (loop.ThreadId != "" && e.Account == loop.Account && e.ThreadId == loop.ThreadId && e.Person.ToLower() == lower)
                || (e.Person.ToLower() == lower && loop.SubjectNorm != "" && e.SubjectNorm == loop.SubjectNorm)))
            .OrderBy(e => e.Date).Select(e => (DateTimeOffset?)e.Date).FirstOrDefault();
        if (answered is null)
        {
            return false;
        }
        (loop.Status, loop.ResolvedAt) = (LoopStatus.Resolved, answered);
        db.SaveChanges();
        return true;
    }

    /// <summary>"Mine" loops from emails the user has since replied to (from any account) are done.</summary>
    public int ResolveRepliedEmails()
    {
        using var db = Db();
        var replied = db.Emails.Where(e => e.Replied).Select(e => e.MessageId);
        var n = db.Loops.Where(l => (l.Status == LoopStatus.Open || l.Status == LoopStatus.Merged) && l.Direction == Mine && l.Source == LoopSource.Email
                && replied.Contains(l.SourceRef!))
            .ExecuteUpdate(s => s.SetProperty(l => l.Status, LoopStatus.Resolved).SetProperty(l => l.ResolvedAt, DateTimeOffset.Now));
        CloseThroughOrigins(db);
        return n;
    }

    /// <summary>
    /// "Mine" email loops in group threads where someone else (not the original sender, not the user) wrote after the
    /// question: somebody else handled it. Status "handled" (hidden from open lists).
    /// </summary>
    public int ResolveHandledByOthers()
    {
        using var db = Db();
        var n = db.Loops.Where(l => (l.Status == LoopStatus.Open || l.Status == LoopStatus.Merged) && l.Direction == Mine && l.Source == LoopSource.Email
                && db.Emails.Any(e => e.MessageId == l.SourceRef && e.ThreadId != ""
                    && db.Emails.Any(e2 => e2.Account == e.Account && e2.ThreadId == e.ThreadId && e2.Date > e.Date
                        && e2.FromAddress.ToLower() != e.FromAddress.ToLower())))
            .ExecuteUpdate(s => s.SetProperty(l => l.Status, LoopStatus.Handled).SetProperty(l => l.ResolvedAt, DateTimeOffset.Now));
        CloseThroughOrigins(db);
        if (n > 0)
        {
            _log.LogInformation("Closed {Count} 'you owe' item(s) someone else answered in the thread.", n);
        }
        return n;
    }

    /// <summary>
    /// Sets one loop's status (open reopens it: the closure is forgotten). The user's own changes go through
    /// <see cref="Corrections.ApplyUserStatus"/>, which also learns from them.
    /// </summary>
    /// <param name="closedBy">The user or Delta (one of its checks decided), or null for closures that follow from what happened (a reply).</param>
    /// <param name="reason">For not mine: why.</param>
    /// <param name="note">Delta's own explanation of a closure, shown when the user reviews it.</param>
    public bool SetStatus(long id, LoopStatus status, LoopCloser? closedBy = null, LoopReason? reason = null, string? note = null)
    {
        using var db = Db();
        if (db.Loops.Find(id) is not { } loop || loop.Status == LoopStatus.Deleted)
        {
            return false;
        }
        (loop.Status, loop.ResolvedAt, loop.ClosedBy, loop.CloseReason, loop.CloseNote) =
            (status, status == LoopStatus.Open ? null : DateTimeOffset.Now, closedBy, reason, note is null ? null : Quarantine.Clip(note, 300));
        if (status != LoopStatus.Open)
        {
            loop.Reviewed = false;
        }
        else
        {
            loop.Did = [];
        }
        db.SaveChanges();
        return true;
    }

    /// <summary>Says who does it. Parts done before count only while it stays everyone's.</summary>
    public bool SetDoing(long id, LoopDoing doing, string? doer)
    {
        using var db = Db();
        if (db.Loops.Find(id) is not { } loop || loop.Status == LoopStatus.Deleted)
        {
            return false;
        }
        if (loop.Doing != doing && loop.Status == LoopStatus.Open)
        {
            loop.Did = [];
        }
        (loop.Doing, loop.Doer) = (doing, doing == LoopDoing.One ? doer ?? "" : null);
        db.SaveChanges();
        return true;
    }

    /// <summary>Someone did it, or their part; returns who has by now.</summary>
    public IReadOnlyList<string> AddDid(long id, string person)
    {
        using var db = Db();
        if (db.Loops.Find(id) is not { } loop)
        {
            return [];
        }
        if (!loop.Did.Contains(person))
        {
            loop.Did = [.. loop.Did, person];
            db.SaveChanges();
        }
        return loop.Did;
    }

    /// <summary>Someone's own part isn't done after all: it's open again, and the others' parts stay done.</summary>
    public void UndoDid(long id, string person)
    {
        using var db = Db();
        if (db.Loops.Find(id) is not { } loop)
        {
            return;
        }
        loop.Did = [.. loop.Did.Where(p => p != person)];
        (loop.Status, loop.ResolvedAt, loop.ClosedBy, loop.CloseReason, loop.CloseNote) = (LoopStatus.Open, null, null, null, null);
        db.SaveChanges();
    }

    /// <summary>Those that waited only for someone who's gone, or may no longer change them, are done.</summary>
    /// <param name="doers">Who may do one, by its number.</param>
    public int SettleParts(Func<long, IReadOnlyCollection<string>> doers)
    {
        using var db = Db();
        var done = db.Loops.Where(l => l.Status == LoopStatus.Open && l.Doing == LoopDoing.Both).ToList()
            .Where(l => l.Did.Count > 0 && doers(l.Id).All(l.Did.Contains)).ToList();
        foreach (var l in done)
        {
            (l.Status, l.ResolvedAt, l.ClosedBy) = (LoopStatus.Done, DateTimeOffset.Now, LoopCloser.User);
        }
        if (done.Count > 0)
        {
            db.SaveChanges();
        }
        return done.Count;
    }

    /// <summary>One of Delta's checks decided this isn't the user's (or isn't an item): closed as not mine, for the user to review.</summary>
    public bool CloseByDelta(long id, LoopReason reason, string? note) => SetStatus(id, LoopStatus.NotMine, LoopCloser.Delta, reason, note);

    /// <summary>The user has seen Delta's closure (kept it closed or reopened it): it leaves the review list.</summary>
    public void MarkReviewed(long id)
    {
        using var db = Db();
        db.Loops.Where(l => l.Id == id).ExecuteUpdate(s => s.SetProperty(l => l.Reviewed, true));
    }

    /// <summary>
    /// Rewrites a loop by hand (the website's editor): what it is, who it's with, and which way it goes. Null leaves a field
    /// as it is. The sync clock stamps each changed field, so a phone edit made earlier loses to this one.
    /// </summary>
    public bool Edit(long id, string? what, string? person, LoopDirection? direction)
    {
        using var db = Db();
        if (db.Loops.Find(id) is not { } loop || loop.Status == LoopStatus.Deleted)
        {
            return false;
        }
        (loop.What, loop.Person, loop.Direction, loop.Edited) = (what ?? loop.What, person ?? loop.Person, direction ?? loop.Direction, true);
        db.SaveChanges();
        return true;
    }

    /// <summary>
    /// Deletes a loop for good (one that was never real). Its source item stays recorded as read: a re-read would add it again
    /// without its row, so a deleted loop is kept as deleted instead. Loops added by hand have no source to re-read and are
    /// removed outright.
    /// </summary>
    public bool Delete(long id)
    {
        using var db = Db();
        if (db.Loops.Find(id) is not { } loop)
        {
            return false;
        }
        if (loop.SourceRef is null)
        {
            db.Loops.Remove(loop);
        }
        else
        {
            (loop.Status, loop.ResolvedAt) = (LoopStatus.Deleted, DateTimeOffset.Now);
        }
        db.SaveChanges();
        return true;
    }

    /// <summary>
    /// Removes the loops a source made that are still open, outright (a re-read of a capture replaces them, and a deleted
    /// capture takes them along). The ones the user closed or acted on stay. Returns how many went.
    /// </summary>
    public int Forget(string sourceRef)
    {
        using var db = Db();
        using var tx = db.Database.BeginTransaction();
        var going = db.Loops.Where(l => l.SourceRef == sourceRef && l.Status == LoopStatus.Open).Select(l => l.Id);
        db.Loops.Where(l => l.Status == LoopStatus.Merged && l.MergedInto != null && going.Contains(l.MergedInto.Value))
            .ExecuteUpdate(s => s.SetProperty(l => l.Status, LoopStatus.Open).SetProperty(l => l.MergedInto, (long?)null));
        var n = db.Loops.Where(l => l.SourceRef == sourceRef && l.Status == LoopStatus.Open).ExecuteDelete();
        tx.Commit();
        return n;
    }

    public LoopReason? CloseReason(long id) => Read(db => db.Loops.Where(l => l.Id == id).Select(l => l.CloseReason).FirstOrDefault(), null);

    /// <summary>Loops Delta closed as not the user's that the user hasn't looked at yet, newest first.</summary>
    public List<(Loop Loop, LoopReason Reason, string? Note)> DeltaClosures(int days = 60) => Read(db =>
    {
        var since = DateTimeOffset.Now.AddDays(-days);
        var closed = db.Loops.AsNoTracking().Where(l => l.Status == LoopStatus.NotMine && l.ClosedBy == LoopCloser.Delta && !l.Reviewed).ToList()
            .Where(l => (l.ResolvedAt ?? l.Created) >= since).OrderByDescending(l => l.ResolvedAt).ToList();
        var threads = Threads(db, closed);
        return closed.Select(l => (AsLoop(l, threads), l.CloseReason ?? LoopReason.Other, l.CloseNote)).ToList();
    }, []);

    /// <summary>Open loops matching a person or words (the user says they're done).</summary>
    public List<long> Matching(string match, LoopDirection? direction = null) => Read(db =>
    {
        var like = $"%{match}%";
        return db.Loops.Where(l => l.Status == LoopStatus.Open && (direction == null || l.Direction == direction)
                && (EF.Functions.Like(l.Person, like) || EF.Functions.Like(l.What, like) || EF.Functions.Like(l.Context, like)))
            .Select(l => l.Id).ToList().Where(Hidden().Sees).ToList();
    }, []);

    /// <summary>What's hidden from whoever the workspace is answering now; nothing while it's at work itself.</summary>
    private HiddenSet Hidden() => HiddenSet.Of(_options);

    /// <summary>
    /// The emails (account, message id) the user settled through their loops: they have "you owe" loops and none is still
    /// open (marked done or won't do, or closed by Delta). Such an email waits on no reply any more (<see cref="MailTriage"/>).
    /// </summary>
    public HashSet<(string Account, string MessageId)> SettledEmails() => Read(db =>
        db.Loops.Where(l => l.Direction == Mine && l.Source == LoopSource.Email && l.SourceRef != null)
            .Select(l => new { l.Account, l.SourceRef, l.Status }).AsEnumerable()
            .GroupBy(l => (l.Account, l.SourceRef!)).Where(g => g.All(l => l.Status != LoopStatus.Open)).Select(g => g.Key).ToHashSet(), []);

    /// <summary>The open "you owe" loops from this account's emails, with each email's message id.</summary>
    public List<(long Id, string MessageId)> OpenEmailLoops(string account) => Read(db =>
        db.Loops.Where(l => l.Direction == Mine && l.Source == LoopSource.Email && l.Status == LoopStatus.Open && l.Account == account && l.SourceRef != null)
            .Select(l => new { l.Id, l.SourceRef }).AsEnumerable().Select(l => (l.Id, l.SourceRef!)).ToList(), []);

    /// <summary>Delta's new wording for a loop, when its source is read again (the user's own edits go through <see cref="Edit"/>).</summary>
    public void Reword(long id, string what)
    {
        using var db = Db();
        db.Loops.Where(l => l.Id == id).ExecuteUpdate(s => s.SetProperty(l => l.What, what));
    }

    // ---- Gmail "Awaiting Reply" label bookkeeping -----------------------------------

    public void MarkLabeled(long id, bool labeled)
    {
        using var db = Db();
        db.Loops.Where(l => l.Id == id).ExecuteUpdate(s => s.SetProperty(l => l.Labeled, labeled));
    }

    /// <summary>Closed loops whose sent message (in this account) still carries the label.</summary>
    public List<(long Id, long Uid, long Validity)> StaleLabels(string account) => Read(db =>
        db.Loops.Where(l => l.Account == account && l.Labeled && l.Status != LoopStatus.Open && l.SentUid != null)
            .Select(l => new { l.Id, l.SentUid, l.SentValidity }).AsEnumerable().Select(l => (l.Id, l.SentUid!.Value, l.SentValidity ?? 0)).ToList(), []);

    // ---- queries ----------------------------------------------------------------

    /// <summary>
    /// This engine's loops and the other workspaces' (<paramref name="others"/>), for what's read across your day. Closed ones
    /// from elsewhere are kept as long as the picture keeps them.
    /// </summary>
    public List<Loop> Everywhere(IOtherLoops? others, LoopDirection? direction = null, bool includeClosed = false, int days = 180) =>
        [.. List(direction, includeClosed, days), .. (others?.Loops(direction, includeClosed) ?? [])
            .Where(l => !includeClosed || l.Since >= DateTimeOffset.Now.AddDays(-days) || l.Status == LoopStatus.Open)];

    /// <remarks>Without an engine, Delta has no loops of its own (they're all the workspaces', in the picture): none.</remarks>
    public List<Loop> List(LoopDirection? direction = null, bool includeClosed = false, int days = 180) => Read(db =>
    {
        var since = DateTimeOffset.Now.AddDays(-days);
        var query = db.Loops.AsNoTracking().Where(l => l.Created >= since && (direction == null || l.Direction == direction));
        query = includeClosed
            ? query.Where(l => l.Status != LoopStatus.Deleted && l.Status != LoopStatus.Merged)
            : query.Where(l => l.Status == LoopStatus.Open);
        var now = WallTime.Of(DateTime.Now);  // a snoozed day comes back at its start, a time at that time
        var loops = query.OrderBy(l => l.Created).ToList().Where(l => includeClosed || l.SnoozedUntil is not { } u || u.CompareTo(now) <= 0).ToList();
        var threads = Threads(db, loops);
        var hidden = Hidden();
        return loops.Where(l => hidden.Sees(l.Id)).Select(l => AsLoop(l, threads)).ToList();
    }, []);

    /// <summary>The email thread of each of these loops that has none of its own, from its email (by message id).</summary>
    private static Dictionary<string, string> Threads(EngineDb db, IEnumerable<StoredLoop> loops)
    {
        var wanted = loops.Where(l => l.ThreadId == "" && l.SourceRef is not null).Select(l => l.SourceRef!).Distinct().ToList();
        return wanted.Count == 0 ? []
            : db.Emails.Where(e => wanted.Contains(e.MessageId) && e.ThreadId != "").Select(e => new { e.MessageId, e.ThreadId }).AsEnumerable()
                .DistinctBy(e => e.MessageId).ToDictionary(e => e.MessageId, e => e.ThreadId);
    }

    private static Loop AsLoop(StoredLoop l, IReadOnlyDictionary<string, string>? threads = null) =>
        new(l.Id, l.Direction, l.Source, l.Account, l.Person, l.What, l.Due, l.Created, l.Status, l.ResolvedAt, l.Context, l.SourceRef,
            l.ThreadId is { Length: > 0 } t ? t : l.SourceRef is { } r && threads?.GetValueOrDefault(r) is { } found ? found : null,
            l.Quote, l.SnoozedUntil, l.Deadline) { Doing = l.Doing, Doer = l.Doer, Did = l.Did };

    /// <summary>Every loop one source item made (deleted ones aside), oldest first: a capture's to-dos (<see cref="Captures"/>).</summary>
    public List<Loop> FromSource(string sourceRef) => Read(db => Hidden() is var hidden ?
        db.Loops.AsNoTracking().Where(l => l.SourceRef == sourceRef && l.Status != LoopStatus.Deleted).OrderBy(l => l.Id).AsEnumerable()
            .Where(l => hidden.Sees(l.Id)).Select(l => AsLoop(l)).ToList() : [], []);

    /// <summary>One loop with what's needed to find its source again.</summary>
    public LoopSourceInfo? Source(long id) => Read(db =>
    {
        if (db.Loops.AsNoTracking().FirstOrDefault(l => l.Id == id) is not { } loop || !Hidden().Sees(id))
        {
            return null;
        }
        return new LoopSourceInfo(AsLoop(loop, Threads(db, [loop])), loop.QuoteChecked, loop.SentUid, loop.SentValidity);
    }, null);

    /// <summary>Open loops whose quote hasn't been looked for yet, newest first.</summary>
    public List<long> NeedingQuotes(int max) => Read(db =>
        db.Loops.Where(l => l.Status == LoopStatus.Open && !l.QuoteChecked && l.Source != LoopSource.Manual && l.Source != LoopSource.WhenTalking)
            .OrderByDescending(l => l.Created).Select(l => l.Id).Take(max).ToList(), []);

    /// <summary>Records the quote found for a loop (or that there is none), so it isn't looked for again (under this <see cref="LoopQuotes.Version"/>).</summary>
    public void SetQuote(long id, string? quote)
    {
        using var db = Db();
        db.Loops.Where(l => l.Id == id).ExecuteUpdate(s => s.SetProperty(l => l.Quote, quote).SetProperty(l => l.QuoteChecked, true)
            .SetProperty(l => l.QuoteVersion, LoopQuotes.Version));
    }

    /// <summary>
    /// Open loops with days whose quote was found under an older version are looked up again (from a source that can be
    /// fetched again: texts, email, voicemail; a capture keeps the quote its reader checked). Returns how many.
    /// </summary>
    public int Requote(int version)
    {
        using var db = Db();
        return db.Loops.Where(l => l.Status == LoopStatus.Open && l.QuoteChecked && l.QuoteVersion < version && (l.Due != null || l.Deadline != null)
                && !(l.SourceRef ?? "").StartsWith("capture:")
                && (l.Source == LoopSource.Text || l.Source == LoopSource.Email || l.Source == LoopSource.EmailSent || l.Source == LoopSource.Voicemail
                    || (l.Source == LoopSource.Meeting && l.Account != "")))
            .ExecuteUpdate(s => s.SetProperty(l => l.QuoteChecked, false));
    }

    /// <summary>Hides a loop until a day (from its start) or a local time; null brings it back now.</summary>
    public bool Snooze(long id, WallTime? until)
    {
        using var db = Db();
        return db.Loops.Where(l => l.Id == id && l.Status != LoopStatus.Deleted).ExecuteUpdate(s => s.SetProperty(l => l.SnoozedUntil, until)) == 1;
    }

    /// <summary>
    /// Loops from <paramref name="source"/> that a reader settled (resolved, not by the user or a check of Delta's) within
    /// <paramref name="within"/>, while their day was still ahead and still is: open again, to be judged again. Returns how many.
    /// </summary>
    public int ReopenSettledEarly(LoopSource source, TimeSpan within)
    {
        var since = DateTimeOffset.Now.Add(-within);
        var today = Days.Today;
        using var db = Db();
        return db.Loops.Where(l => l.Source == source && l.Status == LoopStatus.Resolved && l.ClosedBy == null && l.ResolvedAt >= since
                && (l.Deadline ?? l.Due) != null && (l.Deadline ?? l.Due) >= today)
            .ExecuteUpdate(s => s.SetProperty(l => l.Status, LoopStatus.Open).SetProperty(l => l.ResolvedAt, (DateTimeOffset?)null));
    }

    /// <summary>Sets or clears a loop's deadline: the latest it can happen.</summary>
    public bool SetDeadline(long id, DateOnly? deadline)
    {
        using var db = Db();
        return db.Loops.Where(l => l.Id == id && l.Status != LoopStatus.Deleted)
            .ExecuteUpdate(s => s.SetProperty(l => l.Deadline, deadline).SetProperty(l => l.DatesSet, true)) == 1;
    }

    /// <summary>
    /// A reader worked a loop's days out again (a re-check): both are set, unless the user set either by hand. Returns whether
    /// anything changed.
    /// </summary>
    public bool Redate(long id, DateOnly? due, DateOnly? deadline)
    {
        (due, deadline) = Dates(due, deadline);
        using var db = Db();
        return db.Loops.Where(l => l.Id == id && l.Status == LoopStatus.Open && !l.DatesSet && (l.Due != due || l.Deadline != deadline))
            .ExecuteUpdate(s => s.SetProperty(l => l.Due, due).SetProperty(l => l.Deadline, deadline)) == 1;
    }

    /// <summary>Sets or clears a loop's due date.</summary>
    public bool SetDue(long id, DateOnly? due)
    {
        using var db = Db();
        return db.Loops.Where(l => l.Id == id && l.Status != LoopStatus.Deleted)
            .ExecuteUpdate(s => s.SetProperty(l => l.Due, due).SetProperty(l => l.DatesSet, true)) == 1;
    }

    /// <summary>Keeps the text of a source Delta doesn't otherwise store (voicemail, notes), for its loops' quotes.</summary>
    public void SaveSourceText(string sourceRef, string text)
    {
        using var db = Db();
        db.LoopSourceTexts.Where(s => s.SourceRef == sourceRef).ExecuteDelete();
        db.LoopSourceTexts.Add(new LoopSourceText { SourceRef = sourceRef, Text = text, Created = DateTimeOffset.Now });
        db.SaveChanges();
    }

    public string? SourceText(string sourceRef) => Read(db => db.LoopSourceTexts.Where(s => s.SourceRef == sourceRef).Select(s => s.Text).FirstOrDefault(), null);
}
