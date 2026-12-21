using System.Globalization;

namespace Delta.Agent;

/// <summary>
/// Goals and the life profile, for the website's Goals page (docs/architecture/learning-ui-build.md, stage A). Both live in
/// DeltaDb, so these are hub routes. Everything Delta can change here, the user can change too.
/// </summary>
public static class GoalsApi
{
    /// <summary>A new goal. <c>targetDate</c> is <c>YYYY-MM-DD</c>.</summary>
    public sealed record GoalCreate(string Title, string? Why, string? TargetDate, string? Priority, string? Notes);

    /// <summary>A change to a goal: a missing part stays as it is; an empty <c>targetDate</c> removes the date.</summary>
    public sealed record GoalChange(string? Title, string? Why, string? TargetDate, string? Status, string? Priority, string? Notes);

    /// <summary>A new or changed milestone: a missing part stays as it is; an empty <c>due</c> removes the date.</summary>
    public sealed record MilestoneRequest(string? Title, string? Due);

    public sealed record MilestoneStatusRequest(string? Status);

    public sealed record LinkRequest(string? Gid, string? Label);

    /// <summary>
    /// A change to the life profile: a missing field stays as it is. <c>release</c> names fields to give back to Delta (their
    /// text stays; the next refresh may rewrite them).
    /// </summary>
    public sealed record LifeProfileEdit(string? ActivePriorities, string? CurrentLoad, string? DecisionHeuristics,
        string? CommunicationPreferences, List<string>? Release);

    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/life-profile", (LifeProfile profile) => Results.Ok(profile.Current()));

        api.MapPut("/life-profile", (LifeProfileEdit edit, LifeProfile profile) =>
        {
            if (edit.Release?.FirstOrDefault(f => !LifeProfile.Fields.Contains(f)) is { } unknown)
            {
                return Results.BadRequest(new { error = $"There's no field called \"{unknown}\"." });
            }
            var shown = profile.Update(edit.ActivePriorities, edit.CurrentLoad, edit.DecisionHeuristics, edit.CommunicationPreferences, byUser: true);
            return Results.Ok(edit.Release is { Count: > 0 } release ? profile.Release(release) : shown);
        });

        api.MapPost("/life-profile/refresh", async (LifeProfile profile, CancellationToken ct) =>
        {
            try
            {
                return Results.Ok(await profile.RefreshAsync(ct));
            }
            catch (BackgroundPausedException ex)
            {
                return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        });

        api.MapGet("/goals", (string? status, Goals goals) =>
        {
            GoalStatus? only = null;
            if (!string.IsNullOrWhiteSpace(status))
            {
                if (EnumText.Parse<GoalStatus>(status) is not { } s)
                {
                    return Results.BadRequest(new { error = $"\"{status}\" isn't a goal status." });
                }
                only = s;
            }
            return Results.Ok(new { goals = goals.All(only), review = goals.WeeklyReviewSummary(DateOnly.FromDateTime(DateTime.Today)) });
        });

        api.MapGet("/goals/{id:long}", (long id, Goals goals) => goals.Get(id) is { } g ? Results.Ok(g) : NoGoal());

        api.MapPost("/goals", (GoalCreate req, Goals goals) =>
        {
            if (string.IsNullOrWhiteSpace(req.Title))
            {
                return Results.BadRequest(new { error = "A goal needs a title." });
            }
            if (!TryDate(req.TargetDate, out var target, out _))
            {
                return BadDate(req.TargetDate);
            }
            if (!TryEnum<GoalPriority>(req.Priority, out var priority))
            {
                return Results.BadRequest(new { error = $"\"{req.Priority}\" isn't a priority." });
            }
            var made = goals.Create(req.Title, req.Why ?? "", target, priority ?? GoalPriority.Normal, req.Notes ?? "");
            return Results.Ok(goals.Get(made.Id) ?? made);
        });

        api.MapPut("/goals/{id:long}", (long id, GoalChange req, Goals goals) =>
        {
            if (req.Title is { } title && string.IsNullOrWhiteSpace(title))
            {
                return Results.BadRequest(new { error = "A goal needs a title." });
            }
            if (!TryDate(req.TargetDate, out var target, out var clearTarget))
            {
                return BadDate(req.TargetDate);
            }
            if (!TryEnum<GoalStatus>(req.Status, out var status))
            {
                return Results.BadRequest(new { error = $"\"{req.Status}\" isn't a goal status." });
            }
            if (!TryEnum<GoalPriority>(req.Priority, out var priority))
            {
                return Results.BadRequest(new { error = $"\"{req.Priority}\" isn't a priority." });
            }
            return goals.Update(id, req.Title, req.Why, target, status, priority, req.Notes, clearTarget)
                ? Results.Ok(goals.Get(id))
                : NoGoal();
        });

        api.MapDelete("/goals/{id:long}", (long id, Goals goals) => goals.Delete(id) ? Results.Ok(new { ok = true }) : NoGoal());

        api.MapPost("/goals/{id:long}/milestones", (long id, MilestoneRequest req, Goals goals) =>
        {
            if (string.IsNullOrWhiteSpace(req.Title))
            {
                return Results.BadRequest(new { error = "A milestone needs a title." });
            }
            if (!TryDate(req.Due, out var due, out _))
            {
                return BadDate(req.Due);
            }
            return goals.AddMilestone(id, req.Title, due) is null ? NoGoal() : Results.Ok(goals.Get(id));
        });

        api.MapPut("/goals/{id:long}/milestones/{mid:long}", (long id, long mid, MilestoneRequest req, Goals goals) =>
        {
            if (req.Title is { } title && string.IsNullOrWhiteSpace(title))
            {
                return Results.BadRequest(new { error = "A milestone needs a title." });
            }
            if (!TryDate(req.Due, out var due, out var clearDue))
            {
                return BadDate(req.Due);
            }
            return goals.Milestone(id, mid) is null || !goals.UpdateMilestone(mid, req.Title, due, clearDue) ? NoMilestone() : Results.Ok(goals.Get(id));
        });

        api.MapPost("/goals/{id:long}/milestones/{mid:long}/status", (long id, long mid, MilestoneStatusRequest req, Goals goals) =>
        {
            if (EnumText.Parse<MilestoneStatus>(req.Status) is not { } status)
            {
                return Results.BadRequest(new { error = $"\"{req.Status}\" isn't a milestone status." });
            }
            return goals.Milestone(id, mid) is null || !goals.SetMilestoneStatus(mid, status) ? NoMilestone() : Results.Ok(goals.Get(id));
        });

        api.MapDelete("/goals/{id:long}/milestones/{mid:long}", (long id, long mid, Goals goals) =>
            goals.Milestone(id, mid) is null || !goals.DeleteMilestone(mid) ? NoMilestone() : Results.Ok(goals.Get(id)));

        api.MapPost("/goals/{id:long}/links", (long id, LinkRequest req, Goals goals) =>
        {
            if (string.IsNullOrWhiteSpace(req.Gid))
            {
                return Results.BadRequest(new { error = "Say which item to link." });
            }
            return goals.Link(id, req.Gid, req.Label ?? "") is null ? NoGoal() : Results.Ok(goals.Get(id));
        });

        api.MapDelete("/goals/{id:long}/links/{lid:long}", (long id, long lid, Goals goals) =>
            goals.Unlink(id, lid) ? Results.Ok(goals.Get(id)) : Results.NotFound(new { error = "That link is gone already." }));
    }

    /// <summary>
    /// Reads an optional date: null or missing means "unchanged"; an empty string means "remove it". False when the text isn't a
    /// <c>YYYY-MM-DD</c> date.
    /// </summary>
    public static bool TryDate(string? text, out DateOnly? date, out bool clear)
    {
        date = null;
        clear = false;
        if (text is null)
        {
            return true;
        }
        if (text.Trim().Length == 0)
        {
            clear = true;
            return true;
        }
        if (DateOnly.TryParseExact(text.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
        {
            date = d;
            return true;
        }
        return false;
    }

    /// <summary>Reads an optional enum: blank means "unchanged"; false when the text names no value.</summary>
    public static bool TryEnum<T>(string? text, out T? value) where T : struct, Enum
    {
        value = null;
        if (string.IsNullOrWhiteSpace(text))
        {
            return true;
        }
        value = EnumText.Parse<T>(text);
        return value is not null;
    }

    private static IResult BadDate(string? text) => Results.BadRequest(new { error = $"\"{text}\" isn't a date (YYYY-MM-DD)." });

    private static IResult NoGoal() => Results.NotFound(new { error = "That goal is gone." });

    private static IResult NoMilestone() => Results.NotFound(new { error = "That milestone is gone." });
}
