using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;
using Delta.Agent.Data;
using Microsoft.EntityFrameworkCore;

namespace Delta.Agent;

/// <summary>Lifecycle status of a multi-step <see cref="Goal"/>.</summary>
[JsonConverter(typeof(CamelCaseEnum<GoalStatus>))]
public enum GoalStatus
{
    Active,
    Paused,
    Completed,
    Dropped,
}

/// <summary>Relative priority of a <see cref="Goal"/>.</summary>
[JsonConverter(typeof(CamelCaseEnum<GoalPriority>))]
public enum GoalPriority
{
    Low,
    Normal,
    High,
}

/// <summary>Status of one <see cref="GoalMilestone"/>.</summary>
[JsonConverter(typeof(CamelCaseEnum<MilestoneStatus>))]
public enum MilestoneStatus
{
    Open,
    Done,
    Skipped,
}

/// <summary>A multi-step personal or strategic goal/mission (<see cref="DeltaDb.Goals"/>).</summary>
[Logged("goal", "Goal", nameof(Title), Quiet = [nameof(Updated)])]
public sealed class Goal
{
    public long Id { get; set; }

    public required string Title { get; set; }

    public string Why { get; set; } = "";

    public DateOnly? TargetDate { get; set; }

    public GoalStatus Status { get; set; } = GoalStatus.Active;

    public GoalPriority Priority { get; set; } = GoalPriority.Normal;

    public string Notes { get; set; } = "";

    public DateTimeOffset Created { get; set; }

    public DateTimeOffset Updated { get; set; }

    public List<GoalMilestone> Milestones { get; set; } = [];

    public List<GoalLink> Links { get; set; } = [];
}

/// <summary>One concrete milestone toward a <see cref="Goal"/> (<see cref="DeltaDb.GoalMilestones"/>).</summary>
[Microsoft.EntityFrameworkCore.Index(nameof(GoalId), nameof(Status))]
[Logged("milestone", "Milestone", nameof(Title), Parent = "goal", ParentId = nameof(GoalId), Quiet = [nameof(CompletedAt)])]
public sealed class GoalMilestone
{
    public long Id { get; set; }

    public long GoalId { get; set; }

    public required string Title { get; set; }

    public DateOnly? Due { get; set; }

    public MilestoneStatus Status { get; set; } = MilestoneStatus.Open;

    public DateTimeOffset? CompletedAt { get; set; }
}

/// <summary>Links any cross-workspace item (<c>loop</c>, <c>note</c>, <c>trip</c>, <c>person</c>, <c>playbook</c>) to a <see cref="Goal"/>.</summary>
[Microsoft.EntityFrameworkCore.Index(nameof(GoalId), nameof(TargetGid), IsUnique = true)]
[Logged("goalLink", "Link", nameof(Label), Parent = "goal", ParentId = nameof(GoalId))]
public sealed class GoalLink
{
    public long Id { get; set; }

    public long GoalId { get; set; }

    /// <summary>Global item id (e.g. <c>personal:loop:42</c>, <c>work:note:10</c>, <c>playbook:3</c>).</summary>
    public required string TargetGid { get; set; }

    public string Label { get; set; } = "";

    public DateTimeOffset Created { get; set; }
}

/// <summary>One active goal as the weekly review sees it: what's overdue, what's next, whether it has stalled.</summary>
public sealed record GoalReview(long GoalId, string Title, GoalPriority Priority, DateOnly? TargetDate, int Done, int Total,
    IReadOnlyList<GoalMilestone> Overdue, GoalMilestone? Next, bool Stalled, int Linked);

/// <summary>An open milestone of an active goal that's due (Today's "Goals this week").</summary>
public sealed record MilestoneDue(long GoalId, string Goal, long MilestoneId, string Title, DateOnly Due);

/// <summary>
/// Multi-step Goals &amp; Missions store (<see cref="DeltaDb"/>): tracks long-running goals, milestones, cross-workspace links,
/// and produces the weekly Chief-of-Staff goal review (spotting overdue/stalled milestones and connecting incoming loops).
/// Every change goes through here, from the website, the app and chat alike: lengths are clipped here, and a milestone or a
/// link is only ever changed through the goal it belongs to.
/// </summary>
public sealed class Goals(DeltaOptions options)
{
    public const int TitleMax = 200;
    public const int WhyMax = 1000;
    public const int NotesMax = 4000;

    /// <summary>A goal with no change for this long is stalled.</summary>
    public const int StalledDays = 14;

    public Goal Create(string title, string why = "", DateOnly? targetDate = null, GoalPriority priority = GoalPriority.Normal, string notes = "")
    {
        var now = DateTimeOffset.Now;
        var row = new Goal
        {
            Title = Clip(title, TitleMax),
            Why = Clip(why, WhyMax),
            TargetDate = targetDate,
            Status = GoalStatus.Active,
            Priority = priority,
            Notes = Clip(notes, NotesMax),
            Created = now,
            Updated = now,
        };
        using var db = DeltaDb.Open(options);
        db.Goals.Add(row);
        db.SaveChanges();
        return row;
    }

    public Goal? Get(long id)
    {
        if (options.Engine)
        {
            return null;
        }
        using var db = DeltaDb.Open(options);
        return db.Goals.AsNoTracking()
            .Include(g => g.Milestones)
            .Include(g => g.Links)
            .FirstOrDefault(g => g.Id == id);
    }

    public List<Goal> All(GoalStatus? status = null)
    {
        if (options.Engine)
        {
            return [];
        }
        using var db = DeltaDb.Open(options);
        return [.. db.Goals.AsNoTracking()
            .Include(g => g.Milestones)
            .Include(g => g.Links)
            .Where(g => status == null || g.Status == status)
            .OrderByDescending(g => g.Priority)
            .ThenBy(g => g.TargetDate ?? DateOnly.MaxValue)
            .ThenByDescending(g => g.Id)];
    }

    /// <summary>
    /// Changes the given parts of a goal; a null part is left as it is. <paramref name="clearTargetDate"/> removes the target
    /// date (a null <paramref name="targetDate"/> can't, since null means "unchanged"). Nothing is written, and the goal isn't
    /// marked as touched, when nothing differs. False when there's no such goal.
    /// </summary>
    public bool Update(long id, string? title = null, string? why = null, DateOnly? targetDate = null, GoalStatus? status = null,
        GoalPriority? priority = null, string? notes = null, bool clearTargetDate = false)
    {
        using var db = DeltaDb.Open(options);
        if (db.Goals.Find(id) is not { } row)
        {
            return false;
        }
        if (!string.IsNullOrWhiteSpace(title))
        {
            row.Title = Clip(title, TitleMax);
        }
        if (why is not null)
        {
            row.Why = Clip(why, WhyMax);
        }
        if (clearTargetDate)
        {
            row.TargetDate = null;
        }
        else if (targetDate is not null)
        {
            row.TargetDate = targetDate;
        }
        if (status is { } s)
        {
            row.Status = s;
        }
        if (priority is { } p)
        {
            row.Priority = p;
        }
        if (notes is not null)
        {
            row.Notes = Clip(notes, NotesMax);
        }
        if (db.ChangeTracker.HasChanges())
        {
            row.Updated = DateTimeOffset.Now;
            db.SaveChanges();
        }
        return true;
    }

    /// <summary>Deletes a goal; its milestones and links go with it (the foreign keys cascade).</summary>
    public bool Delete(long id)
    {
        using var db = DeltaDb.Open(options);
        return db.Goals.Where(g => g.Id == id).ExecuteDelete() > 0;
    }

    public GoalMilestone? AddMilestone(long goalId, string title, DateOnly? due = null, MilestoneStatus status = MilestoneStatus.Open)
    {
        using var db = DeltaDb.Open(options);
        if (db.Goals.Find(goalId) is not { } goal)
        {
            return null;
        }
        var row = new GoalMilestone
        {
            GoalId = goalId, Title = Clip(title, TitleMax), Due = due, Status = status,
            CompletedAt = status == MilestoneStatus.Done ? DateTimeOffset.Now : null,
        };
        db.GoalMilestones.Add(row);
        goal.Updated = DateTimeOffset.Now;
        db.SaveChanges();
        return row;
    }

    /// <summary>Renames a milestone of the goal or moves its due date; <paramref name="clearDue"/> removes the due date.</summary>
    public bool UpdateMilestone(long goalId, long milestoneId, string? title = null, DateOnly? due = null, bool clearDue = false)
    {
        using var db = DeltaDb.Open(options);
        if (db.GoalMilestones.FirstOrDefault(m => m.Id == milestoneId && m.GoalId == goalId) is not { } row)
        {
            return false;
        }
        if (!string.IsNullOrWhiteSpace(title))
        {
            row.Title = Clip(title, TitleMax);
        }
        if (clearDue)
        {
            row.Due = null;
        }
        else if (due is not null)
        {
            row.Due = due;
        }
        Touch(db, goalId);
        return true;
    }

    public bool SetMilestoneStatus(long goalId, long milestoneId, MilestoneStatus status)
    {
        using var db = DeltaDb.Open(options);
        if (db.GoalMilestones.FirstOrDefault(m => m.Id == milestoneId && m.GoalId == goalId) is not { } row)
        {
            return false;
        }
        if (row.Status != status)
        {
            row.Status = status;
            row.CompletedAt = status == MilestoneStatus.Done ? DateTimeOffset.Now : null;
        }
        Touch(db, goalId);
        return true;
    }

    public bool DeleteMilestone(long goalId, long milestoneId)
    {
        using var db = DeltaDb.Open(options);
        if (db.GoalMilestones.FirstOrDefault(m => m.Id == milestoneId && m.GoalId == goalId) is not { } row)
        {
            return false;
        }
        db.GoalMilestones.Remove(row);
        Touch(db, goalId);
        return true;
    }

    public GoalLink? Link(long goalId, string targetGid, string label = "")
    {
        var gid = targetGid.Trim();
        if (gid.Length == 0)
        {
            return null;
        }
        using var db = DeltaDb.Open(options);
        if (db.Goals.Find(goalId) is not { } goal)
        {
            return null;
        }
        var existing = db.GoalLinks.FirstOrDefault(l => l.GoalId == goalId && l.TargetGid == gid);
        if (existing is not null)
        {
            if (label.Trim().Length > 0)
            {
                existing.Label = Clip(label, TitleMax);
                db.SaveChanges();
            }
            return existing;
        }
        var row = new GoalLink { GoalId = goalId, TargetGid = Clip(gid, TitleMax), Label = Clip(label, TitleMax), Created = DateTimeOffset.Now };
        db.GoalLinks.Add(row);
        goal.Updated = DateTimeOffset.Now;
        db.SaveChanges();
        return row;
    }

    public bool Unlink(long goalId, string targetGid)
    {
        using var db = DeltaDb.Open(options);
        return db.GoalLinks.Where(l => l.GoalId == goalId && l.TargetGid == targetGid.Trim()).ExecuteDelete() > 0;
    }

    /// <summary>Removes one link of the goal by its id.</summary>
    public bool Unlink(long goalId, long linkId)
    {
        using var db = DeltaDb.Open(options);
        return db.GoalLinks.Where(l => l.GoalId == goalId && l.Id == linkId).ExecuteDelete() > 0;
    }

    /// <summary>The active goals as the weekly review sees them, in the order <see cref="All"/> gives.</summary>
    public List<GoalReview> Review(DateOnly today)
    {
        var now = DateTimeOffset.Now;
        return [.. All(GoalStatus.Active).Select(g =>
        {
            var open = g.Milestones.Where(m => m.Status == MilestoneStatus.Open).OrderBy(m => m.Due ?? DateOnly.MaxValue).ThenBy(m => m.Id).ToList();
            var overdue = open.Where(m => m.Due is { } d && d < today).ToList();
            return new GoalReview(g.Id, g.Title, g.Priority, g.TargetDate,
                g.Milestones.Count(m => m.Status == MilestoneStatus.Done), g.Milestones.Count(m => m.Status != MilestoneStatus.Skipped),
                overdue, open.Except(overdue).FirstOrDefault(), (now - g.Updated).TotalDays >= StalledDays, g.Links.Count);
        })];
    }

    /// <summary>The active goals' open milestones due within <paramref name="days"/> days, and those already late, soonest first.</summary>
    public List<MilestoneDue> DueWithin(DateOnly today, int days) =>
        [.. All(GoalStatus.Active)
            .SelectMany(g => g.Milestones, (g, m) => (Goal: g, Milestone: m))
            .Where(x => x.Milestone.Status == MilestoneStatus.Open && x.Milestone.Due is { } due && due <= today.AddDays(days))
            .OrderBy(x => x.Milestone.Due).ThenByDescending(x => x.Goal.Priority).ThenBy(x => x.Milestone.Id)
            .Select(x => new MilestoneDue(x.Goal.Id, x.Goal.Title, x.Milestone.Id, x.Milestone.Title, x.Milestone.Due!.Value))];

    /// <summary>The weekly Chief-of-Staff goal review as text for briefs (the pages and the app show <see cref="Review"/>).</summary>
    public string WeeklyReviewSummary(DateOnly today)
    {
        var review = Review(today);
        if (review.Count == 0)
        {
            return "";
        }
        var sb = new StringBuilder("Active goals & missions:\n");
        foreach (var g in review)
        {
            sb.Append(CultureInfo.InvariantCulture, $"- #{g.GoalId} [{g.Priority.Name()}] {g.Title}");
            if (g.TargetDate is { } td)
            {
                sb.Append(CultureInfo.InvariantCulture, $" (target {td:MMM d, yyyy})");
            }
            sb.Append(CultureInfo.InvariantCulture, $": {g.Done}/{g.Total} milestones done");
            if (g.Overdue.Count > 0)
            {
                sb.Append(CultureInfo.InvariantCulture, $"; {g.Overdue.Count} OVERDUE ({string.Join(", ", g.Overdue.Select(m => m.Title))})");
            }
            else if (g.Next is { } next)
            {
                sb.Append(CultureInfo.InvariantCulture, $"; next: {next.Title}{(next.Due is { } nd ? $" by {nd:MMM d}" : "")}");
            }
            if (g.Stalled)
            {
                sb.Append(CultureInfo.InvariantCulture, $" [STALLED >= {StalledDays}d]");
            }
            if (g.Linked > 0)
            {
                sb.Append(CultureInfo.InvariantCulture, $" ({g.Linked} linked items)");
            }
            sb.Append('\n');
        }
        return sb.ToString().TrimEnd();
    }

    /// <summary>Saves a change to one of the goal's milestones, marking the goal touched only when something changed.</summary>
    private static void Touch(DeltaDb db, long goalId)
    {
        if (!db.ChangeTracker.HasChanges())
        {
            return;
        }
        if (db.Goals.Find(goalId) is { } goal)
        {
            goal.Updated = DateTimeOffset.Now;
        }
        db.SaveChanges();
    }

    private static string Clip(string? text, int max) => Quarantine.Clip((text ?? "").Trim(), max);
}
