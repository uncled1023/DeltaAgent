using System.Text.Json.Nodes;
using Delta.Phone.Assistant;
using Xunit;

namespace Delta.Phone.Tests;

/// <summary>The Learning screen: the tidying's runs across places, the budget, how hard Delta thinks, and the log in order.</summary>
public class LearningFormTests
{
    private static JsonObject Json(string json) => (JsonObject)JsonNode.Parse(json)!;

    [Fact]
    public void RunsThatDidSomethingComeNewestFirstAcrossPlaces()
    {
        List<Placed> places =
        [
            new("", Json("""{"runs":[{"id":3,"time":"2026-12-20T11:00:00Z","items":2},{"id":2,"time":"2026-12-13T11:00:00Z","items":0}]}""")),
            new("hgc", Json("""{"runs":[{"id":3,"time":"2026-12-20T12:00:00Z","items":1}]}""")),
        ];
        Assert.Equal(["hgc", ""], LearningForm.Runs(places).Select(r => r.Place));
        Assert.StartsWith("It found nothing to tidy once, last on Dec 13", LearningForm.Quiet(places));
        Assert.Null(LearningForm.Quiet(places.Skip(1)));
    }

    [Fact]
    public void ABudgetSaysWhenLearningWaits()
    {
        Assert.Equal((0.5, false), Of(500));
        Assert.Equal((0.75, true), Of(750));
        Assert.Equal((1, true), Of(1200));
        Assert.Contains("All of it is paused", LearningForm.Budget(Budget(1200)).Says);
        Assert.Contains("Learning is paused", LearningForm.Budget(Budget(800)).Says);

        static JsonObject Budget(int used) => Json($$"""{"used":{{used}},"learning":750,"all":1000}""");
        static (double, bool) Of(int used) => LearningForm.Budget(Budget(used)) is var b ? (b.Share, b.Paused) : default;
    }

    [Fact]
    public void AKindSaysHowItsAnsweredAndWhoseChoiceItIs()
    {
        var routing = Json("""
            {"kinds":[{"kind":"packages","tier":"strong","effort":"high","pinned":false,"learned":true,"turns":22,"trouble":6},
                      {"kind":"messages","tier":"default","effort":"low","pinned":true,"learned":false,"turns":0,"trouble":0},
                      {"kind":"trips","tier":"default","effort":"low","pinned":false,"learned":false,"turns":0,"trouble":0}]}
            """);
        Assert.Equal(["packages", "messages"], LearningForm.Asked(routing, false).Select(k => (string?)k["kind"]));
        var all = LearningForm.Asked(routing, true);
        Assert.Equal("Thinks it through · stronger model · 22 answers in 30 days, 6 with trouble", LearningForm.Says(all[0]));
        Assert.Equal("Quick · not asked in 30 days", LearningForm.Says(all[1]));
        Assert.Equal(["Delta stepped up", "Your choice", null], all.Select(LearningForm.Whose));
        Assert.Equal(["Packages", "Email and texts", "Trips and travel"], all.Select(k => LearningForm.KindTitle((string?)k["kind"])));
    }

    [Fact]
    public void AnEntrySaysWhatItWasAbout()
    {
        var tool = LearningForm.Entry(new Placed("hgc", Json("""{"kind":"tool","signal":"softError","about":"cashPlan","detail":"Not connected."}""")), true);
        Assert.Equal(("Cash plan", "Tools that failed · Not connected. · HGC", "Failed"), tool);
        var kept = LearningForm.Entry(new Placed("", Json("""{"kind":"suggestion","signal":"kept","detail":"fact: Prefers aisle seats"}""")), false);
        Assert.Equal(("fact: Prefers aisle seats", "Suggestions", "Kept"), kept);
    }

    [Fact]
    public async Task TheLogIsInOrderAcrossPlacesAndSkipsNothing()
    {
        // One place has many, close together; the other a few, spread out; one is out of touch.
        var start = new DateTimeOffset(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);
        List<JsonObject> Made(int count, double hours) =>
            [.. Enumerable.Range(0, count).Select(i => Json($$"""{"id":{{count - i}},"time":"{{start.AddHours(-hours * i):O}}"}"""))];
        var kept = new Dictionary<string, List<JsonObject>> { [""] = Made(23, 1), ["hgc"] = Made(4, 6), ["away"] = [] };
        var log = new LearningLog(kept.Keys, (place, before) =>
            Task.FromResult(kept[place].Where(e => before is null || (long?)e["id"] < before).Take(5).Select(e => (JsonObject)e.DeepClone()).ToList()), 5);
        var all = new List<Placed>();
        while (log.More)
        {
            all.AddRange(await log.NextAsync());
        }
        Assert.Equal(27, all.Count);
        Assert.Equal(27, all.Select(e => (e.Place, (long?)e.Item["id"])).Distinct().Count());
        var times = all.Select(e => ActionForm.Time(e.Item["time"])).ToList();
        Assert.Equal(times.OrderDescending(), times);
    }

    [Fact]
    public async Task APlaceThatDoesntAnswerIsNamedAndAskedAgainAndNothingIsLost()
    {
        var start = new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
        var down = true;
        var hub = Enumerable.Range(0, 12).Select(i => Json($$"""{"id":{{12 - i}},"time":"{{start.AddHours(-i):O}}"}""")).ToList();
        var log = new LearningLog(["", "hgc"], (place, before) => place == "hgc"
            ? down ? throw new HttpRequestException("away") : Task.FromResult<List<JsonObject>>(before is null ? [Json($$"""{"id":1,"time":"{{start.AddDays(-9):O}}"}""")] : [])
            : down && before is not null ? throw new HttpRequestException("away")
            : Task.FromResult(hub.Where(e => before is null || (long?)e["id"] < before).Take(5).Select(e => (JsonObject)e.DeepClone()).ToList()), 5);

        var all = await log.NextAsync();
        Assert.Equal(["hgc"], log.Lost);
        Assert.Empty(await log.NextAsync());  // the hub is out of touch now too
        Assert.Equal(2, log.Lost.Count);
        Assert.True(log.More);
        down = false;
        while (log.More)
        {
            all.AddRange(await log.NextAsync());
        }
        Assert.Equal(13, all.Count);
        Assert.Equal(13, all.Select(e => (e.Place, (long?)e.Item["id"])).Distinct().Count());
        Assert.Empty(log.Lost);
    }
}
