using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Delta.Agent;
using Delta.Agent.Compartments;
using Delta.Agent.Data;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Delta.Agent.Tests;

/// <summary>
/// Learning UI stage E: what the weekly tidying set aside and bringing it back, how hard Delta thinks about what, the words it
/// knows tools by, its learning budget and the log of what the user did; over HTTP on a loopback server.
/// </summary>
public sealed class LearningRoutesTests : IAsyncLifetime
{
    private static readonly ModelChoice Fast = new("anthropic", "claude-haiku-5-5", "Fast");

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "delta-learning-routes-" + Guid.NewGuid().ToString("N"));
    private readonly DeltaOptions _options;
    private readonly ThreadStore _thread;
    private readonly Feedback _feedback;
    private readonly Suggestions _suggestions;
    private readonly SpecialistNotes _notes;
    private readonly People _people;
    private readonly Curation _curation;
    private readonly ComputeRouter _router;
    private readonly ToolVocabulary _vocabulary;
    private readonly Store _store;
    private readonly WebApplication _app;
    private HttpClient _http = null!;

    public LearningRoutesTests()
    {
        Directory.CreateDirectory(_dir);
        _options = new DeltaOptions
        {
            DataDirectory = _dir, Engine = true, BackgroundDailyTokenBudget = 1000, You = new You { Name = "Jordan", TimeZone = "America/Denver" },
        };
        _thread = new ThreadStore(_options);
        _feedback = new Feedback(_options, NullLogger<Feedback>.Instance);
        _notes = new SpecialistNotes(_options);
        _suggestions = new Suggestions(_options, _thread, _feedback, new Tuning(_options), new Routines(_options), specialistNotes: _notes);
        _store = new Store(_options);
        var http = new NoHttp();
        var models = new ModelSelection(_options, new Secrets(_options), http, NullLogger<ModelSelection>.Instance);
        var quarantine = new Quarantine(_options, http, models, _store, new ModelGate(_options, Owners.For(_options), [], NullLogger<ModelGate>.Instance),
            NullLogger<Quarantine>.Instance);
        _people = new People(_options, new Contacts(_options, NullLogger<Contacts>.Instance), quarantine, new Patterns(_options, new Activity(_options)),
            new Loops(_options, NullLogger<Loops>.Instance), NullLogger<People>.Instance);
        _curation = new Curation(_options, _thread, _suggestions, _notes, _people, quarantine, _feedback, NullLogger<Curation>.Instance);
        _router = new ComputeRouter(_options, _feedback);
        _vocabulary = new ToolVocabulary(_options);

        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        builder.Services.AddSingleton(_options);
        builder.Services.AddSingleton(_curation);
        builder.Services.AddSingleton(quarantine);
        builder.Services.AddSingleton(models);
        builder.Services.AddSingleton(_router);
        builder.Services.AddSingleton(_vocabulary);
        _app = builder.Build();
        var api = _app.MapGroup("/api");
        LearningApi.Map(api);
        LearningApi.MapRouting(api);
    }

    public async Task InitializeAsync()
    {
        await _app.StartAsync();
        _http = new HttpClient { BaseAddress = new Uri(_app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First()) };
    }

    public async Task DisposeAsync()
    {
        _http.Dispose();
        await _app.DisposeAsync();
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_dir, true);
        }
        catch (IOException)
        {
        }
    }

    // ---- the weekly tidying -----------------------------------------------------------------------------------

    [Fact]
    public async Task WhatATidyingSetAsideIsShownInWordsAndComesBackOnce()
    {
        var (old, now) = (_thread.AddProfileFact("Works at Initech."), _thread.AddProfileFact("Works at Globex."));
        var note = _notes.Add("travel", "The Denver flight moved to Nov 12.");
        var (seattle, portland) = (_people.AddFact("Ray Mercer", "Lives in Seattle."), _people.AddFact("Ray Mercer", "Lives in Portland."));
        _curation.Apply(new Curation.Plan([new(old.Id, now.Id, "A newer job.")], [new(note.Id, "That trip is over.")], [], [new(seattle.Id, portland.Id, "Moved.")]),
            DateTimeOffset.Now);

        var run = Assert.Single((await Send(HttpMethod.Get, "/api/learning/curation"))["runs"]!.AsArray())!;
        Assert.Equal((3, "1 fact about you replaced, 1 fact about someone replaced, 1 note to a desk is over"), ((int)run["items"]!, (string?)run["summary"]));
        var path = $"/api/learning/curation/{run["id"]}";
        var items = (await Send(HttpMethod.Get, path))["items"]!.AsArray();
        Assert.Equal(
            [("fact", "Works at Initech.", "Works at Globex.", null, "setAside"), ("note", "The Denver flight moved to Nov 12.", null, "travel", "setAside"),
             ("person", "Lives in Seattle.", "Lives in Portland.", "Ray Mercer", "setAside")],
            items.Select(i => ((string?)i!["kind"], (string?)i["text"], (string?)i["by"], (string?)i["whose"], (string?)i["state"])));

        foreach (var (kind, id) in new[] { ("fact", old.Id), ("note", note.Id), ("person", seattle.Id) })
        {
            Assert.Equal(HttpStatusCode.OK, await Status(HttpMethod.Post, path + "/restore", new { kind, id }));
            Assert.Equal(HttpStatusCode.NotFound, await Status(HttpMethod.Post, path + "/restore", new { kind, id }));
        }
        Assert.All((await Send(HttpMethod.Get, path))["items"]!.AsArray(), i => Assert.Equal("restored", (string?)i!["state"]));
        Assert.Equal(2, _thread.ProfileFacts().Count);
        // Only what that run set aside.
        Assert.Equal(HttpStatusCode.NotFound, await Status(HttpMethod.Post, path + "/restore", new { kind = "fact", id = now.Id }));
        Assert.Equal(HttpStatusCode.NotFound, await Status(HttpMethod.Get, "/api/learning/curation/999"));

        // Deleted since: said so, without what it was.
        _thread.DeleteProfileFact(old.Id);
        var gone = (await Send(HttpMethod.Get, path))["items"]![0]!;
        Assert.Equal(("gone", null), ((string?)gone["state"], (string?)gone["text"]));
    }

    [Fact]
    public void WhatTheUserBroughtBackOrTurnedDownIsntDoneAgain()
    {
        var (old, now) = (_thread.AddProfileFact("Works at Initech."), _thread.AddProfileFact("Works at Globex."));
        var (one, two) = (_suggestions.AddLesson("Keep briefs short."), _suggestions.AddLesson("Briefs should be brief."));
        var plan = new Curation.Plan([new(old.Id, now.Id, "A newer job.")], [], [new([one.Id, two.Id], "Keep briefs short and plain.", "The same.")], []);
        Assert.Equal((1, 1), Counts(_curation.Unsettled(plan)));
        _curation.Apply(plan, DateTimeOffset.Now);
        var run = _curation.RecentRuns()[0];

        // The rules wait for an answer, so they aren't proposed again; nor once they're turned down.
        Assert.Equal(0, Counts(_curation.Unsettled(plan)).Item2);
        _suggestions.Decide(_suggestions.Pending()[0].Id, false, null, "web");
        Assert.Equal(CurationState.TurnedDown, _curation.Items(run)[1].State);
        Assert.True(_curation.Restore(run.Id, CurationKind.Fact, old.Id, "web"));
        Assert.Equal((0, 0), Counts(_curation.Unsettled(plan)));

        static (int, int) Counts(Curation.Plan p) => (p.SupersedeFacts.Count, p.MergeLessons.Count);
    }

    [Fact]
    public void RulesKeptAsOneTakeThePlaceOfTheOnesTheySay()
    {
        var (one, two) = (_suggestions.AddLesson("Keep briefs short."), _suggestions.AddLesson("Briefs should be brief."));
        _suggestions.AddLesson("No emoji.");
        _curation.Apply(new Curation.Plan([], [], [new([one.Id, two.Id], "Keep briefs short and plain.", "The same.")], []), DateTimeOffset.Now);
        var proposed = Assert.Single(_suggestions.Pending());
        Assert.Contains("“Keep briefs short.” and “Briefs should be brief.”", proposed.Why);
        // One of them reworded since says something of its own now.
        _suggestions.UpdateLesson(two.Id, "Briefs are at most five lines.");

        _suggestions.Decide(proposed.Id, true, null, "web");

        Assert.Equal(["No emoji.", "Briefs are at most five lines.", "Keep briefs short and plain."],
            _suggestions.Lessons().Select(l => l.Text).OrderBy(t => Array.IndexOf(["No emoji.", "Briefs are at most five lines."], t) is var i && i < 0 ? 9 : i));
        Assert.Equal(CurationState.Kept, Assert.Single(_curation.Items(_curation.RecentRuns()[0])).State);
    }

    /// <summary>Left to expire, or undone from History, counts as let go too.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RulesLeftUnansweredOrUndoneArentProposedAgain(bool expired)
    {
        var (one, two) = (_suggestions.AddLesson("Keep briefs short."), _suggestions.AddLesson("Briefs should be brief."));
        var plan = new Curation.Plan([], [], [new([one.Id, two.Id], "Keep briefs short and plain.", "The same.")], []);
        _curation.Apply(plan, DateTimeOffset.Now);
        var id = Assert.Single(_suggestions.Pending()).Id;
        using (var db = LocalDb.Open(_options))
        {
            var row = db.Suggestions.Find(id)!;
            if (expired)
            {
                row.Status = SuggestionStatus.Expired;
            }
            else
            {
                db.Suggestions.Remove(row);
            }
            db.SaveChanges();
        }
        Assert.Empty(_curation.Unsettled(plan).MergeLessons);
    }

    [Fact]
    public async Task AMergedRuleDeletedLaterGivesTheOldOnesBack()
    {
        var (one, two) = (_suggestions.AddLesson("Keep briefs short."), _suggestions.AddLesson("Briefs should be brief."));
        var plan = new Curation.Plan([], [], [new([one.Id, two.Id], "Keep briefs short and plain.", "The same.")], []);
        _curation.Apply(plan, DateTimeOffset.Now);
        var id = _suggestions.Pending()[0].Id;
        _suggestions.Decide(id, true, null, "web");
        _suggestions.DeleteLesson(Assert.Single(_suggestions.Lessons()).Id, "web");

        var path = $"/api/learning/curation/{_curation.RecentRuns()[0].Id}";
        var item = (await Send(HttpMethod.Get, path))["items"]![0]!;
        Assert.Equal(("removed", true), ((string?)item["state"], (bool)item["back"]!));
        Assert.Equal(HttpStatusCode.OK, await Status(HttpMethod.Post, path + "/restore", new { kind = "lesson", id }));
        Assert.Equal([(one.Id, one.Text), (two.Id, two.Text)], _suggestions.Lessons().Select(l => (l.Id, l.Text)));
        Assert.False((bool)(await Send(HttpMethod.Get, path))["items"]![0]!["back"]!);
        Assert.Equal(HttpStatusCode.NotFound, await Status(HttpMethod.Post, path + "/restore", new { kind = "lesson", id }));
        Assert.Empty(_curation.Unsettled(plan).MergeLessons);
    }

    [Fact]
    public void WhatsErasedIsGoneFromTheRunsToo()
    {
        var (old, now) = (_thread.AddProfileFact("Works at Initech."), _thread.AddProfileFact("Works at Globex."));
        var (one, two) = (_suggestions.AddLesson("Never mention Initech."), _suggestions.AddLesson("Leave Initech out."));
        _curation.Apply(new Curation.Plan([new(old.Id, now.Id, "Left Initech.")], [], [new([one.Id, two.Id], "Keep the old job out.", "Both about Initech.")], []), DateTimeOffset.Now);
        var changes = new ChangeLog(_options, _feedback, NullLogger<ChangeLog>.Instance);
        Assert.Null(changes.Erase("fact", $"{old.Id}", true));
        Assert.Null(changes.Erase("lesson", $"{one.Id}", true));
        Assert.Null(changes.Erase("lesson", $"{two.Id}", true));
        Assert.DoesNotContain("Initech", _curation.RecentRuns()[0].DetailJson);
        var merge = Assert.Single(_suggestions.Pending());
        Assert.DoesNotContain("Initech", merge.Value + merge.Why);
        Assert.False(StillSays("Initech"));
    }

    /// <summary>In the log, a proposal, a run or feedback.</summary>
    private bool StillSays(string word)
    {
        using var db = LocalDb.Open(_options);
        return db.Changes.AsEnumerable().Select(c => c.Before + c.After + c.Name + c.Why)
            .Concat(db.Suggestions.AsEnumerable().Select(s => s.Text + s.Why + s.Value))
            .Concat(db.CurationRuns.AsEnumerable().Select(r => r.DetailJson))
            .Concat(db.Feedback.AsEnumerable().Select(f => f.Detail ?? "")).Any(t => t.Contains(word, StringComparison.Ordinal));
    }

    /// <summary>The rule a merge became, erased; and a rule that merge replaced, whose history is all that was left.</summary>
    [Fact]
    public async Task AnErasedRuleIsGoneFromWhatItWasKeptFromAndFromWhatReplacedIt()
    {
        var (one, two) = (_suggestions.AddLesson("Never mention Initech."), _suggestions.AddLesson("Leave old jobs out."));
        _curation.Apply(new Curation.Plan([], [], [new([one.Id, two.Id], "Keep Globex to yourself.", "The same.")], []), DateTimeOffset.Now);
        _suggestions.Decide(_suggestions.Pending()[0].Id, true, null, "web");
        var merged = Assert.Single(_suggestions.Lessons());
        var changes = new ChangeLog(_options, _feedback, NullLogger<ChangeLog>.Instance);

        Assert.True(StillSays("Initech"));
        Assert.Null(changes.Erase("lesson", $"{one.Id}", false));  // only its history: it's gone already
        Assert.False(StillSays("Initech"));
        Assert.True(StillSays("Globex"));
        Assert.Null(changes.Erase("lesson", $"{merged.Id}", true));
        Assert.False(StillSays("Globex"));
        var item = (await Send(HttpMethod.Get, $"/api/learning/curation/{_curation.RecentRuns()[0].Id}"))["items"]![0]!;
        Assert.Equal(("gone", null, false), ((string?)item["state"], (string?)item["text"], (bool)item["back"]!));
    }

    [Fact]
    public void OnlyTheRulesAMergeReplacedComeBackAsTheyWere()
    {
        var (one, two) = (_suggestions.AddLesson("Keep briefs short."), _suggestions.AddLesson("Briefs should be brief.", sharedFrom: "hgc:4"));
        _curation.Apply(new Curation.Plan([], [], [new([one.Id, two.Id], "Keep briefs short and plain.", "The same.")], []), DateTimeOffset.Now);
        _suggestions.DeleteLesson(one.Id, "web");  // the user's own doing, before answering
        var id = _suggestions.Pending()[0].Id;
        _suggestions.Decide(id, true, null, "web");
        _suggestions.DeleteLesson(Assert.Single(_suggestions.Lessons()).Id, "web");
        Assert.True(_suggestions.RestoreMerged(id));
        Assert.Equal(two, Assert.Single(_suggestions.Lessons()));
    }

    [Fact]
    public void TheNextTidyingIsNeverSoonerThanSixDaysAfterTheLast()
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById(_options.You.TimeZone);
        DateTimeOffset At(int day, int hour) => new(new DateTime(2026, 12, day, hour, 0, 0), zone.GetUtcOffset(new DateTime(2026, 12, day, hour, 0, 0)));
        // Sundays at 4:00 AM (the default): the 20th and the 27th.
        Assert.Equal(At(20, 4), _curation.Next(At(15, 12), At(13, 4)));
        Assert.Equal(At(27, 4), _curation.Next(At(15, 12), At(15, 11)));  // "Tidy now" on the Tuesday
        Assert.Equal(At(27, 4), _curation.Next(At(20, 5), At(20, 4)));
        // Six days end within its three hours: then, that same day. And never a time that's past.
        Assert.Equal(At(20, 5), _curation.Next(At(15, 12), At(14, 5)));
        Assert.Equal(At(20, 6), _curation.Next(At(20, 6), At(13, 4)));
        Assert.Equal(At(27, 4), _curation.Next(At(20, 7), At(13, 4)));
        Assert.False(_curation.IsDue(At(20, 4), At(15, 11)));
        Assert.True(_curation.IsDue(At(27, 4), At(15, 11)));
    }

    [Fact]
    public void RunsFromBeforeReadTheSame()
    {
        var items = CurationItem.Read("""
            ["Superseded fact #12 with #15: A newer job: Globex.", "Retired specialist note #3: Over.", "Superseded person fact #4 with #5: Moved.",
             "Proposed consolidated lesson for #1, #2, #7: Keep it short.", "Something else"]
            """);
        Assert.Equal([(CurationKind.Fact, 12, (long?)15, "A newer job: Globex."), (CurationKind.Note, 3, null, "Over."), (CurationKind.Person, 4, 5, "Moved.")],
            items.Take(3).Select(i => (i.Kind, i.Id, i.By is 0 ? null : i.By, i.Why)));
        Assert.Equal(4, items.Count);
        Assert.Equal(("Keep it short.", "1,2,7"), (items[3].Text, string.Join(",", items[3].Of!)));
        Assert.Empty(CurationItem.Read(""));
        Assert.Empty(CurationItem.Read("not json"));
    }

    [Fact]
    public async Task LearningStopsBeforeTheBudgetIsGoneAndSaysSo()
    {
        var budget = (await Send(HttpMethod.Get, "/api/learning/curation"))["budget"]!;
        Assert.Equal((0, 750, 1000), ((int)budget["used"]!, (int)budget["learning"]!, (int)budget["all"]!));
        _store.AddUsage(DateTime.Now, new ModelCall(Store.Jobs.Reflection, ModelEngine.Claude, Fast.Model, CallEffort.Default, 800, 0, 0, 0, 0, 10), UsageKind.Background);
        using var response = await _http.PostAsync("/api/learning/curation/run", null);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Contains("paused until midnight", await response.Content.ReadAsStringAsync());
    }

    // ---- how hard it thinks -----------------------------------------------------------------------------------

    [Fact]
    public async Task APinnedKindIsAnsweredAsTheUserSaysAndDeltaLeavesItAlone()
    {
        const string ask = "how much free cash is in checking?";
        Assert.Equal("high", _router.Choose(ask, [], Fast).Effort);
        Assert.Equal(("high", false), Of(await Send(HttpMethod.Get, "/api/routing"), "money"));

        // Less than Delta would start with, also when a money tool turns up midway.
        Assert.True((bool)(await Send(HttpMethod.Put, "/api/routing/rules/money", new { tier = "default", effort = "low" }))["changed"]!);
        Assert.False((bool)(await Send(HttpMethod.Put, "/api/routing/rules/money", new { tier = "default", effort = "low" }))["changed"]!);
        Assert.Equal(("low", true), Of(await Send(HttpMethod.Get, "/api/routing"), "money"));
        var low = _router.Choose(ask, [], Fast);
        Assert.Equal("low", low.Effort);
        Assert.Equal("low", _router.EscalateForTool(low, "cashPlan", Fast).Effort);

        // Trouble raises a kind that's Delta's, not the user's.
        for (var i = 0; i < 8; i++)
        {
            _router.RecordOutcome("money", Fast.Model, "low", stretched: true, false, 0, 100, 100, at: DateTimeOffset.Now.AddMinutes(1 + i));
            _router.RecordOutcome("packages", Fast.Model, "low", stretched: true, false, 0, 100, 100, at: DateTimeOffset.Now.AddMinutes(1 + i));
        }
        _router.RecomputePolicies(DateTimeOffset.Now.AddHours(1));
        Assert.Equal("low", _router.Choose(ask, [], Fast).Effort);
        Assert.Equal("high", _router.Choose("where is my chewy package?", [], Fast).Effort);

        // Given back, it's Delta's again.
        Assert.Equal(HttpStatusCode.OK, await Status(HttpMethod.Delete, "/api/routing/rules/money"));
        Assert.Equal(HttpStatusCode.NotFound, await Status(HttpMethod.Delete, "/api/routing/rules/money"));
        Assert.Equal("high", _router.Choose(ask, [], Fast).Effort);

        await Send(HttpMethod.Put, "/api/routing/rules/packages", new { tier = "strong", effort = "medium" });
        var strong = _router.Choose("where is my chewy package?", [], Fast);
        Assert.Equal((_options.ReflectionModel, "medium"), (strong.Model, strong.Effort));

        // One choice leaves the other as it is.
        await Send(HttpMethod.Put, "/api/routing/rules/packages", new { effort = "low" });
        strong = _router.Choose("where is my chewy package?", [], Fast);
        Assert.Equal((_options.ReflectionModel, "low"), (strong.Model, strong.Effort));
        Assert.Equal(HttpStatusCode.BadRequest, await Status(HttpMethod.Put, "/api/routing/rules/packages", new { }));

        Assert.Equal(HttpStatusCode.NotFound, await Status(HttpMethod.Put, "/api/routing/rules/nonsense", new { tier = "default", effort = "low" }));
        Assert.Equal(HttpStatusCode.BadRequest, await Status(HttpMethod.Put, "/api/routing/rules/money", new { tier = "default", effort = "huge" }));
        Assert.Equal(HttpStatusCode.BadRequest, await Status(HttpMethod.Put, "/api/routing/rules/money", new { tier = "best", effort = "low" }));

        static (string?, bool) Of(JsonObject routing, string kind)
        {
            var k = routing["kinds"]!.AsArray().Single(k => (string?)k!["kind"] == kind)!;
            return ((string?)k["effort"], (bool)k["pinned"]!);
        }
    }

    [Fact]
    public async Task AForgottenPhraseNoLongerBringsItsTool()
    {
        _vocabulary.RecordDiscovery("what's the drawbridge doing", "trips");
        _vocabulary.RecordDiscovery("what's the drawbridge doing", "trips");
        Assert.Contains("trips", _vocabulary.Match("is the drawbridge up"));
        var phrases = (await Send(HttpMethod.Get, "/api/routing"))["phrases"]!.AsArray().Where(p => ((string)p!["phrase"]!).Contains("drawbridge")).ToList();
        Assert.NotEmpty(phrases);
        foreach (var p in phrases)
        {
            Assert.Equal(HttpStatusCode.OK, await Status(HttpMethod.Delete, "/api/routing/phrases", new { phrase = (string?)p!["phrase"], tool = (string?)p["toolName"] }));
        }
        Assert.DoesNotContain("trips", _vocabulary.Match("is the drawbridge up"));
        Assert.Equal(HttpStatusCode.NotFound, await Status(HttpMethod.Delete, "/api/routing/phrases", new { phrase = "drawbridge", tool = "trips" }));
    }

    // ---- what the user did ------------------------------------------------------------------------------------

    [Fact]
    public async Task TheLogSaysWhatEachWasAboutAndPages()
    {
        var topic = _thread.OpenTopicId();
        var answer = _thread.AddExchange(topic, "When's the dentist?", "Thursday at 3.", [], "web");
        _feedback.Record(FeedbackKind.Chat, answer.ToString(), FeedbackSignal.ThumbsDown, null, "web");
        _feedback.Record(FeedbackKind.Tool, "monarch", FeedbackSignal.SoftError, "Monarch isn't connected.", "chat");
        _feedback.Record(FeedbackKind.Loop, "42", FeedbackSignal.Edited, "direction: mine", "web");

        var all = (await Send(HttpMethod.Get, "/api/learning/log"))["entries"]!.AsArray();
        Assert.Equal([("loop", null), ("tool", "monarch"), ("chat", "Thursday at 3.")], all.Select(e => ((string?)e!["kind"], (string?)e["about"])));
        Assert.Equal("tool", (string?)Assert.Single((await Send(HttpMethod.Get, "/api/learning/log?kind=tool"))["entries"]!.AsArray())!["kind"]);
        var next = (await Send(HttpMethod.Get, $"/api/learning/log?take=1&before={all[0]!["id"]}"))["entries"]!.AsArray();
        Assert.Equal("tool", (string?)Assert.Single(next)!["kind"]);
        Assert.Equal(HttpStatusCode.BadRequest, await Status(HttpMethod.Get, "/api/learning/log?kind=nonsense"));
    }

    private async Task<HttpStatusCode> Status(HttpMethod method, string path, object? body = null)
    {
        using var request = new HttpRequestMessage(method, path) { Content = body is null ? null : JsonContent.Create(body) };
        using var response = await _http.SendAsync(request);
        return response.StatusCode;
    }

    private async Task<JsonObject> Send(HttpMethod method, string path, object? body = null)
    {
        using var request = new HttpRequestMessage(method, path) { Content = body is null ? null : JsonContent.Create(body) };
        using var response = await _http.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{method} {path}: {(int)response.StatusCode} {text}");
        return JsonNode.Parse(text)!.AsObject();
    }

    private sealed class NoHttp : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }
}
