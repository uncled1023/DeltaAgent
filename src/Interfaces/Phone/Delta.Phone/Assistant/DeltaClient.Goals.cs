using System.Text.Json.Nodes;

namespace Delta.Phone.Assistant;

/// <summary>
/// Goals and "Right now" (the life profile): the website's routes. Reads are saved like every screen's; changes need Delta to
/// answer (they aren't kept for later). Each change answers with the whole goal, or profile, as it is now.
/// </summary>
public sealed partial class DeltaClient
{
    /// <summary>{ goals, review }: the goals with a status (all when empty), and how the active ones are going.</summary>
    public Task<JsonObject> GetGoalsAsync(string status, CancellationToken ct = default) =>
        GoalAsync(HttpMethod.Get, status.Length > 0 ? $"/api/goals?status={status}" : "/api/goals", null, ct);

    /// <summary>Who at home sees a goal; null from an older Delta, or offline.</summary>
    public async Task<JsonObject?> GetGoalShareAsync(long id, CancellationToken ct = default)
    {
        try
        {
            return await SendLiveAsync(HttpMethod.Get, $"/api/goal-shares/{id}", null, ct) as JsonObject;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>Who sees a goal from now on (<see cref="GoalSharing.Request"/>). True: it's still on its way.</summary>
    public async Task<bool> ShareGoalAsync(long id, JsonObject request, CancellationToken ct = default) =>
        (bool?)(await SendLiveAsync(HttpMethod.Put, $"/api/goal-shares/{id}", request, ct))?["moving"] == true;

    /// <summary>Changes a milestone of someone else's goal, or adds one (<see cref="GoalSharing.Mark"/>, <see cref="GoalSharing.Add"/>).</summary>
    public Task ChangeTheirGoalAsync(JsonObject change, CancellationToken ct = default) => SendLiveAsync(HttpMethod.Post, "/api/their-goals", change, ct);

    public Task<JsonObject> AddGoalAsync(JsonObject goal, CancellationToken ct = default) => GoalAsync(HttpMethod.Post, "/api/goals", goal, ct);

    /// <summary>Changes the fields given; the rest stay as they are.</summary>
    public Task<JsonObject> ChangeGoalAsync(long id, JsonObject changes, CancellationToken ct = default) =>
        GoalAsync(HttpMethod.Put, $"/api/goals/{id}", changes, ct);

    public Task DeleteGoalAsync(long id, CancellationToken ct = default) => SendAsync(HttpMethod.Delete, $"/api/goals/{id}", null, ct);

    public Task<JsonObject> AddMilestoneAsync(long goal, string title, CancellationToken ct = default) =>
        GoalAsync(HttpMethod.Post, $"/api/goals/{goal}/milestones", new JsonObject { ["title"] = title }, ct);

    /// <summary>A new title and date ("" for none).</summary>
    public Task<JsonObject> ChangeMilestoneAsync(long goal, long id, string title, string due, CancellationToken ct = default) =>
        GoalAsync(HttpMethod.Put, $"/api/goals/{goal}/milestones/{id}", new JsonObject { ["title"] = title, ["due"] = due }, ct);

    /// <summary>open, done or skipped.</summary>
    public Task<JsonObject> SetMilestoneAsync(long goal, long id, string status, CancellationToken ct = default) =>
        GoalAsync(HttpMethod.Post, $"/api/goals/{goal}/milestones/{id}/status", new JsonObject { ["status"] = status }, ct);

    public Task<JsonObject> DeleteMilestoneAsync(long goal, long id, CancellationToken ct = default) =>
        GoalAsync(HttpMethod.Delete, $"/api/goals/{goal}/milestones/{id}", null, ct);

    public Task<JsonObject> LinkGoalAsync(long goal, string gid, string label, CancellationToken ct = default) =>
        GoalAsync(HttpMethod.Post, $"/api/goals/{goal}/links", new JsonObject { ["gid"] = gid, ["label"] = label }, ct);

    public Task<JsonObject> UnlinkGoalAsync(long goal, long link, CancellationToken ct = default) =>
        GoalAsync(HttpMethod.Delete, $"/api/goals/{goal}/links/{link}", null, ct);

    /// <summary>Items in any workspace with these words: { gid, kind, owner, title, sub }. Not saved: it's a search.</summary>
    public async Task<JsonArray> SearchItemsAsync(string words, CancellationToken ct = default) =>
        (await SendLiveAsync(HttpMethod.Get, $"/api/items/search?q={Uri.EscapeDataString(words)}", null, ct))?["items"] as JsonArray ?? [];

    public Task<JsonObject> GetLifeProfileAsync(CancellationToken ct = default) => GoalAsync(HttpMethod.Get, "/api/life-profile", null, ct);

    /// <summary>Changes one field: it's yours then, and Delta leaves it alone ("" gives it back, empty).</summary>
    public Task<JsonObject> SetLifeProfileAsync(string field, string text, CancellationToken ct = default) =>
        GoalAsync(HttpMethod.Put, "/api/life-profile", new JsonObject { [field] = text }, ct);

    /// <summary>Lets Delta update a field you changed; its text stays until then.</summary>
    public Task<JsonObject> ReleaseLifeProfileAsync(string field, CancellationToken ct = default) =>
        GoalAsync(HttpMethod.Put, "/api/life-profile", new JsonObject { ["release"] = new JsonArray(field) }, ct);

    public Task<JsonObject> RefreshLifeProfileAsync(CancellationToken ct = default) => GoalAsync(HttpMethod.Post, "/api/life-profile/refresh", null, ct);

    private async Task<JsonObject> GoalAsync(HttpMethod method, string path, JsonObject? body, CancellationToken ct) =>
        await SendAsync(method, path, body, ct) as JsonObject ?? throw new InvalidOperationException("Delta sent nothing back.");
}
