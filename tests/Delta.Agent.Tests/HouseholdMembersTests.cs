using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Delta.Agent;
using Delta.Agent.Compartments;
using Delta.Agent.Picture;
using Delta.Door;
using Delta.Sealing;
using Delta.Workspaces;
using Delta.Workspaces.Spoke;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Delta.Agent.Tests;

/// <summary>
/// A workspace two people share (docs/architecture/household.md, H2): what a member may see and do is the workspace's to
/// enforce, by area, on every record, command, tool and page; and each member's Delta has a link and a place of its own.
/// </summary>
public sealed partial class HouseholdMembersTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "delta-household-" + Guid.NewGuid().ToString("N"));

    public HouseholdMembersTests() => Directory.CreateDirectory(_dir);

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

    private static MemberAccess Access(params (string Area, string Level)[] levels) => new(levels.ToDictionary(l => l.Area, l => l.Level));

    private static readonly MemberAccess Everything = Access([.. Areas.All.Select(a => (a, Areas.Change))]);

    // ---- what the areas let through ----------------------------------------------------------------------------------------

    [Fact]
    public void WhatIsInNoAreaIsNobodysHoweverMuchTheyMayDo()
    {
        foreach (var kind in new[] { RecordKinds.Message, RecordKinds.Person, RecordKinds.Notice, RecordKinds.Activity, RecordKinds.Suggestion, RecordKinds.Health,
            RecordKinds.Usage, RecordKinds.Pattern, RecordKinds.Action, RecordKinds.Wellness })
        {
            Assert.False(Everything.Sees(new PictureRecord(ItemId.Of("household", kind, 1), [], null, Label.None, null)), kind);
        }
        // A notification that doesn't say what it's about, or is about something that's nobody's, is its owner's.
        Assert.False(Everything.Sees(Finding("notify")));
        Assert.False(Everything.Sees(Notice([])));
        Assert.False(Everything.Sees(Notice(["mail"])));
        Assert.True(Everything.Sees(Notice([Areas.Home])));
        Assert.False(Everything.Sees(Finding("unansweredText")));
        Assert.True(Everything.Sees(Finding("homeSafety")));
        foreach (var tool in new[] { "recentTexts", "searchEmails", "aboutPerson", "remember", "askSpecialist", "draftReply", "createPlaybook", "aToolAddedLater" })
        {
            Assert.False(Everything.MayUse(tool), tool);
        }
        foreach (var page in new[] { "/api/changes", "/api/monarch", "/api/mail/status", "/api/texts", "/api/people/Pat", "/api/learning", "/api/loops/ingest",
            "/api/loops/4/quote", "/api/packages/scan", "/api/aPageAddedLater", "/api" })
        {
            Assert.True(Everything.RefusesPage("GET", page) is not null, page);
            Assert.True(Everything.RefusesPage("POST", page) is not null, page);
        }
    }

    [Theory]
    [InlineData("/api/loops/%69ngest")]
    [InlineData("/api/Loops/Ingest/")]
    [InlineData("/api/loops%2Fingest")]
    [InlineData("/api/shopping/../mail/status")]
    [InlineData("/api/shopping/%2E%2E/mail/status")]
    [InlineData("/api/loops/%2569ngest")]
    [InlineData("/api/shoppinglists")]
    public void APathWrittenAnotherWayIsStillThePageItIs(string path) => Assert.NotNull(Everything.RefusesPage("POST", path));

    [Fact]
    public void SeeingIsNotChanging()
    {
        var sees = Access((Areas.Shopping, Areas.See), (Areas.Lists, Areas.Off), (Areas.Money, "everything"));
        Assert.Null(sees.RefusesPage("GET", "/api/shopping"));
        Assert.Contains("not change it", sees.RefusesPage("POST", "/api/shopping/4/status"));
        Assert.True(sees.MayUse("shoppingList"));
        Assert.False(sees.MayUse("gotShopping"));
        Assert.False(sees.MaySync("shopping.add", null));
        Assert.False(sees.May(Areas.Lists));
        Assert.False(sees.May(Areas.Money));  // a level it doesn't know is none
        Assert.False(MemberAccess.None.Any);

        // Every list at once: only theirs. The shopping list is shopping's, whichever way it's asked for.
        Assert.Equal(["shopping"], sees.Lists(new JsonObject { ["shopping"] = new JsonArray(), ["errands"] = new JsonArray() }).Select(l => l.Key));
        var lists = Access((Areas.Lists, Areas.Change));
        Assert.True(lists.MaySync("todo.add", new JsonObject { ["list"] = "errands" }));
        Assert.False(lists.MaySync("todo.add", new JsonObject { ["list"] = " Groceries " }));
        Assert.False(lists.MaySync("fact.add", null));
        Assert.NotNull(lists.Tool("getTodos", Input(new { list = "shopping" })).Problem);
        Assert.Null(lists.Tool("getTodos", Input(new { list = "errands" })).Problem);

        // What to do at a store: never that someone's buying a gift, which may be for them.
        Errand[] errands = [new("milk", Delta.Agent.Errands.ShoppingWhy, []), new("post a parcel", "Errands list", []), new("a gift for Robin", Delta.Agent.Errands.GiftWhy, [])];
        Assert.Equal(["milk"], sees.Errands(errands).Select(e => e.Text));
        Assert.Equal(["milk", "post a parcel"], Everything.Errands(errands).Select(e => e.Text));
    }

    [Fact]
    public void AnEventOnAPrivateAndTheSharedCalendarIsOnceAndInTheHouse()
    {
        var at = new DateTime(2027, 1, 4, 18, 0, 0);
        CalendarEvent On(string workspace, string title = "Dinner with Pat") => new(title, at, at.AddHours(2), false, "", "", $"workspace:{workspace}");
        var once = Assert.Single(CalendarEvent.Join([], [On("personal"), On("household")]));
        Assert.Equal("household", once.InWorkspace("household"));
        Assert.Equal("personal", once.InWorkspace("elsewhere"));
        Assert.Equal("personal", On("personal").InWorkspace("household"));
        Assert.Null((On("personal") with { Calendar = "calendar.mine" }).InWorkspace("household"));
    }

    [Fact]
    public void ANotificationIsForEveryoneWhoMaySeeAllItsAbout()
    {
        var guest = Access((Areas.Home, Areas.See), (Areas.Lists, Areas.See));
        Assert.True(guest.Sees(Notice([Areas.Home])));
        Assert.True(guest.Sees(Notice([Areas.Home, Areas.Lists])));
        Assert.False(guest.Sees(Notice([Areas.Locks])));
        Assert.False(guest.Sees(Notice([Areas.Lists, Areas.Money])));
        // Who shares an area is told to those who share it.
        Assert.True(guest.Sees(new PictureRecord(ItemId.Of("household", RecordKinds.Sharing, Areas.Lists), [], null, Label.None, null)));
        Assert.False(guest.Sees(new PictureRecord(ItemId.Of("household", RecordKinds.Sharing, Areas.Money), [], null, Label.None, null)));
    }

    [Fact]
    public void WithoutTheLocksTheHouseIsWhatAGuestMayTouch()
    {
        var home = Access((Areas.Home, Areas.Change));
        Assert.Null(home.Tool("homeTurnOn", Input(new { name = "Lamp" })).Problem);
        var limited = home.Tool("homeTurnOn", Input(new { name = "Front door" })).Input["domain"];
        Assert.DoesNotContain("lock", limited.EnumerateArray().Select(d => d.GetString()));
        Assert.NotNull(home.Tool("homeTurnOn", Input(new { name = "Front door", domain = "lock" })).Problem);
        Assert.False(home.MayUse("homeControl"));  // one sentence could unlock the door
        Assert.False(home.Sees(Finding("homeOpen")));
        Assert.True(home.Sees(Finding("homeBattery")));

        var locks = Access((Areas.Home, Areas.Change), (Areas.Locks, Areas.Change));
        Assert.Null(locks.Tool("homeTurnOn", Input(new { name = "Front door", domain = "lock" })).Problem);
        Assert.True(locks.MayUse("homeControl"));
        Assert.True(locks.Sees(Finding("homeOpen")));
        // The locks go no further than the house does.
        Assert.False(Access((Areas.Locks, Areas.Change)).May(Areas.Locks));
        Assert.False(Access((Areas.Home, Areas.See), (Areas.Locks, Areas.Change)).May(Areas.Locks, change: true));
    }

    [Fact]
    public void OnlyASignatureLetsAMemberIntoMore()
    {
        static WorkspaceSettings With(params (string Area, string Level)[] levels) => new()
        {
            Out = "full", Members = new Dictionary<string, IReadOnlyDictionary<string, string>> { ["robin"] = levels.ToDictionary(l => l.Area, l => l.Level) },
        };
        var now = With((Areas.Lists, Areas.See));
        Assert.True(With((Areas.Lists, Areas.Change)).LooserThan(now));
        Assert.True(With((Areas.Lists, Areas.See), (Areas.Money, Areas.See)).LooserThan(now));
        Assert.True(now.LooserThan(new WorkspaceSettings { Out = "full" }));
        Assert.False(With((Areas.Lists, Areas.Off)).LooserThan(now));
        Assert.False(new WorkspaceSettings { Out = "full" }.LooserThan(now));

        // As it's kept and read again; and nothing at all from a workspace that isn't Open.
        var read = WorkspaceSettings.Parse(With((Areas.Lists, Areas.Change), ("attic", Areas.Change), (Areas.Money, "lots")).ToJson())!;
        Assert.Equal([Areas.Lists], read.Members!["robin"].Keys);
        Assert.True(read.AccessOf("robin").May(Areas.Lists, change: true));
        Assert.False(read.AccessOf("pat").Any);
        Assert.False((read with { Out = "cleaned" }).AccessOf("robin").Any);
        Assert.False(WorkspaceSettings.Tightest.AccessOf("robin").Any);
    }

    // ---- what's sent -------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task AnAreaTurnedOffIsTakenBackEvenWhatWaitedOrCantBeRead()
    {
        var options = new DeltaOptions { DataDirectory = _dir, Compartment = "household", PictureOut = "full" };
        var access = Access((Areas.Lists, Areas.See), (Areas.Calendars, Areas.See));
        var loops = new Fixed(RecordKinds.Loop, 1);
        var events = new Fixed(RecordKinds.Event, 7);
        var robin = new Robin();
        using var publisher = new Publisher(options, new Owners(options), [loops, events], robin, NullLogger<Publisher>.Instance, () => access, "members/robin");

        await publisher.PassAsync(CancellationToken.None);
        Assert.Equal(["household:event:7", "household:loop:1"], robin.Has);

        // A new to-do is on its way, and its answer doesn't come; then the lists are turned off. It never goes again.
        loops.Ids = [1, 2];
        robin.Answers = false;
        await publisher.PassAsync(CancellationToken.None);
        robin.Answers = true;
        robin.Seen.Clear();
        access = Access((Areas.Calendars, Areas.See));
        await publisher.PassAsync(CancellationToken.None);
        Assert.Equal(["household:event:7"], robin.Has);
        Assert.DoesNotContain(robin.Seen, r => r.Kind == RecordKinds.Loop && !r.Deleted);

        // The calendar can't be read just now: turned off, what they had of it goes all the same.
        events.Ids = null;
        access = MemberAccess.None;
        await publisher.PassAsync(CancellationToken.None);
        Assert.Empty(robin.Has);

        // Back on: there again, from its own place in what was sent (the workspace's own publisher's isn't touched).
        events.Ids = [7];
        access = Access((Areas.Lists, Areas.See));
        await publisher.PassAsync(CancellationToken.None);
        Assert.Equal(["household:loop:1", "household:loop:2"], robin.Has);
        Assert.False(File.Exists(Path.Combine(_dir, "publish.db")));
    }

    // ---- two Deltas and the workspace they share ---------------------------------------------------------------------------

    [Fact]
    public async Task BothDeltasShowTheSameThingsAndTurningOffAnAreaRemovesItFromOne()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var ct = cts.Token;
        await using var jordan = await APersonsDelta.StartAsync(Path.Combine(_dir, "jordan"));
        await using var robin = await APersonsDelta.StartAsync(Path.Combine(_dir, "robin"), "robin");

        // Household, with its engine and its pages, as its own process has them (nothing in the background).
        var instance = new WorkspaceInstance("household", Path.Combine(_dir, "household"), machineScope: false);
        WorkspaceSettings Settings(string lists) => new()
        {
            Out = "full", Actions = "act", Members = new Dictionary<string, IReadOnlyDictionary<string, string>>
            {
                ["robin"] = new Dictionary<string, string> { [Areas.Lists] = lists, [Areas.Shopping] = Areas.Change },
            },
        };
        TestSettings.Put(instance, new WorkspaceSettings { Out = "full", Actions = "act" }, (jordan.OwnerPub, jordan.Owner));
        var secrets = new WorkspaceSecrets(instance);
        secrets.Set(WorkspaceSecrets.Anthropic, "sk-test");
        using var identity = WorkspaceIdentity.Load(secrets);
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(k => k.Listen(System.Net.IPAddress.Loopback, 0));
        builder.Services.AddSingleton<EnginePages>();
        using var connection = new HubConnection(instance, secrets);
        var before = builder.Services.Where(d => d.ServiceType == typeof(IHostedService)).ToList();
        Assert.True(WorkspaceEngine.Add(builder.Services, instance, secrets, connection: connection));
        foreach (var work in builder.Services.Where(d => d.ServiceType == typeof(IHostedService) && !before.Contains(d)).ToList())
        {
            builder.Services.Remove(work);
        }
        await using var household = builder.Build();
        var pages = household.MapGroup("/api");
        EnginePages.Guard(pages);
        EngineApi.Map(pages, household.Services.GetRequiredService<DeltaOptions>());
        await household.StartAsync(ct);
        household.Services.GetRequiredService<MailTriage>().EnsureReady();

        jordan.Pairs(new HubPairing(instance, secrets), "");
        var store = new WorkspaceStore(instance);
        using var members = new MemberLinks(instance, secrets, identity, household.Services, NullLoggerFactory.Instance);
        using var link = new HubLink(instance, secrets, identity, store, () => null, [], NullLogger<HubLink>.Instance, connection)
        {
            Commands = household.Services.GetRequiredService<CommandApplier>(),
            Calls = WorkspaceCalls.From(household.Services, instance, identity, store, NullLogger<HubLink>.Instance, secrets: secrets),
            Changed = members.Poke,
        };
        var own = household.Services.GetRequiredService<Publisher>();
        WorkspaceEngine.Wire(connection, own);
        await own.StartAsync(ct);
        await link.StartAsync(ct);
        await members.StartAsync(ct);
        await Until(() => jordan.Hub.Online("household"), ct);

        // Jordan's Delta offers it to nobody until Jordan's phone has let them in; then to them alone, and connects whoever takes it.
        var share = new HouseholdShare(jordan.Options, jordan.Hub, jordan.Http, NullLogger<HouseholdShare>.Instance);
        DoorPerson[] people = [new("robin", "Robin", robin.Url)];
        var (invite, check) = (robin.Invite, SealFormat.OwnerCheck(robin.OwnerPub, "household"));
        await share.PassAsync(people, "", ct);
        Assert.Null(invite.Offered().Workspace);
        Assert.NotNull(invite.Join("robin", check));
        var early = await jordan.Hub.CallAsync("household", "member-pair", new JsonObject { ["id"] = "robin", ["hub"] = robin.Url, ["code"] = "123456-" + check }, ct);
        Assert.Null(early.Result);
        Assert.Contains("don't let robin in", early.ForDelta + early.Problem);

        var loops = household.Services.GetRequiredService<Loops>();
        var bins = loops.Add(Loops.Mine, LoopSource.Manual, "", "", null, "Take the bins out", null, DateTimeOffset.Now, "manual:1")!.Value;
        household.Services.GetRequiredService<Shopping>().Add("oat milk", null, null, null, ShoppingSource.App);
        var gid = ItemId.Of("household", RecordKinds.Loop, bins);
        own.Poke();  // straight into its store, not through a command: nothing else says so

        // Jordan's phone lets Robin into the lists; Robin hasn't opened Household to their own Delta yet, so nothing goes there.
        jordan.Approve(identity);
        jordan.Sign(instance, Settings(Areas.Change));
        await Until(() => jordan.Picture.Get(gid) is not null && instance.Settings.AccessOf("robin").May(Areas.Lists, change: true), ct);
        await share.PassAsync(people, "", ct);
        Assert.Equal(("household", false), invite.Offered());
        Assert.NotNull(invite.Join("robin", "not a check"));
        Assert.Null(invite.Join("robin", check));
        await share.PassAsync(people, "", ct);
        Assert.Equal(new HouseholdShare.State(false, null), share.Of("robin"));
        Assert.Equal("robin", Assert.Single(instance.Config.Members).Id);
        Assert.DoesNotContain(store.RecentAudit(200), e => e.Question.Contains(check, StringComparison.Ordinal));
        await Until(() => robin.Hub.Online("household"), ct);

        // Taken off by Robin and taken again: connected with the new pairing at once, not when the old one is next tried.
        robin.Unpair();
        await Task.Delay(1000, ct);
        await share.PassAsync(people, "", ct);
        Assert.Null(invite.Join("robin", check));
        var again = System.Diagnostics.Stopwatch.StartNew();
        await share.PassAsync(people, "", ct);
        await Until(() => robin.Hub.Link("household") is not null && robin.Hub.Online("household"), ct);
        Assert.True(again.Elapsed < TimeSpan.FromSeconds(30), $"It took {again.Elapsed}.");
        Assert.Null(robin.Picture.Get(gid));
        robin.Approve(identity);
        robin.Sign(null, new WorkspaceSettings { Out = "full", Members = new Dictionary<string, IReadOnlyDictionary<string, string>>
        {
            ["robin"] = new Dictionary<string, string> { [Areas.Money] = Areas.Change },  // not Robin's to say
        } });
        own.Poke();
        await Until(() => robin.Picture.Get(gid) is not null, ct);
        await share.PassAsync(people, "", ct);
        Assert.True(share.Of("robin")!.Connected);

        // Robin's own phone may ask what waits for them, over their own Delta; how Household is set up isn't theirs.
        using (var ical = JsonDocument.Parse("""{"name":"choir"}"""))
        {
            Assert.True((bool)new HandOver(instance, secrets, identity, () => jordan.Options, null, (_, _, _) => Task.CompletedTask, (_, _) => Task.CompletedTask)
            .KeepCalendar("robin", new IcalConnector("choir"), "https://calendar.test/private-Thistledown.ics").Reply["ok"]!);
        }
        var waits = await robin.AskAsync(identity, new JsonObject { ["op"] = "handed" }, ct);
        Assert.Equal("choir", (string?)Assert.Single(waits["handed"]!.AsArray())!["title"]);
        Assert.Contains("Only whoever", (string?)(await robin.AskAsync(identity, new JsonObject { ["op"] = "connectors" }, ct))["error"]);
        // A member's own Delta can't bring anyone in, or put anyone out.
        foreach (var op in new[] { "member-pair", "member-keep" })
        {
            Assert.Null((await robin.Hub.CallAsync("household", op, new JsonObject { ["ids"] = new JsonArray(), ["id"] = "robin", ["hub"] = robin.Url }, ct)).Result);
        }
        Assert.Single(instance.Config.Members);
        Assert.Equal("Take the bins out", (string?)robin.Picture.Get(gid)!.Content!["what"]);
        Assert.False(instance.Settings.AccessOf("robin").May(Areas.Money));

        // The same shopping list, from both; and what either puts on it is there for the other.
        var added = await robin.Forward.SendAsync("household", "POST", "/api/shopping", new JsonObject { ["name"] = "batteries" }, ct);
        Assert.Equal(200, added.Status);
        foreach (var delta in new[] { jordan, robin })
        {
            var (status, list, _) = await delta.Forward.SendAsync("household", "GET", "/api/shopping", null, ct);
            Assert.Equal(200, status);
            Assert.Contains("oat milk", list!.ToJsonString(), StringComparison.OrdinalIgnoreCase);
            Assert.Contains("batteries", list.ToJsonString(), StringComparison.OrdinalIgnoreCase);
        }
        Assert.Equal("household", (string?)(await robin.Forward.SendAsync(robin.Forward.Places().House, "GET", "/api/shopping", null, ct)).Body!["in"]);
        Assert.Equal(403, (await robin.Forward.SendAsync("household", "GET", "/api/spending", null, ct)).Status);
        Assert.NotEqual(403, (await jordan.Forward.SendAsync("household", "GET", "/api/spending", null, ct)).Status);

        // Chat's tools: only theirs are offered, and one asked for anyway is refused.
        var tools = ((await robin.Hub.CallAsync("household", "tools", [], ct)).Result!["tools"] as JsonArray)!.Select(t => (string?)t!["name"]).ToList();
        Assert.Contains("shoppingList", tools);
        Assert.Contains("openLoops", tools);
        Assert.DoesNotContain("spending", tools);
        Assert.DoesNotContain("recentTexts", tools);
        Assert.Null((await robin.Hub.CallAsync("household", "tool", new JsonObject { ["tool"] = "spending", ["input"] = new JsonObject() }, ct)).Result);
        Assert.Null((await robin.Hub.CallAsync("household", "labels", [], ct)).Result);
        // Its own model reads everything it has, so it answers only Jordan's Delta.
        Assert.Contains("not with a model of its own", (await robin.Hub.AskAsync("household", "What does Jordan owe?", ct)).ForDelta);

        // Robin does it; Jordan's Delta has it done.
        Assert.True(robin.Commands.Send(ItemCommand.New(gid, "status", new JsonObject { ["status"] = "done" })).Queued);
        await Until(() => (string?)jordan.Picture.Get(gid)?.Structure["status"] == "done" && (string?)robin.Picture.Get(gid)?.Structure["status"] == "done", ct);

        // Offline changes: Robin's own to make are made, each other one is answered.
        var ops = new JsonArray(Op("shopping.add", new JsonObject { ["name"] = "rice" }), Op("fact.add", new JsonObject { ["text"] = "Jordan snores" }));
        var synced = await robin.Forward.SendAsync("household", "POST", MemberAccess.SyncPage, new JsonObject { ["ops"] = ops }, ct);
        Assert.Equal(["applied", "invalid"], ((JsonArray)synced.Body!["results"]!).Select(r => (string?)r!["status"]));

        // Facts about the house: Jordan picks which of their own become it, and both Deltas know them. The rest stays Jordan's.
        var stairs = jordan.Thread.AddProfileFact("The water shutoff is behind the stairs");
        jordan.Thread.SetFactPinned(stairs.Id, true);
        var gift = jordan.Thread.AddProfileFact("Jordan is planning a surprise for Robin");
        var picked = await jordan.House.MoveAsync([stairs.Id], jordan.Thread, jordan.Forward, ct);
        Assert.Equal((null, stairs.Id), (picked.Error, Assert.Single(picked.Moved)));
        Assert.Equal(gift.Id, Assert.Single(jordan.Thread.ProfileFacts()).Id);
        await Until(() => jordan.House.All().Count == 1 && robin.House.All().Count == 1, ct);
        Assert.Equal(("The water shutoff is behind the stairs", true), (robin.House.All()[0].Text, robin.House.All()[0].Pinned));
        // Moved again (it was still in both), nothing is doubled.
        var again2 = jordan.Thread.AddProfileFact("the water shutoff is behind the stairs");
        Assert.Null((await jordan.House.MoveAsync([again2.Id], jordan.Thread, jordan.Forward, ct)).Error);
        var facts = household.Services.GetRequiredService<HouseFacts>();
        Assert.Single(facts.All());
        // Robin's Delta remembers one from chat; it comes up for Jordan when it matters, and only then.
        Assert.Contains("rememberForHouse", tools);
        var said = await robin.Hub.CallAsync("household", "tool", new JsonObject
        {
            ["tool"] = "rememberForHouse", ["input"] = new JsonObject { ["fact"] = "The recycling goes out on alternate Thursdays" },
        }, ct);
        Assert.Contains("for everyone who shares it", (string?)said.Result!["output"]);
        await Until(() => jordan.House.All().Count == 2, ct);
        Assert.Contains("recycling", Assert.Single((await jordan.Memory.FindAsync("when does the recycling go", 5, 5, [], 0.3, ct)).House).Fact.Text);
        Assert.Empty((await jordan.Memory.FindAsync("what's on tonight", 5, 5, [], 0.3, ct)).House);
        // By meaning too, with an embedding model: none of the fact's words are in the question.
        await using (var model = WebApplication.CreateSlimBuilder().Build())
        {
            model.Urls.Add("http://127.0.0.1:0");
            model.MapPost("/api/embed", (JsonObject asked) => new
            {
                embeddings = asked["input"]!.AsArray().Select(t => ((string)t!).Contains("recycling") || ((string)t!).Contains("bottles") ? new[] { 1f, 0f } : [0f, 1f]),
            });
            await model.StartAsync(ct);
            jordan.Options.OllamaUrl = model.Urls.First();
            var hit = Assert.Single((await jordan.Memory.FindAsync("where do empty bottles go", 5, 5, [], 0.5, ct)).House);
            Assert.Equal((true, 1.0), (hit.Fact.Text.Contains("recycling", StringComparison.Ordinal), hit.Score));
            jordan.Options.OllamaUrl = "http://127.0.0.1:9";
        }
        Assert.DoesNotContain(robin.House.All(), f => f.Text.Contains("surprise", StringComparison.Ordinal));
        Assert.Equal(400, (await robin.Forward.SendAsync("household", "POST", "/api/house-facts", new JsonObject { ["text"] = " " }, ct)).Status);

        // Each is told who else sees what: the areas they share, and never themselves.
        instance.Update(c => c with { You = new You { Name = "Jordan" } });
        own.Poke();
        await Until(() => robin.Sharing.All().TryGetValue("household", out var with) && with.ContainsKey(Areas.Lists)
            && jordan.Sharing.All().ContainsKey("household"), ct);
        Assert.Equal(["Robin"], jordan.Sharing.All()["household"][Areas.Lists]);
        Assert.Equal(["Jordan"], robin.Sharing.All()["household"][Areas.Shopping]);
        Assert.Equal([Areas.Lists, Areas.Shopping], jordan.Forward.Places().Shared["household"].Keys.Order());
        Assert.True(robin.Sharing.MayChange("household", Areas.Lists));

        // Notifications: what's about the lists is for both; what's about money, or says nothing, is only for Jordan.
        var (night, day) = (new Hours { Allow = false }, new Hours());
        var outbox = household.Services.GetRequiredService<Outbox>();
        var gutters = loops.Add(Loops.Mine, LoopSource.Manual, "", "", null, "Clear the gutters", null, DateTimeOffset.Now, "manual:2")!.Value;
        var filter = loops.Add(Loops.Mine, LoopSource.Manual, "", "", null, "Change the filter", null, DateTimeOffset.Now, "manual:3")!.Value;
        var insights = household.Services.GetRequiredService<Insights>();
        insights.Report([InsightKind.Budget], [new Insight("budget:1", InsightKind.Budget, InsightSeverity.Urgent, "Over budget", "By 40")]);
        outbox.Add(NotificationKind.Interrupt, "Gutters", "Rain tomorrow", "gutters", subject: $"loop:{gutters}");
        outbox.Add(NotificationKind.Nudge, "Filter", "It's been three months", "filter", subject: $"loop:{filter}");
        outbox.Add(NotificationKind.Interrupt, "Over budget", "By 40", "budget", subject: $"insight:{insights.Active()[0].Id}");
        outbox.Add(NotificationKind.Interrupt, "Something", "It doesn't say", "other");
        own.Poke();
        int Told(APersonsDelta who) => who.Picture.RecordsFromOthers(RecordKinds.Insight, "").Count(r => (string?)r.Structure["kind"] == "notify");
        await Until(() => Told(jordan) == 4 && Told(robin) == 2, ct);
        await jordan.NotifiedAsync(day, ct);
        await robin.NotifiedAsync(night, ct);
        Assert.Equal(["Filter", "Gutters", "Over budget", "Something"], day.Shown.Keys.Order());
        Assert.Equal(["Gutters"], night.Shown.Keys);  // the other waits for Robin's morning
        Assert.Equal(["done", "later", "notAThing"], night.Shown["Gutters"]!.Select(a => a.Id));

        // Robin does both. Jordan's phone lets go of the two it showed; Robin isn't told of the filter in the morning.
        foreach (var id in new[] { gutters, filter })
        {
            Assert.True(robin.Commands.Send(ItemCommand.New(ItemId.Of("household", RecordKinds.Loop, id), "status", new JsonObject { ["status"] = "done" })).Queued);
        }
        int Settled(APersonsDelta who) => who.Picture.RecordsFromOthers(RecordKinds.Insight, "").Count(r => (bool?)r.Structure["settled"] == true);
        await Until(() => Settled(jordan) == 2 && Settled(robin) == 2, ct);
        var taken = await jordan.NotifiedAsync(day, ct);
        Assert.All(taken, t => Assert.Equal((NotificationKind.Command, "clear"), (t.Kind, t.Title)));
        Assert.Equal(["ws-household-filter", "ws-household-gutters"], taken.Select(t => (string?)JsonNode.Parse(t.Message)!["tag"]).Order());
        night.Allow = true;
        Assert.Equal("ws-household-gutters", (string?)JsonNode.Parse(Assert.Single(await robin.NotifiedAsync(night, ct)).Message)!["tag"]);
        Assert.Equal(["Gutters"], night.Shown.Keys);
        Assert.Empty(await jordan.NotifiedAsync(day, ct));  // once

        // Who does what. One is given to Robin: it's Robin's to be reminded of, and Jordan's to see on the Loops page.
        JsonObject Row(APersonsDelta who, string what) => who.Loops.List(null, includeClosed: true).Single(l => (string?)l["what"] == what);
        bool Has(APersonsDelta who, string what) => who.Loops.List(null, includeClosed: true).Any(l => (string?)l["what"] == what);
        bool Todo(APersonsDelta who, string what) => who.Loops.Others(null).Any(l => l.Loop.What == what);
        string? Says(APersonsDelta who, string what) => Has(who, what) ? (string?)Row(who, what)["doingText"] : "not there";
        Assert.Equal([("", "Jordan", false), ("robin", "Robin", true)], robin.Forward.Places().Doers["household"].Select(d => (d.Id, d.Name, d.Me)));
        async Task<long> Add(APersonsDelta who, string what, string doing, string? doer)
        {
            var (status, body, _) = await who.Forward.SendAsync("household", "POST", "/api/loops",
                new JsonObject { ["direction"] = "mine", ["what"] = what, ["doing"] = doing, ["doer"] = doer }, ct);
            Assert.Equal(200, status);
            return (long)body!["id"]!;
        }
        Assert.Equal(400, (await jordan.Forward.SendAsync("household", "POST", "/api/loops",
            new JsonObject { ["direction"] = "mine", ["what"] = "Anything", ["doing"] = "one", ["doer"] = "sam" }, ct)).Status);
        var plants = await Add(jordan, "Water the plants", "one", "robin");
        await Until(() => Says(jordan, "Water the plants") == "For Robin" && Says(robin, "Water the plants") == "For you", ct);
        Assert.Equal((false, true), (Todo(jordan, "Water the plants"), Todo(robin, "Water the plants")));
        Assert.False((bool)Row(jordan, "Water the plants")["forMe"]!);
        outbox.Add(NotificationKind.Interrupt, "Plants", "They're dry", "plants", subject: $"loop:{plants}");

        // Both do the next one: each says so for themselves, whoever's Delta claims otherwise, and it's done when both have.
        var taxes = await Add(robin, "Sign the tax forms", "both", null);
        outbox.Add(NotificationKind.Interrupt, "Forms", "Due Friday", "forms", subject: $"loop:{taxes}");
        own.Poke();
        await Until(() => Says(jordan, "Sign the tax forms") == "For both of you" && Told(jordan) == 6 && Told(robin) == 4, ct);
        await jordan.NotifiedAsync(day, ct);
        await robin.NotifiedAsync(night, ct);
        Assert.False(day.Shown.ContainsKey("Plants"));
        Assert.True(day.Shown.ContainsKey("Forms") && night.Shown.ContainsKey("Plants") && night.Shown.ContainsKey("Forms"));
        ItemCommand Mark(long id, string status) => ItemCommand.New(ItemId.Of("household", RecordKinds.Loop, id), "status", new JsonObject { ["status"] = status });
        Assert.True(robin.Commands.Send(Mark(taxes, "done") with { By = new JsonObject { ["by"] = "you", ["person"] = "" } }).Queued);
        await Until(() => Says(jordan, "Sign the tax forms") == "For both of you · Robin's part is done" && !Todo(robin, "Sign the tax forms"), ct);
        Assert.Equal(("open", true), ((string?)Row(robin, "Sign the tax forms")["status"], (bool)Row(robin, "Sign the tax forms")["myPartDone"]!));
        Assert.True(Todo(jordan, "Sign the tax forms"));
        Assert.Equal("ws-household-forms", (string?)JsonNode.Parse(Assert.Single(await robin.NotifiedAsync(night, ct)).Message)!["tag"]);
        Assert.Empty(await jordan.NotifiedAsync(day, ct));  // still Jordan's
        // Robin's part isn't done after all, and then is, from a phone that was offline.
        foreach (var (status, says) in new[] { ("open", "For both of you"), ("done", "For both of you · Robin's part is done") })
        {
            var op = Op("loop.status", new JsonObject { ["id"] = taxes, ["status"] = status, ["base"] = new JsonObject { ["status"] = "open" } });
            var sync = await robin.Forward.SendAsync("household", "POST", MemberAccess.SyncPage, new JsonObject { ["ops"] = new JsonArray(op) }, ct);
            Assert.Equal("applied", (string?)sync.Body!["results"]![0]!["status"]);
            own.Poke();
            await Until(() => Says(jordan, "Sign the tax forms") == says, ct);
        }
        async Task<string> Tool(APersonsDelta who, string tool, JsonObject input) =>
            (string)(await who.Hub.CallAsync("household", "tool", new JsonObject { ["tool"] = tool, ["input"] = input }, ct)).Result!["output"]!;
        Assert.Contains("For Jordan and Robin · Robin's part is done", await Tool(jordan, "openLoops", []));
        Assert.Contains("Closed 1", await Tool(jordan, "closeLoop", new JsonObject { ["match"] = "tax forms" }));
        own.Poke();
        await Until(() => Says(jordan, "Sign the tax forms") == "You and Robin did it" && Says(robin, "Sign the tax forms") == "You and Jordan did it", ct);

        // "I've got it": either's until one takes it.
        var hall = await Add(jordan, "Paint the hall", "either", null);
        Assert.Contains("For Robin", await Tool(robin, "whoDoesLoop", new JsonObject { ["match"] = "hall", ["who"] = "me" }));
        Assert.Contains("Who may: Jordan, Robin", await Tool(robin, "whoDoesLoop", new JsonObject { ["match"] = "hall", ["who"] = "Sam" }));
        own.Poke();
        await Until(() => Says(jordan, "Paint the hall") == "For Robin", ct);
        // Whoever does one that's Robin's, it's done, and says by whom. What Robin did isn't Jordan's to learn from.
        Assert.True(jordan.Commands.Send(Mark(plants, "done")).Queued);
        await Until(() => Says(robin, "Water the plants") == "Jordan did it", ct);
        Assert.DoesNotContain(robin.Loops.Others(null, includeClosed: true), l => l.Loop.What == "Water the plants");
        // One that waits for Robin alone, for when Robin can't do them any more.
        var shed = await Add(jordan, "Clear the shed", "both", null);
        Assert.True(jordan.Commands.Send(Mark(shed, "done")).Queued);
        await Until(() => Says(robin, "Clear the shed") == "For both of you · Jordan's part is done", ct);

        // Seen but not changed.
        jordan.Sign(instance, Settings(Areas.See));
        await Until(() => !robin.Sharing.MayChange("household", Areas.Lists), ct);
        // Then nothing is Robin's to do: what was is Jordan's, and what waited only for Robin is done.
        await Until(() => Todo(jordan, "Paint the hall") && Says(jordan, "Paint the hall") is null
            && (string?)Row(jordan, "Clear the shed")["status"] == "done", ct);
        Assert.Empty(jordan.Forward.Places().Doers);
        // Told of it, without buttons the house would refuse.
        var porch = loops.Add(Loops.Mine, LoopSource.Manual, "", "", null, "Fix the porch light", null, DateTimeOffset.Now, "manual:4")!.Value;
        outbox.Add(NotificationKind.Interrupt, "Porch", "It's out", "porch", subject: $"loop:{porch}");
        own.Poke();
        await Until(() => Told(robin) == 5, ct);
        await robin.NotifiedAsync(night, ct);
        Assert.Null(night.Shown["Porch"]);
        await Until(() => !instance.Settings.AccessOf("robin").May(Areas.Lists, change: true), ct);
        var recycling = facts.All().Single(f => f.Text.Contains("recycling", StringComparison.Ordinal)).Id;
        Assert.Equal(200, (await robin.Forward.SendAsync("household", "GET", "/api/house-facts", null, ct)).Status);
        Assert.Equal(403, (await robin.Forward.SendAsync("household", "DELETE", $"/api/house-facts/{recycling}", null, ct)).Status);
        // What the house refuses stays where it was.
        var theirs = robin.Thread.AddProfileFact("The spare key is with Pat");
        var no = await robin.House.MoveAsync([theirs.Id], robin.Thread, robin.Forward, ct);
        Assert.Contains("not change it", no.Error);
        Assert.Empty(no.Moved);
        Assert.Single(robin.Thread.ProfileFacts());

        // Forgotten by one, forgotten by both.
        Assert.Equal(200, (await jordan.Forward.SendAsync("household", "DELETE", $"/api/house-facts/{recycling}", null, ct)).Status);
        await Until(() => jordan.House.All().Count == 1 && robin.House.All().Count == 1, ct);

        // Turned off for Robin: gone from Robin's Delta, still on Jordan's, and there's no way round.
        jordan.Sign(instance, Settings(Areas.Off));
        await Until(() => robin.Picture.Get(gid) is null, ct);
        Assert.NotNull(jordan.Picture.Get(gid));
        await Until(() => robin.House.All().Count == 0 && Told(robin) == 0, ct);
        await Until(() => !jordan.Sharing.All()["household"].ContainsKey(Areas.Lists) && !robin.Sharing.All()["household"].ContainsKey(Areas.Lists), ct);
        Assert.Single(jordan.House.All());
        Assert.Equal(403, (await robin.Forward.SendAsync("household", "GET", "/api/house-facts", null, ct)).Status);
        Assert.Equal(403, (await robin.Forward.SendAsync("household", "POST", $"/api/loops/{bins}/snooze", new JsonObject(), ct)).Status);
        Assert.Null((await robin.Hub.CallAsync("household", "gather", new JsonObject { ["query"] = "bins" }, ct)).Result);
        var refused = ItemCommand.New(gid, "delete");
        robin.Commands.Send(refused);
        await Until(() => new WorkspaceStore(instance, WorkspaceInstance.MemberFolder("robin")).RecentAudit(50).Count > 0 && !robin.Waits(refused.Id), ct);
        Assert.NotNull(jordan.Picture.Get(gid));
        Assert.NotNull(loops.Source(bins));
        Assert.Equal(200, (await robin.Forward.SendAsync("household", "GET", "/api/shopping", null, ct)).Status);  // the rest is as it was

        // What Robin's Delta asked is in Robin's log, not the workspace's own, which goes to Jordan's devices.
        Assert.DoesNotContain(store.RecentAudit(200), e => e.Question.Contains("bins", StringComparison.Ordinal) || e.Question.Contains("owe", StringComparison.Ordinal));

        // No longer a member: the link ends, and nothing of theirs is kept.
        await share.PassAsync([], "", ct);
        Assert.Empty(instance.Config.Members);
        Assert.Null(secrets.Get(WorkspaceSecrets.HubTokenOf("robin")));
        await Until(() => jordan.Sharing.All().Count == 0, ct);
        await Until(() => new WorkspaceStore(instance, WorkspaceInstance.MemberFolder("robin")).RecentAudit(1).Count == 0, ct);
        Assert.True(jordan.Hub.Online("household"));
        await members.StopAsync(CancellationToken.None);
        await link.StopAsync(CancellationToken.None);
        await own.StopAsync(CancellationToken.None);
    }

    private static JsonObject Op(string kind, JsonObject data) => new()
    {
        ["id"] = Guid.NewGuid().ToString("N"), ["at"] = DateTimeOffset.UtcNow.ToString("o"), ["kind"] = kind, ["data"] = data,
    };

    private static async Task Until(Func<bool> done, CancellationToken ct)
    {
        while (!done())
        {
            await Task.Delay(50, ct);
        }
    }

    private static Dictionary<string, JsonElement> Input(object input) =>
        JsonSerializer.SerializeToElement(input).EnumerateObject().ToDictionary(p => p.Name, p => p.Value);

    private static PictureRecord Notice(string[] areas) => new(ItemId.Of("household", RecordKinds.Insight, "notify-1"),
        new JsonObject { ["kind"] = "notify", ["areas"] = new JsonArray([.. areas.Select(a => (JsonNode)a)]) }, null, Label.None, null);

    private static PictureRecord Finding(string kind) =>
        new(ItemId.Of("household", RecordKinds.Insight, 1), new JsonObject { ["kind"] = kind }, null, Label.None, null);

    private sealed class Fixed(string kind, params int[] ids) : IProjector
    {
        public int[]? Ids { get; set; } = ids;

        public string Kind => kind;

        public Task<IReadOnlyList<PictureRecord>?> ProjectAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<PictureRecord>?>(
            Ids is null ? null : [.. Ids.Select(i => new PictureRecord(ItemId.Of("household", kind, i), [], null, Label.None, null))]);
    }

    /// <summary>What someone was interrupted with, and its buttons; whether now is a time for what can wait.</summary>
    private sealed class Hours : IInterrupter
    {
        public bool Allow { get; set; } = true;

        public Dictionary<string, IReadOnlyList<NoticeAction>?> Shown { get; } = [];

        public Task<bool> TryNudgeAsync(string title, string message, string tag, CancellationToken ct, string? kind = null, string subject = "",
            IReadOnlyList<NoticeAction>? actions = null)
        {
            if (Allow)
            {
                Shown[title] = actions;
            }
            return Task.FromResult(Allow);
        }

        public void InterruptNow(string title, string message, string tag, string subject = "", IReadOnlyList<NoticeAction>? actions = null) => Shown[title] = actions;
    }

    /// <summary>What Robin's Delta was sent, and has.</summary>
    private sealed class Robin : IPictureSink
    {
        private readonly HashSet<string> _has = [];

        public List<PictureRecord> Seen { get; } = [];

        public bool Answers { get; set; } = true;

        public IEnumerable<string> Has => _has.Order(StringComparer.Ordinal);

        public Task<SinkResult> SendAsync(string feed, long seq, IReadOnlyList<PictureRecord> records, bool reset, CancellationToken ct)
        {
            Seen.AddRange(records);
            if (reset)
            {
                _has.Clear();
            }
            foreach (var r in records)
            {
                _ = r.Deleted ? _has.Remove(r.Id.ToString()) : _has.Add(r.Id.ToString());
            }
            return Task.FromResult(Answers ? SinkResult.Taken : SinkResult.NotNow);
        }
    }

    /// <summary>Someone's own Delta, with their phone approved.</summary>
    private sealed class APersonsDelta(SpokeServer server, SealingTests.TestDevice phone, string ownerPub, ECDsa owner) : IAsyncDisposable
    {
        public string OwnerPub => ownerPub;

        public string Url => server.Url;

        public DeltaOptions Options => server.Get<DeltaOptions>();

        public IHttpClientFactory Http => server.Get<IHttpClientFactory>();

        public HouseholdInvite Invite => server.Get<HouseholdInvite>();

        public ECDsa Owner => owner;

        public WorkspaceHub Hub => server.Get<WorkspaceHub>();

        public PictureStore Picture => server.Get<PictureStore>();

        public LoopsView Loops => server.Get<LoopsView>();

        public SharingView Sharing => server.Get<SharingView>();

        /// <summary>One round of its notifications, now (none of its background work runs here). Its quiet hours are the test's.</summary>
        public async Task<List<OutboxItem>> NotifiedAsync(IInterrupter interrupter, CancellationToken ct)
        {
            var outbox = server.Get<Outbox>();
            var before = (await outbox.WaitAsync(-1, TimeSpan.Zero, ct)).LastId;
            await new Attention(Options, Picture, outbox, interrupter, server.Get<Owners>(), NullLogger<Attention>.Instance, Sharing).PassAsync(DateTimeOffset.Now, ct);
            return (await outbox.WaitAsync(before, TimeSpan.Zero, ct)).Items;
        }

        public HouseFactsView House => server.Get<HouseFactsView>();

        public ThreadStore Thread => server.Get<ThreadStore>();

        public MemoryIndex Memory => server.Get<MemoryIndex>();

        public EngineForward Forward => server.Get<EngineForward>();

        public IItemCommands Commands => server.Get<IItemCommands>();

        public bool Waits(string command) => Commands.Has(command) && server.Get<IPendingCommands>().Pending().Count > 0;

        public static async Task<APersonsDelta> StartAsync(string folder, string person = "")
        {
            var server = await SpokeServer.StartAsync(new DeltaOptions { DataDirectory = folder, Person = person, Engine = false, HouseWorkspace = "household", OllamaUrl = "http://127.0.0.1:9" }, engineApi: true, map: (app, api) =>
            {
                HouseholdInvite.Map(app, api);
                app.MapPost("/api/pair", (PairRequest r, Devices devices) => devices.Pair(r.Code!, r.Name!, r.Kind!) is { Token: { } token }
                    ? Microsoft.AspNetCore.Http.Results.Ok(new { token }) : Microsoft.AspNetCore.Http.Results.BadRequest(new { error = "No." }));
            });
            var phone = new SealingTests.TestDevice("Pixel");
            var keys = server.Get<KeyDirectory>();
            var at = SealFormat.Now();
            Assert.Null(keys.Register(1, phone.Name, phone.AgreePub, phone.SignPub, at, SealFormat.B64u(phone.Sign(SealFormat.RegisterStatement(phone.KeyId, 1, at)))).Error);
            var (ownerPub, _, owner) = SealFormat.NewOwner();
            Assert.Null(keys.Setup(ownerPub, phone.KeyId, new KeySignature(SealFormat.Owner, at, SealFormat.SignWith(owner,
                SealFormat.EnrollStatement(phone.KeyId, phone.AgreePub, phone.SignPub, phone.Name, at, SealFormat.Owner)))));
            return new APersonsDelta(server, phone, ownerPub, owner);
        }

        /// <summary>With a code made on their phone, which carries the check of their own owner key.</summary>
        public void Pairs(HubPairing pairing, string name, string workspace = "household") =>
            pairing.Paired(server.Url, server.Pair(workspace), SealFormat.OwnerCheck(ownerPub, workspace), name);

        /// <summary>What their phone asks Household, sealed for it, and its sealed answer.</summary>
        public async Task<JsonObject> AskAsync(WorkspaceIdentity household, JsonObject request, CancellationToken ct)
        {
            var reply = SealFormat.ReplyRef("household");
            request["reply"] = reply;
            Assert.Null(Hub.AddInbound("household", SealFormat.SealInbound(SealFormat.InboundRef("household"), "household", household.AgreePub, phone.KeyId,
                DateTimeOffset.UtcNow, System.Text.Encoding.UTF8.GetBytes(request.ToJsonString()), phone.Sign), null));
            var kept = server.Get<SealedStore>();
            while (kept.Get(reply, phone.KeyId) is null)
            {
                await Task.Delay(50, ct);
            }
            return (JsonObject)JsonNode.Parse(SealFormat.Open(kept.Get(reply, phone.KeyId)!, household.SignPub, phone)!)!;
        }

        public void Unpair() => server.Get<Devices>().Revoke(Hub.Remove("household")!.Value);

        /// <summary>One of Delta's own services.</summary>
        public T Get<T>() where T : notnull => server.Get<T>();

        public void Approve(WorkspaceIdentity identity, string workspace = "household")
        {
            var at = SealFormat.Now();
            Assert.Null(server.Get<SealedStore>().ApproveWorkspace(workspace, new KeySignature(phone.KeyId, at,
                SealFormat.B64u(phone.Sign(SealFormat.WorkspaceStatement(workspace, identity.SignPub, at, phone.KeyId)))), server.Get<KeyDirectory>()));
        }

        /// <param name="held">The workspace, for its owner: newer than what it took last.</param>
        public void Sign(WorkspaceInstance? held, WorkspaceSettings settings, string workspace = "household")
        {
            var json = (settings with { Version = SealFormat.NextSettingsVersion(Math.Max(Hub.SettingsOf(workspace).Version,
                held?.Config.SettingsVersion ?? 0), DateTimeOffset.UtcNow) }).ToJson();
            var at = SealFormat.Now();
            Assert.Null(Hub.SaveSettings(workspace, json, new KeySignature(phone.KeyId, at,
                SealFormat.B64u(phone.Sign(SealFormat.SettingsStatement(workspace, json, at, phone.KeyId))))));
        }

        public async ValueTask DisposeAsync()
        {
            owner.Dispose();
            phone.Dispose();
            await server.DisposeAsync();
        }
    }
}
