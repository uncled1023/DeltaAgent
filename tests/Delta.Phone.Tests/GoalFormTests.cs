using System.Text.Json.Nodes;
using Delta.Phone.Assistant;
using Xunit;

namespace Delta.Phone.Tests;

/// <summary>The Goals screens: what's sent when a goal is saved, and how its dates, milestones and links read.</summary>
public class GoalFormTests
{
    private static readonly DateOnly Today = new(2026, 12, 21);

    private static JsonObject Goal() => (JsonObject)JsonNode.Parse("""
        {"id":1,"title":"Half marathon","why":"","targetDate":"2027-04-15","priority":"high","status":"active","notes":"",
         "milestones":[{"id":4,"title":"Shoes","due":null,"status":"open"},{"id":3,"title":"Register","due":"2026-12-01","status":"done"},
                       {"id":2,"title":"10-mile run","due":"2027-01-10","status":"open"},{"id":5,"title":"Pacer","due":null,"status":"skipped"}]}
        """)!;

    [Fact]
    public void OnlyWhatChangedIsSent()
    {
        var target = new DateOnly(2027, 4, 15);
        Assert.Empty(GoalForm.Changes(Goal(), "Half marathon ", "", target, "high", "active", ""));
        Assert.Equal("""{"notes":"Lake loop"}""", GoalForm.Changes(Goal(), "Half marathon", "", target, "high", "active", "Lake loop").ToJsonString());
        // A date taken away is sent as "", which clears it; null would leave it.
        Assert.Equal("""{"targetDate":"","status":"paused"}""", GoalForm.Changes(Goal(), "Half marathon", "", null, "high", "paused", "").ToJsonString());
    }

    [Fact]
    public void OpenMilestonesComeFirstSoonestDueFirstAndSkippedOnesDontCount()
    {
        Assert.Equal([2L, 4L, 3L, 5L], GoalForm.Milestones(Goal()).Select(m => (long)m["id"]!));
        Assert.Equal((1, 3), GoalForm.Progress(Goal()));
    }

    [Theory]
    [InlineData("2026-12-21", "today")]
    [InlineData("2026-12-22", "in 1 day")]
    [InlineData("2026-12-19", "2 days ago")]
    [InlineData("2027-01-11", "in 3 weeks")]
    [InlineData("2027-04-15", "in 4 months")]
    public void HowFarOffADateIs(string day, string words) => Assert.Equal(words, GoalForm.HowFar(DateOnly.Parse(day), Today));

    [Theory]
    [InlineData("hgc:note:9", "delta://notes/9/hgc")]
    [InlineData("personal:loop:42", "delta://loops")]
    [InlineData("personal:package:3", "delta://packages")]
    [InlineData("personal:health:3", null)]
    [InlineData("nonsense", null)]
    [InlineData(null, null)]
    public void ALinkedItemOpensItsScreen(string? gid, string? link) => Assert.Equal(link, GoalForm.LinkOf(gid));
}
