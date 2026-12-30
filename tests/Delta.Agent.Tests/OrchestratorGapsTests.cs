using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Delta.Agent;
using Delta.Agent.Compartments;
using Delta.Agent.Picture;
using Delta.Workspaces;
using Delta.Workspaces.Spoke;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Delta.Agent.Tests;

/// <summary>
/// What Delta without an engine still does through its workspaces (docs/orchestrator-build.md, H, 2026-12-15): calendars
/// shared with the user and the birthdays calendar from the picture, no service credential of its own, routes with traffic
/// from a workspace's key, local models that stop answering, a workspace's "Talking with" notification with its buttons,
/// a call's reminders from every workspace, offline list changes to the workspace that has the list, and a recording named
/// for the user's own meeting.
/// </summary>
public sealed class OrchestratorGapsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "delta-gaps-" + Guid.NewGuid().ToString("N"));

    public OrchestratorGapsTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_dir, true);
        }
        catch (IOException)
        {
        }
    }

    private string Folder(string name)
    {
        var path = Path.Combine(_dir, name);
        Directory.CreateDirectory(path);
        return path;
    }

    private sealed class Linked(params LinkedCompartment[] linked) : ICompartmentDirectory
    {
        IEnumerable<LinkedCompartment> ICompartmentDirectory.Linked() => linked;
    }

    /// <summary>Delta without an engine, Personal Open and HGC Sealed, and its picture.</summary>
    private (DeltaOptions Options, PictureStore Picture, Owners Owners) Delta()
    {
        var options = new DeltaOptions
        {
            DataDirectory = Folder("delta"), Engine = false, DefaultWorkspace = "personal",
            HomeAssistantUrl = "http://127.0.0.1:9", You = new You { TimeZone = TimeZoneInfo.Local.Id },
        };
        var owners = new Owners(options);
        var gate = new ModelGate(options, owners, [new Linked(new LinkedCompartment("personal", Open: true), new LinkedCompartment("hgc", Open: false))],
            NullLogger<ModelGate>.Instance);
        return (options, new PictureStore(options, gate, NullLogger<PictureStore>.Instance), owners);
    }

    /// <summary>Home Assistant's calendars, as a workspace reads them: Robin's and the birthdays calendar.</summary>
    private sealed class Calendars(DateTime day) : HttpMessageHandler
    {
        public int Asked { get; private set; }

        private static string At(DateTime local) => new DateTimeOffset(local).ToString("yyyy-MM-ddTHH:mm:sszzz");

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Asked++;
            var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!;
            var response = new JsonObject();
            foreach (var entity in (body["entity_id"] as JsonArray ?? []).Select(e => (string?)e))
            {
                var events = entity switch
                {
                    "calendar.robin" => new JsonArray(new JsonObject { ["summary"] = "Study group", ["start"] = At(day.AddHours(19)), ["end"] = At(day.AddHours(21)) }),
                    "calendar.birthdays" => new JsonArray(
                        new JsonObject { ["summary"] = "Pat's birthday", ["start"] = day.ToString("yyyy-MM-dd"), ["end"] = day.AddDays(1).ToString("yyyy-MM-dd") },
                        new JsonObject { ["summary"] = "Happy birthday!", ["start"] = DateTime.Today.ToString("yyyy-MM-dd"), ["end"] = DateTime.Today.AddDays(1).ToString("yyyy-MM-dd") }),
                    _ => new JsonArray(),
                };
                response[entity!] = new JsonObject { ["events"] = events };
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(new JsonObject { ["service_response"] = response }.ToJsonString(), Encoding.UTF8, "application/json"),
            };
        }
    }

    /// <summary>A workspace's engine reading Robin's calendar and the birthdays calendar from its own Home Assistant.</summary>
    private (SharedEventProjector Projector, Calendars House) Workspace(string name, string pictureOut, DateTime day)
    {
        var options = new DeltaOptions
        {
            DataDirectory = Folder(name), Compartment = name, PictureOut = pictureOut, HomeAssistantUrl = "http://127.0.0.1:9",
            SharedCalendars = new() { ["Robin"] = ["calendar.robin"] }, BirthdayCalendars = ["calendar.birthdays"], You = new You { TimeZone = TimeZoneInfo.Local.Id },
        };
        File.WriteAllText(options.DataPath("ha-token.txt"), "test");
        var house = new Calendars(day);
        var calendar = new CalendarReader(new HomeAssistant(new HttpClient(house), options, new Secrets(options)), options);
        return (new SharedEventProjector(options, new Owners(options), calendar, new RecordShape(options)), house);
    }

    [Fact]
    public async Task CalendarsSharedWithTheUserAndBirthdaysComeFromTheWorkspacesThatReadThem()
    {
        var day = DateTime.Today.AddDays(2);
        var (personal, house) = Workspace("personal", "full", day);
        var records = (await personal.ProjectAsync(CancellationToken.None))!;
        Assert.True(house.Asked > 0);
        Assert.Contains(records, r => r.Id.ToString() == "personal:shared:calendar-robin" && (string?)r.Content?["whose"] == "Robin");
        Assert.Contains(records, r => (string?)r.Structure["kind"] == "event" && (string?)r.Content?["title"] == "Study group");
        Assert.Contains(records, r => (string?)r.Structure["kind"] == "birthday" && (string?)r.Content?["title"] == "Pat's birthday");
        // A Sealed one's go as structure only: Delta can't say whose they are.
        var (hgc, _) = Workspace("hgc", "structure", day);
        var sealedRecords = (await hgc.ProjectAsync(CancellationToken.None))!;
        Assert.NotEmpty(sealedRecords);
        Assert.All(sealedRecords, r => Assert.Null(r.Content));

        // Delta, with no engine and no Home Assistant token: every feature reads them from its picture.
        var (options, picture, owners) = Delta();
        Assert.True(picture.Apply("personal", new HashSet<string> { "personal" }, 1, records, DateTimeOffset.Now));
        Assert.True(picture.Apply("hgc", new HashSet<string> { "hgc" }, 1, sealedRecords, DateTimeOffset.Now));
        var reader = new CalendarReader(null!, options, new Others(options, picture, owners));
        Assert.Equal(["Robin"], reader.SharedNames);
        Assert.Equal("Robin", reader.Whose("Robin Vale"));
        var theirs = await reader.TheirEventsAsync("robin", day, day.AddDays(1), CancellationToken.None);
        var study = Assert.Single(theirs);
        Assert.Equal(("Study group", day.AddHours(19)), (study.Title, study.Start));
        var birthdays = await reader.BirthdayEventsAsync(DateTime.Today, DateTime.Today.AddDays(7), CancellationToken.None);
        Assert.Contains(birthdays, e => e.Title == "Pat's birthday" && e.AllDay && e.Start == day);
        Assert.Contains(birthdays, e => e.Title == "Happy birthday!" && e.Start == DateTime.Today);
        Assert.True(reader.HasBirthdays);
        // Its own settings naming a shared calendar mean nothing without an engine: there's no token to read it with.
        options.SharedCalendars["the council"] = ["calendar.council"];
        Assert.Equal(["Robin"], reader.SharedNames);
    }

    [Fact]
    public void DeltaWithoutAnEngineReadsNoServicesCredentialsOnlyItsModelKey()
    {
        var options = new DeltaOptions { DataDirectory = Folder("delta"), Engine = false };
        foreach (var file in new[] { options.AnthropicKeyFile, options.HomeAssistantTokenFile, options.GoogleMapsKeyFile, "gmail-app-password.txt" })
        {
            File.WriteAllText(options.DataPath(file), "left from before the move");
        }
        File.WriteAllText(options.DataPath("ups-api.json"), """{"clientId":"a","clientSecret":"b"}""");
        Assert.NotNull(options.ReadSecret(options.AnthropicKeyFile));
        Assert.Null(options.ReadSecret(options.HomeAssistantTokenFile));
        Assert.Null(options.ReadSecret(options.GoogleMapsKeyFile));
        Assert.Null(options.ReadSecret("gmail-app-password.txt"));
        Assert.Null(new Secrets(options).HomeAssistantToken);
        Assert.False(new LiveRoutes(options, null!, new NoNetwork(), NullLogger<LiveRoutes>.Instance).HasTraffic);
        Assert.Empty(new CarrierTracking(options, null!, null!, new NoNetwork(), NullLogger<CarrierTracking>.Instance).Configured());
        // With an engine (and in a workspace, from its own store) they're read as ever.
        options.Engine = true;
        Assert.Equal("left from before the move", options.ReadSecret(options.HomeAssistantTokenFile));
        Assert.True(new LiveRoutes(options, null!, new NoNetwork(), NullLogger<LiveRoutes>.Instance).HasTraffic);
    }

    [Fact]
    public async Task TheRouteCallAnswersOnlyFromAWorkspacesOwnKey()
    {
        var options = new DeltaOptions { DataDirectory = Folder("board") };
        var none = new LiveRoutes(options, null!, new NoNetwork(), NullLogger<LiveRoutes>.Instance);
        var input = new JsonObject
        {
            ["mode"] = "drive", ["from"] = new JsonObject { ["lat"] = 39.8, ["lon"] = -89.6 }, ["to"] = new JsonObject { ["lat"] = 39.6, ["lon"] = -104.9 },
            ["at"] = DateTimeOffset.Now.ToString("o"),
        };
        var (result, problem) = await none.AnswerAsync(input, CancellationToken.None);
        Assert.Null(result);
        Assert.Contains("no Google Maps key", problem);

        File.WriteAllText(options.DataPath(options.GoogleMapsKeyFile), "key");
        var keyed = new LiveRoutes(options, null!, new NoNetwork(), NullLogger<LiveRoutes>.Instance);
        (result, problem) = await keyed.AnswerAsync(new JsonObject { ["mode"] = "drive", ["from"] = new JsonObject { ["lat"] = 300 } }, CancellationToken.None);
        Assert.Null(result);
        Assert.Contains("needs from and to", problem);
        (result, problem) = await keyed.AnswerAsync(new JsonObject(input.Select(p => KeyValuePair.Create(p.Key, p.Key == "mode" ? (JsonNode?)"fly" : p.Value?.DeepClone()))),
            CancellationToken.None);
        Assert.Null(result);
        Assert.Contains("route mode", problem);
    }

    /// <summary>
    /// Ollama as the watch sees it: answering or not (no network). While it loads a model (<see cref="Loading"/>) it answers
    /// its version at once and its model list not at all, as the real one did for minutes at a time.
    /// </summary>
    private sealed class Ollama : IHttpClientFactory
    {
        public bool Up { get; set; }

        public bool Loading { get; set; }

        public List<string> Asked { get; } = [];

        public HttpClient CreateClient(string name) => new(new Handler(this));

        private sealed class Handler(Ollama ollama) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                ollama.Asked.Add(request.RequestUri!.ToString());
                if (!ollama.Up)
                {
                    throw new HttpRequestException("Connection refused");
                }
                if (request.RequestUri.AbsolutePath == "/api/tags" && ollama.Loading)
                {
                    await Task.Delay(Timeout.Infinite, cancellationToken);
                }
                return request.RequestUri.AbsolutePath switch
                {
                    "/api/version" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"version":"0.40.16"}""") },
                    "/api/tags" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"models":[]}""") },
                    _ => new HttpResponseMessage(HttpStatusCode.NotFound),
                };
            }
        }
    }

    [Fact]
    public async Task ALocalModelBusyLoadingAModelIsntSaidToBeDown()
    {
        var options = new DeltaOptions { DataDirectory = Folder("delta-loading"), Engine = false, OllamaUrl = "http://127.0.0.1:9/" };
        var ollama = new Ollama { Up = true, Loading = true };
        var watch = new LocalModelWatch(options, ollama, NullLogger<LocalModelWatch>.Instance);
        var first = DateTimeOffset.UtcNow;
        await watch.CheckAsync(CancellationToken.None, first).WaitAsync(TimeSpan.FromSeconds(5));
        await watch.CheckAsync(CancellationToken.None, first + LocalModelWatch.DownAfter + TimeSpan.FromMinutes(1)).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(watch.Down(first + LocalModelWatch.DownAfter + TimeSpan.FromMinutes(1)));
        Assert.All(ollama.Asked, a => Assert.EndsWith("/api/version", a));
    }

    [Fact]
    public async Task ALocalModelThatStopsAnsweringIsSaidWithItsAddressAndSinceWhen()
    {
        var options = new DeltaOptions { DataDirectory = Folder("delta"), Engine = false, OllamaUrl = "http://127.0.0.1:9/" };
        var ollama = new Ollama();
        var watch = new LocalModelWatch(options, ollama, NullLogger<LocalModelWatch>.Instance);
        var first = DateTimeOffset.UtcNow;
        await watch.CheckAsync(CancellationToken.None, first);
        Assert.Equal(["http://127.0.0.1:9/api/version"], ollama.Asked);
        // One check it missed isn't an outage (a busy workspace can miss one): nothing is said yet.
        Assert.Empty(watch.Down(first));
        // Still not answering minutes later: it's down since the first check it missed, also after a restart.
        var later = first + LocalModelWatch.DownAfter + TimeSpan.FromMinutes(1);
        await watch.CheckAsync(CancellationToken.None, later);
        var down = Assert.Single(watch.Down(later));
        Assert.Equal("http://127.0.0.1:9", down.Url);
        Assert.Equal(first.ToUnixTimeSeconds(), down.Since.ToUnixTimeSeconds());
        Assert.Equal(down.Since, Assert.Single(new LocalModelWatch(options, ollama, NullLogger<LocalModelWatch>.Instance).Down(later)).Since);

        // Delta's own: on Today (opening Delta's settings) and in Settings → Check.
        var zone = TimeZoneInfo.Local;
        var alert = Assert.Single(TodaySummary.OwnModelAlerts(watch.Down(later), zone));
        Assert.Equal("Delta's local model at http://127.0.0.1:9 isn't answering", (string?)alert["title"]);
        Assert.Null(alert["target"]);
        var facts = new SettingsCheck.Facts(true, true, true, false, "personal", [], [], watch.Down(later), zone);
        Assert.Contains(SettingsCheck.Find(facts), f => f.Page == "delta" && f.Severity == SettingsCheck.Fix && f.Title.Contains("http://127.0.0.1:9"));

        // A workspace's, from its health record: which address, since when, on its page.
        var health = new JsonObject
        {
            ["kind"] = "health",
            ["localModelsDown"] = new JsonArray(new JsonObject { ["url"] = "http://localhost:11500", ["since"] = down.Since.ToUnixTimeMilliseconds() }),
        };
        var theirs = Assert.Single(TodaySummary.WorkspaceAlerts([], _ => true, [("hgc", health)], zone, DateTimeOffset.UtcNow));
        Assert.Equal($"{Others.Name("hgc")}'s local model at http://localhost:11500 isn't answering", (string?)theirs["title"]);
        Assert.Equal(("workspace", "hgc"), ((string?)theirs["target"], (string?)theirs["workspace"]));
        Assert.Contains($"Not since {TimeZoneInfo.ConvertTime(down.Since, zone):ddd MMM d}", (string?)theirs["note"]);

        // Back: nothing to say.
        ollama.Up = true;
        await watch.CheckAsync(CancellationToken.None);
        Assert.Empty(watch.Down());
        Assert.Empty(new LocalModelWatch(options, ollama, NullLogger<LocalModelWatch>.Instance).Down());

        // No local model at all: nothing is checked, nothing said.
        options.OllamaUrl = "";
        ollama.Asked.Clear();
        await watch.CheckAsync(CancellationToken.None);
        Assert.Empty(ollama.Asked);
    }

    [Fact]
    public void ABriefWrittenWhileAWorkspaceWasSealedIsRewrittenOnceItsOpen()
    {
        var active = new HashSet<string> { "personal:insight:4" };
        Brief Written(params string[] seen) => new(BriefKind.Morning, DateTimeOffset.Now, "Your day is open.",
            [new BriefItem("travel", "Personal event", "", "", "tomorrow 7:00 PM")], NoticedIds: ["personal:insight:4"], SeenInFull: [.. seen]);
        // Written while Personal and HGC were Sealed (it saw their outlines only: "Personal event"); both are Open now.
        Assert.NotNull(Proactive.Outdated(Written("delta"), active.Contains, ["delta", "hgc", "personal"]));
        // Written with everything it can see now, its notices still active: as it is.
        Assert.Null(Proactive.Outdated(Written("delta", "hgc", "personal"), active.Contains, ["delta", "hgc", "personal"]));
        // One that was Open is Sealed now: what it named may not be seen any more.
        Assert.NotNull(Proactive.Outdated(Written("delta", "hgc", "personal"), active.Contains, ["delta", "personal"]));
        // A notice it named is settled.
        Assert.NotNull(Proactive.Outdated(Written("delta", "hgc", "personal"), _ => false, ["delta", "hgc", "personal"]));
        // From before briefs kept what they saw: rewritten once (the rewrite keeps it).
        Assert.NotNull(Proactive.Outdated(Written("delta") with { SeenInFull = null }, active.Contains, ["delta"]));
    }

    [Fact]
    public void AWorkspaceWatchesItsLocalModelAndWhereItsTextIsEmbedded()
    {
        var instance = new WorkspaceInstance("hgc", Folder("hgc-instance"), machineScope: false);
        instance.Update(c => c with { Settings = new WorkspaceSettings { Out = "structure" }.ToJson() });
        // Sealed, no local model, and the machine's Ollama elsewhere: its search goes by words, nothing to watch.
        Assert.Empty(WorkspaceEngine.LocalModelsOf(instance, "http://192.168.1.50:11434"));
        instance.Update(c => c with { LocalModel = new LocalModel("http://localhost:11500", "gemma") });
        Assert.Equal(["http://localhost:11500"], WorkspaceEngine.LocalModelsOf(instance, "http://192.168.1.50:11434"));
        // Open: the machine's, where its text is embedded.
        instance.Update(c => c with { LocalModel = null });
        TestSettings.Put(instance, new WorkspaceSettings { Out = "full" });  // signed by a device, as Open settings must be
        Assert.Equal(["http://192.168.1.50:11434"], WorkspaceEngine.LocalModelsOf(instance, "http://192.168.1.50:11434"));
        Assert.Empty(WorkspaceEngine.LocalModelsOf(instance, ""));
    }

    [Fact]
    public async Task ATalkingWithNotificationFromAWorkspaceKeepsItsButtonsWhichActOnItsLoops()
    {
        // In the workspace: the reminders it's about, as it names them, become its global ids; its buttons go along.
        var board = new DeltaOptions { DataDirectory = Folder("board"), Compartment = "board" };
        var outbox = new Outbox(board);
        outbox.Add(NotificationKind.Interrupt, "Talking with Pat", "• Ask about the trip", "delta-person-pat", subject: "loop:12,loop:13",
            actions: [new(Triage.Done, "Asked it", "loop:12,loop:13"), new(Triage.Drop, "Drop it", "loop:12,loop:13"), new("bogus", "Bogus", "x")]);
        var projector = new OutboxProjector(board, new Owners(board), outbox, new RecordShape(board));
        Assert.Null(projector.About("loop:12,hgc:loop:3"));  // another's: not this one's to name
        var candidate = Assert.Single((await projector.ProjectAsync(CancellationToken.None))!);
        Assert.Equal("board:loop:12,board:loop:13", (string?)candidate.Structure["about"]);
        Assert.Equal(["done", "drop"], (candidate.Structure["actions"] as JsonArray)!.Select(a => (string?)a));
        Assert.Equal("interrupt", (string?)candidate.Structure["channel"]);

        // At Delta: shown at once (the user asked for it), with Asked it and Drop it on that workspace's loops.
        var (options, picture, owners) = Delta();
        var gate = new ModelGate(options, owners, [new Linked(new LinkedCompartment("board", Open: true))], NullLogger<ModelGate>.Instance);
        picture = new PictureStore(options, gate, NullLogger<PictureStore>.Instance);
        Assert.True(picture.Apply("board", new HashSet<string> { "board" }, 1, [candidate], DateTimeOffset.Now));
        var interrupter = new Interrupter();
        var attention = new Attention(options, picture, new Outbox(options), interrupter, owners, NullLogger<Attention>.Instance);
        Assert.Equal(1, await attention.PassAsync(DateTimeOffset.Now, CancellationToken.None));
        var (title, subject, actions) = Assert.Single(interrupter.Interrupted);
        Assert.Equal("Talking with Pat", title);
        Assert.Equal("board:loop:12,board:loop:13", subject);
        Assert.Equal([("done", "Asked it"), ("drop", "Drop it")], actions!.Select(a => (a.Id, a.Label)));
        Assert.All(actions!, a => Assert.Equal(subject, a.Subject));
    }

    private sealed class Interrupter : IInterrupter
    {
        public List<(string Title, string Subject, IReadOnlyList<NoticeAction>? Actions)> Interrupted { get; } = [];

        public Task<bool> TryNudgeAsync(string title, string message, string tag, CancellationToken ct, string? kind = null, string subject = "",
            IReadOnlyList<NoticeAction>? actions = null) => Task.FromResult(false);

        public void InterruptNow(string title, string message, string tag, string subject = "", IReadOnlyList<NoticeAction>? actions = null) =>
            Interrupted.Add((title, subject, actions));
    }

    [Fact]
    public void ACallsRemindersFromEveryWorkspaceComeBackAsOne()
    {
        JsonObject Answer(string? person, params string[] what) => new()
        {
            ["person"] = person,
            ["reminders"] = new JsonArray([.. what.Select(w => (JsonNode)new JsonObject { ["id"] = 1, ["what"] = w, ["when"] = "", ["category"] = "owe" })]),
        };
        var merged = EngineForward.Merge([Answer("Pat Lee", "Ask about the trip"), null, Answer(null), Answer("Pat", "Send the minutes", "ask about the trip")]);
        Assert.Equal("Pat Lee", (string?)merged["person"]);
        Assert.Equal(["Ask about the trip", "Send the minutes"], (merged["reminders"] as JsonArray)!.Select(r => (string?)r?["what"]));
        Assert.Null(EngineForward.Merge([Answer(null)])["person"]);
    }

    [Fact]
    public void AListChangedOfflineGoesToTheWorkspaceWhoseListItIs()
    {
        var options = new DeltaOptions { DataDirectory = Folder("delta"), Engine = false };
        var places = new ListPlaces(options);
        places.Remember(new Dictionary<string, (string?, string)>
        {
            ["notes"] = ("personal", "notes"), ["errands"] = ("hgc", "errands"), ["notes (hgc)"] = ("hgc", "notes"),
        });
        bool IsWorkspace(string w) => w is "personal" or "hgc";
        Assert.Equal(new ListPlaces.Place("hgc", "errands"), places.Of("Errands", IsWorkspace));
        Assert.Equal(new ListPlaces.Place("hgc", "notes"), places.Of("notes (hgc)", IsWorkspace));
        // Kept across a restart, for a phone that still has that snapshot.
        Assert.Equal(new ListPlaces.Place("hgc", "errands"), new ListPlaces(options).Of("errands", IsWorkspace));
        // Named for its workspace, though not in a snapshot seen yet; an unknown list is the default's (as older phones' were).
        Assert.Equal(new ListPlaces.Place("hgc", "reading list"), places.Of("reading list (hgc)", IsWorkspace));
        Assert.Null(places.Of("reading list (nowhere)", IsWorkspace));
        Assert.Null(places.Of("groceries", IsWorkspace));
    }

    [Fact]
    public void ARecordingIsMatchedToTheUsersOwnMeetingOnlyWhenItsTitlesMayComeIn()
    {
        var received = new ReceivedContext(Folder("work"), TimeZoneInfo.Local.Id);
        var start = DateTimeOffset.Now.AddHours(-1);
        var context = new JsonObject
        {
            ["busy"] = new JsonArray(new JsonObject { ["start"] = start.ToString("o"), ["end"] = start.AddHours(2).ToString("o"), ["allDay"] = false, ["title"] = "Acme renewal" }),
        };
        // Busy times without titles: nothing to name a recording for.
        received.Take(context, new WorkspaceSettings { Out = "structure", In = ["busy"] });
        Assert.Single(received.Events(DateTime.Now.AddHours(-3), DateTime.Now.AddHours(3)));
        Assert.Empty(received.TitledEvents(DateTime.Now.AddHours(-3), DateTime.Now.AddHours(3)));
        // With titles: the meeting going on is the one.
        received.Take(context, new WorkspaceSettings { Out = "structure", In = ["busy", "titles"] });
        var events = received.TitledEvents(DateTime.Now.AddHours(-3), DateTime.Now.AddHours(3));
        Assert.Equal("Acme renewal", Captures.PickEvent(events, DateTime.Now, null)?.Title);
    }

    private sealed class NoNetwork : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new Fail()) { BaseAddress = new Uri("http://127.0.0.1:9/") };

        private sealed class Fail : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
                throw new HttpRequestException("no network in tests");
        }
    }
}
