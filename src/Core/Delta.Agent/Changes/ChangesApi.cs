namespace Delta.Agent;

/// <summary>
/// The change log's routes, for the History page and an item's own history: each engine's for its database, Delta's own under
/// <c>/delta</c>. The page reads both and shows them as one: a group made in several places has one id everywhere.
/// </summary>
public static class ChangesApi
{
    /// <param name="Force">Though something changed since (what the first answer listed).</param>
    public sealed record RevertRequest(bool Force = false);

    /// <param name="KeepItem">Only its history: the item stays as it is.</param>
    public sealed record EraseRequest(string? Kind, string? Item, bool KeepItem = false);

    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/changes", (string? kind, string? item, string? by, DateTimeOffset? from, DateTimeOffset? before, string? q, int? take, ChangeLog changes) =>
        {
            ChangeBy? who = null;
            if (!string.IsNullOrEmpty(by) && (who = EnumText.Parse<ChangeBy>(by)) is null)
            {
                return Results.BadRequest(new { error = $"\"{by}\" isn't who makes changes." });
            }
            return Results.Ok(new { groups = changes.List(new ChangeQuery(kind, item, who, from, before, q, take ?? 40)) });
        });

        api.MapGet("/changes/kinds", (ChangeLog changes) => Results.Ok(changes.Kinds().Select(k => new { k.Kind, k.Title })));

        api.MapPost("/changes/{id:long}/revert", (long id, RevertRequest? request, ChangeLog changes) => Answer(changes.Revert(id, request?.Force == true)));

        api.MapPost("/changes/groups/{group}/revert", (string group, RevertRequest? request, ChangeLog changes) =>
            Answer(changes.RevertGroup(group, request?.Force == true)));

        api.MapPost("/changes/erase", (EraseRequest request, ChangeLog changes) =>
            string.IsNullOrEmpty(request.Kind) || string.IsNullOrEmpty(request.Item) ? Results.BadRequest(new { error = "Say which item to erase." })
            : changes.Erase(request.Kind, request.Item, !request.KeepItem) is { } why ? Results.BadRequest(new { error = why })
            : Results.Ok(new { ok = true }));
    }

    /// <summary>What was asked in the chats behind some groups: Delta has the conversations, whichever database changed.</summary>
    public static void MapAsked(RouteGroupBuilder api) =>
        api.MapGet("/delta/changes/asked", (string? groups, ThreadStore thread) =>
            Results.Ok(thread.Asked((groups ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries).Take(200).ToList())));

    /// <summary>409 with what changed since: the page asks, and sends it again with <c>force</c>.</summary>
    private static IResult Answer(RevertResult result) =>
        result.Ok ? Results.Ok(new { ok = true, result.Done, left = result.Left ?? [] })
        : result.Missing ? Results.NotFound(new { error = result.Error })
        : result.Conflicts is { Count: > 0 } conflicts ? Results.Conflict(new { error = result.Error, conflicts })
        : Results.BadRequest(new { error = result.Error });
}
