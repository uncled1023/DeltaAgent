using System.Text.Json.Nodes;
using Delta.Agent;
using Delta.Sealing;
using Delta.Workspaces;
using Delta.Workspaces.Spoke;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Delta.Agent.Tests;

/// <summary>
/// Delta's calls on a workspace (docs/orchestrator.md, the protocol; stage D1): <c>tool</c> and <c>tools</c> (chat runs an Open
/// workspace's tools), <c>gather</c> (its own text: plain from an Open one; from a Sealed one, structure for Delta and the
/// passages sealed for the devices) and <c>fetch</c> (one item's raw content, Open only). Over the wire both ways.
/// </summary>
public sealed class WorkspaceCallsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "delta-calls-" + Guid.NewGuid().ToString("N"));

    public WorkspaceCallsTests() => Directory.CreateDirectory(_dir);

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

    [Theory]
    [MemberData(nameof(SpokeServer.Transports), MemberType = typeof(SpokeServer))]
    public async Task OpenAnswersInPlainAndSealedSendsOnlyStructure(string transport)
    {
        // The workspace, its engine, and one thing saved there.
        var instance = new WorkspaceInstance("board", Path.Combine(_dir, "board"), machineScope: false);
        var (ownerPub, _, owner) = SealFormat.NewOwner();
        instance.Update(c => c with
        {
            Connectors = new WorkspaceConnectors { HomeAssistantUrl = "http://ha.local:8123", Calendars = ["calendar.board"], HomeControl = true },
        });
        TestSettings.Put(instance, new WorkspaceSettings { Out = "full" }, (ownerPub, owner));
        var secrets = new WorkspaceSecrets(instance);
        secrets.Set(WorkspaceSecrets.Anthropic, "sk-test");
        secrets.Set(WorkspaceSecrets.HomeAssistant, "ha-token");
        var services = new ServiceCollection();
        services.AddLogging(b => b.ClearProviders());
        Assert.True(WorkspaceEngine.Add(services, instance, secrets));
        services.AddHttpClient<HomeAssistant>().ConfigurePrimaryHttpMessageHandler(() => new FakeHouse());  // its Home Assistant
        await using var engine = services.BuildServiceProvider();
        var captures = engine.GetRequiredService<Captures>();
        engine.GetRequiredService<Shopping>().Add("paper towels", null, null, "Costco", ShoppingSource.App);
        var note = await captures.AddAsync(new CaptureInput(Text: "The storage unit's gate code is 4826."), CancellationToken.None);
        using (var db = Delta.Agent.Data.EngineDb.Open(engine.GetRequiredService<DeltaOptions>()))
        {
            db.CapturePassages.Add(new CapturePassage { CaptureId = note.Id, Index = 0, Text = "The storage unit's gate code is 4826." });
            db.SaveChanges();  // as its reading leaves it (reading needs a model)
        }

        // A correction: an item the user said wasn't theirs.
        engine.GetRequiredService<MailTriage>().EnsureReady();
        var loop = engine.GetRequiredService<Loops>().Add(Loops.Mine, LoopSource.Email, "board", "Pat", "pat@board.org", "Order the chairs", null, DateTimeOffset.Now, "m1@board.org")!.Value;
        Assert.True(engine.GetRequiredService<Corrections>().ApplyUserStatus(loop, LoopStatus.NotMine, LoopReason.SomeoneElse, "test"));

        // Delta, with the user's phone approved, and the board's settings signed Open.
        var options = new DeltaOptions { DataDirectory = Path.Combine(_dir, "delta"), Engine = false };
        await using var server = await SpokeServer.StartAsync(options);
        using var phone = new SealingTests.TestDevice("Pixel");
        var keys = server.Get<KeyDirectory>();
        var at = SealFormat.Now();
        Assert.Null(keys.Register(1, phone.Name, phone.AgreePub, phone.SignPub, at, SealFormat.B64u(phone.Sign(SealFormat.RegisterStatement(phone.KeyId, 1, at)))).Error);
        using (owner)
        {
            Assert.Null(keys.Setup(ownerPub, phone.KeyId, new KeySignature(SealFormat.Owner, at, SealFormat.SignWith(owner,
                SealFormat.EnrollStatement(phone.KeyId, phone.AgreePub, phone.SignPub, phone.Name, at, SealFormat.Owner)))));
        }
        using var identity = WorkspaceIdentity.Load(secrets);
        var store = new WorkspaceStore(instance);
        HubLink Link(HubConnection connection) => new(instance, secrets, identity, store, () => null, [], NullLogger<HubLink>.Instance, connection)
        {
            Calls = new WorkspaceCalls(instance, identity, store, engine.GetRequiredService<DeltaTools>(), captures, null, NullLogger<HubLink>.Instance,
                engine.GetRequiredService<Corrections>(), engine.GetRequiredService<SelfTuning>(), ha: engine.GetRequiredService<HomeAssistant>(),
                errands: engine.GetRequiredService<Errands>(), homeTools: engine.GetRequiredService<HomeTools>(), shopping: engine.GetRequiredService<Shopping>()),
        };
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var hub = server.Get<WorkspaceHub>();
        void Sign(WorkspaceSettings settings)
        {
            // As a device does: newer than the settings it changed (the ones in force here and on Delta).
            var json = (settings with { Version = SealFormat.NextSettingsVersion(Math.Max(hub.SettingsOf("board").Version,
                instance.Config.SettingsVersion ?? 0), DateTimeOffset.UtcNow) }).ToJson();
            var when = SealFormat.Now();
            Assert.Null(hub.SaveSettings("board", json, new KeySignature(phone.KeyId, when,
                SealFormat.B64u(phone.Sign(SealFormat.SettingsStatement("board", json, when, phone.KeyId))))));
        }
        // It connects (Delta has it Sealed, so it tightens to that); the user's phone signs it Open; it takes that when it next looks.
        using (var firstConnection = server.Connect(instance, secrets, transport))
        using (var first = Link(firstConnection))
        {
            await first.StartAsync(cts.Token);
            while (!hub.Online("board"))
            {
                await Task.Delay(50, cts.Token);
            }
            await first.StopAsync(CancellationToken.None);
        }
        Assert.Null(server.Get<SealedStore>().ApproveWorkspace("board", new KeySignature(phone.KeyId, at,
            SealFormat.B64u(phone.Sign(SealFormat.WorkspaceStatement("board", identity.SignPub, at, phone.KeyId)))), keys));
        Sign(new WorkspaceSettings { Out = "full" });
        using var connection = server.Connect(instance, secrets, transport);
        using var link = Link(connection);
        await link.StartAsync(cts.Token);
        while (!instance.Settings.Open)
        {
            await Task.Delay(50, cts.Token);
        }
        // Signed again while it's connected: it takes them at once, not at its next refresh minutes later.
        Sign(new WorkspaceSettings { Out = "full", Names = ["Acme"] });
        using (var soon = CancellationTokenSource.CreateLinkedTokenSource(cts.Token))
        {
            soon.CancelAfter(TimeSpan.FromSeconds(15));
            while (!instance.Settings.Names.Contains("Acme"))
            {
                await Task.Delay(50, soon.Token);
            }
        }

        // Open: its tools that read (it may only read), run for Delta; others refused.
        var tools = await hub.CallAsync("board", "tools", [], cts.Token);
        Assert.True(tools.Result is not null, tools.Problem ?? tools.ForDelta);
        var names = (tools.Result?["tools"] as JsonArray ?? []).Select(t => (string?)t?["name"]).ToList();
        Assert.Contains("recentNotes", names);
        Assert.DoesNotContain("addTodo", names);
        var ran = await hub.CallAsync("board", "tool", new JsonObject { ["tool"] = "recentNotes", ["input"] = new JsonObject { ["days"] = 7 } }, cts.Token);
        Assert.Null(ran.Problem);
        Assert.Contains($"note #{note.Id}", (string?)ran.Result?["output"]);
        Assert.IsType<JsonArray>(ran.Result?["cards"]);  // the cards it made come back with what it said
        var refused = await hub.CallAsync("board", "tool", new JsonObject { ["tool"] = "addTodo", ["input"] = new JsonObject() }, cts.Token);
        Assert.Null(refused.Result);
        Assert.Contains("may only read", refused.ForDelta);

        // Delta without an engine of its own: chat's tools on your data are the board's (it's the default), run there; its
        // own (memory, the phone, the workspaces) stay here.
        options.DefaultWorkspace = "board";
        var chatTools = server.Get<DeltaTools>();
        await chatTools.RefreshRemoteAsync();  // in the background for chat; awaited here for the list
        var offered = chatTools.Definitions.Select(t => t.TryPickTool(out var tool) ? tool.Name : "").ToList();
        Assert.Contains("recentNotes", offered);
        Assert.Contains("searchMemory", offered);
        Assert.DoesNotContain("addTodo", offered);  // the board may only read
        var labels = chatTools.CollectLabels();
        var viaBoard = await chatTools.RunAsync("recentNotes", new Dictionary<string, System.Text.Json.JsonElement>
        {
            ["days"] = System.Text.Json.JsonDocument.Parse("7").RootElement,
        }, cts.Token);
        Assert.Contains($"note #{note.Id}", viaBoard);
        Assert.Contains("board", labels.Value.Parts);  // what it said is the board's
        Assert.StartsWith("Failed", await chatTools.RunAsync("addTodo", new Dictionary<string, System.Text.Json.JsonElement>(), cts.Token));
        // The house is the board's too (Delta has no Home Assistant of its own): where home is, and what to do at a store (its
        // shopping list); a home command, which may change the house, only from a workspace that may act.
        var house = server.Get<Home>();
        Assert.Equal(new HomeZone(39.78, -89.65, 150), await house.ZoneAsync(cts.Token));
        Assert.Equal([new HomePerson("Pat", true), new HomePerson("Lee", null)], await house.PeopleAsync(cts.Token));  // who's home, the same way
        Assert.Null(await house.ConverseAsync("turn off the porch light", cts.Token));  // the board may only read
        // A guest at a voice device has the board's house too, over the same link: less of it, and only reading here.
        Assert.True(await engine.GetRequiredService<HomeTools>().RefreshAsync(cts.Token));
        var guests = server.Get<IGuestTools>();
        Assert.Equal([HomeTools.LiveContext, GuestTools.WeatherTool, GuestTools.AskOwnerTool], (await guests.ListAsync(cts.Token)).Select(t => t.Name));
        var seen = await guests.RunAsync(HomeTools.LiveContext, new Dictionary<string, System.Text.Json.JsonElement>(), "5:kitchen", cts.Token);
        Assert.Contains("Porch light", seen.Value);
        Assert.DoesNotContain("Front door", seen.Value);
        Assert.Equal(Delta.Agent.Compartments.Label.House.Parts, seen.Label.Parts);
        Assert.StartsWith("Failed", (await guests.RunAsync("homeTurnOn", new Dictionary<string, System.Text.Json.JsonElement>(), "5:kitchen", cts.Token)).Value);
        Assert.StartsWith("Failed", (await guests.RunAsync("recentNotes", new Dictionary<string, System.Text.Json.JsonElement>(), "5:kitchen", cts.Token)).Value);
        server.Get<MailTriage>().EnsureReady();  // Delta's own tables, as at its start
        var atCostco = await server.Get<Errands>().ForKindAsync(PlaceKind.General, "Costco Wholesale", DateTime.Today, cts.Token);
        Assert.Equal(("Paper towels", Errands.ShoppingWhy), (Assert.Single(atCostco).Text, atCostco[0].Why));

        // Gather: plain passages, each with its global id; fetch gives that item in full.
        var gathered = await hub.GatherAsync("gate code", 8, cts.Token);
        var (who, found) = Assert.Single(gathered);
        Assert.Equal("board", who);
        var passage = Assert.IsType<JsonObject>(Assert.Single((JsonArray)found.Result!["passages"]!));
        Assert.Equal($"board:note:{note.Id}", (string?)passage["gid"]);
        Assert.Contains("4826", (string?)passage["text"]);
        Assert.Null(found.Ref);
        var fetched = await hub.CallAsync("board", "fetch", new JsonObject { ["gid"] = $"board:note:{note.Id}" }, cts.Token);
        Assert.Contains("4826", (string?)fetched.Result?["text"]);
        Assert.Null((await hub.CallAsync("board", "fetch", new JsonObject { ["gid"] = "personal:note:1" }, cts.Token)).Result);

        // Learning together: its corrections, and a draft of the rules judged there (one it has no correction for: no verdict).
        var learning = new WorkspaceLearning(hub, NullLogger<WorkspaceLearning>.Instance);
        var shared = Assert.Single(await learning.LabelsAsync(cts.Token));
        Assert.Equal(("board", loop, Corrections.Wrong), (shared.Owner, shared.Label.LoopId, shared.Label.Verdict));
        Assert.Contains("Order the chairs", shared.Label.Item);
        var judged = await learning.JudgeAsync("board", [loop + 1000], ["• one rule", "• another"], cts.Token);
        Assert.Equal([null, null], judged[loop + 1000]);

        // A guest adds to its shopping list only once it may act, and its history says a guest did.
        var towels = new Dictionary<string, System.Text.Json.JsonElement>
        {
            ["items"] = System.Text.Json.JsonDocument.Parse("""[{"name":"paper towels"},{"name":"oat milk","quantity":"2"}]""").RootElement,
        };
        async Task<string> AddAsync()
        {
            using var guest = ChangeScope.Begin(ChangeBy.Guest, "chat", "Kitchen");  // as a guest's turn does
            return (await guests.RunAsync(GuestHouse.ShoppingTool, towels, "5:kitchen", cts.Token)).Value;
        }
        Assert.StartsWith("Failed", await AddAsync());
        Assert.Single(engine.GetRequiredService<Shopping>().OpenItems());
        Sign(new WorkspaceSettings { Out = "full", Actions = ToolAccess.Act });
        while (instance.Settings.Actions != ToolAccess.Act)
        {
            await Task.Delay(50, cts.Token);
        }
        Assert.Equal("Added to the shopping list: paper towels, oat milk.", await AddAsync());
        Assert.Equal(["Paper towels", "Oat milk"], engine.GetRequiredService<Shopping>().OpenItems().Select(i => i.Name));
        var change = Assert.Single(engine.GetRequiredService<ChangeLog>().List(new ChangeQuery(Kind: "shopping", By: ChangeBy.Guest)));
        Assert.Equal(("Kitchen", "Oat milk"), (change.Device, Assert.Single(change.Changes).Name));

        // Sealed (both sides say so): no tools or fetch; gather sends kinds, times and scores, and the passages sealed.
        instance.Update(c => c with { Settings = WorkspaceSettings.Default.ToJson() });
        Sign(WorkspaceSettings.Default);
        var noTools = await hub.CallAsync("board", "tool", new JsonObject { ["tool"] = "recentNotes" }, cts.Token);
        Assert.Null(noTools.Result);
        Assert.Contains("Sealed", noTools.ForDelta);
        Assert.Null((await hub.CallAsync("board", "guest", new JsonObject { ["what"] = "run", ["tool"] = HomeTools.LiveContext }, cts.Token)).Result);
        Assert.Null((await hub.CallAsync("board", "fetch", new JsonObject { ["gid"] = $"board:note:{note.Id}" }, cts.Token)).Result);
        var keptHere = await hub.CallAsync("board", "labels", [], cts.Token);
        Assert.Null(keptHere.Result);
        Assert.Contains("its own corrections", keptHere.ForDelta);
        Assert.Empty(await learning.LabelsAsync(cts.Token));
        var (_, sealedFound) = Assert.Single(await hub.GatherAsync("gate code", 8, cts.Token));
        Assert.Null(sealedFound.Problem);
        Assert.DoesNotContain("4826", sealedFound.Result!.ToJsonString());
        Assert.DoesNotContain("gate", sealedFound.Result!.ToJsonString());
        Assert.True(WorkspaceHub.StructureOnly(sealedFound.Result));
        Assert.Single((JsonArray)sealedFound.Result!["passages"]!);
        var card = server.Get<SealedStore>().Get(sealedFound.Ref!, phone.KeyId);
        Assert.NotNull(card);
        var opened = System.Text.Encoding.UTF8.GetString(SealFormat.Open(card!, identity.SignPub, phone)!);
        Assert.Contains("4826", opened);  // only the devices read them
        await link.StopAsync(CancellationToken.None);
        SpokeServer.AssertWent(connection, transport);
        Assert.Empty(server.Errors);
    }

    /// <summary>The home call, answered from an engine's Home Assistant: the zone, and a home command only when it may act.</summary>
    [Fact]
    public async Task TheHomeCallAnswersFromTheEnginesHomeAssistant()
    {
        var options = new DeltaOptions { DataDirectory = _dir, HomeAssistantUrl = "http://ha.local:8123" };
        File.WriteAllText(options.DataPath("ha-token.txt"), "ha-token");
        var ha = new HomeAssistant(new HttpClient(new FakeHouse()), options, new Secrets(options));

        var (zone, _) = await Home.AnswerAsync(ha, new JsonObject { ["what"] = "zone" }, mayAct: false, CancellationToken.None);
        Assert.Equal((39.78, -89.65, 150.0), ((double?)zone?["lat"], (double?)zone?["lon"], (double?)zone?["radius"]));
        var (refused, why) = await Home.AnswerAsync(ha, new JsonObject { ["what"] = "converse", ["text"] = "turn off the porch light" }, mayAct: false, CancellationToken.None);
        Assert.Null(refused);
        Assert.Contains("may only read", why);
        var (said, _) = await Home.AnswerAsync(ha, new JsonObject { ["what"] = "converse", ["text"] = "turn off the porch light" }, mayAct: true, CancellationToken.None);
        Assert.Equal("Turned off the porch light", (string?)said?["speech"]);
        Assert.True((bool?)said?["ok"]);
        Assert.Equal(["light.porch"], (said?["entities"] as JsonArray ?? []).Select(e => (string?)e));
    }

    /// <summary>A Home Assistant with a home zone and a built-in assistant that turns off the porch light.</summary>
    private sealed class FakeHouse : HttpMessageHandler
    {
        private const string Overview = "- names: Porch light\n  domain: light\n  state: 'on'\n- names: Front door\n  domain: lock\n  state: locked\n";

        private static string Mcp(string asked) => new JsonObject
        {
            ["jsonrpc"] = "2.0", ["id"] = 1,
            ["result"] = asked.Contains("tools/list")
                ? new JsonObject
                {
                    ["tools"] = new JsonArray([.. new[] { "homeassistant__GetLiveContext", "intent__HassTurnOn" }.Select(n => new JsonObject
                    {
                        ["name"] = n, ["description"] = n, ["inputSchema"] = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() },
                    })]),
                }
                : new JsonObject { ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = Overview }) },
        }.ToJsonString();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            var body = path switch
            {
                "/api/mcp" => Mcp(await request.Content!.ReadAsStringAsync(cancellationToken)),
                "/api/states/zone.home" => """{"entity_id":"zone.home","state":"2","attributes":{"latitude":39.78,"longitude":-89.65,"radius":150}}""",
                "/api/states" => """[{"entity_id":"person.pat","state":"home","attributes":{"friendly_name":"Pat"}},{"entity_id":"person.lee","state":"unknown","attributes":{"friendly_name":"Lee"}},{"entity_id":"light.porch","state":"on","attributes":{}}]""",
                "/api/conversation/process" => """{"response":{"response_type":"action_done","speech":{"plain":{"speech":"Turned off the porch light"}},"data":{"targets":[],"success":[{"id":"light.porch"}],"failed":[]}}}""",
                _ => null,
            };
            return body is null ? new HttpResponseMessage(System.Net.HttpStatusCode.NotFound)
                : new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };
        }
    }

    [Fact]
    public void StructureIsNumbersTimesAndKinds()
    {
        Assert.True(WorkspaceHub.StructureOnly(JsonNode.Parse("""{"passages":[{"kind":"meeting","at":"2026-12-14T10:00:00Z","score":0.8}]}""")));
        Assert.False(WorkspaceHub.StructureOnly(JsonNode.Parse("""{"passages":[{"kind":"meeting","title":"Acme renewal"}]}""")));
        Assert.False(WorkspaceHub.StructureOnly(JsonNode.Parse("""{"passages":[{"kind":"acme"}]}""")));
        Assert.False(WorkspaceHub.StructureOnly(JsonNode.Parse("""{"text":"call Pat"}""")));
        Assert.False(WorkspaceHub.StructureOnly(JsonNode.Parse("""{"Customer Name":1}""")));
        Assert.True(WorkspaceHub.StructureOnly(JsonNode.Parse("""{"count":3,"done":true}""")));
    }
}
