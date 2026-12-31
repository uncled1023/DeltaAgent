using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Delta.Agent.Compartments;
using Delta.Agent.Data;
using Delta.Agent.Picture;
using Microsoft.EntityFrameworkCore;

namespace Delta.Agent;

/// <summary>What someone at home may do with a goal another shares with them.</summary>
public static class GoalLevels
{
    /// <summary>See what it is, its date and its milestones.</summary>
    public const string See = "see";

    /// <summary>The same, and mark its milestones done or add one.</summary>
    public const string Together = "together";

    /// <summary>From least to most.</summary>
    public static readonly string[] All = [See, Together];
}

/// <summary>
/// A goal that someone at home shared with others there (docs/architecture/household.md, "Sharing goals"): a copy that follows
/// theirs, kept by whose it is.
/// </summary>
[PrimaryKey(nameof(Person), nameof(Key))]
public sealed class SharedGoal
{
    /// <summary>Who shared it, by id; "" for whoever runs the workspace.</summary>
    public string Person { get; set; } = "";

    /// <summary>What their Delta calls it.</summary>
    public string Key { get; set; } = "";

    /// <summary>The goal (<see cref="HandedGoal"/>), as JSON.</summary>
    public string Given { get; set; } = "{}";

    public HandedGoal? Now() => JsonSerializer.Deserialize<HandedGoal>(Given, JsonSerializerOptions.Web);
}

/// <summary>One milestone of a shared goal.</summary>
/// <param name="Key">What its owner's Delta calls it.</param>
public sealed record HandedStep(string Key, string Title, DateOnly? Due, MilestoneStatus Status);

/// <param name="Levels">What each of the others may do with it (<see cref="GoalLevels"/>), by id. Whoever isn't in it sees nothing.</param>
/// <remarks>Why it matters, the notes, the priority and what's linked to it aren't here: they're never shared.</remarks>
public sealed record HandedGoal(string Key, string Title, Dictionary<string, string> Levels, GoalStatus Status, DateOnly? TargetDate, List<HandedStep> Steps);

/// <summary>Every goal someone shares, as their Delta sends it to the house: what isn't in it goes.</summary>
public sealed record SharedGoalsRequest(List<HandedGoal>? Goals);

/// <summary>What someone it's shared with changes: a milestone (<c>Step</c>) done or not, or a new one (<c>Title</c>, <c>Due</c>).</summary>
public sealed record GoalAskRequest(string? Person, string? Key, string? Step = null, bool Done = true, string? Title = null, DateOnly? Due = null);

/// <summary>The same, waiting for its owner's Delta.</summary>
public sealed record GoalAsk(string Id, string By, string ByName, string Key, string? Step, bool Done, string? Title, DateOnly? Due);

/// <summary>What the owner's Delta said of it. <c>Error</c>: why it wasn't done.</summary>
public sealed record GoalAskDone(string? Error);

/// <summary>
/// The goals people at home shared with each other, on the house's side: what each of them sees of the others', and the
/// milestones they mark or add (<see cref="HouseAsks{T}"/>).
/// </summary>
/// <param name="nameOf">What the others call someone.</param>
/// <param name="poke">Something changed that the others' Deltas should hear of.</param>
public sealed class HouseGoals(DeltaOptions options, Func<string, string?>? nameOf = null, Action? poke = null)
{
    /// <summary>The most goals of one person that are kept, and milestones of one goal.</summary>
    public const int Most = 200;

    public TimeSpan Reach { get; init; } = TimeSpan.FromSeconds(20);

    public TimeSpan Finish { get; init; } = TimeSpan.FromSeconds(40);

    public HouseAsks<GoalAsk> Asks { get; } = new(poke);

    /// <summary>What <paramref name="viewer"/> sees of the others' goals, with whose each is.</summary>
    public List<(string Person, string Name, HandedGoal Goal, string Level)> For(string viewer)
    {
        if (!options.Engine)
        {
            return [];
        }
        using var db = EngineDb.Open(options);
        var list = new List<(string, string, HandedGoal, string)>();
        foreach (var row in db.SharedGoals.AsNoTracking().Where(g => g.Person != viewer).OrderBy(g => g.Person).ThenBy(g => g.Key).AsEnumerable())
        {
            if (nameOf?.Invoke(row.Person) is { Length: > 0 } name  // still here
                && row.Now() is { } g && g.Levels.GetValueOrDefault(viewer) is { } level && GoalLevels.All.Contains(level))
            {
                list.Add((row.Person, name, g, level));
            }
        }
        return list;
    }

    /// <summary>Takes what <paramref name="person"/> shares now, in place of what they shared before. Why not, when it makes no sense.</summary>
    public string? Take(string person, SharedGoalsRequest request)
    {
        var given = request.Goals ?? [];
        if (given.Any(g => g is not { Key.Length: > 0, Title.Length: > 0, Levels: not null, Steps: not null } || g.Steps.Any(s => s is not { Key.Length: > 0, Title.Length: > 0 }))
            || given.Select(g => g.Key).Distinct().Count() != given.Count)
        {
            return "Those aren't goals.";
        }
        using (var db = EngineDb.Open(options))
        {
            using var tx = db.Database.BeginTransaction();
            db.SharedGoals.Where(g => g.Person == person).ExecuteDelete();
            db.SharedGoals.AddRange(given.Take(Most).Select(g => new SharedGoal
            {
                Person = person, Key = g.Key,
                Given = JsonSerializer.Serialize(g with
                {
                    Title = Quarantine.Clip(g.Title, Goals.TitleMax),
                    Levels = g.Levels.Where(l => l.Key != person && GoalLevels.All.Contains(l.Value)).ToDictionary(l => l.Key, l => l.Value),
                    Steps = [.. g.Steps.Take(Most).Select(s => s with { Title = Quarantine.Clip(s.Title, Goals.TitleMax) })],
                }, JsonSerializerOptions.Web),
            }));
            db.SaveChanges();
            tx.Commit();
        }
        poke?.Invoke();
        return null;
    }

    /// <summary>Everything someone shared goes: they stopped, or they aren't a member any more.</summary>
    public void Forget(string person)
    {
        using (var db = EngineDb.Open(options))
        {
            db.SharedGoals.Where(g => g.Person == person).ExecuteDelete();
        }
        poke?.Invoke();
    }

    /// <summary>The same for everyone who isn't among <paramref name="here"/> (or whoever runs it).</summary>
    public void Keep(IReadOnlyCollection<string> here)
    {
        List<string> gone;
        using (var db = EngineDb.Open(options))
        {
            gone = [.. db.SharedGoals.Select(g => g.Person).Distinct().AsEnumerable().Where(p => p.Length > 0 && !here.Contains(p))];
        }
        gone.ForEach(Forget);
    }

    /// <summary>
    /// Asks the owner's Delta to change a milestone or add one, and waits until it's done. Why it wasn't, for whoever asked; null
    /// when it was. Their Delta checks again that it's theirs to change.
    /// </summary>
    public async Task<string?> AskAsync(string by, GoalAskRequest r, CancellationToken ct)
    {
        if (r.Person is not { } owner || For(by).FirstOrDefault(g => g.Person == owner && g.Goal.Key == r.Key) is not { Goal: { } goal } theirs)
        {
            return "That goal isn't shared with you, or isn't there any more.";
        }
        if (theirs.Level != GoalLevels.Together)
        {
            return $"{theirs.Name} lets you see that goal, but not change it.";
        }
        var title = r.Step is null ? Quarantine.Clip((r.Title ?? "").Trim(), Goals.TitleMax) : null;
        if (r.Step is null ? title!.Length == 0 : goal.Steps.All(s => s.Key != r.Step))
        {
            return r.Step is null ? "A milestone needs a title." : "That milestone isn't there any more.";
        }
        var ask = new GoalAsk(Guid.NewGuid().ToString("N"), by, nameOf?.Invoke(by) ?? "Someone at home", goal.Key, r.Step, r.Done, title, r.Step is null ? r.Due : null);
        return await Asks.AskAsync(owner, theirs.Name, "the goal", ask.Id, ask, Reach, Finish, ct);
    }

    public static void Map(RouteGroupBuilder api)
    {
        // Whoever sends it, it's theirs: only they replace it, take it back, or make the changes the others ask for.
        api.MapPut("/shared-goals", (SharedGoalsRequest request, HouseGoals house) =>
            house.Take(Viewer.Current ?? "", request) is { } problem ? Results.BadRequest(new { error = problem }) : Results.Ok(new { ok = true }));
        api.MapDelete("/shared-goals", (HouseGoals house) =>
        {
            house.Forget(Viewer.Current ?? "");
            return Results.Ok(new { ok = true });
        });
        api.MapPost("/shared-goals/asked/{id}/start", (string id, HouseGoals house) =>
            house.Asks.Start(Viewer.Current ?? "", id) is { } ask ? Results.Ok(ask) : Results.NotFound(new { error = "Nobody waits for that any more." }));
        api.MapPost("/shared-goals/asked/{id}/done", (string id, GoalAskDone done, HouseGoals house) =>
            house.Asks.Answer(Viewer.Current ?? "", id, done.Error) ? Results.Ok(new { ok = true }) : Results.NotFound(new { error = "Nobody waits for that any more." }));
        // A change to someone else's.
        api.MapPost("/shared-goals/ask", async (GoalAskRequest request, HouseGoals house, CancellationToken ct) =>
            await house.AskAsync(Viewer.Current ?? "", request, ct) is { } problem ? Results.BadRequest(new { error = problem }) : Results.Ok(new { ok = true }));
    }
}

/// <summary>The others' goals as each person's Delta gets them, never someone's own.</summary>
public sealed class HouseGoalProjector(HouseGoals house, Owners owners, RecordShape shape) : IProjector
{
    /// <summary>The local id of the record that says what waits for someone's Delta. It's no goal.</summary>
    public const string AskedLocal = HouseTripProjector.Prefix + "asked";

    public string Kind => RecordKinds.SharedGoal;

    public Task<IReadOnlyList<PictureRecord>?> ProjectAsync(CancellationToken ct) => ProjectForAsync("", ct);

    public Task<IReadOnlyList<PictureRecord>?> ProjectForAsync(string person, CancellationToken ct)
    {
        var list = new List<PictureRecord>();
        foreach (var (owner, name, g, level) in house.For(person))
        {
            list.Add(shape.Make(ItemId.Of(owners.Self, Kind, HouseDeliveryProjector.LocalOf(owner, g.Key)),
                new JsonObject { ["kind"] = "goal", ["level"] = level, ["status"] = g.Status.Name(), ["target"] = g.TargetDate.Iso() },
                new JsonObject
                {
                    ["whose"] = name, ["person"] = owner, ["key"] = g.Key, ["title"] = g.Title, ["steps"] = JsonSerializer.SerializeToNode(g.Steps, JsonSerializerOptions.Web),
                }));
        }
        if (house.Asks.Asked(person) is { Count: > 0 } asked)
        {
            list.Add(shape.Make(ItemId.Of(owners.Self, Kind, AskedLocal), new JsonObject { ["kind"] = "asked" }, new JsonObject { ["ids"] = new JsonArray([.. asked.Select(id => (JsonNode)id)]) }));
        }
        return Task.FromResult<IReadOnlyList<PictureRecord>?>(list);
    }
}

/// <summary>A goal of someone else at home, as they share it with the user.</summary>
/// <param name="Together">Whether the user may mark its milestones and add to them.</param>
public sealed record TheirGoal(string Gid, string Person, string Whose, string Key, string Title, bool Together, GoalStatus Status, DateOnly? TargetDate, List<HandedStep> Steps)
{
    public int Done => Steps.Count(s => s.Status == MilestoneStatus.Done);

    /// <summary>The open ones, soonest due first.</summary>
    public List<HandedStep> Open => [.. Steps.Where(s => s.Status == MilestoneStatus.Open).OrderBy(s => s.Due ?? DateOnly.MaxValue)];

    /// <summary>All that's shared of it, for the model.</summary>
    public string Describe() => string.Create(CultureInfo.InvariantCulture, $"{Whose}'s goal \"{Title}\" [{Status.Name()}]{(TargetDate is { } t ? $" (target {t:yyyy-MM-dd})" : "")}")
        + (Steps.Count > 0 ? $": {Done}/{Steps.Count} milestones done" : "")
        + (Open.Count > 0 ? $"; open: {string.Join(", ", Open.Take(20).Select(s => s.Title + (s.Due is { } d ? $" (by {d.Iso()})" : "")))}" : "")
        + (Together ? "; the user works on it too" : "; the user may only see it");
}

/// <summary>What of the others' goals is the user's to keep an eye on: only those they work on too.</summary>
public static class GoalsOfOthers
{
    /// <summary>Their open milestones due within <paramref name="days"/> days, and those already late. They have no id of the user's own goals.</summary>
    public static IEnumerable<(TheirGoal Goal, HandedStep Step)> DueWithin(IEnumerable<TheirGoal> theirs, DateOnly today, int days) =>
        theirs.Where(g => g is { Together: true, Status: GoalStatus.Active })
            .SelectMany(g => g.Open.Where(s => s.Due is { } due && due <= today.AddDays(days)), (g, s) => (g, s)).OrderBy(x => x.s.Due);

    /// <summary>How they're going, for the morning brief; "" when there are none. A late one says OVERDUE, like the user's own.</summary>
    public static string Review(IEnumerable<TheirGoal> theirs, DateOnly today) => string.Join("\n", theirs.Where(g => g is { Together: true, Status: GoalStatus.Active }).Select(g =>
    {
        var late = g.Open.Where(s => s.Due < today).ToList();
        return string.Create(CultureInfo.InvariantCulture, $"- {g.Title} ({g.Whose}'s goal, the user works on it too): {g.Done}/{g.Steps.Count} milestones done")
            + (late.Count > 0 ? $"; {late.Count} OVERDUE ({string.Join(", ", late.Select(s => s.Title))})"
                : g.Open.FirstOrDefault() is { } next ? string.Create(CultureInfo.InvariantCulture, $"; next: {next.Title}{(next.Due is { } d ? $" by {d:MMM d}" : "")}") : "");
    }));
}
