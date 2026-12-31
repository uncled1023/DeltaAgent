using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Delta.Agent.Data;

/// <summary>
/// Delta's own database (<c>delta.db</c> in Delta's folder): what Delta keeps as the orchestrator, besides the tables every
/// process keeps (<see cref="LocalDb"/>; docs/data.md). Only Delta's process opens it; a workspace engine's is <see cref="EngineDb"/>.
/// </summary>
public sealed class DeltaDb(string path) : LocalDb(path)
{
    public DbSet<StoredDevice> Devices => Set<StoredDevice>();

    public DbSet<PairingCode> PairingCodes => Set<PairingCode>();

    public DbSet<Account> Accounts => Set<Account>();

    public DbSet<Passkey> Passkeys => Set<Passkey>();

    public DbSet<SealOwner> SealOwners => Set<SealOwner>();

    public DbSet<DeviceKey> DeviceKeys => Set<DeviceKey>();

    public DbSet<SealedWorkspace> SealedWorkspaces => Set<SealedWorkspace>();

    public DbSet<SealedItem> SealedItems => Set<SealedItem>();

    public DbSet<Picture.StoredShare> Shares => Set<Picture.StoredShare>();

    public DbSet<Picture.StoredMoneyShare> MoneyShares => Set<Picture.StoredMoneyShare>();

    public DbSet<Picture.StoredCalendarShare> CalendarShares => Set<Picture.StoredCalendarShare>();

    public DbSet<Picture.PrivateEvent> PrivateEvents => Set<Picture.PrivateEvent>();

    public DbSet<Picture.StoredCalendarChange> CalendarChanges => Set<Picture.StoredCalendarChange>();

    public DbSet<Picture.StoredTripShare> TripShares => Set<Picture.StoredTripShare>();

    public DbSet<Picture.TripShareBooking> TripShareBookings => Set<Picture.TripShareBooking>();

    public DbSet<Picture.StoredTripChange> TripChanges => Set<Picture.StoredTripChange>();

    public DbSet<Picture.StoredPackageShare> PackageShares => Set<Picture.StoredPackageShare>();

    public DbSet<Picture.StoredPersonShare> PersonShares => Set<Picture.StoredPersonShare>();

    public DbSet<Picture.StoredGoalShare> GoalShares => Set<Picture.StoredGoalShare>();

    public DbSet<StoredPlace> Places => Set<StoredPlace>();

    public DbSet<MapSquare> MapSquares => Set<MapSquare>();

    public DbSet<StoredPlaceReminder> PlaceReminders => Set<StoredPlaceReminder>();

    public DbSet<StoredBrief> Briefs => Set<StoredBrief>();

    public DbSet<BriefSend> BriefSends => Set<BriefSend>();

    public DbSet<BriefTime> BriefTimes => Set<BriefTime>();

    public DbSet<BirthdayWish> BirthdayWishes => Set<BirthdayWish>();

    public DbSet<InterruptionCount> InterruptionCounts => Set<InterruptionCount>();

    public DbSet<NudgeKindCount> NudgeKindCounts => Set<NudgeKindCount>();

    public DbSet<PlaceNudge> PlaceNudges => Set<PlaceNudge>();

    public DbSet<FlightCheckIn> FlightCheckIns => Set<FlightCheckIn>();

    public DbSet<FlightStatusSeen> FlightStatusesSeen => Set<FlightStatusSeen>();

    public DbSet<LeaveCheck> LeaveChecks => Set<LeaveCheck>();

    public DbSet<Delta.Workspaces.StoredWorkspaceLink> WorkspaceLinks => Set<Delta.Workspaces.StoredWorkspaceLink>();

    public DbSet<Delta.Workspaces.InboundNote> InboundNotes => Set<Delta.Workspaces.InboundNote>();

    public DbSet<Delta.Workspaces.LinkProblem> LinkProblems => Set<Delta.Workspaces.LinkProblem>();

    public DbSet<Delta.Workspaces.FailedCommand> FailedCommands => Set<Delta.Workspaces.FailedCommand>();

    /// <summary>Who the user is (one row), and what it points to: their addresses, their post office, their other email addresses.</summary>
    public DbSet<StoredYou> You => Set<StoredYou>();

    public DbSet<StoredAddress> Addresses => Set<StoredAddress>();

    public DbSet<StoredPostOffice> PostOffices => Set<StoredPostOffice>();

    public DbSet<YourEmail> Emails => Set<YourEmail>();

    public DbSet<StoredLifeProfile> LifeProfiles => Set<StoredLifeProfile>();

    public DbSet<Goal> Goals => Set<Goal>();

    public DbSet<GoalMilestone> GoalMilestones => Set<GoalMilestone>();

    public DbSet<GoalLink> GoalLinks => Set<GoalLink>();

    public DbSet<ChangeReason> ChangeReasons => Set<ChangeReason>();

    /// <summary>Delta's database in <paramref name="options"/>' folder, migrated to the latest.</summary>
    /// <exception cref="InvalidOperationException">In a workspace's process, whose <c>delta.db</c> is its engine's.</exception>
    public static new DeltaDb Open(DeltaOptions options) => !options.Engine
        ? Ready(new DeltaDb(options.DataPath("delta.db")))
        : throw new InvalidOperationException("A workspace's process has only its engine's data: Delta's own is Delta's.");
}

/// <summary>For <c>dotnet ef migrations</c>: a context on a scratch file, never one of Delta's.</summary>
public sealed class DeltaDbDesign : IDesignTimeDbContextFactory<DeltaDb>
{
    public DeltaDb CreateDbContext(string[] args) => new(Path.Combine(Path.GetTempPath(), "delta-design-delta.db"));
}
