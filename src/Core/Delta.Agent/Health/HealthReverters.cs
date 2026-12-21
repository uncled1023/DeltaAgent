namespace Delta.Agent;

/// <summary>
/// Puts back what was typed in for a day. The row is a watch's too, and what a watch writes isn't in the log, so it goes field
/// by field and leaves the watch's alone.
/// </summary>
public sealed class HealthDayReverter(HealthStore health) : IChangeReverter
{
    public string Kind => "healthDay";

    public string Title => "Health for a day";

    public string? Conflict(StoredChange change) => health.DayConflict(change);

    public string? Revert(StoredChange change) => health.PutDayBack(change);
}

/// <summary>A workout typed in that a watch turned out to have too is the watch's: undoing the typing doesn't delete it.</summary>
public sealed class WorkoutGuard(HealthStore health) : IChangeGuard
{
    public string Kind => "workout";

    public string? Blocked(StoredChange change) => health.WorkoutTaken(change);
}
