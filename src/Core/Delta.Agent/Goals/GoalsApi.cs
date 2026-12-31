using System.Globalization;
using Microsoft.AspNetCore.Mvc;

namespace Delta.Agent;

/// <summary>
/// Goals and the life profile, for the website's Goals page and the app's (docs/architecture/learning-ui-build.md, stage A).
/// Both live in DeltaDb, so these are hub routes. Everything Delta can change here, the user can change too. Each change
/// answers with the whole goal (or profile) as it is now, so a page shows it without asking again.
/// </summary>
public static class GoalsApi
{
    /// <summary>A new goal. <c>targetDate</c> is <c>YYYY-MM-DD</c>.</summary>
    public sealed record GoalCreate(string? Title, string? Why, string? TargetDate, string? Priority, string? Notes);

    /// <summary>A change to a goal: a missing part stays as it is; an empty <c>targetDate</c> removes the date.</summary>
    public sealed record GoalChange(string? Title, string? Why, string? TargetDate, string? Status, string? Priority, string? Notes);

    /// <summary>
    /// A new or changed milestone: a missing part stays as it is; an empty <c>due</c> removes the date. <c>status</c> (open,
    /// done, skipped) is for a new one, so an undone delete comes back as it was.
    /// </summary>
    public sealed record MilestoneRequest(string? Title, string? Due, string? Status);

    public sealed record MilestoneStatusRequest(string? Status);

    public sealed record LinkRequest(string? Gid, string? Label);

    /// <summary>
    /// A change to the life profile: a missing field stays as it is. <c>release</c> names fields to give back to Delta (their
    /// text stays; the next refresh may rewrite them).
    /// </summary>
    public sealed record LifeProfileEdit(string? ActivePriorities, string? CurrentLoad, string? DecisionHeuristics,
        string? CommunicationPreferences, List<string?>? Release);

    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/life-profile", (LifeProfile profile) => Results.Ok(profile.Current()));

        api.MapPut("/life-profile", (LifeProfileEdit edit, LifeProfile profile) =>
        {
            var release = edit.Release?.Select(f => f ?? "").ToList() ?? [];
            if (release.FirstOrDefault(f => !LifeProfile.Fields.Contains(f)) is { } unknown)
            {
                return Results.BadRequest(new { error = $"There's no field called \"{unknown}\"." });
            }
            return Results.Ok(profile.Update(edit.ActivePriorities, edit.CurrentLoad, edit.DecisionHeuristics, edit.CommunicationPreferences,
                byUser: true, release: release));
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

        // The goals, and for the active ones how each is going this week (overdue, next, stalled).
        api.MapGet("/goals", (string? status, Goals goals, [FromServices] Picture.GoalShares? shares, [FromServices] Picture.Others? others) =>
        {
            if (!TryEnum<GoalStatus>(status, out var only))
            {
                return Results.BadRequest(new { error = $"\"{status}\" isn't a goal status." });
            }
            var review = only is null or GoalStatus.Active ? goals.Review(DateOnly.FromDateTime(DateTime.Today)) : [];
            var (own, seen) = (goals.All(only), shares?.Sayer());
            return Results.Ok(new
            {
                goals = own, review,
                // Whether there's anyone at home to share them with, who sees which (by goal id), and what the others there share.
                sharing = shares?.With.Count > 0,
                seen = own.Select(g => (g.Id, Seen: seen?.Invoke(g.Id))).Where(x => x.Seen is not null).ToDictionary(x => x.Id, x => x.Seen),
                theirs = (others?.GoalsOfOthers() ?? []).Where(g => only is null || g.Status == only),
            });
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
            return Results.Ok(goals.Get(made.Id));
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
            return goals.Update(id, req.Title, req.Why, target, status, priority, req.Notes, clearTarget) ? Results.Ok(goals.Get(id)) : NoGoal();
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
            if (!TryEnum<MilestoneStatus>(req.Status, out var status))
            {
                return Results.BadRequest(new { error = $"\"{req.Status}\" isn't a milestone status." });
            }
            return goals.AddMilestone(id, req.Title, due, status ?? MilestoneStatus.Open) is null ? NoGoal() : Results.Ok(goals.Get(id));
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
            if (!TryEnum<MilestoneStatus>(req.Status, out var status))
            {
                return Results.BadRequest(new { error = $"\"{req.Status}\" isn't a milestone status." });
            }
            if (!goals.UpdateMilestone(id, mid, req.Title, due, clearDue) || (status is { } s && !goals.SetMilestoneStatus(id, mid, s)))
            {
                return NoMilestone();
            }
            return Results.Ok(goals.Get(id));
        });

        api.MapPost("/goals/{id:long}/milestones/{mid:long}/status", (long id, long mid, MilestoneStatusRequest req, Goals goals) =>
        {
            if (EnumText.Parse<MilestoneStatus>(req.Status) is not { } status)
            {
                return Results.BadRequest(new { error = $"\"{req.Status}\" isn't a milestone status." });
            }
            return goals.SetMilestoneStatus(id, mid, status) ? Results.Ok(goals.Get(id)) : NoMilestone();
        });

        api.MapDelete("/goals/{id:long}/milestones/{mid:long}", (long id, long mid, Goals goals) =>
            goals.DeleteMilestone(id, mid) ? Results.Ok(goals.Get(id)) : NoMilestone());

        api.MapPost("/goals/{id:long}/links", (long id, LinkRequest req, Goals goals) =>
        {
            if (string.IsNullOrWhiteSpace(req.Gid))
            {
                return Results.BadRequest(new { error = "Say which item to link." });
            }
            if (!Picture.ItemId.TryParse(req.Gid.Trim(), out _))
            {
                return Results.BadRequest(new { error = $"\"{req.Gid}\" isn't an item's id (workspace:kind:id)." });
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
