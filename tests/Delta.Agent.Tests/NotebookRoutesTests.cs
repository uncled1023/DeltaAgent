using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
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
/// Learning UI stage D: the Notebook's desks, and who people are related to and how they communicate, as the user says it and
/// as Delta reads it from their messages (a stubbed model); over HTTP on a loopback server, in a workspace's process.
/// </summary>
public sealed class NotebookRoutesTests : IAsyncLifetime
{
    private const string Brief = "Look at what's due in the next two weeks and say what doesn't fit, in one plain sentence each.";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "delta-notebook-routes-" + Guid.NewGuid().ToString("N"));
    private readonly DeltaOptions _options;
    private readonly Model _model = new();
    private readonly People _people;
    private readonly SpecialistNotes _notes;
    private readonly Suggestions _suggestions;
    private readonly WebApplication _app;
    private HttpClient _http = null!;

    public NotebookRoutesTests()
    {
        Directory.CreateDirectory(_dir);
        _options = new DeltaOptions
        {
            DataDirectory = _dir, Engine = true, LoopExtractionProvider = "ollama", Desks = ["finance"],
            You = new You { Name = "Jordan", TimeZone = "America/Denver" },
        };
        var contacts = new Contacts(_options, NullLogger<Contacts>.Instance);
        contacts.Upload([
            new UploadedContact("1", "Jordan Ellis", null, null, [new UploadedRelation("Robin Ellis", "spouse")], null, null, null, null, null, true),
            new UploadedContact("2", "Robin Ellis", null, null, null, null, ["+15550001111"], null, null, null, false),
            new UploadedContact("3", "Paige Ellis", null, null, null, null, ["+15550002222"], null, null, null, false),
            new UploadedContact("4", "Milo Ellis", null, null, null, null, null, null, null, null, false),
        ]);
        var gate = new ModelGate(_options, Owners.For(_options), [], NullLogger<ModelGate>.Instance);
        var quarantine = new Quarantine(_options, _model, new ModelSelection(_options, new Secrets(_options), _model, NullLogger<ModelSelection>.Instance),
            new Store(_options), gate, NullLogger<Quarantine>.Instance);
        _people = new People(_options, contacts, quarantine, new Patterns(_options, new Activity(_options)), new Loops(_options, NullLogger<Loops>.Instance),
            NullLogger<People>.Instance);
        _notes = new SpecialistNotes(_options);
        var tuning = new Tuning(_options);
        _suggestions = new Suggestions(_options, new ThreadStore(_options), new Feedback(_options, NullLogger<Feedback>.Instance), tuning, new Routines(_options),
            specialistNotes: _notes);
        var insights = new Insights(_options, new Feedback(_options, NullLogger<Feedback>.Instance));
        var specialists = new Specialists(_options, null!, quarantine, insights, _notes, NullLogger<Specialists>.Instance);

        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        builder.Services.AddSingleton(_options);
        builder.Services.AddSingleton(_people);
        builder.Services.AddSingleton(_notes);
        builder.Services.AddSingleton(_suggestions);
        builder.Services.AddSingleton(tuning);
        builder.Services.AddSingleton(specialists);
        builder.Services.AddSingleton(new SpecialistTuner(_options, specialists, _notes, insights, _suggestions, quarantine, tuning, NullLogger<SpecialistTuner>.Instance));
        _app = builder.Build();
        var api = _app.MapGroup("/api");
        PeopleApi.Map(api);
        DesksApi.Map(api);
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

    // ---- who they're related to --------------------------------------------------------------------------------

    [Fact]
    public async Task ARelationTheUserSaysIsKeptAndReadsFromBothSides()
    {
        var made = await Send(HttpMethod.Post, "/api/people/relations", new { person = "Milo", relation = "child of", other = "Paige" });
        Assert.Equal(("Milo Ellis", "childOf", "Paige Ellis", "kept"), ((string?)made["personA"], (string?)made["relation"], (string?)made["personB"], (string?)made["status"]));

        var paige = Assert.Single((await Send(HttpMethod.Get, "/api/people/Paige%20Ellis/relations"))["relations"]!.AsArray())!;
        Assert.Equal("parent of Milo Ellis", (string?)paige["text"]);
        // The same one, said the other way round.
        var again = await Send(HttpMethod.Post, "/api/people/relations", new { person = "Paige", relation = "Parent of", other = "Milo Ellis" });
        Assert.Equal((long?)made["id"], (long?)again["id"]);
        Assert.Contains(_people.Everyone(), p => p is { Person: "Paige Ellis", Pending: 0 });

        Assert.Equal(HttpStatusCode.OK, await Status(HttpMethod.Delete, $"/api/people/relations/{made["id"]}"));
        Assert.Empty(_people.RelationsOf("Paige Ellis", includePending: true));
        Assert.Equal(HttpStatusCode.NotFound, await Status(HttpMethod.Delete, $"/api/people/relations/{made["id"]}"));
        // Said again, it's back.
        Assert.Equal("kept", (string?)(await Send(HttpMethod.Post, "/api/people/relations", new { person = "Milo", relation = "childOf", other = "Paige" }))["status"]);

        Assert.Equal(HttpStatusCode.BadRequest, await Status(HttpMethod.Post, "/api/people/relations", new { person = "Milo", relation = "child of", other = "milo ellis" }));
        Assert.Equal(HttpStatusCode.BadRequest, await Status(HttpMethod.Post, "/api/people/relations", new { person = "Milo", relation = " ", other = "Paige" }));
    }

    [Fact]
    public async Task AStatedRelationWaitsForAnAnswerAndATurnedDownOneStaysGone()
    {
        _model.Says(relations:
        [
            ("siblingOf", "my sister Robin", "Paige: \"my sister Robin is coming\""),
            ("friendOf", "Jordan", "the user themself"),
            ("friendOf", "my boss", "no name"),
        ]);
        Texts("Paige Ellis");
        await _people.RunAsync(12, CancellationToken.None);
        Assert.Contains("only when the messages state it in so many words", _model.Asked);

        var waiting = Assert.Single(_people.RelationViews("Paige Ellis"));
        Assert.Equal(("sibling of Robin Ellis", PersonRelationStatus.Pending, "Paige: \"my sister Robin is coming\"", PersonNoteSource.Texts),
            (waiting.Text, waiting.Status, waiting.Why, waiting.Source));
        Assert.Empty(_people.RelationsOf("Paige Ellis"));  // not used until it's kept
        Assert.Equal(1, _people.Everyone().Sum(p => p.Pending));

        Assert.Equal(HttpStatusCode.OK, await Status(HttpMethod.Post, $"/api/people/relations/{waiting.Id}/decide", new { answer = "turnDown" }));
        Assert.Equal(HttpStatusCode.NotFound, await Status(HttpMethod.Post, $"/api/people/relations/{waiting.Id}/decide", new { answer = "keep" }));
        Assert.Equal(HttpStatusCode.BadRequest, await Status(HttpMethod.Post, $"/api/people/relations/{waiting.Id}/decide", new { answer = "perhaps" }));

        // Read again (also from Robin's side): not proposed again.
        Assert.Null(_people.AddRelation("Robin Ellis", "siblingOf", "Paige Ellis", PersonNoteSource.Email) is { Status: PersonRelationStatus.Pending } p ? p : null);
        Texts("Paige Ellis");
        await _people.RunAsync(12, CancellationToken.None);
        Assert.Empty(_people.RelationsOf("Paige Ellis", includePending: true));
        Assert.Contains("Paige Ellis: sibling of Robin Ellis", _model.Asked);  // and the model is told
    }

    [Fact]
    public async Task WhoWasReadUnderAnOlderVersionIsReadAgainOnce()
    {
        Texts("Paige Ellis");
        await _people.RunAsync(12, CancellationToken.None);
        Assert.Empty(_people.NewExchanges());

        using (var db = EngineDb.Open(_options))
        {
            db.PersonReads.Single().Version = 0;
            db.SaveChanges();
        }
        Assert.Equal(3, Assert.Single(_people.NewExchanges()).Texts.Count);
        await _people.RunAsync(12, CancellationToken.None);
        Assert.Empty(_people.NewExchanges());
    }

    // ---- how they communicate -----------------------------------------------------------------------------------

    [Fact]
    public async Task WhatTheUserWroteOfAStyleSurvivesWhatDeltaNotices()
    {
        var empty = await Send(HttpMethod.Get, "/api/people/Paige%20Ellis/style");
        Assert.Equal(("", 0), ((string?)empty["warmth"], empty["userEdited"]!.AsArray().Count));

        await Send(HttpMethod.Put, "/api/people/Paige%20Ellis/style", new { warmth = "dry humor" });
        _model.Says(style: new() { ["warmth"] = "warm and casual", ["preferredChannel"] = "text", ["workingHabits"] = "none" });
        Texts("Paige Ellis");
        await _people.RunAsync(12, CancellationToken.None);

        var style = await Send(HttpMethod.Get, "/api/people/paige/style");
        Assert.Equal(("dry humor", "text", ""), ((string?)style["warmth"], (string?)style["preferredChannel"], (string?)style["workingHabits"]));
        Assert.Equal(["warmth"], style["userEdited"]!.AsArray().Select(x => (string?)x));

        // Given back: its text stays until Delta notices something.
        var released = await Send(HttpMethod.Put, "/api/people/Paige%20Ellis/style", new { release = new[] { "warmth" } });
        Assert.Equal(("dry humor", 0), ((string?)released["warmth"], released["userEdited"]!.AsArray().Count));
        Texts("Paige Ellis");
        await _people.RunAsync(12, CancellationToken.None);
        Assert.Equal("warm and casual", _people.StyleView("Paige Ellis").Warmth);

        // What the messages don't show leaves what was noted; the same again writes nothing.
        var at = _people.StyleView("Paige Ellis").Updated;
        _model.Says(style: new() { ["warmth"] = "", ["preferredChannel"] = "text" });
        Texts("Paige Ellis");
        await _people.RunAsync(12, CancellationToken.None);
        Assert.Equal(("warm and casual", at), (_people.StyleView("Paige Ellis").Warmth, _people.StyleView("Paige Ellis").Updated));

        Assert.Equal(HttpStatusCode.BadRequest, await Status(HttpMethod.Put, "/api/people/Paige%20Ellis/style", new { release = new[] { "shoeSize" } }));
    }

    // ---- desks --------------------------------------------------------------------------------------------------

    [Fact]
    public async Task ADeskShowsItsBriefItsNotesAndTheChangeWaiting()
    {
        var kept = _notes.Add("finance", "The annual pass is paid.", said: "we already paid the pass");
        var old = _notes.Add("finance", "Skip the March trip.");
        _notes.Retire(old.Id);
        var id = _suggestions.AddSpecialistBrief("finance", Brief, "Shorter, and only what's due.", "Based on 2 notes.", [kept.Id]);

        var all = (await Send(HttpMethod.Get, "/api/specialists"))["desks"]!.AsArray();
        Assert.DoesNotContain(all, d => (string?)d!["name"] == "review");  // Delta's, across every workspace
        Assert.False((bool?)all.Single(d => (string?)d!["name"] == "travel")!["on"]);
        var desk = all.Single(d => (string?)d!["name"] == "finance")!;
        Assert.Equal((true, false, false), ((bool?)desk["on"], (bool?)desk["changed"], (bool?)desk["canUndo"]));
        Assert.True(((string?)desk["brief"])!.Length > 80);
        Assert.Equal((id, Brief, kept.Id), ((long?)desk["proposal"]!["id"], (string?)desk["proposal"]!["brief"], (long?)desk["proposal"]!["absorbs"]![0]));
        Assert.Equal([(kept.Id, true), (old.Id, false)], desk["notes"]!.AsArray().Select(n => ((long)n!["id"]!, (bool)n["active"]!)));
        Assert.Equal("we already paid the pass", (string?)desk["notes"]![0]!["said"]);
    }

    [Fact]
    public async Task KeepingADraftedBriefTakesItAsDraftedAndUndoBringsItsNotesBack()
    {
        var note = _notes.Add("finance", "The annual pass is paid.");
        var id = _suggestions.AddSpecialistBrief("finance", Brief, "Shorter, and only what's due.", "Based on a note.", [note.Id])!.Value;
        // An app from before sends the summary, reworded: that's no brief.
        Assert.True(_suggestions.Decide(id, true, new string('x', 200), "app").Found);
        var desk = await Desk();
        Assert.Equal((Brief, true, true), ((string?)desk["brief"], (bool?)desk["changed"], (bool?)desk["canUndo"]));
        Assert.Empty(_notes.For("finance"));

        await Send(HttpMethod.Post, "/api/specialists/finance/undo");
        desk = await Desk();
        Assert.Equal((false, false), ((bool?)desk["changed"], (bool?)desk["canUndo"]));
        Assert.Equal(note.Id, Assert.Single(_notes.For("finance")).Id);
        Assert.Equal(HttpStatusCode.NotFound, await Status(HttpMethod.Post, "/api/specialists/finance/undo"));
        Assert.Equal(HttpStatusCode.NotFound, await Status(HttpMethod.Post, $"/api/specialists/proposals/{id}", new { keep = true }));
    }

    /// <summary>What the user told a desk is in its brief or counts by itself, whichever way the brief goes back.</summary>
    [Fact]
    public async Task ANoteTakenIntoABriefIsNeverLostWithIt()
    {
        var note = _notes.Add("finance", "The annual pass is paid.");
        var aside = _notes.Add("finance", "Skip the March trip.");
        _notes.Retire(aside.Id);  // by the user: it stays that way
        bool Counts() => _notes.For("finance").Any(n => n.Id == note.Id);
        async Task Keep()
        {
            var id = _suggestions.AddSpecialistBrief("finance", Brief, "Shorter.", "Based on notes.", [note.Id, aside.Id], quietDays: 0)!.Value;
            Assert.Equal(HttpStatusCode.OK, await Status(HttpMethod.Post, $"/api/specialists/proposals/{id}", new { keep = true }));
            Assert.False(Counts());
        }
        await Keep();

        // The one it came with, then back again (also with a change by hand between).
        await Send(HttpMethod.Put, "/api/specialists/finance/brief", new { brief = Brief + " Then stop." });
        await Send(HttpMethod.Delete, "/api/specialists/finance/brief");
        Assert.True(Counts());
        await Send(HttpMethod.Post, "/api/specialists/finance/undo");
        Assert.False(Counts());
        await Send(HttpMethod.Post, "/api/specialists/finance/undo");
        await Send(HttpMethod.Post, "/api/specialists/finance/undo");
        Assert.Equal((false, true), ((bool?)(await Desk())["changed"], Counts()));

        // From History: undone, and the undo undone.
        await Keep();
        using var services = new ServiceCollection().AddSingleton<IChangeReverter>(new DeskBriefReverter(_options)).BuildServiceProvider();
        var log = new ChangeLog(_options, new Feedback(_options, NullLogger<Feedback>.Instance), NullLogger<ChangeLog>.Instance, services);
        long Newest() => log.List(new ChangeQuery("deskBrief", "finance")).SelectMany(g => g.Changes).Max(c => c.Id);
        var kept = Newest();
        Assert.True(log.Revert(kept).Ok);
        Assert.Equal((false, true), ((bool?)(await Desk())["changed"], Counts()));
        Assert.True(log.List(new ChangeQuery("deskBrief", "finance")).SelectMany(g => g.Changes).Single(c => c.Id == kept).Undone);
        Assert.True(log.Revert(Newest()).Ok);
        Assert.Equal((Brief, false), ((string?)(await Desk())["brief"], Counts()));
        Assert.All(log.List(new ChangeQuery("deskBrief", "finance")).SelectMany(g => g.Changes), c => Assert.Equal("Brief", Assert.Single(c.Fields).Field, ignoreCase: true));
        Assert.DoesNotContain(_notes.For("finance"), n => n.Id == aside.Id);
    }

    [Fact]
    public async Task ADraftedBriefTurnedDownChangesNothing()
    {
        var note = _notes.Add("finance", "The annual pass is paid.");
        var id = _suggestions.AddSpecialistBrief("finance", Brief, "Shorter.", "Based on a note.", [note.Id])!.Value;
        Assert.Equal(HttpStatusCode.OK, await Status(HttpMethod.Post, $"/api/specialists/proposals/{id}", new { keep = false }));
        var desk = await Desk();
        Assert.Equal((false, false, true), ((bool?)desk["changed"], (bool?)desk["canUndo"], desk["proposal"] is null));
        Assert.Single(_notes.For("finance"));
    }

    /// <summary>A desk of the user's own, in a file called something else, by a name with a space: changed where it is.</summary>
    [Fact]
    public async Task ADeskAddedByHandIsChangedInItsOwnFile()
    {
        var file = Path.Combine(_options.DataPath("specialists"), "zz.md");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var written = $"---\nname: home budget\nkind: finance\n---\n{Brief}\n";
        File.WriteAllText(file, written);
        Assert.Equal(HttpStatusCode.OK, await Status(HttpMethod.Put, "/api/specialists/home%20budget/brief", new { brief = Brief + " Then stop." }));
        Assert.Equal(Brief + " Then stop.", SpecialistDefinition.Load(_options).Single(d => d.Name == "home budget").Brief);
        Assert.Equal([file], Directory.GetFiles(Path.GetDirectoryName(file)!, "*.md"));
        await Send(HttpMethod.Post, "/api/specialists/home%20budget/undo");
        Assert.Equal(written, File.ReadAllText(file));
    }

    [Fact]
    public async Task ABriefWrittenByHandKeepsTheOneBefore()
    {
        var builtIn = (string?)(await Desk())["brief"];
        await Send(HttpMethod.Put, "/api/specialists/finance/brief", new { brief = Brief + "\r\n" });
        Assert.Equal(Brief, SpecialistDefinition.Load(_options).Single(d => d.Name == "finance").Brief);
        var file = SpecialistTuner.Written(_options, "finance");
        await Send(HttpMethod.Put, "/api/specialists/finance/brief", new { brief = Brief });  // the same: nothing to undo twice
        Assert.Equal(file, SpecialistTuner.Written(_options, "finance"));

        await Send(HttpMethod.Put, "/api/specialists/finance/brief", new { brief = Brief + " Then stop." });
        await Send(HttpMethod.Post, "/api/specialists/finance/undo");
        Assert.Equal(Brief, (string?)(await Desk())["brief"]);

        await Send(HttpMethod.Delete, "/api/specialists/finance/brief");
        Assert.Equal((builtIn, false, true), ((string?)(await Desk())["brief"], (bool?)(await Desk())["changed"], (bool?)(await Desk())["canUndo"]));
        await Send(HttpMethod.Post, "/api/specialists/finance/undo");
        Assert.Equal(Brief, (string?)(await Desk())["brief"]);

        Assert.Equal(HttpStatusCode.BadRequest, await Status(HttpMethod.Put, "/api/specialists/finance/brief", new { brief = "Be brief." }));
        Assert.Equal(HttpStatusCode.NotFound, await Status(HttpMethod.Put, "/api/specialists/review/brief", new { brief = Brief }));
        Assert.Equal(HttpStatusCode.NotFound, await Status(HttpMethod.Put, "/api/specialists/nosuch/brief", new { brief = Brief }));
    }

    [Fact]
    public async Task WhatADeskWasToldIsSetAsideBroughtBackAndRemoved()
    {
        var note = _notes.Add("finance", "The annual pass is paid.");
        await Send(HttpMethod.Post, $"/api/specialists/notes/{note.Id}/retire");
        Assert.Empty(_notes.For("finance"));
        await Send(HttpMethod.Post, $"/api/specialists/notes/{note.Id}/restore");
        Assert.Single(_notes.For("finance"));
        await Send(HttpMethod.Delete, $"/api/specialists/notes/{note.Id}");
        Assert.Empty((await Desk())["notes"]!.AsArray());
        Assert.Equal(HttpStatusCode.NotFound, await Status(HttpMethod.Post, $"/api/specialists/notes/{note.Id}/restore"));
    }

    [Fact]
    public async Task TuningADeskWithNothingToGoOnSaysSo()
    {
        var report = (await Send(HttpMethod.Post, "/api/specialists/tune?desk=finance"))["report"]!.AsArray();
        Assert.Contains("nothing to go on yet", (string?)Assert.Single(report));
        Assert.Equal(HttpStatusCode.NotFound, await Status(HttpMethod.Post, "/api/specialists/tune?desk=travel"));  // not on here
    }

    // ---- helpers ------------------------------------------------------------------------------------------------

    private async Task<JsonNode> Desk() => (await Send(HttpMethod.Get, "/api/specialists"))["desks"]!.AsArray().Single(d => (string?)d!["name"] == "finance")!;

    private int _sent;

    /// <summary>Three new texts from someone (enough to be read).</summary>
    private void Texts(string person)
    {
        using var db = EngineDb.Open(_options);
        for (var i = 0; i < 3; i++)
        {
            var at = DateTimeOffset.Now.AddHours(-2).AddMinutes(_sent++);
            db.Texts.Add(new StoredText
            {
                App = "sms", Conversation = person, Sender = person, FromMe = false, Body = $"message {i}", Time = at, Kind = TextKind.Text,
                Hash = Guid.NewGuid().ToString("N"), Processed = true, Received = at, ThreadKey = $"p:{person.ToLowerInvariant()}",
            });
        }
        db.SaveChanges();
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

    /// <summary>The local model that reads messages: it answers what the test says, and keeps what it was asked.</summary>
    private sealed class Model : IHttpClientFactory
    {
        private string _answer = "";

        public string Asked { get; private set; } = "";

        public Model() => Says();

        public void Says(List<(string Relation, string Other, string Why)>? relations = null, JsonObject? style = null) =>
            _answer = new JsonObject
            {
                ["facts"] = new JsonArray(), ["now"] = new JsonArray(), ["asked"] = new JsonArray(),
                ["relations"] = new JsonArray([.. (relations ?? []).Select(r => (JsonNode)new JsonObject { ["relation"] = r.Relation, ["other"] = r.Other, ["why"] = r.Why })]),
                ["style"] = style ?? new JsonObject(),
            }.ToJsonString();

        public HttpClient CreateClient(string name) => new(new Handler(this)) { BaseAddress = new Uri("http://model.test/") };

        private sealed class Handler(Model model) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var sent = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!;
                model.Asked = string.Join("\n", sent["messages"]!.AsArray().Select(m => (string?)m!["content"]));
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(new { message = new { content = model._answer } })),
                };
            }
        }
    }
}
