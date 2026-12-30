using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Delta.Agent;
using Delta.Agent.Compartments;
using Delta.Agent.Picture;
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
/// Learning UI stage A, at the routes: what the Goals page and the app send and get back (JSON names, dates, enums, status
/// codes), over HTTP, on a loopback server with the same routes the hub maps.
/// </summary>
public sealed class GoalsRoutesTests : IAsyncLifetime
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "delta-goal-routes-" + Guid.NewGuid().ToString("N"));
    private readonly DeltaOptions _options;
    private WebApplication? _app;
    private HttpClient _http = null!;

    public GoalsRoutesTests()
    {
        Directory.CreateDirectory(_dir);
        _options = new DeltaOptions { DataDirectory = _dir, Engine = false, You = new You { Name = "Jordan", TimeZone = "America/Denver" } };
    }

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        var gate = new ModelGate(_options, Owners.For(_options), [new Directory_([new LinkedCompartment("personal", true)])], NullLogger<ModelGate>.Instance);
        var thread = new ThreadStore(_options);
        var feedback = new Feedback(_options, NullLogger<Feedback>.Instance);
        var suggestions = new Suggestions(_options, thread, feedback, new Tuning(_options), new Routines(_options));
        var quarantine = new Quarantine(_options, new NoHttp(),
            new ModelSelection(_options, new Secrets(_options), new NoHttp(), NullLogger<ModelSelection>.Instance), new Store(_options), gate,
            NullLogger<Quarantine>.Instance);
        builder.Services.AddSingleton(_options);
        builder.Services.AddSingleton(new Goals(_options));
        builder.Services.AddSingleton(new LifeProfile(_options, thread, suggestions, quarantine, NullLogger<LifeProfile>.Instance));
        builder.Services.AddSingleton(new PictureStore(_options, gate, NullLogger<PictureStore>.Instance));
        builder.Services.AddSingleton<ShareStore>();
        _app = builder.Build();
        var api = _app.MapGroup("/api");
        GoalsApi.Map(api);
        ItemSearch.Map(api);
        await _app.StartAsync();
        var address = _app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        _http = new HttpClient { BaseAddress = new Uri(address) };
    }

    public async Task DisposeAsync()
    {
        _http.Dispose();
        if (_app is not null)
        {
            await _app.DisposeAsync();
        }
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
    public async Task AGoalComesBackInThePagesShape()
    {
        var made = await Send(HttpMethod.Post, "/api/goals", new { title = "Half marathon", targetDate = "2027-04-15", priority = "high" });
        Assert.Equal("Half marathon", (string?)made["title"]);
        Assert.Equal("2027-04-15", (string?)made["targetDate"]);
        Assert.Equal("high", (string?)made["priority"]);
        Assert.Equal("active", (string?)made["status"]);
        Assert.Empty(made["milestones"]!.AsArray());
        Assert.Empty(made["links"]!.AsArray());

        var list = await Send(HttpMethod.Get, "/api/goals");
        Assert.Single(list["goals"]!.AsArray());
        var review = Assert.Single(list["review"]!.AsArray())!;
        Assert.Equal((long?)made["id"], (long?)review["goalId"]);
        Assert.Equal(0, (int?)review["total"]);
    }

    [Fact]
    public async Task AChangeTouchesOnlyWhatItNames()
    {
        var id = (long)(await Send(HttpMethod.Post, "/api/goals", new { title = "Sail", targetDate = "2027-06-01" }))["id"]!;
        await Send(HttpMethod.Put, $"/api/goals/{id}", new { status = "paused" });

        var changed = await Send(HttpMethod.Put, $"/api/goals/{id}", new { notes = "Lessons at the lake" });
        Assert.Equal(("paused", "2027-06-01", "Lessons at the lake"), ((string?)changed["status"], (string?)changed["targetDate"], (string?)changed["notes"]));

        var cleared = await Send(HttpMethod.Put, $"/api/goals/{id}", new { targetDate = "" });
        Assert.Null(cleared["targetDate"]);
        Assert.Equal("paused", (string?)cleared["status"]);
    }

    [Theory]
    [InlineData("""{"targetDate":"June 1"}""", "isn't a date")]
    [InlineData("""{"status":"someday"}""", "isn't a goal status")]
    [InlineData("""{"priority":"urgent"}""", "isn't a priority")]
    [InlineData("""{"title":"  "}""", "needs a title")]
    public async Task ABadChangeIsRefusedAndSaysWhy(string body, string why)
    {
        var id = (long)(await Send(HttpMethod.Post, "/api/goals", new { title = "Sail" }))["id"]!;
        var response = await _http.PutAsync($"/api/goals/{id}", new StringContent(body, System.Text.Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains(why, (string?)(await response.Content.ReadFromJsonAsync<JsonObject>())!["error"]);
    }

    [Fact]
    public async Task AGoneGoalOrAnotherGoalsMilestoneIsNotFound()
    {
        var a = (long)(await Send(HttpMethod.Post, "/api/goals", new { title = "A" }))["id"]!;
        var b = (long)(await Send(HttpMethod.Post, "/api/goals", new { title = "B" }))["id"]!;
        var withStep = await Send(HttpMethod.Post, $"/api/goals/{a}/milestones", new { title = "Step" });
        var mid = (long)withStep["milestones"]![0]!["id"]!;

        Assert.Equal(HttpStatusCode.NotFound, (await _http.PutAsJsonAsync($"/api/goals/999/milestones/{mid}", new { title = "x" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _http.PostAsJsonAsync($"/api/goals/{b}/milestones/{mid}/status", new { status = "done" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _http.DeleteAsync($"/api/goals/{b}/milestones/{mid}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _http.PutAsJsonAsync("/api/goals/999", new { notes = "x" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _http.DeleteAsync("/api/goals/999")).StatusCode);
    }

    [Fact]
    public async Task MilestonesGoRoundAndADeletedOneComesBackAsItWas()
    {
        var id = (long)(await Send(HttpMethod.Post, "/api/goals", new { title = "Half marathon" }))["id"]!;
        var added = await Send(HttpMethod.Post, $"/api/goals/{id}/milestones", new { title = "10-mile run", due = "2027-01-10" });
        var mid = (long)added["milestones"]![0]!["id"]!;

        var done = await Send(HttpMethod.Post, $"/api/goals/{id}/milestones/{mid}/status", new { status = "done" });
        var m = done["milestones"]![0]!;
        Assert.Equal(("done", "2027-01-10"), ((string?)m["status"], (string?)m["due"]));
        Assert.NotNull(m["completedAt"]);

        var moved = await Send(HttpMethod.Put, $"/api/goals/{id}/milestones/{mid}", new { due = "" });
        Assert.Null(moved["milestones"]![0]!["due"]);

        var gone = await Send(HttpMethod.Delete, $"/api/goals/{id}/milestones/{mid}");
        Assert.Empty(gone["milestones"]!.AsArray());

        // Undo: the same title, date and status, as a new milestone.
        var back = await Send(HttpMethod.Post, $"/api/goals/{id}/milestones", new { title = "10-mile run", due = "2027-01-10", status = "done" });
        Assert.Equal("done", (string?)back["milestones"]![0]!["status"]);
    }

    [Fact]
    public async Task OnlyARealItemCanBeLinked()
    {
        var id = (long)(await Send(HttpMethod.Post, "/api/goals", new { title = "Half marathon" }))["id"]!;
        var refused = await _http.PostAsJsonAsync($"/api/goals/{id}/links", new { gid = "trip:t20270502", label = "Lisbon" });
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);

        var linked = await Send(HttpMethod.Post, $"/api/goals/{id}/links", new { gid = "personal:booking:7", label = "Race hotel" });
        var link = Assert.Single(linked["links"]!.AsArray())!;
        Assert.Equal(("personal:booking:7", "Race hotel"), ((string?)link["targetGid"], (string?)link["label"]));

        var unlinked = await Send(HttpMethod.Delete, $"/api/goals/{id}/links/{(long)link["id"]!}");
        Assert.Empty(unlinked["links"]!.AsArray());
        Assert.Equal(HttpStatusCode.NotFound, (await _http.DeleteAsync($"/api/goals/{id}/links/{(long)link["id"]!}")).StatusCode);
    }

    [Fact]
    public async Task TheReviewIsOnlyForActiveGoalsAndAStatusMustBeReal()
    {
        var id = (long)(await Send(HttpMethod.Post, "/api/goals", new { title = "Spanish" }))["id"]!;
        await Send(HttpMethod.Put, $"/api/goals/{id}", new { status = "paused" });

        var paused = await Send(HttpMethod.Get, "/api/goals?status=paused");
        Assert.Single(paused["goals"]!.AsArray());
        Assert.Empty(paused["review"]!.AsArray());
        Assert.Equal(HttpStatusCode.BadRequest, (await _http.GetAsync("/api/goals?status=someday")).StatusCode);
    }

    [Fact]
    public async Task TheLifeProfileMarksWhatsYoursAndGivesItBack()
    {
        var empty = await Send(HttpMethod.Get, "/api/life-profile");
        Assert.StartsWith("0001-01-01", (string?)empty["updated"]);
        Assert.Null(empty["refreshed"]);
        Assert.Empty(empty["userEditedFields"]!.AsArray());

        var mine = await Send(HttpMethod.Put, "/api/life-profile", new { currentLoad = "Busy month" });
        Assert.Equal(["currentLoad"], mine["userEditedFields"]!.AsArray().Select(f => (string?)f));

        var given = await Send(HttpMethod.Put, "/api/life-profile", new { release = new[] { "currentLoad" } });
        Assert.Empty(given["userEditedFields"]!.AsArray());
        Assert.Equal("Busy month", (string?)given["currentLoad"]);

        var refused = await _http.PutAsJsonAsync("/api/life-profile", new { release = new[] { "mood" } });
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
    }

    [Fact]
    public async Task ItemsAreFoundByTheirWordsAcrossWorkspacesWithRealIds()
    {
        var picture = _app!.Services.GetRequiredService<PictureStore>();
        Assert.True(picture.Apply("personal", new HashSet<string> { "personal" }, 1,
        [
            new PictureRecord(ItemId.Of("personal", RecordKinds.Loop, 42), new JsonObject { ["status"] = "open" },
                new JsonObject { ["what"] = "Book the race hotel", ["person"] = "me" }, Label.Of("personal"), null),
            new PictureRecord(ItemId.Of("personal", RecordKinds.Loop, 43), new JsonObject { ["status"] = "done" },
                new JsonObject { ["what"] = "Race bib pickup", ["person"] = "" }, Label.Of("personal"), null),
            new PictureRecord(ItemId.Of("personal", RecordKinds.Note, 9), new JsonObject(),
                new JsonObject { ["title"] = "Training plan", ["summary"] = "Twelve weeks to race day" }, Label.Of("personal"), null),
            new PictureRecord(ItemId.Of("personal", RecordKinds.Loop, 44), new JsonObject { ["status"] = "open" }, null, Label.None, null),
        ], DateTimeOffset.Now));

        var race = (await Send(HttpMethod.Get, "/api/items/search?q=race"))["items"]!.AsArray();
        Assert.Equal(["personal:loop:42", "personal:note:9", "personal:loop:43"], race.Select(i => (string?)i!["gid"]));
        Assert.Equal(("loop", "personal", "Book the race hotel", "me", true),
            ((string?)race[0]!["kind"], (string?)race[0]!["owner"], (string?)race[0]!["title"], (string?)race[0]!["sub"], (bool?)race[0]!["open"]));

        var notes = (await Send(HttpMethod.Get, "/api/items/search?q=RACE%20day&kinds=note"))["items"]!.AsArray();
        Assert.Equal("personal:note:9", (string?)Assert.Single(notes)!["gid"]);
        Assert.Equal(HttpStatusCode.BadRequest, (await _http.GetAsync("/api/items/search?kinds=widget")).StatusCode);
    }

    [Fact]
    public void EachKindShowsItsOwnWords()
    {
        static FoundItem? Shown(string kind, JsonObject structure, JsonObject content) =>
            ItemSearch.Describe(new PictureRecord(ItemId.Of("personal", kind, 1), structure, content, Label.Of("personal"), null));

        var stay = Shown(RecordKinds.Booking, new JsonObject { ["status"] = "confirmed", ["start"] = "2099-05-02", ["end"] = "2099-05-09" },
            new JsonObject { ["title"] = "Race hotel", ["provider"] = "Harbor Inn" })!;
        Assert.Equal(("Race hotel", "Harbor Inn · 2099-05-02", true), (stay.Title, stay.Sub, stay.Open));
        Assert.False(Shown(RecordKinds.Booking, new JsonObject { ["status"] = "cancelled", ["start"] = "2099-05-02" }, new JsonObject { ["title"] = "Race hotel" })!.Open);
        Assert.False(Shown(RecordKinds.Booking, new JsonObject { ["start"] = "2020-05-02" }, new JsonObject { ["title"] = "Old trip" })!.Open);

        Assert.Null(Shown(RecordKinds.Booking, new JsonObject { ["status"] = "removed" }, new JsonObject { ["title"] = "Not mine" }));

        var shoes = Shown(RecordKinds.Package, new JsonObject { ["status"] = "inTransit", ["delivered"] = null },
            new JsonObject { ["items"] = "", ["store"] = "Trail Shop", ["carrier"] = "ups", ["tracking"] = "1Z" })!;
        Assert.Equal(("Trail Shop", "ups · inTransit", true), (shoes.Title, shoes.Sub, shoes.Open));
        Assert.Equal("Robin Ellis", Shown(RecordKinds.Person, new JsonObject(), new JsonObject { ["name"] = "Robin Ellis" })?.Title);
    }

    private async Task<JsonObject> Send(HttpMethod method, string path, object? body = null)
    {
        using var request = new HttpRequestMessage(method, path) { Content = body is null ? null : JsonContent.Create(body) };
        using var response = await _http.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{method} {path}: {(int)response.StatusCode} {text}");
        return JsonNode.Parse(text)!.AsObject();
    }

    private sealed class Directory_(List<LinkedCompartment> linked) : ICompartmentDirectory
    {
        IEnumerable<LinkedCompartment> ICompartmentDirectory.Linked() => linked;
    }

    private sealed class NoHttp : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }
}
