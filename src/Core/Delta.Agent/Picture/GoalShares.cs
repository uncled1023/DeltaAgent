using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Delta.Agent.Data;
using Delta.Workspaces;
using Microsoft.EntityFrameworkCore;

namespace Delta.Agent.Picture;

/// <summary>What one person at home may do with one of the user's goals.</summary>
[Logged("goalShare", "Goals shared at home", nameof(Name))]
public sealed class StoredGoalShare
{
    [Key]
    public long Id { get; set; }

    /// <summary>Who it's for, by id; "" for whoever runs the install.</summary>
    public string Person { get; set; } = "";

    /// <summary>What they may do (<see cref="GoalLevels"/>).</summary>
    public string Level { get; set; } = "";

    public long GoalId { get; set; }

    /// <summary>What the goal was called when it was picked.</summary>
    public string Name { get; set; } = "";
}

/// <summary>Who sees a goal from now on and what they may do, by id: whoever isn't in it, or has "", sees nothing.</summary>
public sealed record GoalShareRequest(Dictionary<string, string?>? People);

/// <summary>A change to someone else's goal: a milestone (<c>Step</c>) done or not, or a new one (<c>Title</c>, <c>Due</c> as YYYY-MM-DD).</summary>
public sealed record TheirGoalRequest(string? Gid, string? Step = null, bool Done = true, string? Title = null, string? Due = null);

/// <summary>
/// The user's own goals shared at home, one by one and person by person (docs/architecture/household.md, "Sharing goals"). This
/// is their Delta's side: it keeps what they picked, sends the house a copy that follows the goals, and makes the changes that
/// those who work on one too ask for.
/// </summary>
/// <remarks>Why a goal matters, its notes, its priority and what's linked to it are never sent.</remarks>
public sealed class GoalShares(DeltaOptions options, WorkspaceHub hub, EngineForward forward, SharingView sharing, Goals goals, Others elsewhere, PictureStore picture,
    ILogger<GoalShares> log) : Job
{
    /// <summary>How long a goal that's done stays at home. One that's dropped goes at once.</summary>
    public const int DoneDays = 30;

    private readonly HouseCopy _copy = new(options, hub, forward, log, MemberAccess.SharedGoalsPage);
    private readonly Lock _choose = new();

    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/goal-shares/{id:long}", (long id, GoalShares shares) => shares.State(id) is { } state ? Results.Ok(state) : Results.NotFound(new { error = "That goal is gone." }));
        api.MapPut("/goal-shares/{id:long}", async (long id, GoalShareRequest request, GoalShares shares, CancellationToken ct) =>
        {
            var (error, moving) = await shares.ChooseAsync(id, request, ct);
            return error is null ? Results.Ok(new { ok = true, moving }) : Results.BadRequest(new { error });
        });
        // A change to someone else's goal, that they let the user work on.
        api.MapPost("/their-goals", async (TheirGoalRequest request, GoalShares shares, CancellationToken ct) =>
            !GoalsApi.TryDate(request.Due, out var due, out _) ? Results.BadRequest(new { error = $"\"{request.Due}\" isn't a date (YYYY-MM-DD)." })
                : await shares.ChangeTheirsAsync(request.Gid ?? "", request.Step, request.Done, request.Title, due, ct) is { } error ? Results.BadRequest(new { error })
                : Results.Ok(new { ok = true }));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ChangesAsync(stoppingToken);
                await PassAsync(stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                log.LogWarning(ex, "Keeping shared goals the same failed; trying again shortly.");
            }
            await Task.Delay(HouseCopy.Listen, stoppingToken);
        }
    }

    // ---- what the user picks ---------------------------------------------------------------------------------------------

    /// <summary>Who else at home may see lists and to-dos, and goals with them.</summary>
    public List<HousePerson> With => options.HasHouse ? [.. sharing.Among(options.House, Areas.Lists)] : [];

    private string? WhyNot() => !options.HasHouse ? "The house needs a workspace of its own first."
        : With.Count == 0 ? "Nobody else at home may see lists and to-dos yet. Whoever runs the server turns that on in Settings, under People." : null;

    private List<StoredGoalShare> Rows()
    {
        using var db = DeltaDb.Open(options);
        return [.. db.GoalShares.AsNoTracking().OrderBy(s => s.Id)];
    }

    private static string Seen(List<StoredGoalShare> rows, long goal, string person) => rows.LastOrDefault(r => r.GoalId == goal && r.Person == person)?.Level ?? "";

    /// <summary>Who sees a goal and who could, for the page that asks; null when there's no such goal.</summary>
    public JsonObject? State(long id)
    {
        if (goals.Get(id) is not { } goal)
        {
            return null;
        }
        var rows = Rows();
        return new JsonObject
        {
            ["name"] = goal.Title, ["why"] = WhyNot(), ["problem"] = _copy.Problem,
            ["with"] = new JsonArray([.. With.Select(p => (JsonNode)new JsonObject { ["id"] = p.Id, ["name"] = p.Said, ["level"] = Seen(rows, id, p.Id) })]),
        };
    }

    /// <summary>The user picked who sees one of their goals. <c>Moving</c>: it's on its way.</summary>
    public async Task<(string? Error, bool Moving)> ChooseAsync(long id, GoalShareRequest request, CancellationToken ct)
    {
        if (goals.Get(id) is not { } goal)
        {
            return ("That goal is gone.", false);
        }
        var (people, with) = (request.People ?? [], With);
        if (people.Values.Any(l => l is { Length: > 0 } && !GoalLevels.All.Contains(l)))
        {
            return ("Say for each person what they may do: see or together.", false);
        }
        if (people.Keys.Any(p => with.All(w => w.Id != p)))
        {
            return (WhyNot() ?? "That isn't someone at home who may see goals.", false);
        }
        lock (_choose)
        {
            using var db = DeltaDb.Open(options);
            foreach (var p in with)
            {
                var had = db.GoalShares.Where(s => s.GoalId == id && s.Person == p.Id).OrderBy(s => s.Id).ToList();
                if (people.GetValueOrDefault(p.Id) is not { Length: > 0 } level)
                {
                    db.GoalShares.RemoveRange(had);
                    continue;
                }
                if (had.Count == 0)
                {
                    had.Add(new StoredGoalShare { Person = p.Id, GoalId = id });
                    db.GoalShares.Add(had[0]);
                }
                db.GoalShares.RemoveRange(had[..^1]);
                (had[^1].Level, had[^1].Name) = (level, goal.Title);
            }
            db.SaveChanges();
        }
        return (null, !await NowAsync(ct));
    }

    /// <summary>For each goal, who sees it ("Shared with Jordan"); null when nobody else does.</summary>
    public Func<long, string?> Sayer()
    {
        var (with, rows) = (With, Rows());
        return id => with.Where(w => Seen(rows, id, w.Id).Length > 0).Select(w => w.Said).ToList() is { Count: > 0 } see ? $"Shared with {Doing.And(see)}" : null;
    }

    /// <summary>What <paramref name="said"/> could mean among the user's own: its number, or words in its title.</summary>
    public List<Goal> Find(string said)
    {
        var all = goals.All().Where(g => g.Status != GoalStatus.Dropped).ToList();
        return long.TryParse(said.Trim().TrimStart('#'), NumberStyles.None, CultureInfo.InvariantCulture, out var id) && all.Where(g => g.Id == id).ToList() is { Count: > 0 } numbered
            ? numbered : Named(all, g => g.Title, said);
    }

    /// <summary>Those whose name is <paramref name="said"/>, or else has all of its words.</summary>
    private static List<T> Named<T>(IReadOnlyCollection<T> all, Func<T, string> name, string said)
    {
        if (all.Where(x => name(x).Equals(said.Trim(), StringComparison.OrdinalIgnoreCase)).ToList() is { Count: > 0 } exact)
        {
            return exact;
        }
        var words = said.Split(' ', StringSplitOptions.RemoveEmptyEntries).Except(["the", "my", "our", "goal"], StringComparer.OrdinalIgnoreCase).ToList();
        return words.Count == 0 ? [] : [.. all.Where(x => words.All(w => name(x).Contains(w, StringComparison.OrdinalIgnoreCase)))];
    }

    // ---- the copy at home ------------------------------------------------------------------------------------------------

    /// <summary>One round: what's at home is what's picked, and as it is now. Whether the house has it so.</summary>
    public Task<bool> PassAsync(CancellationToken ct, bool force = false) => _copy.PassAsync(ToHouse, force, ct);

    public Task<bool> NowAsync(CancellationToken ct) => _copy.NowAsync(ToHouse, ct);

    private static string KeyOf(Goal g) => HouseCopy.NameOf($"goal:{g.Id}");

    private static string KeyOf(GoalMilestone m) => HouseCopy.NameOf($"goal:{m.GoalId}:{m.Id}");

    private static bool Shown(Goal g) => g.Status is GoalStatus.Active or GoalStatus.Paused
        || g.Status == GoalStatus.Completed && (DateTimeOffset.Now - g.Updated).TotalDays < DoneDays;

    /// <summary>Everything that's shared, as the house gets it. Null: nothing is.</summary>
    private JsonNode? ToHouse()
    {
        var (with, rows) = (With, Rows());
        if (with.Count == 0 || rows.Count == 0)
        {
            return null;
        }
        var list = new List<HandedGoal>();
        foreach (var g in goals.All().Where(Shown))
        {
            var levels = with.Select(w => (w.Id, Level: Seen(rows, g.Id, w.Id))).Where(l => l.Level.Length > 0).ToDictionary(l => l.Id, l => l.Level);
            if (levels.Count > 0)
            {
                list.Add(new HandedGoal(KeyOf(g), g.Title, levels, g.Status, g.TargetDate,
                    [.. g.Milestones.Where(m => m.Status != MilestoneStatus.Skipped).OrderBy(m => m.Id).Select(m => new HandedStep(KeyOf(m), m.Title, m.Due, m.Status))]));
            }
        }
        return list.Count == 0 ? null : JsonSerializer.SerializeToNode(new SharedGoalsRequest([.. list.OrderBy(g => g.Key, StringComparer.Ordinal)]), JsonSerializerOptions.Web);
    }

    // ---- what the others change ------------------------------------------------------------------------------------------

    /// <summary>Makes the changes that others at home ask for, each once.</summary>
    public Task ChangesAsync(CancellationToken ct) => _copy.ChangesAsync<GoalAsk>(
        options.HasHouse ? picture.Get(ItemId.Of(options.House, RecordKinds.SharedGoal, HouseGoalProjector.AskedLocal)) : null, ask => MakeAsync(ask, ct), ct);

    private async Task<string?> MakeAsync(GoalAsk ask, CancellationToken ct)
    {
        // What's picked here decides, whatever the house still has.
        if (With.All(p => p.Id != ask.By) || goals.All().FirstOrDefault(g => Shown(g) && KeyOf(g) == ask.Key) is not { } goal || Seen(Rows(), goal.Id, ask.By) is not GoalLevels.Together)
        {
            return "That goal isn't shared with you to change any more.";
        }
        // Its history says who did it.
        if (ask.Step is null)
        {
            using var adding = ChangeScope.Pass(nameof(GoalShares), $"{ask.ByName} added it");
            if (goals.AddMilestone(goal.Id, ask.Title ?? "", ask.Due) is null)
            {
                return "That goal isn't there any more.";
            }
        }
        else
        {
            using var marking = ChangeScope.Pass(nameof(GoalShares), $"{ask.ByName} marked it {(ask.Done ? "done" : "not done")}");
            if (goal.Milestones.FirstOrDefault(m => m.Status != MilestoneStatus.Skipped && KeyOf(m) == ask.Step) is not { } step
                || !goals.SetMilestoneStatus(goal.Id, step.Id, ask.Done ? MilestoneStatus.Done : MilestoneStatus.Open))
            {
                return "That milestone isn't there any more.";
            }
        }
        await PassAsync(ct, force: true);  // the house hears it as it is now, not at the next look
        return null;
    }

    // ---- what the user changes of theirs ---------------------------------------------------------------------------------

    /// <summary>What <paramref name="said"/> could mean among the goals the others share with the user: its id, or words in it (with or without whose it is).</summary>
    public List<TheirGoal> FindTheirs(string said)
    {
        var theirs = elsewhere.GoalsOfOthers();
        return theirs.Where(g => g.Gid == said.Trim()).ToList() is { Count: > 0 } one ? one
            : Named(theirs, g => g.Title, said) is { Count: > 0 } titled ? titled : Named(theirs, g => $"{g.Whose}'s {g.Title}", said);
    }

    /// <summary>Of a goal's milestones, those <paramref name="said"/> could mean.</summary>
    public static List<HandedStep> FindStep(TheirGoal goal, string said) => Named(goal.Steps, s => s.Title, said);

    /// <summary>Changes a milestone of a goal someone shares with the user, or adds one (no <paramref name="step"/>). Why it wasn't done; null when it was.</summary>
    public async Task<string?> ChangeTheirsAsync(string gid, string? step, bool done, string? title, DateOnly? due, CancellationToken ct)
    {
        TheirGoal? Theirs() => elsewhere.GoalsOfOthers().FirstOrDefault(g => g.Gid == gid);
        if (Theirs() is not { } goal)
        {
            return "That goal isn't shared with you, or isn't there any more.";
        }
        if (step is not null && goal.Together && goal.Steps.FirstOrDefault(s => s.Key == step)?.Status == (done ? MilestoneStatus.Done : MilestoneStatus.Open))
        {
            return null;  // it is already
        }
        var (status, body, problem) = await forward.SendAsync(options.House, "POST", $"{MemberAccess.SharedGoalsPage}/ask",
            JsonSerializer.SerializeToNode(new GoalAskRequest(goal.Person, goal.Key, step, done, title, due), JsonSerializerOptions.Web), ct);
        if (status != 200)
        {
            return problem ?? (string?)(body as JsonObject)?["error"] ?? string.Create(CultureInfo.InvariantCulture, $"It couldn't be done (HTTP {status}).");
        }
        // Shown as it is now, when the page asks again.
        for (var until = DateTimeOffset.UtcNow.AddSeconds(5); Theirs() is { } now && now.Steps.SequenceEqual(goal.Steps) && DateTimeOffset.UtcNow < until;)
        {
            await Task.Delay(150, ct);
        }
        return null;
    }
}
