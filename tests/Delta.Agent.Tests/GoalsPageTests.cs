using Delta.Agent;
using Delta.Agent.Compartments;
using Delta.Agent.Data;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Delta.Agent.Tests;

/// <summary>Learning UI stage A: everything the Goals page can change about goals, milestones, links and the life profile.</summary>
public sealed class GoalsPageTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "delta-goals-" + Guid.NewGuid().ToString("N"));
    private readonly DeltaOptions _options;

    public GoalsPageTests()
    {
        Directory.CreateDirectory(_dir);
        _options = new DeltaOptions
        {
            DataDirectory = _dir,
            Engine = false,
            You = new You { Name = "Jordan", TimeZone = "America/Los_Angeles" },
        };
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_dir, true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public void TargetDateCanBeClearedAndANullDateLeavesItAlone()
    {
        var goals = new Goals(_options);
        var g = goals.Create("Learn to sail", targetDate: new DateOnly(2027, 6, 1));

        Assert.True(goals.Update(g.Id, notes: "Lessons at the lake"));
        Assert.Equal(new DateOnly(2027, 6, 1), goals.Get(g.Id)!.TargetDate);

        Assert.True(goals.Update(g.Id, clearTargetDate: true));
        var cleared = goals.Get(g.Id)!;
        Assert.Null(cleared.TargetDate);
        Assert.Equal("Lessons at the lake", cleared.Notes);
    }

    [Fact]
    public void MilestonesCanBeRenamedRedatedAndDeleted()
    {
        var goals = new Goals(_options);
        var g = goals.Create("Learn to sail");
        var m = goals.AddMilestone(g.Id, "Book a lesson", new DateOnly(2027, 1, 10))!;

        Assert.True(goals.UpdateMilestone(g.Id, m.Id, title: "Book two lessons"));
        Assert.Equal(new DateOnly(2027, 1, 10), goals.Get(g.Id)!.Milestones.Single().Due);

        Assert.True(goals.UpdateMilestone(g.Id, m.Id, title: "   ", clearDue: true));
        var changed = goals.Get(g.Id)!.Milestones.Single();
        Assert.Equal("Book two lessons", changed.Title);
        Assert.Null(changed.Due);

        Assert.True(goals.DeleteMilestone(g.Id, m.Id));
        Assert.Empty(goals.Get(g.Id)!.Milestones);
        Assert.False(goals.DeleteMilestone(g.Id, m.Id));
    }

    [Fact]
    public void AMilestoneIsOnlyFoundThroughItsOwnGoal()
    {
        var goals = new Goals(_options);
        var a = goals.Create("A");
        var b = goals.Create("B");
        var m = goals.AddMilestone(a.Id, "Step")!;

        Assert.False(goals.SetMilestoneStatus(b.Id, m.Id, MilestoneStatus.Done));
        Assert.False(goals.UpdateMilestone(b.Id, m.Id, title: "Hijacked"));
        Assert.False(goals.DeleteMilestone(b.Id, m.Id));
        Assert.Equal(("Step", MilestoneStatus.Open), (goals.Get(a.Id)!.Milestones.Single().Title, goals.Get(a.Id)!.Milestones.Single().Status));
    }

    [Fact]
    public void DeletingAGoalTakesItsMilestonesAndLinksAndLeavesOthers()
    {
        var goals = new Goals(_options);
        var gone = goals.Create("Gone");
        goals.AddMilestone(gone.Id, "Step");
        goals.Link(gone.Id, "personal:loop:1");
        var kept = goals.Create("Kept");
        goals.AddMilestone(kept.Id, "Other step");
        goals.Link(kept.Id, "personal:loop:2");

        Assert.True(goals.Delete(gone.Id));
        Assert.Null(goals.Get(gone.Id));
        Assert.False(goals.Delete(gone.Id));

        using var db = DeltaDb.Open(_options);
        Assert.Single(db.GoalMilestones);
        Assert.Single(db.GoalLinks);
        Assert.Single(goals.Get(kept.Id)!.Milestones);
    }

    [Fact]
    public void ALinkIsRemovedByItsIdOnlyFromItsOwnGoal()
    {
        var goals = new Goals(_options);
        var a = goals.Create("A");
        var b = goals.Create("B");
        var link = goals.Link(a.Id, "work:note:10", "Plan")!;

        Assert.False(goals.Unlink(b.Id, link.Id));
        Assert.True(goals.Unlink(a.Id, link.Id));
        Assert.Empty(goals.Get(a.Id)!.Links);
    }

    [Theory]
    [InlineData(null, true, false, null)]
    [InlineData("", true, true, null)]
    [InlineData("  ", true, true, null)]
    [InlineData("2027-03-04", true, false, "2027-03-04")]
    [InlineData("March 4", false, false, null)]
    [InlineData("2027-13-01", false, false, null)]
    public void DatesAreUnchangedClearedOrExact(string? text, bool ok, bool clear, string? expected)
    {
        Assert.Equal(ok, GoalsApi.TryDate(text, out var date, out var cleared));
        Assert.Equal(clear, cleared);
        Assert.Equal(expected is null ? null : DateOnly.Parse(expected, System.Globalization.CultureInfo.InvariantCulture), date);
    }

    [Fact]
    public void EnumsAreUnchangedWhenBlankAndRefusedWhenUnknown()
    {
        Assert.True(GoalsApi.TryEnum<GoalStatus>(null, out var none));
        Assert.Null(none);
        Assert.True(GoalsApi.TryEnum<GoalStatus>("paused", out var paused));
        Assert.Equal(GoalStatus.Paused, paused);
        Assert.False(GoalsApi.TryEnum<GoalStatus>("someday", out _));
    }

    [Fact]
    public void ReleasingAFieldKeepsItsTextAndLetsDeltaRewriteIt()
    {
        var profile = NewProfile();
        profile.Update(currentLoad: "Busy month", decisionHeuristics: "Sleep first", byUser: true);

        var released = profile.Release(["currentLoad", "noSuchField"]);
        Assert.Equal("Busy month", released.CurrentLoad);
        Assert.DoesNotContain("currentLoad", released.UserEditedFields);
        Assert.Contains("decisionHeuristics", released.UserEditedFields);

        var refreshed = profile.Update(currentLoad: "Quieter now", decisionHeuristics: "Overwrite?", byUser: false);
        Assert.Equal("Quieter now", refreshed.CurrentLoad);
        Assert.Equal("Sleep first", refreshed.DecisionHeuristics);
    }

    [Fact]
    public void ASaveThatChangesNothingDoesntTouchTheGoal()
    {
        var goals = new Goals(_options);
        var g = goals.Create("Learn to sail", why: "Summers at the lake");
        using (var db = DeltaDb.Open(_options))
        {
            db.Goals.Find(g.Id)!.Updated = DateTimeOffset.Now.AddDays(-20);
            db.SaveChanges();
        }
        Assert.Contains(goals.Review(DateOnly.FromDateTime(DateTime.Today)), r => r.GoalId == g.Id && r.Stalled);

        Assert.True(goals.Update(g.Id, title: "Learn to sail", why: "Summers at the lake", status: GoalStatus.Active));
        Assert.True(goals.Review(DateOnly.FromDateTime(DateTime.Today)).Single(r => r.GoalId == g.Id).Stalled);

        Assert.True(goals.Update(g.Id, notes: "Booked a first lesson"));
        Assert.False(goals.Review(DateOnly.FromDateTime(DateTime.Today)).Single(r => r.GoalId == g.Id).Stalled);
    }

    [Fact]
    public void LongTextIsClippedForEveryCaller()
    {
        var goals = new Goals(_options);
        var g = goals.Create(new string('t', 500), why: new string('w', 5000), notes: new string('n', 9000));
        var m = goals.AddMilestone(g.Id, new string('m', 500))!;
        var link = goals.Link(g.Id, "personal:loop:1", new string('l', 500))!;

        var loaded = goals.Get(g.Id)!;
        Assert.Equal((Goals.TitleMax, Goals.WhyMax, Goals.NotesMax), (loaded.Title.Length, loaded.Why.Length, loaded.Notes.Length));
        Assert.Equal(Goals.TitleMax, m.Title.Length);
        Assert.Equal(Goals.TitleMax, link.Label.Length);
    }

    [Fact]
    public void TheReviewSaysWhatsOverdueWhatsNextAndCountsOnlyWhatCounts()
    {
        var goals = new Goals(_options);
        var g = goals.Create("Half marathon", priority: GoalPriority.High);
        goals.AddMilestone(g.Id, "10-mile run", new DateOnly(2026, 12, 10));
        goals.AddMilestone(g.Id, "Register", new DateOnly(2027, 1, 15));
        goals.AddMilestone(g.Id, "Shoes", status: MilestoneStatus.Done);
        goals.AddMilestone(g.Id, "Pacer group", status: MilestoneStatus.Skipped);
        var paused = goals.Create("Spanish");
        goals.Update(paused.Id, status: GoalStatus.Paused);

        var r = Assert.Single(goals.Review(new DateOnly(2026, 12, 20)));
        Assert.Equal((g.Id, 1, 3, false, 0), (r.GoalId, r.Done, r.Total, r.Stalled, r.Linked));
        Assert.Equal("10-mile run", Assert.Single(r.Overdue).Title);
        Assert.Equal("Register", r.Next?.Title);
        Assert.Contains("1 OVERDUE (10-mile run)", goals.WeeklyReviewSummary(new DateOnly(2026, 12, 20)));
    }

    [Fact]
    public void AUserEditIsntARefreshAndAnEmptyReleaseWritesNothing()
    {
        var profile = NewProfile();
        var none = profile.Release(["currentLoad"]);
        Assert.Equal(DateTimeOffset.MinValue, none.Updated);
        using (var db = DeltaDb.Open(_options))
        {
            Assert.Empty(db.LifeProfiles);
        }

        var mine = profile.Update(currentLoad: "Busy month", byUser: true);
        Assert.Null(mine.Refreshed);
        Assert.NotEqual(DateTimeOffset.MinValue, mine.Updated);

        var same = profile.Update(currentLoad: "Busy month", byUser: true);
        Assert.Equal(mine.Updated, same.Updated);

        var delta = profile.Update(activePriorities: "Training", currentLoad: "Not mine to change", byUser: false);
        Assert.NotNull(delta.Refreshed);
        Assert.Equal("Busy month", delta.CurrentLoad);

        var both = profile.Update(decisionHeuristics: "Sleep first", release: ["currentLoad"]);
        Assert.Equal(["decisionHeuristics"], both.UserEditedFields.Order());
        Assert.Equal("Busy month", both.CurrentLoad);
    }

    private LifeProfile NewProfile()
    {
        var thread = new ThreadStore(_options);
        var feedback = new Feedback(_options, NullLogger<Feedback>.Instance);
        var suggestions = new Suggestions(_options, thread, feedback, new Tuning(_options), new Routines(_options));
        var store = new Store(_options);
        var gate = new ModelGate(_options, Owners.For(_options), [], NullLogger<ModelGate>.Instance);
        var quarantine = new Quarantine(_options, new NoHttp(),
            new ModelSelection(_options, new Secrets(_options), new NoHttp(), NullLogger<ModelSelection>.Instance),
            store, gate, NullLogger<Quarantine>.Instance);
        return new LifeProfile(_options, thread, suggestions, quarantine, NullLogger<LifeProfile>.Instance);
    }

    private sealed class NoHttp : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }
}
