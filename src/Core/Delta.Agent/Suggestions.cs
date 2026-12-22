using System.Globalization;
using System.Text.Json;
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
    public bool IsSpecialistBrief => Kind == SuggestionKind.SpecialistBrief;
    public bool IsAutonomyUpgrade => Kind == SuggestionKind.AutonomyUpgrade;

    /// <summary>For a tier change: which action, from what to what.</summary>
    public AutonomyUpgradeProposal? Upgrade => IsAutonomyUpgrade ? AutonomyUpgradeProposal.Decode(Value) : null;

    /// <summary>Shown under How I work (rules, Delta's own settings, routines, specialist briefs, autonomy upgrades) rather than About you.</summary>
    public bool IsHowIWork => IsLesson || IsTuning || IsRoutine || IsSpecialistBrief || IsAutonomyUpgrade;
}

/// <summary>A standing instruction for how Delta works for the user (the Notebook's How I work).</summary>
/// <param name="SuggestionId">The suggestion of Delta's the user kept, if it came from one (none: the user added it).</param>
/// <param name="SharedFrom">The workspace's suggestion it was kept from (its global id), if it came from one.</param>
public sealed record Lesson(long Id, string Text, DateTimeOffset Created, long? SuggestionId = null, string? SharedFrom = null);

/// <summary>A rule another one is proposed to take the place of (<see cref="Curation"/>), as it read then; kept in <see cref="StoredSuggestion.Value"/>.</summary>
public sealed record LessonMergeProposal(long Id, string Text, DateTimeOffset? Created = null, long? SuggestionId = null, string? SharedFrom = null)
{
    public static string Encode(IEnumerable<Lesson> rules) => JsonSerializer.Serialize(rules.Select(l => new LessonMergeProposal(l.Id, l.Text, l.Created, l.SuggestionId, l.SharedFrom)));

    public static IReadOnlyList<LessonMergeProposal> Decode(string? value)
    {
        try
        {
            return value is { Length: > 0 } ? JsonSerializer.Deserialize<List<LessonMergeProposal>>(value) ?? [] : [];
        }
        catch (JsonException)
        {
            return [];
        }
    }
}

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
public sealed class Suggestions(DeltaOptions options, ThreadStore thread, Feedback feedback, Tuning tuning, Routines routines,
    YouStore? you = null, SpecialistNotes? specialistNotes = null)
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

    /// <summary>
    /// Low-risk facts directly from the user's own chat or actions with high confidence can be auto-kept into About you
    /// (announced in the morning brief with 1-tap Undo). Anything inferred from untrusted external data (email/texts/bills)
    /// or any permanent rule/lesson/routine always waits for explicit user approval.
    /// </summary>
    public static bool CanAutoKeep(SuggestionKind kind, SuggestionSource source, SuggestionConfidence confidence) =>
        confidence == SuggestionConfidence.High
        && kind is SuggestionKind.Person or SuggestionKind.Preference or SuggestionKind.Default or SuggestionKind.Fact
        && source is SuggestionSource.Chat or SuggestionSource.Actions;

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

    /// <summary>
    /// A proposed refinement to a specialist desk's brief (<see cref="SpecialistTuner"/>), waiting for explicit user approval.
    /// Approving writes <c>&lt;data&gt;\specialists\{deskName}.md</c> with backup for 1-tap Undo and retires absorbed notes.
    /// </summary>
    public long? AddSpecialistBrief(string deskName, string revisedBrief, string summary, string why, IReadOnlyList<long>? absorbedNoteIds = null, int quietDays = 30) =>
        AddMeasured(SuggestionKind.SpecialistBrief, SpecialistTuner.SettingOf(deskName),
            SpecialistBriefProposal.Encode(deskName, revisedBrief, absorbedNoteIds ?? []), summary, why, quietDays);

    /// <summary>
    /// A proposed autonomy tier upgrade after 4 consecutive approvals (0 undos) for an action pattern (<see cref="Actions"/>).
    /// Never silently applied—requires explicit user approval.
    /// </summary>
    public long? AddAutonomyUpgrade(string patternKey, AutonomyTier fromTier, AutonomyTier toTier, string title, string text, string why, int quietDays = 30) =>
        AddMeasured(SuggestionKind.AutonomyUpgrade, $"autonomy:{patternKey}",
            AutonomyUpgradeProposal.Encode(patternKey, fromTier, toTier, title), text, why, quietDays);

    /// <summary>The user set the pattern's tier themselves: an upgrade waiting for an answer isn't asked any more.</summary>
    public void WithdrawAutonomyUpgrade(string patternKey)
    {
        var setting = $"autonomy:{patternKey}";
        using var db = LocalDb.Open(options);
        foreach (var waiting in db.Suggestions.Where(s => s.Kind == SuggestionKind.AutonomyUpgrade && s.Setting == setting && s.Status == SuggestionStatus.Pending).ToList())
        {
            (waiting.Status, waiting.Decided) = (SuggestionStatus.Replaced, DateTimeOffset.Now);
        }
        db.SaveChanges();
    }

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

    /// <param name="value">For rules proposed as one: the ones it takes the place of (<see cref="LessonMergeProposal"/>).</param>
    public long Add(SuggestionKind kind, string text, string why, SuggestionSource source, SuggestionConfidence confidence, float[]? embedding,
        DateTimeOffset? at = null, string? value = null)
    {
        using var db = LocalDb.Open(options);
        var row = db.Suggestions.Add(new StoredSuggestion
        {
            Kind = kind, Text = text, Why = why, Source = source, Confidence = confidence, Created = at ?? DateTimeOffset.Now,
            Status = SuggestionStatus.Pending, Embedding = embedding is null ? null : MemoryIndex.ToBytes(embedding), Value = value,
        }).Entity;
        db.SaveChanges();
        return row.Id;
    }

    /// <summary>
    /// Auto-keeps a low-risk, high-confidence fact from direct user chat or actions into About you, linking the fact back
    /// so deleting or undoing it marks this suggestion Removed (never re-proposed).
    /// </summary>
    public long AddAutoKept(SuggestionKind kind, string text, string why, SuggestionSource source, float[]? embedding, DateTimeOffset? at = null)
    {
        var now = at ?? DateTimeOffset.Now;
        long id;
        using (var db = LocalDb.Open(options))
        {
            var row = db.Suggestions.Add(new StoredSuggestion
            {
                Kind = kind, Text = text, Why = why, Source = source, Confidence = SuggestionConfidence.High, Created = now,
                Decided = now, Status = SuggestionStatus.AutoKept, Embedding = embedding is null ? null : MemoryIndex.ToBytes(embedding),
            }).Entity;
            db.SaveChanges();
            id = row.Id;
        }
        var fact = thread.AddProfileFact(text, suggestionId: id, label: Compartments.Label.Delta);
        using (var db = LocalDb.Open(options))
        {
            db.Suggestions.Where(s => s.Id == id).ExecuteUpdate(s => s.SetProperty(x => x.ResultId, fact.Id));
        }
        feedback.Record(FeedbackKind.Suggestion, id.ToString(CultureInfo.InvariantCulture), FeedbackSignal.AutoKept,
            $"{kind.Name()}: {Quarantine.Clip(text, 200)}", "reflection");
        return id;
    }

    /// <summary>Auto-kept suggestions from since <paramref name="since"/> (still active, for morning brief announcement with Undo).</summary>
    public List<Suggestion> AutoKeptSince(DateTimeOffset since) =>
        Query(q => q.Where(s => s.Status == SuggestionStatus.AutoKept && s.Created >= since).OrderByDescending(s => s.Id));

    /// <summary>Undoes an auto-kept suggestion: removes its About you fact and remembers not to propose it again.</summary>
    public bool UndoAutoKept(long id, string via)
    {
        if (Get(id) is not { Status: SuggestionStatus.AutoKept } s)
        {
            return false;
        }
        if (s.ResultId is { } factId)
        {
            thread.DeleteProfileFact(factId);
        }
        Removed(id, via);
        return true;
    }

    /// <summary>Expires up to <paramref name="count"/> oldest medium-confidence pending suggestions to keep the queue fresh.</summary>
    public int EvictOldestMediumPending(int count)
    {
        if (count <= 0)
        {
            return 0;
        }
        var now = DateTimeOffset.Now;
        using var db = LocalDb.Open(options);
        var ids = db.Suggestions.Where(s => s.Status == SuggestionStatus.Pending && s.Confidence == SuggestionConfidence.Medium && s.Kind != SuggestionKind.Tuning && s.Kind != SuggestionKind.Detail)
            .OrderBy(s => s.Created).Take(count).Select(s => s.Id).ToList();
        if (ids.Count == 0)
        {
            return 0;
        }
        using var upkeep = ChangeScope.Upkeep("Making room for newer suggestions");
        return db.Suggestions.Where(s => ids.Contains(s.Id))
            .ExecuteUpdate(s => s.SetProperty(x => x.Status, SuggestionStatus.Expired).SetProperty(x => x.Decided, now));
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
        // Only the item-spotting rules can be reworded; a number, a time or a routine is kept as measured. What a brief or a
        // tier change says is only about it: reworded, it's no brief (that's changed on its desk).
        if ((s.IsTuning && s.Setting != Tuning.Guidance) || s.IsRoutine || s.IsSpecialistBrief || s.IsAutonomyUpgrade)
        {
            words = s.Text;
        }
        var edited = !string.Equals(words, s.Text, StringComparison.Ordinal);
        long? result = null;
        var value = s.Value;
        if (keep && s.IsTuning)
        {
            tuning.Set(s.Setting!, s.Setting == Tuning.Guidance ? words : s.Value!, TuningBy.User, s.Why, id);
        }
        else if (keep && s.IsRoutine && Routine.Decode(s.Value) is { } r)
        {
            result = routines.Add(r.Kind, r.What, r.At, r.Days, id).Id;
        }
        else if (keep && s.IsSpecialistBrief && SpecialistBriefProposal.Decode(s.Value) is { } brief)
        {
            if (!SpecialistTuner.ApplyBrief(options, specialistNotes, brief.Desk, brief.Brief, brief.AbsorbedNoteIds))
            {
                return (true, null, $"Couldn't update the {brief.Desk} desk brief.");
            }
        }
        else if (keep && s.IsAutonomyUpgrade && AutonomyUpgradeProposal.Decode(s.Value) is { } upgrade)
        {
            Actions.ApplyUpgradeInDb(options, upgrade.PatternKey, upgrade.ToTier);
        }
        else if (keep)
        {
            result = s.IsLesson ? AddLesson(words, suggestionId: id).Id : thread.AddProfileFact(words, suggestionId: id).Id;
            if (s.IsLesson && s.Value is not null)
            {
                value = LessonMergeProposal.Encode(Replace(LessonMergeProposal.Decode(s.Value)));  // what it really replaced can come back
            }
        }
        var status = !keep ? SuggestionStatus.TurnedDown : edited ? SuggestionStatus.Edited : SuggestionStatus.Kept;
        using (var db = LocalDb.Open(options))
        {
            var row = db.Suggestions.Find(id)!;
            (row.Status, row.Decided, row.ResultId) = (status, DateTimeOffset.Now, result);
            if (keep)
            {
                (row.Text, row.Value) = (words, value);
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
        var mediumCutoff = now.AddDays(-Math.Max(1, options.SuggestionMediumDays));
        using var upkeep = ChangeScope.Upkeep("It waited too long for an answer");
        using var db = LocalDb.Open(options);
        foreach (var s in db.Suggestions.Where(s => s.Status == SuggestionStatus.Pending
            && (s.Created < cutoff || (s.Confidence == SuggestionConfidence.Medium && s.Created < mediumCutoff))))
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

    /// <summary>The rules a kept one takes the place of go, but not one the user has reworded since it was proposed.</summary>
    /// <returns>Those that went.</returns>
    private List<Lesson> Replace(IReadOnlyList<LessonMergeProposal> rules)
    {
        List<Lesson> went = [];
        using var db = LocalDb.Open(options);
        foreach (var rule in rules)
        {
            if (db.Lessons.Find(rule.Id) is { } lesson && lesson.Text == rule.Text)
            {
                went.Add(lesson.ToLesson());
                db.Lessons.Remove(lesson);
            }
        }
        db.SaveChanges();
        return went;
    }

    /// <summary>The rules one took the place of, back as they were, once that one's been deleted. False when there's none to bring back.</summary>
    public bool RestoreMerged(long suggestionId)
    {
        if (Get(suggestionId) is not { Status: SuggestionStatus.Removed } merge)
        {
            return false;
        }
        using var db = LocalDb.Open(options);
        var there = db.Lessons.AsNoTracking().Select(l => new { l.Id, l.Text }).ToList();
        foreach (var rule in LessonMergeProposal.Decode(merge.Value).Where(r => there.All(l => l.Id != r.Id && l.Text != r.Text)))
        {
            db.Lessons.Add(new StoredLesson { Id = rule.Id, Text = rule.Text, Created = rule.Created ?? DateTimeOffset.Now, SuggestionId = rule.SuggestionId, SharedFrom = rule.SharedFrom });
        }
        return db.SaveChanges() > 0;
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
