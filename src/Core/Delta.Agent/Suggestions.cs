using System.Globalization;
using Delta.Agent.Data;
using Microsoft.EntityFrameworkCore;

namespace Delta.Agent;

/// <summary>
/// Something Delta learned and proposes keeping: a fact for About you, a lesson for How I work, or a change to one of
/// its own settings that measured better (<see cref="SelfTuning"/>).
/// </summary>
/// <param name="Why">The evidence, for the user ("You said on Nov 24 …").</param>
/// <param name="ResultId">The About you fact, lesson or routine it became.</param>
/// <param name="Setting">For tuning: the <see cref="Tuning"/> key it changes.</param>
/// <param name="Value">For tuning: the value it sets.</param>
/// <param name="Detail">For a detail: what it is, typed.</param>
public sealed record Suggestion(long Id, SuggestionKind Kind, string Text, string Why, SuggestionSource Source, SuggestionConfidence Confidence,
    DateTimeOffset Created, SuggestionStatus Status, DateTimeOffset? Decided = null, long? ResultId = null, string? Setting = null, string? Value = null,
    DetailProposal? Detail = null)
{
    public bool IsDetail => Kind == SuggestionKind.Detail;

    /// <summary>For a detail: the answer it proposes, on one line (what an app edits and sends back as the text).</summary>
    public string? Line => Detail?.Line();

    public bool IsLesson => Kind == SuggestionKind.Lesson;
    public bool IsTuning => Kind == SuggestionKind.Tuning;
    public bool IsRoutine => Kind == SuggestionKind.Routine;

    /// <summary>Shown under How I work (rules, Delta's own settings, routines) rather than About you.</summary>
    public bool IsHowIWork => IsLesson || IsTuning || IsRoutine;
}

/// <summary>A standing instruction for how Delta works for the user (the Notebook's How I work).</summary>
/// <param name="SuggestionId">The suggestion of Delta's the user kept, if it came from one (none: the user added it).</param>
/// <param name="SharedFrom">The workspace's suggestion it was kept from (its global id), if it came from one.</param>
public sealed record Lesson(long Id, string Text, DateTimeOffset Created, long? SuggestionId = null, string? SharedFrom = null);

/// <summary>
/// What Delta proposes to learn (<see cref="Reflection"/>), and what the user made of it (<see cref="StoredSuggestion"/>), plus
/// the lessons that were kept (<see cref="StoredLesson"/>), every process's own. Nothing here reaches Delta's prompt until the
/// user keeps it: kept facts go to About you like any other, kept lessons sit in the cached prompt next to the pinned facts.
/// </summary>
/// <remarks>
/// Everything ever proposed is kept, with its embedding, so the same thing (or something meaning the same) isn't
/// proposed again after it was turned down, removed, or left to expire.
/// </remarks>
/// <param name="you">Who the user is (Delta's process only): where a kept detail goes. An engine proposes details too, and
/// Delta asks them (<see cref="DetailIntake"/>); a yes there is only recorded here.</param>
public sealed class Suggestions(DeltaOptions options, ThreadStore thread, Feedback feedback, Tuning tuning, Routines routines, YouStore? you = null)
{
    /// <summary>What the reflection may suggest (a setting change comes only from <see cref="SelfTuning"/>, a routine from habits).</summary>
    public static readonly SuggestionKind[] Kinds =
        [SuggestionKind.Person, SuggestionKind.Preference, SuggestionKind.Default, SuggestionKind.Fact, SuggestionKind.Lesson];

    /// <summary>Where the reflection may say one came from. Lessons only from what the user said or did, never from email or text data.</summary>
    public static readonly SuggestionSource[] Sources =
    [
        SuggestionSource.Chat, SuggestionSource.Corrections, SuggestionSource.Actions, SuggestionSource.People, SuggestionSource.Bills,
        SuggestionSource.Calendar, SuggestionSource.Patterns,
    ];

    public static readonly SuggestionSource[] LessonSources = [SuggestionSource.Chat, SuggestionSource.Corrections, SuggestionSource.Actions];

    /// <summary>Turned down, deleted once kept, or left to expire: never proposed again.</summary>
    public static bool Refused(SuggestionStatus status) => status is SuggestionStatus.TurnedDown or SuggestionStatus.Removed or SuggestionStatus.Expired;

    // ---- suggestions ----------------------------------------------------------------------------------------

    /// <summary>
    /// A setting change that measured better, for the user to keep. Not added if the same change is waiting already, or
    /// was turned down in the last <paramref name="quietDays"/> days. Returns the id, or null.
    /// </summary>
    public long? AddTuning(string setting, string value, string text, string why, int quietDays = 60) =>
        AddMeasured(SuggestionKind.Tuning, setting, value, text, why, quietDays);

    /// <summary>
    /// A habit Delta noticed, offered as a routine it can run ("Set your 6:30 alarm every weekday?"). <paramref name="pattern"/>
    /// is the habit's pattern key (one offer per habit); not offered again for 60 days once turned down.
    /// </summary>
    public long? AddRoutine(string pattern, RoutineKind kind, string what, TimeOnly at, RoutineDays days, string text, string why) =>
        routines.All().Any(r => r.Kind == kind && r.What.Equals(what, StringComparison.OrdinalIgnoreCase) && r.At == at && r.Days == days)
            ? null : AddMeasured(SuggestionKind.Routine, $"routine:{pattern}", Routine.Encode(kind, what, at, days), text, why, 60);

    private long? AddMeasured(SuggestionKind kind, string setting, string value, string text, string why, int quietDays)
    {
        var now = DateTimeOffset.Now;
        var quiet = now.AddDays(-quietDays);
        using var db = LocalDb.Open(options);
        var same = db.Suggestions.Where(s => s.Kind == kind && s.Setting == setting).ToList();
        if (same.Any(s => s.Value == value && (s.Status == SuggestionStatus.Pending || (Refused(s.Status) && s.Decided > quiet))))
        {
            return null;
        }
        // One proposal per setting at a time: a newer measurement replaces a waiting one.
        foreach (var waiting in same.Where(s => s.Status == SuggestionStatus.Pending))
        {
            (waiting.Status, waiting.Decided) = (SuggestionStatus.Replaced, now);
        }
        var row = db.Suggestions.Add(new StoredSuggestion
        {
            Kind = kind, Text = text, Why = why, Source = SuggestionSource.Measured, Confidence = SuggestionConfidence.High, Created = now,
            Status = SuggestionStatus.Pending, Setting = setting, Value = value,
        }).Entity;
        db.SaveChanges();
        return row.Id;
    }

    /// <summary>
    /// One of the user's details Delta isn't sure of, asked as a question card (docs/data.md, "Asking"). Not added when it's
    /// known already, the part it would change is the user's own, or there's nothing to say it of (<see cref="YouStore.Screen(DetailProposal)"/>;
    /// an engine tells only from who the user is), when the same is waiting, or when it was ever turned down (an engine: or
    /// answered at all). Returns the id, or null; an error when it isn't a detail that could be kept.
    /// </summary>
    public (long? Id, string? Error) AddDetail(DetailProposal detail, string why, SuggestionSource source, SuggestionConfidence confidence)
    {
        if (detail.Problem() is { } problem)
        {
            return (null, problem);
        }
        detail = detail.Normalized(you?.Load() ?? options.You);
        if ((you?.Screen(detail) ?? YouStore.Screen(options.You, options.MyAddresses(), detail)) != DetailScreen.Ask)
        {
            return (null, null);
        }
        if (DetailAnswered(detail) is SuggestionStatus.Pending || DetailAnswered(detail) is { } was && (Refused(was) || you is null))
        {
            return (null, null);
        }
        using var db = LocalDb.Open(options);
        var row = db.Suggestions.Add(new StoredSuggestion
        {
            Kind = SuggestionKind.Detail, Text = detail.Question(), Why = Quarantine.Clip(why, 400), Source = source, Confidence = confidence,
            Created = DateTimeOffset.Now, Status = SuggestionStatus.Pending, Detail = detail,
        }).Entity;
        db.SaveChanges();
        return (row.Id, null);
    }

    /// <summary>What became of the latest question about this very detail: waiting, kept, turned down…; null when never asked.</summary>
    public SuggestionStatus? DetailAnswered(DetailProposal detail)
    {
        using var db = LocalDb.Open(options);
        return db.Suggestions.AsNoTracking().Where(s => s.Kind == SuggestionKind.Detail).OrderByDescending(s => s.Id).AsEnumerable()
            .FirstOrDefault(s => detail.Same(s.Detail))?.Status;
    }

    public long Add(SuggestionKind kind, string text, string why, SuggestionSource source, SuggestionConfidence confidence, float[]? embedding,
        DateTimeOffset? at = null)
    {
        using var db = LocalDb.Open(options);
        var row = db.Suggestions.Add(new StoredSuggestion
        {
            Kind = kind, Text = text, Why = why, Source = source, Confidence = confidence, Created = at ?? DateTimeOffset.Now,
            Status = SuggestionStatus.Pending, Embedding = embedding is null ? null : MemoryIndex.ToBytes(embedding),
        }).Entity;
        db.SaveChanges();
        return row.Id;
    }

    /// <summary>Waiting for the user, newest first (expired ones are moved out first).</summary>
    public List<Suggestion> Pending()
    {
        Expire();
        return Query(q => q.Where(s => s.Status == SuggestionStatus.Pending).OrderByDescending(s => s.Id));
    }

    /// <summary>Waiting ones proposed since <paramref name="since"/> (for the brief).</summary>
    public List<Suggestion> PendingSince(DateTimeOffset since) => [.. Pending().Where(s => s.Created >= since)];

    public Suggestion? Get(long id) => Query(q => q.Where(s => s.Id == id)).FirstOrDefault();

    /// <summary>Everything decided (or expired), newest first: what not to propose again.</summary>
    public List<Suggestion> Decided(int max = 300) =>
        Query(q => q.Where(s => s.Status != SuggestionStatus.Pending).OrderByDescending(s => s.Id).Take(max));

    /// <summary>Every suggestion with its vector (where embedded), for spotting a repeat.</summary>
    public List<(Suggestion Suggestion, float[]? Vector)> AllWithVectors()
    {
        using var db = LocalDb.Open(options);
        return [.. db.Suggestions.AsNoTracking().AsEnumerable()
            .Select(s => (s.ToSuggestion(), s.Embedding is { } e ? MemoryIndex.FromBytes(e) : null))];
    }

    /// <summary>
    /// The user's answer. Kept: becomes an About you fact or a lesson (in <paramref name="text"/>'s words, if the user
    /// changed them). Returns what it became (null when turned down), or null if there was nothing pending by that id.
    /// </summary>
    public (bool Found, string? Result) Decide(long id, bool keep, string? text, string via) =>
        Decide(id, keep, text, null, via) is var (found, result, error) ? (found, error ?? result) : default;

    /// <summary>
    /// The user's answer, a detail's included: kept as proposed, or as they changed it (<paramref name="detail"/>, typed, or
    /// <paramref name="text"/> read as its kind). A detail that can't be kept as changed stays waiting; its error is the result.
    /// </summary>
    public (bool Found, string? Result, string? Error) Decide(long id, bool keep, string? text, DetailProposal? detail, string via)
    {
        if (Get(id) is not { Status: SuggestionStatus.Pending } s)
        {
            return (false, null, null);
        }
        if (s.IsDetail)
        {
            return DecideDetail(s, keep, text, detail, via);
        }
        var words = Quarantine.Clip(text, s.IsTuning ? 1500 : 400) is { Length: > 0 } t ? t : s.Text;
        // Only the item-spotting rules can be reworded; a number, a time or a routine is kept as measured.
        if ((s.IsTuning && s.Setting != Tuning.Guidance) || s.IsRoutine)
        {
            words = s.Text;
        }
        var edited = !string.Equals(words, s.Text, StringComparison.Ordinal);
        long? result = null;
        if (keep && s.IsTuning)
        {
            tuning.Set(s.Setting!, s.Setting == Tuning.Guidance ? words : s.Value!, TuningBy.User, s.Why, id);
        }
        else if (keep && s.IsRoutine && Routine.Decode(s.Value) is { } r)
        {
            result = routines.Add(r.Kind, r.What, r.At, r.Days, id).Id;
        }
        else if (keep)
        {
            result = s.IsLesson ? AddLesson(words, suggestionId: id).Id : thread.AddProfileFact(words, suggestionId: id).Id;
        }
        var status = !keep ? SuggestionStatus.TurnedDown : edited ? SuggestionStatus.Edited : SuggestionStatus.Kept;
        using (var db = LocalDb.Open(options))
        {
            var row = db.Suggestions.Find(id)!;
            (row.Status, row.Decided, row.ResultId) = (status, DateTimeOffset.Now, result);
            if (keep)
            {
                row.Text = words;
            }
            db.SaveChanges();
        }
        feedback.Record(FeedbackKind.Suggestion, id.ToString(CultureInfo.InvariantCulture),
            !keep ? FeedbackSignal.TurnedDown : edited ? FeedbackSignal.Edited : FeedbackSignal.Kept, $"{s.Kind.Name()}: {Quarantine.Clip(words, 200)}", via);
        return (true, keep ? words : null, null);
    }

    private (bool Found, string? Result, string? Error) DecideDetail(Suggestion s, bool keep, string? text, DetailProposal? changed, string via)
    {
        var asked = s.Detail!;
        var answer = changed ?? (text is { Length: > 0 } t && t != asked.Line() && t != s.Text ? DetailProposal.FromLine(asked.Kind, t) : asked);
        if (keep && (answer is null || answer.Kind != asked.Kind))
        {
            return (true, null, $"That isn't a {asked.Kind.Words()} Delta can keep.");
        }
        var edited = keep && answer != asked;
        // An engine's question is answered in Delta (DetailIntake), which keeps it: here it's only recorded.
        if (keep && you?.Apply(answer!, $"suggested:{s.Id}", edited, DateTimeOffset.UtcNow) is { } error)
        {
            return (true, null, error);
        }
        var status = !keep ? SuggestionStatus.TurnedDown : edited ? SuggestionStatus.Edited : SuggestionStatus.Kept;
        using (var db = LocalDb.Open(options))
        {
            var row = db.Suggestions.Find(s.Id)!;
            // It stays what was asked (so it isn't asked again); what the user kept is in who they are.
            (row.Status, row.Decided) = (status, DateTimeOffset.Now);
            db.SaveChanges();
        }
        feedback.Record(FeedbackKind.Suggestion, s.Id.ToString(CultureInfo.InvariantCulture),
            !keep ? FeedbackSignal.TurnedDown : edited ? FeedbackSignal.Edited : FeedbackSignal.Kept, $"detail: {(answer ?? asked).Line()}", via);
        return (true, keep ? answer!.Line() : null, null);
    }

    /// <summary>
    /// Something kept from a suggestion was deleted from the Notebook: the suggestion counts as turned down from now on (so it
    /// isn't proposed again), and the deletion is feedback.
    /// </summary>
    public void Removed(long suggestionId, string via)
    {
        using (var db = LocalDb.Open(options))
        {
            if (db.Suggestions.Find(suggestionId) is not { } row)
            {
                return;
            }
            (row.Status, row.Decided) = (SuggestionStatus.Removed, DateTimeOffset.Now);
            db.SaveChanges();
        }
        feedback.Record(FeedbackKind.Suggestion, suggestionId.ToString(CultureInfo.InvariantCulture), FeedbackSignal.Removed, null, via);
    }

    private void Expire()
    {
        var now = DateTimeOffset.Now;
        var cutoff = now.AddDays(-Math.Max(1, options.SuggestionDays));
        using var db = LocalDb.Open(options);
        foreach (var s in db.Suggestions.Where(s => s.Status == SuggestionStatus.Pending && s.Created < cutoff))
        {
            (s.Status, s.Decided) = (SuggestionStatus.Expired, now);
        }
        db.SaveChanges();
    }

    // ---- lessons (How I work) -------------------------------------------------------------------------------

    public List<Lesson> Lessons()
    {
        using var db = LocalDb.Open(options);
        return [.. db.Lessons.AsNoTracking().OrderBy(l => l.Id).AsEnumerable().Select(l => l.ToLesson())];
    }

    /// <summary>A lesson the user added (none of the ids), kept from Delta's suggestion, or kept from a workspace's.</summary>
    public Lesson AddLesson(string text, long? suggestionId = null, string? sharedFrom = null)
    {
        using var db = LocalDb.Open(options);
        var row = db.Lessons.Add(new StoredLesson { Text = text, Created = DateTimeOffset.Now, SuggestionId = suggestionId, SharedFrom = sharedFrom }).Entity;
        db.SaveChanges();
        return row.ToLesson();
    }

    public bool UpdateLesson(long id, string text)
    {
        using var db = LocalDb.Open(options);
        if (db.Lessons.Find(id) is not { } lesson)
        {
            return false;
        }
        lesson.Text = text;
        db.SaveChanges();
        return true;
    }

    public bool DeleteLesson(long id, string via)
    {
        long? suggestion;
        using (var db = LocalDb.Open(options))
        {
            if (db.Lessons.Find(id) is not { } lesson)
            {
                return false;
            }
            suggestion = lesson.SuggestionId;
            db.Lessons.Remove(lesson);
            db.SaveChanges();
        }
        if (suggestion is { } s)
        {
            Removed(s, via);
        }
        return true;
    }

    // ---- reflection runs --------------------------------------------------------------------------------------

    public void RecordRun(DateTimeOffset time, DateTimeOffset since, int proposed, int duplicates, string note)
    {
        using var db = LocalDb.Open(options);
        db.ReflectionRuns.Add(new ReflectionRun { Time = time, Since = since, Proposed = proposed, Duplicates = duplicates, Note = note });
        db.SaveChanges();
    }

    /// <summary>When Delta last reflected, and what came of it.</summary>
    public (DateTimeOffset Time, int Proposed, string Note)? LastRun()
    {
        using var db = LocalDb.Open(options);
        return db.ReflectionRuns.AsNoTracking().OrderByDescending(r => r.Id).FirstOrDefault() is { } r ? (r.Time, r.Proposed, r.Note) : null;
    }

    private List<Suggestion> Query(Func<IQueryable<StoredSuggestion>, IQueryable<StoredSuggestion>> query)
    {
        using var db = LocalDb.Open(options);
        return [.. query(db.Suggestions.AsNoTracking()).AsEnumerable().Select(s => s.ToSuggestion())];
    }
}
