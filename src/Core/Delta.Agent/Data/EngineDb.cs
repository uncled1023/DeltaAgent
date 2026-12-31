using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Delta.Agent.Data;

/// <summary>
/// A workspace engine's database (<c>delta.db</c> in its folder): what it reads from its own sources and works out from them,
/// besides the tables every process keeps (<see cref="LocalDb"/>; docs/data.md). Only a workspace's process opens it; Delta's
/// own is <see cref="DeltaDb"/>.
/// </summary>
public sealed class EngineDb(string path) : LocalDb(path)
{
    public DbSet<CreditCard> CreditCards => Set<CreditCard>();

    public DbSet<StoredBooking> Bookings => Set<StoredBooking>();

    public DbSet<BookingEmail> BookingEmails => Set<BookingEmail>();

    public DbSet<BookingSender> BookingSenders => Set<BookingSender>();

    public DbSet<BookingChange> BookingChanges => Set<BookingChange>();

    public DbSet<TrackedFlight> Flights => Set<TrackedFlight>();

    public DbSet<CalendarKind> CalendarKinds => Set<CalendarKind>();

    public DbSet<Watch> Watches => Set<Watch>();

    public DbSet<StoredEmail> Emails => Set<StoredEmail>();

    public DbSet<MailFolderState> MailFolders => Set<MailFolderState>();

    public DbSet<SentMessage> SentMessages => Set<SentMessage>();

    public DbSet<CheckedSentMessage> CheckedSentMessages => Set<CheckedSentMessage>();

    public DbSet<MailState> MailStates => Set<MailState>();

    public DbSet<MailNotice> MailNotices => Set<MailNotice>();

    public DbSet<StoredLoop> Loops => Set<StoredLoop>();

    public DbSet<LoopSourceText> LoopSourceTexts => Set<LoopSourceText>();

    public DbSet<StoredLoopLabel> LoopLabels => Set<StoredLoopLabel>();

    public DbSet<LoopEvidence> LoopEvidence => Set<LoopEvidence>();

    public DbSet<LoopRecheck> LoopRechecks => Set<LoopRecheck>();

    public DbSet<LoopMergeJudgement> LoopMerges => Set<LoopMergeJudgement>();

    public DbSet<LoopMergeCheck> LoopMergeChecks => Set<LoopMergeCheck>();

    public DbSet<LoopLink> LoopLinks => Set<LoopLink>();

    public DbSet<StoredPackage> Packages => Set<StoredPackage>();

    public DbSet<StoredPackageEvent> PackageEvents => Set<StoredPackageEvent>();

    public DbSet<PackageRead> PackageReads => Set<PackageRead>();

    public DbSet<PackageBuild> PackageBuilds => Set<PackageBuild>();

    public DbSet<PackageDecision> PackageDecisions => Set<PackageDecision>();

    public DbSet<StoredMailPiece> MailPieces => Set<StoredMailPiece>();

    public DbSet<CarrierCheck> CarrierChecks => Set<CarrierCheck>();

    public DbSet<StoredMonarchAccount> MonarchAccounts => Set<StoredMonarchAccount>();

    public DbSet<StoredMonarchTransaction> MonarchTransactions => Set<StoredMonarchTransaction>();

    public DbSet<StoredMonarchBudgetLine> MonarchBudget => Set<StoredMonarchBudgetLine>();

    public DbSet<MonarchState> MonarchStates => Set<MonarchState>();

    public DbSet<StoredPersonNote> PersonNotes => Set<StoredPersonNote>();

    public DbSet<StoredPersonNeed> PersonNeeds => Set<StoredPersonNeed>();

    public DbSet<PersonRead> PersonReads => Set<PersonRead>();

    public DbSet<PeopleState> PeopleStates => Set<PeopleState>();

    public DbSet<PersonRelation> PersonRelations => Set<PersonRelation>();

    public DbSet<PersonStyle> PersonStyles => Set<PersonStyle>();

    public DbSet<StoredText> Texts => Set<StoredText>();

    public DbSet<TextRef> TextRefs => Set<TextRef>();

    public DbSet<TextRules> TextRules => Set<TextRules>();

    public DbSet<StoredCapture> Captures => Set<StoredCapture>();

    public DbSet<CapturePassage> CapturePassages => Set<CapturePassage>();

    public DbSet<StoredShoppingItem> ShoppingItems => Set<StoredShoppingItem>();

    public DbSet<ShoppingDismissal> ShoppingDismissals => Set<ShoppingDismissal>();

    public DbSet<StoredHouseFact> HouseFacts => Set<StoredHouseFact>();

    public DbSet<Delta.Workspaces.Spoke.MovedThing> Moved => Set<Delta.Workspaces.Spoke.MovedThing>();

    public DbSet<HiddenThing> Hidden => Set<HiddenThing>();

    public DbSet<SharedAccount> SharedAccounts => Set<SharedAccount>();

    public DbSet<SharedTransaction> SharedTransactions => Set<SharedTransaction>();

    public DbSet<SharedBudgetLine> SharedBudget => Set<SharedBudgetLine>();

    public DbSet<SharedCalendar> SharedCalendars => Set<SharedCalendar>();

    public DbSet<SharedCalendarEvent> SharedCalendarEvents => Set<SharedCalendarEvent>();

    public DbSet<SharedBooking> SharedBookings => Set<SharedBooking>();

    public DbSet<SharedPackage> SharedPackages => Set<SharedPackage>();

    public DbSet<SharedContact> SharedContacts => Set<SharedContact>();

    public DbSet<SharedGoal> SharedGoals => Set<SharedGoal>();

    public DbSet<SendAllowlist> SendAllowlist => Set<SendAllowlist>();

    public DbSet<OutboundMessageLog> OutboundMessages => Set<OutboundMessageLog>();

    public DbSet<ManagedCalendarBlock> ManagedCalendarBlocks => Set<ManagedCalendarBlock>();

    public DbSet<HealthDaily> HealthDays => Set<HealthDaily>();

    public DbSet<HealthWorkout> HealthWorkouts => Set<HealthWorkout>();

    public DbSet<HealthSample> HealthSamples => Set<HealthSample>();

    public DbSet<HealthConnectorState> HealthConnectors => Set<HealthConnectorState>();

    /// <summary>The engine's database in <paramref name="options"/>' folder, migrated to the latest.</summary>
    /// <exception cref="InvalidOperationException">In Delta's process, which has no engine and must never read one's data.</exception>
    public static new EngineDb Open(DeltaOptions options) => options.Engine
        ? Ready(new EngineDb(options.DataPath("delta.db")))
        : throw new InvalidOperationException("Delta's process has no engine: an engine's data is only its workspace's.");
}

/// <summary>For <c>dotnet ef migrations</c>: a context on a scratch file, never one of Delta's.</summary>
public sealed class EngineDbDesign : IDesignTimeDbContextFactory<EngineDb>
{
    public EngineDb CreateDbContext(string[] args) => new(Path.Combine(Path.GetTempPath(), "delta-design-engine.db"));
}
