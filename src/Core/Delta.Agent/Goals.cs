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
public sealed class GoalLink
{
    public long Id { get; set; }

    public long GoalId { get; set; }

    /// <summary>Global item id (e.g. <c>personal:loop:42</c>, <c>work:note:10</c>, <c>playbook:3</c>).</summary>
    public required string TargetGid { get; set; }

    public string Label { get; set; } = "";

    public DateTimeOffset Created { get; set; }
}

/// <summary>
/// Multi-step Goals &amp; Missions store (<see cref="DeltaDb"/>): tracks long-running goals, milestones, cross-workspace links,
/// and produces the weekly Chief-of-Staff goal review digest (spotting overdue/stalled milestones and connecting incoming loops).
/// </summary>
public sealed class Goals(DeltaOptions options)
{
    public Goal Create(string title, string why = "", DateOnly? targetDate = null, GoalPriority priority = GoalPriority.Normal, string notes = "")
    {
        var now = DateTimeOffset.Now;
        var row = new Goal
        {
            Title = title.Trim(),
            Why = why.Trim(),
            TargetDate = targetDate,
            Status = GoalStatus.Active,
            Priority = priority,
            Notes = notes.Trim(),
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
    /// date (a null <paramref name="targetDate"/> can't, since null means "unchanged").
    /// </summary>
    public bool Update(long id, string? title = null, string? why = null, DateOnly? targetDate = null, GoalStatus? status = null,
        GoalPriority? priority = null, string? notes = null, bool clearTargetDate = false)
    {
        using var db = DeltaDb.Open(options);
        if (db.Goals.Find(id) is not { } row)
        {
            return false;
        }
        if (title is { Length: > 0 })
        {
            row.Title = title.Trim();
        }
        if (why is not null)
        {
            row.Why = why.Trim();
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
            row.Notes = notes.Trim();
        }
        row.Updated = DateTimeOffset.Now;
        db.SaveChanges();
        return true;
    }

    public GoalMilestone? AddMilestone(long goalId, string title, DateOnly? due = null)
    {
        using var db = DeltaDb.Open(options);
        if (db.Goals.Find(goalId) is not { } goal)
        {
            return null;
        }
        var row = new GoalMilestone { GoalId = goalId, Title = title.Trim(), Due = due, Status = MilestoneStatus.Open };
        db.GoalMilestones.Add(row);
        goal.Updated = DateTimeOffset.Now;
        db.SaveChanges();
        return row;
    }

    /// <summary>Deletes a goal with its milestones and links.</summary>
    public bool Delete(long id)
    {
        using var db = DeltaDb.Open(options);
        db.GoalMilestones.Where(m => m.GoalId == id).ExecuteDelete();
        db.GoalLinks.Where(l => l.GoalId == id).ExecuteDelete();
        return db.Goals.Where(g => g.Id == id).ExecuteDelete() > 0;
    }

    /// <summary>The milestone, if it belongs to the goal (routes name both, so one goal's page can't change another's).</summary>
    public GoalMilestone? Milestone(long goalId, long milestoneId)
    {
        using var db = DeltaDb.Open(options);
        return db.GoalMilestones.AsNoTracking().FirstOrDefault(m => m.Id == milestoneId && m.GoalId == goalId);
    }

    /// <summary>Renames a milestone or moves its due date; <paramref name="clearDue"/> removes the due date.</summary>
    public bool UpdateMilestone(long milestoneId, string? title = null, DateOnly? due = null, bool clearDue = false)
    {
        using var db = DeltaDb.Open(options);
        if (db.GoalMilestones.Find(milestoneId) is not { } row)
        {
            return false;
        }
        if (!string.IsNullOrWhiteSpace(title))
        {
            row.Title = title.Trim();
        }
        if (clearDue)
        {
            row.Due = null;
        }
        else if (due is not null)
        {
            row.Due = due;
        }
        if (db.Goals.Find(row.GoalId) is { } goal)
        {
            goal.Updated = DateTimeOffset.Now;
        }
        db.SaveChanges();
        return true;
    }

    public bool DeleteMilestone(long milestoneId)
    {
        using var db = DeltaDb.Open(options);
        if (db.GoalMilestones.Find(milestoneId) is not { } row)
        {
            return false;
        }
        db.GoalMilestones.Remove(row);
        if (db.Goals.Find(row.GoalId) is { } goal)
        {
            goal.Updated = DateTimeOffset.Now;
        }
        db.SaveChanges();
        return true;
    }

    /// <summary>Removes one link by its id.</summary>
    public bool Unlink(long goalId, long linkId)
    {
        using var db = DeltaDb.Open(options);
        return db.GoalLinks.Where(l => l.GoalId == goalId && l.Id == linkId).ExecuteDelete() > 0;
    }

    public bool SetMilestoneStatus(long milestoneId, MilestoneStatus status)
    {
        using var db = DeltaDb.Open(options);
        if (db.GoalMilestones.Find(milestoneId) is not { } row)
        {
            return false;
        }
        row.Status = status;
        row.CompletedAt = status == MilestoneStatus.Done ? DateTimeOffset.Now : null;
        if (db.Goals.Find(row.GoalId) is { } goal)
        {
            goal.Updated = DateTimeOffset.Now;
        }
        db.SaveChanges();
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
            if (label.Length > 0)
            {
                existing.Label = label.Trim();
                db.SaveChanges();
            }
            return existing;
        }
        var row = new GoalLink { GoalId = goalId, TargetGid = gid, Label = label.Trim(), Created = DateTimeOffset.Now };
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

    /// <summary>Builds a weekly Chief-of-Staff goal review digest highlighting stalled or overdue milestones.</summary>
    public string WeeklyReviewSummary(DateOnly today)
    {
        var active = All(GoalStatus.Active);
        if (active.Count == 0)
        {
            return "";
        }
        var sb = new StringBuilder("Active goals & missions:\n");
        foreach (var g in active)
        {
            var open = g.Milestones.Where(m => m.Status == MilestoneStatus.Open).OrderBy(m => m.Due ?? DateOnly.MaxValue).ToList();
            var done = g.Milestones.Count(m => m.Status == MilestoneStatus.Done);
            var overdue = open.Where(m => m.Due is { } d && d < today).ToList();
            var stale = (DateTimeOffset.Now - g.Updated).TotalDays >= 14;
            sb.Append(CultureInfo.InvariantCulture, $"- #{g.Id} [{g.Priority.Name()}] {g.Title}");
            if (g.TargetDate is { } td)
            {
                sb.Append(CultureInfo.InvariantCulture, $" (target {td:MMM d, yyyy})");
            }
            sb.Append(CultureInfo.InvariantCulture, $": {done}/{g.Milestones.Count} milestones done");
            if (overdue.Count > 0)
            {
                sb.Append(CultureInfo.InvariantCulture, $"; {overdue.Count} OVERDUE ({string.Join(", ", overdue.Select(m => m.Title))})");
            }
            else if (open.Count > 0)
            {
                var next = open[0];
                sb.Append(CultureInfo.InvariantCulture, $"; next: {next.Title}{(next.Due is { } nd ? $" by {nd:MMM d}" : "")}");
            }
            if (stale)
            {
                sb.Append(" [STALLED >= 14d]");
            }
            if (g.Links.Count > 0)
            {
                sb.Append(CultureInfo.InvariantCulture, $" ({g.Links.Count} linked items)");
            }
            sb.Append('\n');
        }
        return sb.ToString().TrimEnd();
    }
}
