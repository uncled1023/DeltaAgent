using Microsoft.EntityFrameworkCore;

namespace Delta.Agent.Data;

/// <summary>
/// A process's own <c>delta.db</c>: Delta's (<see cref="DeltaDb"/>) or a workspace engine's (<see cref="EngineDb"/>). The
/// tables every process keeps its own rows of (usage, the outbox, routines, the geocache...) are its sets here; each
/// process's own are on its context (docs/data.md).
/// </summary>
public abstract class LocalDb(string path) : DataContext(path)
{
    public DbSet<CachedPlace> CachedPlaces => Set<CachedPlace>();

    public DbSet<StoredContact> Contacts => Set<StoredContact>();

    public DbSet<ErrandKind> ErrandKinds => Set<ErrandKind>();

    public DbSet<Episode> Episodes => Set<Episode>();

    public DbSet<StoredNotification> Notifications => Set<StoredNotification>();

    public DbSet<FeedbackEntry> Feedback => Set<FeedbackEntry>();

    public DbSet<UsageDay> UsageDays => Set<UsageDay>();

    public DbSet<UsageByKind> UsageByKind => Set<UsageByKind>();

    public DbSet<UsageByJob> UsageByJob => Set<UsageByJob>();

    public DbSet<CachedRoute> CachedRoutes => Set<CachedRoute>();

    public DbSet<LocalModelDown> LocalModelsDown => Set<LocalModelDown>();

    public DbSet<StoredInsight> Insights => Set<StoredInsight>();

    public DbSet<Routine> Routines => Set<Routine>();

    public DbSet<RoutineRun> RoutineRuns => Set<RoutineRun>();

    public DbSet<ProposedAction> ProposedActions => Set<ProposedAction>();

    public DbSet<AutonomyPolicy> AutonomyPolicies => Set<AutonomyPolicy>();

    public DbSet<Playbook> Playbooks => Set<Playbook>();

    public DbSet<PlaybookRun> PlaybookRuns => Set<PlaybookRun>();

    public DbSet<WatchedState> WatchedStates => Set<WatchedState>();

    public DbSet<SpecialistRun> SpecialistRuns => Set<SpecialistRun>();

    public DbSet<TripTake> TripTakes => Set<TripTake>();

    public DbSet<StoredActivity> Activity => Set<StoredActivity>();

    public DbSet<StoredPattern> Patterns => Set<StoredPattern>();

    public DbSet<StoredSuggestion> Suggestions => Set<StoredSuggestion>();

    public DbSet<StoredLesson> Lessons => Set<StoredLesson>();

    public DbSet<ReflectionRun> ReflectionRuns => Set<ReflectionRun>();

    public DbSet<CurationRun> CurationRuns => Set<CurationRun>();

    public DbSet<StoredSpecialistNote> SpecialistNotes => Set<StoredSpecialistNote>();

    public DbSet<StoredTuningChange> TuningChanges => Set<StoredTuningChange>();

    public DbSet<TuningTrial> TuningTrials => Set<TuningTrial>();

    public DbSet<ComputeRouteRule> ComputeRouteRules => Set<ComputeRouteRule>();

    public DbSet<ComputeTurnOutcome> ComputeTurnOutcomes => Set<ComputeTurnOutcome>();

    public DbSet<LearnedToolPhrase> LearnedToolPhrases => Set<LearnedToolPhrase>();

    public DbSet<WatchtowerState> WatchtowerStates => Set<WatchtowerState>();

    public DbSet<StoredTopic> Topics => Set<StoredTopic>();

    public DbSet<StoredMessage> Messages => Set<StoredMessage>();

    public DbSet<StoredSideMessage> SideMessages => Set<StoredSideMessage>();

    public DbSet<StoredProfileFact> ProfileFacts => Set<StoredProfileFact>();

    public DbSet<StoredTurn> Turns => Set<StoredTurn>();

    public DbSet<MemoryRetrieval> MemoryRetrievals => Set<MemoryRetrieval>();

    public DbSet<MemoryJudgement> MemoryJudgements => Set<MemoryJudgement>();

    public DbSet<FieldChange> FieldChanges => Set<FieldChange>();

    public DbSet<SyncedOp> SyncedOps => Set<SyncedOp>();

    public DbSet<SyncRef> SyncRefs => Set<SyncRef>();

    public DbSet<LaterItem> LaterItems => Set<LaterItem>();

    public DbSet<Delta.Agent.Picture.AppliedCommand> AppliedCommands => Set<Delta.Agent.Picture.AppliedCommand>();

    /// <summary>Every change to what the user and Delta decide and edit (the <see cref="LoggedAttribute"/> tables), by triggers.</summary>
    public DbSet<StoredChange> Changes => Set<StoredChange>();

    /// <summary>This process's own <c>delta.db</c>: an engine's in a workspace, Delta's in Delta.</summary>
    public static LocalDb Open(DeltaOptions options) => options.Engine ? EngineDb.Open(options) : DeltaDb.Open(options);
}
