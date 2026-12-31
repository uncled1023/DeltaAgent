using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Delta.Agent;
using Delta.Agent.Data;
using Delta.Agent.Picture;
using Delta.Sealing;
using Delta.Workspaces;
using Delta.Workspaces.Spoke;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Delta.Agent.Tests;

/// <summary>
/// The home moves from the user's own workspace to the house's (docs/architecture/household.md, "Moving what's there"): whole,
/// once however often it's asked for, sealed on the way, and with what a phone changed offline still arriving.
/// </summary>
public sealed class HomeMoveTests : IDisposable
{
    private const string Token = "ha-token-Thistledown-7";
    private const string Feed = "https://calendar.test/private-Thistledown/basic.ics";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "delta-homemove-" + Guid.NewGuid().ToString("N"));
    private readonly List<IDisposable> _open = [];

    public HomeMoveTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        _open.ForEach(o => o.Dispose());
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
    public async Task TheHomeMovesWholeAndTheRestStays()
    {
        var (own, house) = (Personal(), Make("household"));
        var milk = own.Shopping.Add("2 l oat milk", null, "the blue one", "Costco", ShoppingSource.App).Item;
        var eggs = own.Shopping.Add("eggs", null, null, null, ShoppingSource.App).Item;
        own.Shopping.SetStatus(eggs.Id, ShoppingStatus.Bought);
        own.Shopping.Dismiss("bread", 20, DateTimeOffset.Now);
        own.Play("Lights off", PlaybookTriggerKind.Presence, ActionKind.HomeControl);
        own.Play("Leaving text", PlaybookTriggerKind.Presence, ActionKind.SendText);
        own.Play("Morning note", PlaybookTriggerKind.Schedule, ActionKind.Notify);

        var offer = await own.Ask(new JsonObject { ["op"] = "home-offer" });
        Assert.True((bool)offer["home"]!);
        Assert.Equal((1, 1), ((int)offer["shopping"]!["open"]!, (int)offer["shopping"]!["history"]!));
        Assert.Equal(["errands"], offer["lists"]!.AsArray().Select(l => (string?)l));  // never the reminders
        Assert.Equal(["Mine", "Pat", "Birthdays", "school"], offer["calendars"]!.AsArray().Select(c => (string?)c!["name"]));
        Assert.Equal(["Lights off"], offer["playbooks"]!["move"]!.AsArray().Select(p => (string?)p));
        Assert.Equal(["Leaving text"], offer["playbooks"]!["stay"]!.AsArray().Select(p => (string?)p));

        var box = await Pack(own, house, All());
        // On the way it's sealed: neither Delta nor the browser reads the token, the address or the list.
        var sent = box.ToJsonString();
        Assert.All(new[] { Token, "Thistledown", "ha.test", "Milk", "milk" }, secret => Assert.DoesNotContain(secret, sent));  // whole words: three letters turn up in sealed text by chance
        var receipt = await Take(house, own, box);
        Assert.DoesNotContain("Thistledown", receipt.ToJsonString());

        // Until the first lets go, it's in both.
        Assert.Equal(Token, own.Secrets.Get(WorkspaceSecrets.HomeAssistant));
        Assert.Single(own.Shopping.OpenItems());
        Assert.Equal(0, (int)(await Done(own, house, receipt))["left"]!);

        var there = house.Instance.Config.Connectors;
        Assert.Equal("http://ha.test", there.HomeAssistantUrl);
        Assert.Equal(Token, house.Secrets.Get(WorkspaceSecrets.HomeAssistant));
        Assert.True(there.HomeControl);
        Assert.Equal(["person.jordan"], there.People);
        Assert.Equal("todo.shopping_list", there.ShoppingInbox);
        Assert.Equal(["errands"], there.TodoLists.Keys);
        Assert.Equal(["calendar.pat"], there.SharedCalendars["Pat"]);
        Assert.Equal(["calendar.birthdays"], there.Birthdays);
        Assert.Empty(there.Calendars);  // Jordan's own wasn't picked
        Assert.Equal(new IcalConnector("school", "Pat"), Assert.Single(there.Ical));
        Assert.Equal(Feed, house.Secrets.Get("ical-school"));
        var moved = Assert.Single(house.Shopping.OpenItems());
        Assert.Equal((milk.Name, milk.Quantity, "the blue one", "Costco", milk.Added), (moved.Name, moved.Quantity, moved.Note, moved.Store, moved.Added));
        Assert.Equal("Eggs", Assert.Single(house.Shopping.RecentlyBought(7, DateTimeOffset.Now)).Name);
        using (var db = EngineDb.Open(house.Options))
        {
            Assert.Equal("Lights off", Assert.Single(db.Playbooks).Name);
            Assert.Equal("bread", Assert.Single(db.ShoppingDismissals).Key);
        }

        var left = own.Instance.Config.Connectors;
        Assert.False(left.HomeControl);
        Assert.Null(left.ShoppingInbox);
        Assert.Empty(left.People);
        Assert.Empty(left.Ical);
        Assert.False(own.Secrets.Has("ical-school"));
        Assert.Equal(["calendar.mine"], left.Calendars);
        Assert.Equal(["reminders"], left.TodoLists.Keys);
        Assert.Equal("http://ha.test", left.HomeAssistantUrl);  // the reminders and Jordan's calendar are still there
        Assert.True(own.Secrets.Has(WorkspaceSecrets.HomeAssistant));
        Assert.Empty(own.Shopping.OpenItems());
        using (var db = EngineDb.Open(own.Options))
        {
            Assert.Equal(["Leaving text", "Morning note"], db.Playbooks.Where(p => !p.Removed).Select(p => p.Name).Order().ToList());
        }
        // Each database was copied aside as it was.
        Assert.Single(Directory.GetFiles(Path.Combine(house.Instance.DataDirectory, "database-backups"), "*.db"));
        Assert.Single(Directory.GetFiles(Path.Combine(own.Instance.DataDirectory, "database-backups"), "*.db"));
    }

    [Fact]
    public async Task MovedAgainNothingIsDoubledAndWhatChangedMeanwhileIsKept()
    {
        var (own, house) = (Personal(), Make("household"));
        var milk = own.Shopping.Add("milk", null, null, null, ShoppingSource.App).Item;
        var rice = own.Shopping.Add("rice", null, null, null, ShoppingSource.App).Item;
        var batteries = house.Shopping.Add("batteries", null, null, null, ShoppingSource.App).Item;
        own.Shopping.Add("batteries", null, "AA", null, ShoppingSource.App);
        own.Play("Lights off", PlaybookTriggerKind.Presence, ActionKind.HomeControl);

        // Taken, and then it stopped: nobody told the first. Robin buys the milk; Jordan notes something on the rice.
        await Take(house, own, await Pack(own, house, All()));
        Assert.Equal(3, house.Shopping.OpenItems().Count);
        Assert.Equal("AA", house.Shopping.Get(batteries.Id)!.Note);
        house.Shopping.SetStatus(house.Shopping.Find("milk")!.Id, ShoppingStatus.Bought);
        own.Shopping.Edit(rice.Id, null, "2 kg", null, null);

        // Again, from the start. One more thing is added after it was packed.
        var receipt = await Take(house, own, await Pack(own, house, All()));
        Assert.Equal(["Batteries", "Rice"], house.Shopping.OpenItems().Select(i => i.Name).Order());
        Assert.Equal("2 kg", house.Shopping.Find("rice")!.Quantity);
        own.Shopping.Add("soap", null, null, null, ShoppingSource.App);
        own.Shopping.Edit(milk.Id, null, null, "whole", null);
        Assert.Equal(2, (int)(await Done(own, house, receipt))["left"]!);
        Assert.Equal(["Milk", "Soap"], own.Shopping.OpenItems().Select(i => i.Name).Order());
        // Told twice (the answer was lost): the same.
        Assert.Equal(2, (int)(await Done(own, house, receipt))["left"]!);

        // The next move brings those along, and the house keeps one of each.
        receipt = await Take(house, own, await Pack(own, house, new JsonObject { ["shopping"] = true }));
        Assert.Equal(0, (int)(await Done(own, house, receipt))["left"]!);
        Assert.Empty(own.Shopping.OpenItems());
        Assert.Equal(["Batteries", "Milk", "Rice", "Soap"], house.Shopping.OpenItems().Select(i => i.Name).Order());
        using var db = EngineDb.Open(house.Options);
        Assert.Equal(4, db.ShoppingItems.Count());
        Assert.Single(db.Playbooks);
    }

    [Fact]
    public async Task OnlyTheHouseItWasSealedForTakesItAndOnlyWhenItCan()
    {
        var (own, house, other) = (Personal(), Make("household"), Make("cabin"));
        own.Shopping.Add("milk", null, null, null, ShoppingSource.App);
        var box = await Pack(own, house, All());

        async Task Refused(Place place, string why, JsonNode? sealedBox = null, string? sign = null)
        {
            var before = place.Instance.Config.Connectors.HomeAssistantUrl;
            var reply = await place.Ask(new JsonObject { ["op"] = "home-take", ["from"] = "personal", ["sign"] = sign ?? own.Identity.SignPub, ["box"] = (sealedBox ?? box).DeepClone() });
            Assert.False((bool)reply["ok"]!);
            Assert.Contains(why, (string?)reply["error"]);
            Assert.Equal(before, place.Instance.Config.Connectors.HomeAssistantUrl);
            Assert.Empty(place.Shopping.OpenItems());
        }

        await Refused(other, "doesn't check out");
        await Refused(house, "doesn't check out", sign: other.Identity.SignPub);
        // Not Open: each person's Delta couldn't read the home there.
        TestSettings.Put(house.Instance, new WorkspaceSettings { Out = "cleaned" });
        await Refused(house, "Set household to Open");
        TestSettings.Put(house.Instance, new WorkspaceSettings { Out = "full" });
        // Another house's Home Assistant, and another list by the same name.
        house.Instance.Update(c => c with { Connectors = new WorkspaceConnectors { HomeAssistantUrl = "http://other.test" } });
        await Refused(house, "another Home Assistant");
        house.Secrets.Set(WorkspaceSecrets.HomeAssistant, Token);
        house.Instance.Update(c => c with { Connectors = new WorkspaceConnectors { HomeAssistantUrl = "http://ha.test", TodoLists = new() { ["errands"] = "todo.other" } } });
        await Refused(house, "another list called errands");
        house.Instance.Update(c => c with { Connectors = new WorkspaceConnectors { HomeAssistantUrl = "http://ha.test", TodoLists = new() { ["groceries"] = "todo.shopping_list" } } });
        await Refused(house, "its list called groceries too");
        house.Instance.Update(c => c with { Connectors = new WorkspaceConnectors() });
        // Its engine isn't running: there's nowhere to keep it.
        house.Secrets.Delete(WorkspaceSecrets.Anthropic);
        await Refused(house, "model key");
        house.Secrets.Set(WorkspaceSecrets.Anthropic, "sk-test");

        // A Sealed workspace gives nothing.
        TestSettings.Put(own.Instance, WorkspaceSettings.Tightest);
        var ask = All();
        (ask["op"], ask["to"], ask["agree"]) = ("home-pack", "household", house.Identity.AgreePub);
        Assert.Contains("isn't Open", (string?)(await own.Ask(ask))["error"]);
    }

    [Fact]
    public async Task WhatsHiddenFromSomeoneIsStillHiddenFromThemWhereItGoes()
    {
        var (first, second) = (Personal(), Make("household"));
        var candles = first.Shopping.Add("candles", null, null, null, ShoppingSource.App).Item;
        using (var db = EngineDb.Open(first.Options))
        {
            Hiding.Place(db, RecordKinds.Shopping, candles.Id, candles.Name, new HiddenFrom(["sam"]));
        }
        second.Shopping.Add("candles", null, null, null, ShoppingSource.App);  // its own, which everyone sees
        // Asked for twice: hidden once.
        await Take(second, first, await Pack(first, second, All()));
        await Done(first, second, await Take(second, first, await Pack(first, second, All())));
        Assert.Equal(2, second.Shopping.OpenItems().Count);
        using (Viewer.As("sam"))
        {
            Assert.Single(second.Shopping.OpenItems());
        }
        using (var db = EngineDb.Open(second.Options))
        {
            Assert.Equal(["sam"], Assert.Single(db.Hidden).From!);
        }
        using (var db = EngineDb.Open(first.Options))
        {
            Assert.Empty(db.Hidden);
        }
    }

    [Fact]
    public async Task WithNothingLeftThereItKeepsNoKeyToTheHouse()
    {
        var (own, house) = (Personal(), Make("household"));
        own.Instance.Update(c => c with { Connectors = c.Connectors with { Calendars = [], TodoLists = new() { ["errands"] = "todo.errands" } } });
        await Done(own, house, await Take(house, own, await Pack(own, house, All())));
        Assert.Null(own.Instance.Config.Connectors.HomeAssistantUrl);
        Assert.False(own.Secrets.Has(WorkspaceSecrets.HomeAssistant));
    }

    [Fact]
    public async Task WhatAPhoneChangedOfflineArrivesWhereTheListIsNow()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var ct = cts.Token;
        await using var delta = await SpokeServer.StartAsync(new DeltaOptions
        {
            DataDirectory = Path.Combine(_dir, "delta"), Engine = false, DefaultWorkspace = "personal", HouseWorkspace = "household",
        }, engineApi: true);
        // Jordan's phone, approved on their Delta; what it signs is what the workspaces take.
        using var phone = new SealingTests.TestDevice("Pixel");
        var keys = delta.Get<KeyDirectory>();
        var at = SealFormat.Now();
        Assert.Null(keys.Register(1, phone.Name, phone.AgreePub, phone.SignPub, at, SealFormat.B64u(phone.Sign(SealFormat.RegisterStatement(phone.KeyId, 1, at)))).Error);
        var (ownerPub, _, ownerKey) = SealFormat.NewOwner();
        _open.Add(ownerKey);
        Assert.Null(keys.Setup(ownerPub, phone.KeyId, new KeySignature(SealFormat.Owner, at, SealFormat.SignWith(ownerKey,
            SealFormat.EnrollStatement(phone.KeyId, phone.AgreePub, phone.SignPub, phone.Name, at, SealFormat.Owner)))));
        var (own, house) = (Personal((ownerPub, ownerKey)), Make("household", (ownerPub, ownerKey)));
        await using var ownRuns = await Run(own, delta, phone, ct);
        var houseRuns = await Run(house, delta, phone, ct);
        var sync = delta.Get<Sync>();
        static SyncOp Op(string kind, JsonObject data) => new(Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow, kind, data);
        async Task<SyncResult> Send(SyncOp op) => Assert.Single(await sync.ApplyAsync(new SyncBatch("Pixel", DateTimeOffset.UtcNow, [op]), ct));

        // Before the move: the house has things of its own, so the same number means something else there.
        var candles = house.Shopping.Add("candles", null, null, null, ShoppingSource.App).Item;
        var milk = own.Shopping.Add("milk", null, null, null, ShoppingSource.App).Item;
        Assert.Equal(candles.Id, milk.Id);
        var tea = await Send(Op("shopping.add", new JsonObject { ["name"] = "tea", ["ref"] = "local:tea", ["in"] = "personal" }));
        Assert.True(tea.Status == SyncStatus.Applied, tea.Note);

        await Done(own, house, await Take(house, own, await Pack(own, house, All())));

        // At the store with no signal, on the list as the phone had it: by its old number, by the name the phone gave it, and new.
        var bought = await Send(Op("shopping.status", new JsonObject { ["id"] = milk.Id, ["status"] = "bought", ["in"] = "personal" }));
        Assert.Equal(SyncStatus.Applied, bought.Status);
        Assert.Equal(SyncStatus.Applied, (await Send(Op("shopping.status", new JsonObject { ["id"] = "local:tea", ["status"] = "bought", ["in"] = "personal" }))).Status);
        Assert.Equal(SyncStatus.Applied, (await Send(Op("shopping.add", new JsonObject { ["name"] = "jam", ["ref"] = "local:jam", ["in"] = "personal" }))).Status);
        Assert.Equal(["Candles", "Jam"], house.Shopping.OpenItems().Select(i => i.Name).Order());
        Assert.Equal(["Milk", "Tea"], house.Shopping.RecentlyBought(7, DateTimeOffset.Now).Select(i => i.Name).Order());
        Assert.Empty(own.Shopping.OpenItems());

        // While the house can't be reached it isn't lost: the phone keeps it, and sends the same again.
        await houseRuns.DisposeAsync();
        var soap = Op("shopping.add", new JsonObject { ["name"] = "soap", ["in"] = "personal" });
        Assert.Equal(SyncStatus.Failed, (await Send(soap)).Status);
        await using var back = await Run(house, delta, phone, ct);
        Assert.Equal(SyncStatus.Applied, (await Send(soap)).Status);
        Assert.Equal(SyncStatus.Applied, (await Send(soap)).Status);  // it didn't hear back: the first answer, nothing twice
        Assert.Single(house.Shopping.OpenItems(), i => i.Name == "Soap");
        // Delta itself kept nothing of the house's.
        Assert.All(Directory.GetFiles(Path.Combine(_dir, "delta"), "*", SearchOption.AllDirectories), f =>
            Assert.DoesNotContain("Thistledown", Read(f)));
    }

    // ---- the places ------------------------------------------------------------------------------------------------------------

    /// <summary>What's picked: everything but Jordan's own calendar.</summary>
    private static JsonObject All() => new()
    {
        ["home"] = true, ["shopping"] = true, ["lists"] = new JsonArray("errands", "reminders"),
        ["calendars"] = new JsonArray("calendar.pat", "calendar.birthdays", DeltaOptions.IcalPrefix + "school"),
    };

    private static async Task<JsonNode> Pack(Place from, Place to, JsonObject picked)
    {
        (picked["op"], picked["to"], picked["agree"]) = ("home-pack", to.Instance.Name, to.Identity.AgreePub);
        return Ok(await from.Ask(picked))["box"]!;
    }

    private static async Task<JsonNode> Take(Place to, Place from, JsonNode box) =>
        Ok(await to.Ask(new JsonObject { ["op"] = "home-take", ["from"] = from.Instance.Name, ["sign"] = from.Identity.SignPub, ["box"] = box.DeepClone() }))["receipt"]!;

    private static async Task<JsonObject> Done(Place from, Place to, JsonNode receipt) =>
        Ok(await from.Ask(new JsonObject { ["op"] = "home-done", ["to"] = to.Instance.Name, ["receipt"] = receipt.DeepClone() }));

    private static JsonObject Ok(JsonObject reply)
    {
        Assert.True((bool?)reply["ok"] == true, (string?)reply["error"]);
        return reply;
    }

    private Place Personal((string, ECDsa)? owner = null)
    {
        var place = Make("personal", owner);
        place.Instance.Update(c => c with
        {
            Connectors = new WorkspaceConnectors
            {
                HomeAssistantUrl = "http://ha.test", HomeControl = true, People = ["person.jordan"], ShoppingInbox = "todo.shopping_list",
                TodoLists = new() { ["errands"] = "todo.errands", ["reminders"] = "todo.reminders" }, Calendars = ["calendar.mine"],
                SharedCalendars = new() { ["Pat"] = ["calendar.pat"] }, Birthdays = ["calendar.birthdays"], Ical = [new IcalConnector("school", "Pat")],
            },
        });
        place.Secrets.Set(WorkspaceSecrets.HomeAssistant, Token);
        place.Secrets.Set("ical-school", Feed);
        return place;
    }

    private Place Make(string name, (string, ECDsa)? owner = null)
    {
        var instance = new WorkspaceInstance(name, Path.Combine(_dir, name), machineScope: false);
        TestSettings.Put(instance, new WorkspaceSettings { Out = "full", Actions = "act" }, owner);
        var secrets = new WorkspaceSecrets(instance);
        secrets.Set(WorkspaceSecrets.Anthropic, "sk-test");
        var identity = WorkspaceIdentity.Load(secrets);
        _open.Add(identity);
        var defaults = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Delta:DataDirectory"] = Path.Combine(_dir, "machine") }).Build();
        var setup = new WorkspaceSetup(instance, secrets, () => "running", new Outside(), defaults) { Identity = identity };
        return new Place(instance, secrets, identity, setup, WorkspaceEngine.Options(instance, secrets, defaults));
    }

    private sealed record Place(WorkspaceInstance Instance, WorkspaceSecrets Secrets, WorkspaceIdentity Identity, WorkspaceSetup Setup, DeltaOptions Options)
    {
        public Shopping Shopping { get; } = new(Options, new Activity(Options), NullLogger<Shopping>.Instance);

        public async Task<JsonObject> Ask(JsonObject request) => (await Setup.RunAsync((JsonObject)request.DeepClone(), CancellationToken.None)).Reply;

        public void Play(string name, PlaybookTriggerKind trigger, ActionKind step)
        {
            using var db = EngineDb.Open(Options);
            var row = new Playbook { Name = name, TriggerKind = trigger, Created = DateTimeOffset.Now };
            row.StepsJson = System.Text.Json.JsonSerializer.Serialize(new[] { new PlaybookStep(step, name, []) }, System.Text.Json.JsonSerializerOptions.Web);
            db.Playbooks.Add(row);
            db.SaveChanges();
        }
    }

    /// <summary>The workspace's engine and its pages, connected to Delta, with nothing in the background.</summary>
    private static async Task<Running> Run(Place place, SpokeServer delta, SealingTests.TestDevice phone, CancellationToken ct)
    {
        delta.PairWith(place.Instance, place.Secrets);
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(k => k.Listen(IPAddress.Loopback, 0));
        builder.Services.AddSingleton<EnginePages>();
        var before = builder.Services.Where(d => d.ServiceType == typeof(IHostedService)).ToList();
        Assert.True(WorkspaceEngine.Add(builder.Services, place.Instance, place.Secrets));
        foreach (var work in builder.Services.Where(d => d.ServiceType == typeof(IHostedService) && !before.Contains(d)).ToList())
        {
            builder.Services.Remove(work);
        }
        var engine = builder.Build();
        var pages = engine.MapGroup("/api");
        EnginePages.Guard(pages);
        EngineApi.Map(pages, engine.Services.GetRequiredService<DeltaOptions>());
        await engine.StartAsync(ct);
        var store = new WorkspaceStore(place.Instance);
        var connection = new HubConnection(place.Instance, place.Secrets);
        var link = new HubLink(place.Instance, place.Secrets, place.Identity, store, () => null, [], NullLogger<HubLink>.Instance, connection)
        {
            Calls = WorkspaceCalls.From(engine.Services, place.Instance, place.Identity, store, NullLogger<HubLink>.Instance, secrets: place.Secrets),
        };
        await link.StartAsync(ct);
        var (hub, name) = (delta.Get<WorkspaceHub>(), place.Instance.Name);
        while (!hub.Online(name))
        {
            await Task.Delay(50, ct);
        }
        var json = (new WorkspaceSettings { Out = "full", Actions = "act" } with
        {
            Version = SealFormat.NextSettingsVersion(Math.Max(hub.SettingsOf(name).Version, place.Instance.Config.SettingsVersion ?? 0), DateTimeOffset.UtcNow),
        }).ToJson();
        var at = SealFormat.Now();
        Assert.Null(hub.SaveSettings(name, json, new KeySignature(phone.KeyId, at, SealFormat.B64u(phone.Sign(SealFormat.SettingsStatement(name, json, at, phone.KeyId))))));
        while (!place.Instance.Settings.Open || place.Instance.Config.SettingsBy != phone.KeyId)
        {
            await Task.Delay(50, ct);
        }
        return new Running(engine, link, connection);
    }

    private sealed class Running(WebApplication engine, HubLink link, HubConnection connection) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await link.StopAsync(CancellationToken.None);
            link.Dispose();
            connection.Dispose();
            await engine.DisposeAsync();
        }
    }

    /// <summary>What's in a file; nothing in one that's gone (SQLite removes a database's -wal and -shm with its last connection,
    /// which another test may close).</summary>
    private static string Read(string file)
    {
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.Latin1);
            return reader.ReadToEnd();
        }
        catch (FileNotFoundException)
        {
            return "";
        }
    }

    /// <summary>Home Assistant and a calendar's secret address.</summary>
    private sealed class Outside : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            static HttpResponseMessage Text(string text, string type) => new(HttpStatusCode.OK) { Content = new StringContent(text, Encoding.UTF8, type) };
            var url = request.RequestUri!.ToString();
            if (url == Feed)
            {
                return Task.FromResult(Text("BEGIN:VCALENDAR\r\nVERSION:2.0\r\nPRODID:-//test//EN\r\nEND:VCALENDAR\r\n", "text/calendar"));
            }
            if (url != "http://ha.test/api/states")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }
            if (request.Headers.Authorization?.Parameter != Token)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            }
            static JsonObject State(string id, string name) => new() { ["entity_id"] = id, ["state"] = "on", ["attributes"] = new JsonObject { ["friendly_name"] = name } };
            return Task.FromResult(Text(new JsonArray(State("calendar.mine", "Mine"), State("calendar.pat", "Pat"), State("calendar.birthdays", "Birthdays"),
                State("todo.errands", "Errands"), State("todo.reminders", "Reminders"), State("todo.shopping_list", "Shopping list"),
                State("person.jordan", "Jordan")).ToJsonString(), "application/json"));
        }
    }
}
