using System.Text.Json.Nodes;
using Delta.Agent.Data;
using Delta.Agent.Picture;
using Delta.Workspaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Delta.Agent.Tests;

/// <summary>
/// Someone's own goals shared at home: each of the others sees nothing, sees one, or works on it too. Why it matters, its notes
/// and what's linked to it stay with whose it is, and so does every change: the others ask, and the owner's Delta makes it.
/// </summary>
public sealed partial class HouseholdMembersTests
{
    [Fact]
    public async Task AGoalIsSeenOrWorkedOnTogetherAtHomeAndStaysItsOwners()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var ct = cts.Token;
        await using var jordan = await APersonsDelta.StartAsync(Path.Combine(_dir, "jordan"));
        await using var robin = await APersonsDelta.StartAsync(Path.Combine(_dir, "robin"), "robin");
        await using var household = await AWorkspace.StartAsync(Path.Combine(_dir, "household"), "household", jordan, ct);
        // Robin may see lists at home, and nothing else.
        jordan.Sign(household.Instance, new WorkspaceSettings
        {
            Out = "full", Actions = "act",
            Members = new Dictionary<string, IReadOnlyDictionary<string, string>> { ["robin"] = new Dictionary<string, string> { [Areas.Lists] = "see" } },
        });
        var joined = new Delta.Door.HouseholdShare(jordan.Options, jordan.Hub, jordan.Http, NullLogger<Delta.Door.HouseholdShare>.Instance);
        Delta.Door.DoorPerson[] people = [new("robin", "Robin", robin.Url)];
        await Until(() => household.Instance.Settings.AccessOf("robin").Any, ct);
        await joined.PassAsync(people, "", ct);
        Assert.Null(robin.Invite.Join("robin", Delta.Sealing.SealFormat.OwnerCheck(robin.OwnerPub, "household")));
        await joined.PassAsync(people, "", ct);
        await Until(() => robin.Hub.Online("household"), ct);
        robin.Approve(household.Identity);
        robin.Sign(null, new WorkspaceSettings { Out = "full", Actions = "act" });
        await Until(() => robin.Sharing.Among("household", Areas.Lists).Count > 0, ct);

        var today = DateOnly.FromDateTime(DateTime.Today);
        var goals = robin.Get<Goals>();
        var kitchen = goals.Create("Redo the kitchen", "Before the party for Jordan", today.AddDays(60), GoalPriority.High, "the secret budget").Id;
        var quotes = goals.AddMilestone(kitchen, "Get three quotes", today.AddDays(-1))!.Id;
        goals.AddMilestone(kitchen, "Pick tiles", today.AddDays(3));
        goals.AddMilestone(kitchen, "Skipped idea", status: MilestoneStatus.Skipped);
        goals.Link(kitchen, "personal:note:9", "Surprise plan");
        var run = goals.Create("Run a half marathon").Id;
        var shares = robin.Get<GoalShares>();
        List<TheirGoal> Theirs() => jordan.Get<Others>().GoalsOfOthers();
        static GoalShareRequest To(string? level) => new(new() { [""] = level });

        // ---- nobody sees one until it's picked, and only what makes sense
        Assert.Empty(Theirs());
        Assert.Equal((null, ""), ((string?)shares.State(kitchen)!["why"], (string?)shares.State(kitchen)!["with"]![0]!["level"]));
        Assert.Null(shares.State(999));
        Assert.Contains("Say for each", (await shares.ChooseAsync(kitchen, To("edit"), ct)).Error);
        Assert.Contains("isn't someone at home", (await shares.ChooseAsync(kitchen, new GoalShareRequest(new() { ["sam"] = "see" }), ct)).Error);
        Assert.Contains("gone", (await shares.ChooseAsync(999, To("see"), ct)).Error);

        // ---- seen: its title, date and milestones. Not even the house has more
        Assert.Null((await shares.ChooseAsync(kitchen, To("see"), ct)).Error);
        await Until(() => Theirs().Count == 1, ct);
        var seen = Theirs().Single();
        Assert.Equal(("Robin", "Redo the kitchen", false, today.AddDays(60)), (seen.Whose, seen.Title, seen.Together, seen.TargetDate));
        Assert.Equal(["Get three quotes", "Pick tiles"], seen.Steps.Select(s => s.Title));
        string Kept()
        {
            using var db = EngineDb.Open(household.Get<DeltaOptions>());
            return string.Join("|", db.SharedGoals.AsNoTracking().Select(g => g.Given));
        }
        Assert.All(new[] { "party", "secret", "Surprise", "personal:", "Skipped", "marathon", "high" }, said => Assert.DoesNotContain(said, Kept()));
        Assert.Empty(robin.Get<Others>().GoalsOfOthers());  // never one's own
        Assert.StartsWith("Shared with", shares.Sayer()(kitchen));
        Assert.Null(shares.Sayer()(run));
        Assert.Empty(GoalsOfOthers.DueWithin(Theirs(), today, 7));  // only seen: not Jordan's to keep an eye on

        // ---- whoever only sees it can't change it, whatever their Delta asks
        var theirs = jordan.Get<GoalShares>();
        var asks = jordan.Get<DeltaTools>();
        Assert.Contains("not change it", await theirs.ChangeTheirsAsync(seen.Gid, seen.Steps[0].Key, true, null, null, ct));
        Assert.False(Offers(asks, DeltaTools.TheirGoalTool));

        // ---- together: marked and added from Jordan's side, once, and the history says who did
        async Task<string?> Asked(Task<string?> ask)
        {
            while (!ask.IsCompleted)
            {
                await shares.ChangesAsync(ct);
                await Task.Delay(50, ct);
            }
            return await ask;
        }
        Assert.Null((await shares.ChooseAsync(kitchen, To("together"), ct)).Error);
        await Until(() => Theirs() is [{ Together: true }], ct);
        Assert.Equal(["Get three quotes", "Pick tiles"], GoalsOfOthers.DueWithin(Theirs(), today, 7).Select(x => x.Step.Title));
        Assert.Contains("1 OVERDUE (Get three quotes)", GoalsOfOthers.Review(Theirs(), today));
        Assert.Null(await Asked(theirs.ChangeTheirsAsync(seen.Gid, seen.Steps[0].Key, true, null, null, ct)));
        Assert.Equal(MilestoneStatus.Done, goals.Get(kitchen)!.Milestones.Single(m => m.Id == quotes).Status);
        Assert.Equal(1, Theirs().Single().Done);
        using (var db = DeltaDb.Open(robin.Options))
        {
            Assert.Contains(db.Changes.AsNoTracking().AsEnumerable(), c => c.Why.EndsWith("marked it done", StringComparison.Ordinal));
        }
        Assert.Null(await theirs.ChangeTheirsAsync(seen.Gid, seen.Steps[0].Key, true, null, null, ct));  // it is already
        Assert.Contains("needs a title", await theirs.ChangeTheirsAsync(seen.Gid, null, true, " ", null, ct));

        // ---- the same in chat
        Assert.True(Offers(asks, DeltaTools.TheirGoalTool));
        var listed = await asks.RunAsync("myGoals", Input(new { }), ct);
        Assert.Contains("Robin's goal \"Redo the kitchen\"", listed);
        Assert.Contains("1/2 milestones done", listed);
        async Task<string> Chat(object input)
        {
            var turn = asks.RunAsync(DeltaTools.TheirGoalTool, Input(input), ct);
            while (!turn.IsCompleted)
            {
                await shares.ChangesAsync(ct);
                await Task.Delay(50, ct);
            }
            return await turn;
        }
        Assert.Contains("Added \"Order the sink\"", await Chat(new { goal = "Robin's kitchen", add = "Order the sink", due = today.AddDays(9).ToString("yyyy-MM-dd") }));
        Assert.Equal(today.AddDays(9), goals.Get(kitchen)!.Milestones.Single(m => m.Title == "Order the sink").Due);
        Assert.Contains("not done", await Chat(new { goal = "kitchen", milestone = "quotes", done = false }));
        Assert.Equal(MilestoneStatus.Open, goals.Get(kitchen)!.Milestones.Single(m => m.Id == quotes).Status);
        Assert.Contains("no milestone like", await Chat(new { goal = "kitchen", milestone = "party" }));
        Assert.Contains("nobody at home shares", await Chat(new { goal = "marathon", milestone = "anything" }));

        // ---- one's own in chat are the ones the Goals page shows, wherever the other tools run
        Assert.True(robin.Hub.Online("household"));
        Assert.Contains($"#{quotes} Get three quotes", await robin.Get<DeltaTools>().RunAsync("myGoals", Input(new { }), ct));
        Assert.StartsWith("Created goal", await robin.Get<DeltaTools>().RunAsync("createGoal", Input(new { title = "Learn to weld" }), ct));
        Assert.Contains(goals.All(), g => g.Title == "Learn to weld");

        // ---- sharing in chat: only with Robin's words, and what was picked before stays
        var chat = robin.Get<DeltaTools>();
        Assert.True(Offers(chat, DeltaTools.ShareGoalTool));
        Assert.StartsWith("Failed: not shared", await chat.RunAsync(DeltaTools.ShareGoalTool, Input(new { goal = "marathon", said = "share my marathon goal" }), ct));
        chat.Hear("share my marathon goal, and the kitchen");
        Assert.Contains("is shared with", await chat.RunAsync(DeltaTools.ShareGoalTool, Input(new { goal = "marathon", said = "share my marathon goal" }), ct));
        Assert.Contains("may mark", await chat.RunAsync(DeltaTools.ShareGoalTool, Input(new { goal = "kitchen", said = "share my marathon goal" }), ct));
        await Until(() => Theirs().Count == 2, ct);
        Assert.Contains("Shared with", await chat.RunAsync("myGoals", Input(new { }), ct));
        Assert.Contains("isn't shared", await chat.RunAsync(DeltaTools.ShareGoalTool, Input(new { goal = "marathon", stop = true }), ct));
        await Until(() => Theirs() is [{ Title: "Redo the kitchen" }], ct);

        // ---- it follows the goal: dropped, it goes; back, it's shared as before; deleted, it goes
        Assert.True(goals.Update(kitchen, status: GoalStatus.Dropped));
        Assert.True(await shares.PassAsync(ct, force: true));
        await Until(() => Theirs().Count == 0, ct);
        Assert.Equal("", Kept());
        Assert.True(goals.Update(kitchen, title: "Redo the whole kitchen", status: GoalStatus.Completed));
        Assert.True(await shares.PassAsync(ct, force: true));
        await Until(() => Theirs() is [{ Title: "Redo the whole kitchen", Status: GoalStatus.Completed }], ct);
        Assert.Empty(GoalsOfOthers.DueWithin(Theirs(), today, 7));
        Assert.True(goals.Delete(kitchen));
        Assert.True(await shares.PassAsync(ct, force: true));
        await Until(() => Theirs().Count == 0, ct);
        Assert.Contains("isn't there any more", await theirs.ChangeTheirsAsync(seen.Gid, null, true, "Too late", null, ct));
    }

    [Fact]
    public async Task EachPersonSeesOfAGoalWhatTheyWereGivenAndOnlyWhoeverMayAsksForAChange()
    {
        var house = new HouseGoals(new DeltaOptions { DataDirectory = _dir, Engine = true }, p => p switch { "" => "Jordan", "robin" => "Robin", "sam" => "Sam", _ => null })
        {
            Reach = TimeSpan.FromMilliseconds(50),
        };
        static HandedGoal One(string key, Dictionary<string, string> levels) => new(key, "Redo the kitchen", levels, GoalStatus.Active, null, [new("s1", "Pick tiles", null, MilestoneStatus.Open)]);
        Assert.NotNull(house.Take("robin", new SharedGoalsRequest([One("a", []), One("a", [])])));
        Assert.NotNull(house.Take("robin", new SharedGoalsRequest([One("a", []) with { Title = "" }])));
        Assert.Null(house.Take("robin", new SharedGoalsRequest([One("a", new() { [""] = "together", ["sam"] = "see", ["robin"] = "together", ["tam"] = "everything" })])));
        Assert.Equal(("Robin", "together"), (house.For("").Single().Name, house.For("").Single().Level));
        Assert.Equal("see", house.For("sam").Single().Level);
        Assert.Empty(house.For("robin"));
        Assert.Empty(house.For("tam"));

        var ct = CancellationToken.None;
        Assert.Contains("not change it", await house.AskAsync("sam", new GoalAskRequest("robin", "a", "s1"), ct));
        Assert.Contains("isn't shared", await house.AskAsync("tam", new GoalAskRequest("robin", "a", "s1"), ct));
        Assert.Contains("isn't there any more", await house.AskAsync("", new GoalAskRequest("robin", "a", "s9"), ct));
        Assert.Contains("needs a title", await house.AskAsync("", new GoalAskRequest("robin", "a"), ct));
        Assert.Contains("nothing was changed", await house.AskAsync("", new GoalAskRequest("robin", "a", "s1"), ct));  // Robin's Delta is off

        house.Keep(["sam"]);
        Assert.Empty(house.For(""));
    }

    [Fact]
    public void WhoeverMaySeeListsMayShareAndIsShownGoals()
    {
        var sees = new MemberAccess(new Dictionary<string, string> { [Areas.Lists] = "see" });
        var not = new MemberAccess(new Dictionary<string, string> { [Areas.Calendars] = "change" });
        Assert.Null(sees.RefusesPage("PUT", MemberAccess.SharedGoalsPage));
        Assert.Null(sees.RefusesPage("POST", $"{MemberAccess.SharedGoalsPage}/ask"));
        Assert.NotNull(not.RefusesPage("PUT", MemberAccess.SharedGoalsPage));
        Assert.NotNull(not.RefusesPage("POST", $"{MemberAccess.SharedGoalsPage}/ask"));
        Assert.Null(not.RefusesPage("DELETE", MemberAccess.SharedGoalsPage));  // taking back one's own always works
        Assert.Equal((true, false), (sees.SeesKind(RecordKinds.SharedGoal), not.SeesKind(RecordKinds.SharedGoal)));
    }

    [Fact]
    public void AMilestoneOfSomeoneElsesGoalIsOnTodayWithTheUsersOwn()
    {
        var goal = new TheirGoal("household:shared-goal:x", "robin", "Robin", "k", "Redo the kitchen", true, GoalStatus.Active, null,
            [new("s", "Pick tiles", new DateOnly(2027, 1, 3), MilestoneStatus.Open)]);
        var rows = TodaySummary.GoalsThisWeek([new MilestoneDue(4, "Half marathon", 7, "Run 10 miles", new DateOnly(2027, 1, 5))], [(goal, goal.Steps[0])]);
        Assert.Equal([("0", "Robin's goal: Redo the kitchen", "2027-01-03"), ("4", "Half marathon", "2027-01-05")], rows.Select(r => (r!["goalId"]!.ToJsonString(), (string)r["goal"]!, (string)r["due"]!)));
    }
}
