using System.Text.Json;
using Delta.Agent;
using Delta.Agent.Compartments;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Delta.Agent.Tests;

/// <summary>Phase 1 learning loop closures: brief/specialist lessons, feedback wiring, tiered auto-keep, budget priority, and weekly curation.</summary>
public sealed class Phase1LearningTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "delta-p1-" + Guid.NewGuid().ToString("N"));
    private readonly DeltaOptions _options;
    private readonly ThreadStore _thread;
    private readonly Feedback _feedback;
    private readonly Tuning _tuning;
    private readonly Suggestions _suggestions;
    private readonly SpecialistNotes _specialistNotes;

    public Phase1LearningTests()
    {
        Directory.CreateDirectory(_dir);
        _options = new DeltaOptions { DataDirectory = _dir, Engine = true, You = new You { Name = "Jordan" } };
        _thread = new ThreadStore(_options);
        _feedback = new Feedback(_options, NullLogger<Feedback>.Instance);
        _tuning = new Tuning(_options);
        _suggestions = new Suggestions(_options, _thread, _feedback, _tuning, new Routines(_options));
        _specialistNotes = new SpecialistNotes(_options);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_dir, true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public void BriefGuidanceIncludesLessonsAndPinnedFactsNewestFirst()
    {
        var oldLesson = new Lesson(1, "Keep briefs short.", DateTimeOffset.Now.AddDays(-5));
        var newLesson = new Lesson(2, "Don't include weather in the evening wrap-up.", DateTimeOffset.Now);
        var pinned = new ProfileFact(10, "Jordan works East Coast hours.", DateTimeOffset.Now, Pinned: true);

        var block = Proactive.GuidanceBlock([oldLesson, newLesson], [pinned], "Jordan");

        Assert.Contains("What you know about Jordan", block);
        Assert.Contains("Jordan works East Coast hours.", block);
        Assert.Contains("How Jordan wants you to work", block);
        Assert.True(block.IndexOf(newLesson.Text, StringComparison.Ordinal) < block.IndexOf(oldLesson.Text, StringComparison.Ordinal));
        Assert.Equal("", Proactive.GuidanceBlock([], [], "Jordan"));
    }

    [Fact]
    public void SpecialistUserGuidanceFormatsLessonsAndPinnedFacts()
    {
        var block = Specialists.FormatUserGuidance(
            ["Never suggest paying off the 0% promo card early."],
            ["Jordan keeps a $500 checking cushion."],
            "Jordan");

        Assert.Contains("How Jordan wants Delta to work", block);
        Assert.Contains("Never suggest paying off the 0% promo card early.", block);
        Assert.Contains("Pinned facts about Jordan", block);
        Assert.Contains("Jordan keeps a $500 checking cushion.", block);
        Assert.Equal("", Specialists.FormatUserGuidance([], [], "Jordan"));
    }

    [Fact]
    public void GlanceableNudgesAreNotAutoMutedOnLowOpenRates()
    {
        Assert.True(Tuning.Glanceable("place"));
        Assert.True(Tuning.Glanceable("insight:checkIn"));
        Assert.True(Tuning.Glanceable("insight:deliveryAway"));
        Assert.True(Tuning.Glanceable("insight:travelTime"));
        Assert.True(Tuning.Glanceable("insight:scheduleConflict"));
        Assert.False(Tuning.Glanceable("due"));
        Assert.False(Tuning.Glanceable("insight:money"));

        var start = new DateTimeOffset(2026, 11, 1, 8, 0, 0, TimeSpan.FromHours(-7));
        var seen = Enumerable.Range(0, 10).Select(i => new SelfTuning.Seen("place", start.AddDays(i), NotificationReaction.Dismissed, null))
            .Concat(Enumerable.Range(0, 10).Select(i => new SelfTuning.Seen("insight:checkIn", start.AddDays(i), NotificationReaction.Dismissed, null)))
            .ToList();

        var plan = SelfTuning.PlanDelivery(seen, [], new TimeOnly(7, 30), new TimeOnly(20, 0), _ => true);

        Assert.Empty(plan);
    }

    [Fact]
    public void TieredApprovalAutoKeepsOnlyHighConfidenceDirectUserFactsAndSupportsUndo()
    {
        // High-confidence facts from Chat or Actions qualify for auto-keep.
        Assert.True(Suggestions.CanAutoKeep(SuggestionKind.Preference, SuggestionSource.Chat, SuggestionConfidence.High));
        Assert.True(Suggestions.CanAutoKeep(SuggestionKind.Default, SuggestionSource.Actions, SuggestionConfidence.High));

        // Medium confidence, external sources, and permanent lessons/rules NEVER auto-keep.
        Assert.False(Suggestions.CanAutoKeep(SuggestionKind.Preference, SuggestionSource.Chat, SuggestionConfidence.Medium));
        Assert.False(Suggestions.CanAutoKeep(SuggestionKind.Fact, SuggestionSource.Bills, SuggestionConfidence.High));
        Assert.False(Suggestions.CanAutoKeep(SuggestionKind.Person, SuggestionSource.People, SuggestionConfidence.High));
        Assert.False(Suggestions.CanAutoKeep(SuggestionKind.Lesson, SuggestionSource.Chat, SuggestionConfidence.High));

        var id = _suggestions.AddAutoKept(SuggestionKind.Preference, "Jordan prefers morning dentist visits.", "You said so in chat.", SuggestionSource.Chat, null);
        var fact = Assert.Single(_thread.ProfileFacts());
        Assert.Equal("Jordan prefers morning dentist visits.", fact.Text);
        Assert.Equal(id, fact.SuggestionId);
        Assert.Equal(SuggestionStatus.AutoKept, _suggestions.Get(id)!.Status);
        Assert.Single(_suggestions.AutoKeptSince(DateTimeOffset.Now.AddHours(-1)));
        Assert.Contains(_feedback.List(1, FeedbackKind.Suggestion), f => f.Signal == FeedbackSignal.AutoKept);

        // 1-tap Undo removes the fact and marks the suggestion Removed so it isn't proposed again.
        Assert.True(_suggestions.UndoAutoKept(id, "web"));
        Assert.Empty(_thread.ProfileFacts());
        Assert.Equal(SuggestionStatus.Removed, _suggestions.Get(id)!.Status);
        Assert.Empty(_suggestions.AutoKeptSince(DateTimeOffset.Now.AddHours(-1)));
        Assert.False(_suggestions.UndoAutoKept(id, "web"));
    }

    [Fact]
    public void MediumConfidenceSuggestionsExpireFasterAndEvictToUnblockQueue()
    {
        var staleMedium = _suggestions.Add(SuggestionKind.Fact, "Medium guess from 16 days ago.", "Bills.", SuggestionSource.Bills, SuggestionConfidence.Medium, null,
            DateTimeOffset.Now.AddDays(-16));
        var stillFreshHigh = _suggestions.Add(SuggestionKind.Fact, "High confidence from 16 days ago.", "Bills.", SuggestionSource.Bills, SuggestionConfidence.High, null,
            DateTimeOffset.Now.AddDays(-16));
        var recentMedium1 = _suggestions.Add(SuggestionKind.Fact, "Recent medium guess 1.", "Bills.", SuggestionSource.Bills, SuggestionConfidence.Medium, null,
            DateTimeOffset.Now.AddDays(-3));
        var recentMedium2 = _suggestions.Add(SuggestionKind.Fact, "Recent medium guess 2.", "Bills.", SuggestionSource.Bills, SuggestionConfidence.Medium, null,
            DateTimeOffset.Now.AddDays(-1));

        // 16-day-old medium suggestion expires (>14d), while 16-day-old high stays (<30d).
        var pending = _suggestions.Pending().Select(s => s.Id).ToHashSet();
        Assert.DoesNotContain(staleMedium, pending);
        Assert.Contains(stillFreshHigh, pending);
        Assert.Contains(recentMedium1, pending);
        Assert.Contains(recentMedium2, pending);

        // Evicting 1 oldest medium drops recentMedium1 and preserves recentMedium2 and stillFreshHigh.
        Assert.Equal(1, _suggestions.EvictOldestMediumPending(1));
        Assert.Equal(SuggestionStatus.Expired, _suggestions.Get(recentMedium1)!.Status);
        Assert.Equal(SuggestionStatus.Pending, _suggestions.Get(recentMedium2)!.Status);
        Assert.Equal(SuggestionStatus.Pending, _suggestions.Get(stillFreshHigh)!.Status);
    }

    [Fact]
    public void SoftToolErrorsAreDetected()
    {
        Assert.True(DeltaTools.IsSoftError("Failed to contact Home Assistant."));
        Assert.True(DeltaTools.IsSoftError("Monarch isn't connected (or hasn't synced yet)."));
        Assert.True(DeltaTools.IsSoftError("Calendar unavailable right now."));
        Assert.True(DeltaTools.IsSoftError("I couldn't find that item."));
        Assert.True(DeltaTools.IsSoftError("Unknown tool foo."));
        Assert.False(DeltaTools.IsSoftError("Added milk to the shopping list."));
        Assert.False(DeltaTools.IsSoftError("Alarm set for 6:30 AM."));
    }

    [Fact]
    public void BackgroundBudgetReservesCapacityForLiveJobsOverLearningJobs()
    {
        Assert.Equal(BackgroundPriority.Learning, Quarantine.PriorityOf(Store.Jobs.Reflection));
        Assert.Equal(BackgroundPriority.Learning, Quarantine.PriorityOf(Store.Jobs.SelfTune));
        Assert.Equal(BackgroundPriority.Learning, Quarantine.PriorityOf(Store.Jobs.LearningEval));
        Assert.Equal(BackgroundPriority.Learning, Quarantine.PriorityOf(Store.Jobs.Curation));
        Assert.Equal(BackgroundPriority.Live, Quarantine.PriorityOf(Store.Jobs.EmailTriage));
        Assert.Equal(BackgroundPriority.Live, Quarantine.PriorityOf(Store.Jobs.Watches));

        var opts = new DeltaOptions
        {
            DataDirectory = _dir,
            Engine = true,
            BackgroundDailyTokenBudget = 1_000_000,
            BackgroundLearningBudgetRatio = 0.75,
        };
        var store = new Store(opts);
        var gate = new ModelGate(opts, Owners.For(opts), [], NullLogger<ModelGate>.Instance);
        var quarantine = new Quarantine(opts, new DummyHttp(), new ModelSelection(opts, new Secrets(opts), new DummyHttp(), NullLogger<ModelSelection>.Instance), store, gate, NullLogger<Quarantine>.Instance);

        store.AddUsage(DateTime.Now, new ModelCall(Store.Jobs.EmailTriage, ModelEngine.Claude, "haiku", CallEffort.Default, 800_000, 0, 0, 0, 0, 10), UsageKind.Background);

        Assert.True(quarantine.OverBudgetFor(BackgroundPriority.Learning));  // 800k >= 750k learning cap
        Assert.False(quarantine.OverBudgetFor(BackgroundPriority.Live));     // 800k < 1M live cap
        Assert.False(quarantine.OverBudget);
    }

    [Fact]
    public void CurationAppliesAndReversiblyRestoresFactsNotesPersonFactsAndLessonMerges()
    {
        var oldFact = _thread.AddProfileFact("Jordan works at Acme Corp.");
        var newFact = _thread.AddProfileFact("Jordan started a new role at Globex in Dec 2026.");
        var l1 = _suggestions.AddLesson("Keep evening briefs concise.");
        var l2 = _suggestions.AddLesson("Keep evening wrap-ups short and punchy.");
        var oldNote = _specialistNotes.Add("travel", "Flight to Denver was moved to Nov 12.", aboutTitle: "Denver trip");
        var standingNote = _specialistNotes.Add("finance", "Keep a $500 cushion in checking.");

        var contacts = new Contacts(_options, NullLogger<Contacts>.Instance);
        var loops = new Loops(_options, NullLogger<Loops>.Instance);
        var patterns = new Patterns(_options, new Activity(_options));
        var store = new Store(_options);
        var gate = new ModelGate(_options, Owners.For(_options), [], NullLogger<ModelGate>.Instance);
        var quarantine = new Quarantine(_options, new DummyHttp(), new ModelSelection(_options, new Secrets(_options), new DummyHttp(), NullLogger<ModelSelection>.Instance), store, gate, NullLogger<Quarantine>.Instance);
        var people = new People(_options, contacts, quarantine, patterns, loops, NullLogger<People>.Instance);
        var oldPersonFact = people.AddFact("Sam Ortiz", "Sam lives in Seattle.");
        var newPersonFact = people.AddFact("Sam Ortiz", "Sam moved to Portland.");

        var json = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            supersedeFacts = new[] { new { oldId = oldFact.Id, replacedById = newFact.Id, why = "Newer employer replaces old one." } },
            retireSpecialistNotes = new[] { new { id = oldNote.Id, why = "Nov 12 trip is in the past." } },
            mergeLessons = new[] { new { removeIds = new[] { l1.Id, l2.Id }, mergedText = "Keep evening wrap-ups short and concise.", why = "Both say the same thing." } },
            supersedePersonNotes = new[] { new { oldId = oldPersonFact.Id, replacedById = newPersonFact.Id, why = "Sam moved to Portland." } },
        })).RootElement;

        var plan = Curation.Parse(json,
            new HashSet<long> { oldFact.Id, newFact.Id },
            new HashSet<long> { l1.Id, l2.Id },
            new HashSet<long> { oldNote.Id, standingNote.Id },
            new Dictionary<long, string> { [oldPersonFact.Id] = "Sam Ortiz", [newPersonFact.Id] = "Sam Ortiz" });

        var curation = new Curation(_options, _thread, _suggestions, _specialistNotes, people, quarantine, _feedback, NullLogger<Curation>.Instance);
        var result = curation.Apply(plan, DateTimeOffset.Now);

        Assert.Equal((1, 1, 1, 1), (result.FactsSuperseded, result.LessonsProposed, result.NotesRetired, result.PersonNotesSuperseded));
        Assert.Equal([newFact.Id], _thread.ProfileFacts().Select(f => f.Id));
        Assert.Equal([standingNote.Id], _specialistNotes.All().Select(n => n.Id));
        Assert.Equal([newPersonFact.Id], people.AllKeptFacts().Select(n => n.Id));
        // Lesson merges are proposed for approval, never silently overwriting user rules.
        Assert.Equal(2, _suggestions.Lessons().Count);
        var pendingMerge = Assert.Single(_suggestions.Pending());
        Assert.Equal(SuggestionKind.Lesson, pendingMerge.Kind);
        Assert.Equal("Keep evening wrap-ups short and concise.", pendingMerge.Text);
        Assert.Single(curation.RecentRuns());

        // Everything superseded/retired can be cleanly restored.
        Assert.True(_thread.RestoreProfileFact(oldFact.Id));
        Assert.Equal(2, _thread.ProfileFacts().Count);
        Assert.True(_specialistNotes.Restore(oldNote.Id));
        Assert.Equal(2, _specialistNotes.All().Count);
        Assert.True(people.RestoreFact(oldPersonFact.Id));
        Assert.Equal(2, people.AllKeptFacts().Count);
    }

    [Fact]
    public async Task ReflectionDigestIncludesLoopEditsChatRatingsSoftErrorsAndCutoffs()
    {
        var topicId = _thread.OpenTopicId();
        var msgId = _thread.AddExchange(topicId, "Check my budget", "Here is a rough guess.", [], "web");
        _feedback.Record(FeedbackKind.Chat, msgId.ToString(), FeedbackSignal.ThumbsDown, "used stale numbers", "web");
        _feedback.Record(FeedbackKind.Chat, topicId.ToString(), FeedbackSignal.Cutoff, "needed retry cap (tools=cashPlan)", "web");
        _feedback.Record(FeedbackKind.Tool, "monarch", FeedbackSignal.SoftError, "Monarch isn't connected.", "chat");
        _feedback.Record(FeedbackKind.Loop, "42", FeedbackSignal.Edited, "direction: mine → theirs", "web");

        var contacts = new Contacts(_options, NullLogger<Contacts>.Instance);
        var loops = new Loops(_options, NullLogger<Loops>.Instance);
        var activity = new Activity(_options);
        var patterns = new Patterns(_options, activity);
        var store = new Store(_options);
        var secrets = new Secrets(_options);
        var gate = new ModelGate(_options, Owners.For(_options), [], NullLogger<ModelGate>.Instance);
        var quarantine = new Quarantine(_options, new DummyHttp(), new ModelSelection(_options, secrets, new DummyHttp(), NullLogger<ModelSelection>.Instance), store, gate, NullLogger<Quarantine>.Instance);
        var index = new MemoryIndex(new DummyHttp(), _thread, _options, store, NullLogger<MemoryIndex>.Instance);
        var corrections = new Corrections(_options, loops, index, _feedback, NullLogger<Corrections>.Instance);
        var insights = new Insights(_options, _feedback);
        var notices = new MailNotices(_options, null!, quarantine, NullLogger<MailNotices>.Instance);
        var ha = new HomeAssistant(new HttpClient(), _options, secrets);
        var calendar = new CalendarReader(ha, _options);
        var reflection = new Reflection(_options, _suggestions, _thread, _feedback, corrections, loops, insights, activity, contacts, notices, patterns, calendar, quarantine, index, NullLogger<Reflection>.Instance);

        var (digest, fresh) = await reflection.DigestAsync(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now, CancellationToken.None);

        Assert.True(fresh >= 4);
        Assert.Contains("operational error", digest);
        Assert.Contains("monarch", digest);
        Assert.Contains("Here is a rough guess.", digest);
        Assert.Contains("token or tool-round limits", digest);
        Assert.Contains("rewrote an extracted loop", digest);
        Assert.Contains("direction: mine → theirs", digest);
    }

    private sealed class DummyHttp : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }
}
