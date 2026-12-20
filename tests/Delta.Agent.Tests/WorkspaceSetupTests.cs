using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Delta.Agent;
using Delta.Sealing;
using Delta.Workspaces;
using Delta.Workspaces.Spoke;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Delta.Agent.Tests;

/// <summary>
/// Connectors set up from a device (docs/orchestrator.md, "Connectors"): each request is sealed on the device for the
/// workspace, which tries it, keeps it, restarts to use it, and answers sealed for the user's devices. Delta relays
/// ciphertext only, and Monarch's sign-in comes back through Delta without Delta being able to use it.
/// </summary>
public sealed class WorkspaceSetupTests : IDisposable
{
    private const string HaToken = "ha-token-Quillfeather-1";
    private const string MapsKey = "AIzaSy-Quillfeather-good-maps-key";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "delta-setup-" + Guid.NewGuid().ToString("N"));
    private readonly DeltaOptions _options;

    public WorkspaceSetupTests()
    {
        Directory.CreateDirectory(_dir);
        _options = new DeltaOptions { DataDirectory = Path.Combine(_dir, "hub"), Engine = false };
        Directory.CreateDirectory(_options.DataDirectory);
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

    [Theory]
    [MemberData(nameof(SpokeServer.Transports), MemberType = typeof(SpokeServer))]
    public async Task ConnectorsAreSetUpFromADeviceSealedBothWays(string transport)
    {
        using var phone = new SealingTests.TestDevice("Pixel");
        var keys = new KeyDirectory(_options, NullLogger<KeyDirectory>.Instance);
        var at = SealFormat.Now();
        Assert.Null(keys.Register(1, phone.Name, phone.AgreePub, phone.SignPub, at, SealFormat.B64u(phone.Sign(SealFormat.RegisterStatement(phone.KeyId, 1, at)))).Error);
        var (ownerPub, _, owner) = SealFormat.NewOwner();
        using (owner)
        {
            Assert.Null(keys.Setup(ownerPub, phone.KeyId, new KeySignature(SealFormat.Owner, at, SealFormat.SignWith(owner,
                SealFormat.EnrollStatement(phone.KeyId, phone.AgreePub, phone.SignPub, phone.Name, at, SealFormat.Owner)))));
        }
        var sealedStore = new SealedStore(_options, NullLogger<SealedStore>.Instance);
        var hub = new WorkspaceHub(_options, sealedStore, keys, NullLogger<WorkspaceHub>.Instance);
        var instance = new WorkspaceInstance("hgc", Path.Combine(_dir, "hgc"), machineScope: false);
        var secrets = new WorkspaceSecrets(instance);
        using var identity = WorkspaceIdentity.Load(secrets);
        string Registration(string when) => identity.Sign(SealFormat.SpokeStatement("hgc", "register", "hgc", when, identity.SignPub));
        Assert.Null(hub.Register(7, "hgc", identity.SignPub, at, Registration(at), identity.AgreePub, identity.AgreeSig("hgc")));
        Assert.Null(sealedStore.ApproveWorkspace("hgc", new KeySignature(phone.KeyId, at,
            SealFormat.B64u(phone.Sign(SealFormat.WorkspaceStatement("hgc", identity.SignPub, at, phone.KeyId)))), keys));
        instance.Update(c => c with { OwnerPub = ownerPub });

        await using var server = await SpokeServer.StartAsync(_options, s =>
        {
            s.AddSingleton(hub);
            s.AddSingleton(keys);
            s.AddSingleton(sealedStore);
        });
        var outside = new Outside();
        var defaults = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Delta:DataDirectory"] = Path.Combine(_dir, "machine") }).Build();
        var restarts = 0;
        using var connection = server.Connect(instance, secrets, transport);
        using var link = new HubLink(instance, secrets, identity, new WorkspaceStore(instance), () => null, [], NullLogger<HubLink>.Instance, connection)
        {
            Setup = new WorkspaceSetup(instance, secrets, () => WorkspaceEngine.State(instance, secrets), outside, defaults),
            Restart = () => Interlocked.Increment(ref restarts),
        };
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await link.StartAsync(cts.Token);

        // The phone's side: seal the request for the workspace, then open its sealed answer.
        async Task<JsonObject> Ask(JsonObject request)
        {
            var reply = SealFormat.ReplyRef("hgc");
            request["reply"] = reply;
            var envelope = SealFormat.SealInbound(SealFormat.InboundRef("hgc"), "hgc", identity.AgreePub, phone.KeyId, DateTimeOffset.UtcNow,
                Encoding.UTF8.GetBytes(request.ToJsonString()), phone.Sign);
            Assert.Null(hub.AddInbound("hgc", envelope, null));
            while (sealedStore.Get(reply, phone.KeyId) is not { } answer)
            {
                await Task.Delay(50, cts.Token);
            }
            Assert.Null(SealFormat.Open(sealedStore.Get(reply, phone.KeyId)!, identity.SignPub, new SealingTests.TestDevice("Stranger")));
            return (JsonObject)JsonNode.Parse(SealFormat.Open(sealedStore.Get(reply, phone.KeyId)!, identity.SignPub, phone)!)!;
        }

        var first = await Ask(new JsonObject { ["op"] = "connectors" });
        Assert.True((bool)first["ok"]!);
        Assert.Equal("no-key", (string?)first["engine"]);
        Assert.Null(first["homeAssistant"]);

        // Home Assistant: tried first, then what the workspace reads there is chosen.
        Assert.Contains("didn't accept", (string?)(await Ask(new JsonObject { ["op"] = "ha-probe", ["url"] = "http://ha.test", ["token"] = "wrong" }))["error"]);
        var seen = await Ask(new JsonObject { ["op"] = "ha-probe", ["url"] = "http://ha.test/", ["token"] = HaToken });
        Assert.Equal(["calendar.birthdays", "calendar.mine", "calendar.pat"], ((JsonArray)seen["calendars"]!).Select(c => (string?)c!["id"]));
        Assert.Equal("todo.errands", (string?)seen["todos"]![0]!["id"]);
        Assert.Equal("person.jordan", (string?)seen["people"]![0]!["id"]);
        Assert.Equal(0, restarts);

        JsonObject Choice(string? token = HaToken) => new()
        {
            ["op"] = "ha-save", ["url"] = "http://ha.test", ["token"] = token,
            ["calendars"] = new JsonArray("calendar.mine"),
            ["shared"] = new JsonObject { ["Pat"] = new JsonArray("calendar.pat") },
            ["birthdays"] = new JsonArray("calendar.birthdays"),
            ["todos"] = new JsonObject { ["Errands"] = "todo.errands" },
            ["people"] = new JsonArray("person.jordan"),
            ["homeControl"] = false,
        };
        var twice = Choice();
        twice["birthdays"] = new JsonArray("calendar.mine");
        Assert.Contains("twice", (string?)(await Ask(twice))["error"]);
        var unseen = Choice();
        unseen["calendars"] = new JsonArray("calendar.secret");
        Assert.Contains("can't see calendar.secret", (string?)(await Ask(unseen))["error"]);
        Assert.Null(instance.Config.Connectors.HomeAssistantUrl);

        var saved = await Ask(Choice());
        Assert.True((bool)saved["ok"]!);
        while (Volatile.Read(ref restarts) == 0)
        {
            await Task.Delay(20, cts.Token);  // the answer goes first, then it restarts to use it
        }
        Assert.Equal(1, restarts);
        var c = instance.Config.Connectors;
        Assert.Equal("http://ha.test", c.HomeAssistantUrl);
        Assert.Equal(["calendar.mine"], c.Calendars);
        Assert.Equal(["calendar.pat"], c.SharedCalendars["Pat"]);
        Assert.Equal(["calendar.birthdays"], c.Birthdays);
        Assert.Equal("todo.errands", c.TodoLists["errands"]);
        Assert.Equal(["person.jordan"], c.People);
        Assert.False(c.HomeControl);
        Assert.Equal(HaToken, secrets.Get(WorkspaceSecrets.HomeAssistant));

        // Its engine reads only what was chosen.
        var engine = WorkspaceEngine.Options(instance, secrets, defaults);
        Assert.Equal(["calendar.pat"], engine.SharedCalendars["Pat"]);
        Assert.Equal(["calendar.birthdays"], engine.BirthdayCalendars);
        Assert.Equal("todo.errands", Assert.Single(engine.TodoLists).Value);
        Assert.Equal(["person.jordan"], engine.PresencePeople);
        Assert.True(engine.Follows("person.jordan"));
        Assert.False(engine.Follows("person.pat"));
        Assert.False(engine.HomeControl);
        Assert.Equal("", engine.ShoppingInbox);

        // Asked again without the token: the one it has, and what's chosen now.
        var again = await Ask(new JsonObject { ["op"] = "ha-probe", ["url"] = "http://ha.test" });
        var roles = ((JsonArray)again["calendars"]!).ToDictionary(x => (string)x!["id"]!, x => ((string?)x!["role"], (string?)x["whose"]));
        Assert.Equal(("mine", null), roles["calendar.mine"]);
        Assert.Equal(("shared", "Pat"), roles["calendar.pat"]);
        Assert.Equal(("birthdays", null), roles["calendar.birthdays"]);
        Assert.Equal("errands", (string?)again["todos"]![0]!["list"]);

        // Its shopping list, fed from a list there (voice, Home Assistant's app): emptied as it's read, so never a to-do list too.
        var fedTwice = Choice();
        fedTwice["shoppingInbox"] = "todo.errands";
        Assert.Contains("can't be a to-do list too", (string?)(await Ask(fedTwice))["error"]);
        var fed = Choice();
        fed["shoppingInbox"] = "todo.shopping_list";
        Assert.True((bool)(await Ask(fed))["ok"]!);
        Assert.Equal("todo.shopping_list", instance.Config.Connectors.ShoppingInbox);
        Assert.Equal("todo.shopping_list", WorkspaceEngine.Options(instance, secrets, defaults).ShoppingInbox);
        var shown = await Ask(new JsonObject { ["op"] = "ha-probe", ["url"] = "http://ha.test" });
        Assert.True((bool?)((JsonArray)shown["todos"]!).Single(t => (string?)t!["id"] == "todo.shopping_list")!["shopping"]);
        Assert.Equal("todo.shopping_list", (string?)(await Ask(new JsonObject { ["op"] = "connectors" }))["homeAssistant"]!["shoppingInbox"]);

        // Google Maps: a key is tried on a route before it's kept.
        Assert.Contains("API key not valid", (string?)(await Ask(new JsonObject { ["op"] = "maps-save", ["key"] = "AIzaSy-not-a-real-key-at-all" }))["error"]);
        Assert.False(secrets.Has(WorkspaceSecrets.GoogleMaps));
        Assert.True((bool)(await Ask(new JsonObject { ["op"] = "maps-save", ["key"] = MapsKey }))["maps"]!);
        Assert.Equal(MapsKey, secrets.Get(WorkspaceSecrets.GoogleMaps));

        // Monarch: the workspace registers and holds the verifier; the code comes back through Delta, which can't use it.
        var started = await Ask(new JsonObject { ["op"] = "monarch-start", ["redirect"] = "https://delta.test/api/monarch/callback" });
        var url = (string)started["url"]!;
        var state = (string)started["state"]!;
        Assert.StartsWith("https://auth.test/authorize?", url);
        Assert.Contains("code_challenge_method=S256", url);
        var relay = new MonarchRelay();
        Assert.False(relay.Arrived(state, "the-code"));  // nobody's waiting for it
        Assert.True(relay.Expect("hgc", state));
        Assert.Null(relay.Collect("hgc", state));       // Monarch hasn't sent the browser back yet
        Assert.True(relay.Waits("hgc", state));
        Assert.True(relay.Arrived(state, "the-code"));
        Assert.Null(relay.Collect("work", state));       // only for the workspace that started it
        var code = relay.Collect("hgc", state);
        Assert.Equal("the-code", code);
        Assert.Null(relay.Collect("hgc", state));       // once
        Assert.Contains("too old", (string?)(await Ask(new JsonObject { ["op"] = "monarch-complete", ["state"] = "not-it", ["code"] = code }))["error"]);
        var connected = await Ask(new JsonObject { ["op"] = "monarch-complete", ["state"] = state, ["code"] = code });
        Assert.True((bool)connected["monarch"]!);
        Assert.True(instance.Config.Connectors.Monarch);
        var challenge = System.Web.HttpUtility.ParseQueryString(new Uri(url).Query)["code_challenge"];
        Assert.Equal(challenge, SealFormat.B64u(SHA256.HashData(Encoding.ASCII.GetBytes(outside.Verifier!))));
        Assert.Contains("monarch-refresh", File.ReadAllText(Path.Combine(instance.DataDirectory, "monarch.json")));

        // Which of Monarch's accounts it reads.
        var accounts = await Ask(new JsonObject { ["op"] = "monarch-accounts" });
        Assert.True((bool)accounts["all"]!);
        Assert.Equal(["a1", "a2"], ((JsonArray)accounts["accounts"]!).Select(a => (string?)a!["id"]));
        Assert.Contains("no account zz", (string?)(await Ask(new JsonObject { ["op"] = "monarch-accounts-save", ["accounts"] = new JsonArray("zz") }))["error"]);
        var some = await Ask(new JsonObject { ["op"] = "monarch-accounts-save", ["accounts"] = new JsonArray("a2") });
        Assert.Equal("a2", (string?)some["monarchAccounts"]![0]);
        Assert.Equal(["a2"], WorkspaceEngine.Options(instance, secrets, defaults).MonarchAccounts);
        await Ask(new JsonObject { ["op"] = "monarch-accounts-save", ["accounts"] = new JsonArray("a1", "a2") });
        Assert.Null(instance.Config.Connectors.MonarchAccounts);  // every one: all, the budget included

        SpokeServer.AssertWent(connection, transport);
        await link.StopAsync(CancellationToken.None);

        // Delta only ever had ciphertext: no token, key or code.
        SqliteConnection.ClearAllPools();
        // Delta's still running: SQLite may fold a -wal or -shm file away mid-scan (into a file already read), so then it all
        // goes again.
        for (var scan = 0; ; scan++)
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(_options.DataDirectory, "*", SearchOption.AllDirectories))
                {
                    using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var copy = new MemoryStream();
                    stream.CopyTo(copy);
                    var bytes = copy.ToArray();
                    Assert.Equal(-1, bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes("Quillfeather")));
                    Assert.Equal(-1, bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes("monarch-refresh")));
                }
                break;
            }
            catch (FileNotFoundException) when (scan < 5)
            {
            }
        }
        Assert.Empty(server.Errors);
    }

    [Fact]
    public async Task AWorkspaceThatHasTheBridgeFetchesItsMessagesItself()
    {
        var machine = Path.Combine(_dir, "machine");
        Directory.CreateDirectory(Path.Combine(machine, "bridge"));
        File.WriteAllText(Path.Combine(machine, "bridge", "bridge-key.txt"), "bridge-key-0123456789abcdef0123456789abcdef");
        var defaults = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Delta:DataDirectory"] = machine }).Build();
        var instance = new WorkspaceInstance("personal", Path.Combine(_dir, "personal"), machineScope: false);
        var secrets = new WorkspaceSecrets(instance);
        var bridge = new FakeBridge();
        var setup = new WorkspaceSetup(instance, secrets, () => "running", bridge, defaults);

        Assert.Contains("Connect the message bridge", (string?)(await setup.RunAsync(new JsonObject { ["op"] = "bridge-pair" }, CancellationToken.None)).Reply["error"]);
        bridge.Owner = "hgc";
        var taken = await setup.RunAsync(new JsonObject { ["op"] = "bridge-connect" }, CancellationToken.None);
        Assert.Contains("hgc workspace has this bridge", (string?)taken.Reply["error"]);
        Assert.False(instance.Config.Connectors.Bridge);
        bridge.Owner = "";
        var connected = await setup.RunAsync(new JsonObject { ["op"] = "bridge-connect" }, CancellationToken.None);
        Assert.True(connected.Restart);
        Assert.Equal("personal", bridge.Owner);
        Assert.True(instance.Config.Connectors.Bridge);
        Assert.Equal("personal", (string?)connected.Reply["status"]!["owner"]);
        Assert.Equal("connected", (string?)connected.Reply["status"]!["bridges"]!["gmessages"]!["state"]);
        Assert.All(bridge.Keys, k => Assert.Equal("bridge-key-0123456789abcdef0123456789abcdef", k));

        // Messenger's login cookies come sealed from the phone and go only to the bridge.
        var messenger = await setup.RunAsync(new JsonObject { ["op"] = "bridge-messenger", ["cookies"] = new JsonObject { ["c_user"] = "1", ["xs"] = "2" } },
            CancellationToken.None);
        Assert.Equal("Jordan E", (string?)messenger.Reply["account"]);
        Assert.Equal("2", (string?)bridge.Cookies?["xs"]);

        // Its engine fetches what waits there, into its own texts, then tells the bridge it has it.
        var options = WorkspaceEngine.Options(instance, secrets, defaults);
        Assert.Equal(Path.Combine(machine, "bridge"), options.BridgeDirectory);
        secrets.Set(WorkspaceSecrets.Anthropic, "sk-test");
        var services = new ServiceCollection();
        services.AddLogging();
        DeltaServices.Add(services, options);
        services.AddSingleton(new BridgeLink(options, bridge));
        services.AddSingleton<BridgePuller>();
        await using (var provider = services.BuildServiceProvider())
        {
            // As after a move: the connector came with Delta's engine, but nothing claimed the bridge. Another workspace's
            // bridge isn't taken; one that's no one's is claimed before the first fetch.
            bridge.Owner = "hgc";
            var held = await Assert.ThrowsAsync<InvalidOperationException>(() => new BridgePuller(provider.GetRequiredService<BridgeLink>(),
                provider.GetRequiredService<Texts>(), provider.GetRequiredService<MailTriage>(), NullLogger<BridgePuller>.Instance).PullOnceAsync(CancellationToken.None));
            Assert.Contains("hgc workspace has this bridge", held.Message);
            bridge.Owner = "";
            var puller = provider.GetRequiredService<BridgePuller>();
            Assert.Equal(2, await puller.PullOnceAsync(CancellationToken.None));
            Assert.Equal("personal", bridge.Owner);
            Assert.Equal(2, bridge.Acked);
            Assert.Empty(bridge.Waiting);
            Assert.Equal(0, await puller.PullOnceAsync(CancellationToken.None));
            Assert.Equal(2, provider.GetRequiredService<Texts>().Counts().Total);
        }

        // Removed: the bridge is Delta's again.
        var removed = await setup.RunAsync(new JsonObject { ["op"] = "bridge-remove" }, CancellationToken.None);
        Assert.True(removed.Restart);
        Assert.Equal("", bridge.Owner);
        Assert.False(instance.Config.Connectors.Bridge);
        SqliteConnection.ClearAllPools();
    }

    [Fact]
    public async Task AMailboxReadsTheFoldersChosen()
    {
        var instance = new WorkspaceInstance("hgc", Path.Combine(_dir, "hgc"), machineScope: false);
        var secrets = new WorkspaceSecrets(instance);
        var mail = new MailConnector("hgc", "jordan@hgc.test");
        secrets.Set(mail.Secret, "app-password");
        instance.Update(c => c with { Connectors = c.Connectors with { Mail = [mail] } });
        var setup = new WorkspaceSetup(instance, secrets, () => "running")
        {
            ListFolders = (m, password, _) => Task.FromResult<IReadOnlyList<string>>(password == "app-password" ? ["INBOX", "Board/Minutes", "Receipts"] : []),
        };
        async Task<JsonObject> Run(JsonObject request) => (await setup.RunAsync(request, CancellationToken.None)).Reply;
        JsonObject Save(params string[] folders) => new() { ["op"] = "mail-folders-save", ["name"] = "hgc", ["folders"] = new JsonArray([.. folders.Select(f => JsonValue.Create(f))]) };
        List<(string Name, string Folder, bool ReadsSent)> Read() =>
            [.. WorkspaceEngine.Options(instance, secrets).MailAccounts.Select(a => (a.Name, a.Folder, a.ReadsSent))];

        var listed = await Run(new JsonObject { ["op"] = "mail-folders", ["name"] = "hgc" });
        Assert.Equal([("INBOX", true), ("Board/Minutes", false), ("Receipts", false)],
            ((JsonArray)listed["folders"]!).Select(f => ((string)f!["name"]!, (bool)f["chosen"]!)));
        Assert.Equal([("hgc", "INBOX", true)], Read());

        Assert.Contains("no folder \"Spam\"", (string?)(await Run(Save("Spam")))["error"]);
        Assert.Contains("at least one", (string?)(await Run(Save()))["error"]);

        // The Inbox keeps the mailbox's name and reads Sent; another folder is its own entry with the same password.
        Assert.True((await setup.RunAsync(Save("Receipts", "INBOX"), CancellationToken.None)).Restart);
        Assert.Equal([("hgc", "INBOX", true), ("hgc-receipts", "Receipts", false)], Read());
        Assert.All(WorkspaceEngine.Options(instance, secrets).MailAccounts, a => Assert.Equal(mail.Secret, a.PasswordFile));
        Assert.Equal(["INBOX", "Receipts"], ((JsonArray)(await Run(new JsonObject { ["op"] = "connectors" }))["mail"]![0]!["folders"]!).Select(f => (string?)f));

        // Without the Inbox, the first folder chosen reads Sent.
        await Run(Save("Board/Minutes"));
        Assert.Equal([("hgc", "Board/Minutes", true)], Read());
        await Run(Save("INBOX"));
        Assert.Empty(instance.Config.Connectors.Mail[0].Folders);
    }

    [Fact]
    public async Task OnlyTheChosenMonarchAccountsAreRead()
    {
        var options = new DeltaOptions { DataDirectory = Path.Combine(_dir, "money") };
        Directory.CreateDirectory(options.DataDirectory);
        File.WriteAllText(options.DataPath("monarch.json"), new JsonObject
        {
            ["ClientId"] = "client-1", ["AccessToken"] = "monarch-access", ["RefreshToken"] = "monarch-refresh",
            ["ExpiresAt"] = DateTimeOffset.Now.AddHours(1).ToString("o"),
        }.ToJsonString());
        var outside = new Outside();
        var monarch = new Monarch(options, new Http(outside), NullLogger<Monarch>.Instance);

        options.MonarchAccounts = ["a2"];
        var data = new MonarchData(options, monarch, NullLogger<MonarchData>.Instance);
        Assert.True(await data.SyncIfDueAsync(CancellationToken.None, force: true));
        Assert.Equal(["HGC treasury"], data.Accounts().Select(a => a.Name));
        Assert.Equal(["Hall rental"], data.Transactions(DateOnly.MinValue).Select(t => t.Merchant));
        Assert.Empty(data.Budget());  // the household's, not the chosen accounts'

        // Every account again: their history is fetched, and the budget is read.
        options.MonarchAccounts = null;
        Assert.True(await data.SyncIfDueAsync(CancellationToken.None, force: true));
        Assert.Equal(2, data.Accounts().Count);
        Assert.Equal(["Groceries R Us", "Hall rental"], data.Transactions(DateOnly.MinValue).Select(t => t.Merchant).Order());
        Assert.Single(data.Budget());

        // And back to one: what's no longer chosen goes.
        options.MonarchAccounts = ["a2"];
        Assert.True(await data.SyncIfDueAsync(CancellationToken.None, force: true));
        Assert.Equal(["Hall rental"], data.Transactions(DateOnly.MinValue).Select(t => t.Merchant));
        Assert.Empty(data.Budget());
        SqliteConnection.ClearAllPools();
    }

    private sealed class Http(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    /// <summary>Home Assistant, Monarch and Google's Routes API, as the workspace's setup sees them.</summary>
    private sealed class Outside : HttpMessageHandler
    {
        public string? Verifier { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var url = request.RequestUri!.ToString();
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            static HttpResponseMessage Json(JsonNode node, HttpStatusCode status = HttpStatusCode.OK) =>
                new(status) { Content = new StringContent(node.ToJsonString(), Encoding.UTF8, "application/json") };
            if (url == "http://ha.test/api/states")
            {
                if (request.Headers.Authorization?.Parameter != HaToken)
                {
                    return new HttpResponseMessage(HttpStatusCode.Unauthorized);
                }
                JsonObject State(string id, string name) => new() { ["entity_id"] = id, ["state"] = "on", ["attributes"] = new JsonObject { ["friendly_name"] = name } };
                return Json(new JsonArray(State("calendar.mine", "Mine"), State("calendar.pat", "Pat"), State("calendar.birthdays", "Birthdays"),
                    State("todo.errands", "Errands"), State("todo.shopping_list", "Shopping list"), State("person.jordan", "Jordan"), State("light.kitchen", "Kitchen")));
            }
            if (url == "https://routes.googleapis.com/directions/v2:computeRoutes")
            {
                return request.Headers.GetValues("X-Goog-Api-Key").Single() == MapsKey
                    ? Json(new JsonObject { ["routes"] = new JsonArray(new JsonObject { ["duration"] = "300s" }) })
                    : Json(new JsonObject { ["error"] = new JsonObject { ["message"] = "API key not valid. Please pass a valid API key." } }, HttpStatusCode.BadRequest);
            }
            if (url == "https://api.monarch.com/mcp")
            {
                // Monarch's MCP server: JSON-RPC, with the tools Delta reads.
                var rpc = JsonNode.Parse(body)!;
                if (rpc["id"] is null)
                {
                    return new HttpResponseMessage(HttpStatusCode.Accepted);
                }
                var today = DateTime.Today.ToString("yyyy-MM-dd");
                JsonNode result = (string?)rpc["method"] == "tools/call" ? new JsonObject
                {
                    ["structuredContent"] = new JsonObject
                    {
                        ["result"] = ((string?)rpc["params"]!["name"]) switch
                        {
                            "GetAccounts" => new JsonObject
                            {
                                ["accounts"] = new JsonArray(
                                    new JsonObject { ["id"] = "a1", ["name"] = "Joint checking", ["type"] = "checking", ["balance"] = 1200, ["institution"] = "Bank" },
                                    new JsonObject { ["id"] = "a2", ["name"] = "HGC treasury", ["type"] = "checking", ["balance"] = 300, ["institution"] = "Credit union" }),
                            }.ToJsonString(),
                            "GetTransactions" => new JsonObject
                            {
                                ["transactions"] = new JsonArray(
                                    new JsonObject { ["id"] = "t1", ["date"] = today, ["merchant"] = "Groceries R Us", ["amount"] = -50, ["category"] = "Groceries", ["account"] = "Joint checking" },
                                    new JsonObject { ["id"] = "t2", ["date"] = today, ["merchant"] = "Hall rental", ["amount"] = -120, ["category"] = "Rent", ["account"] = "HGC treasury" }),
                            }.ToJsonString(),
                            "GetBudget" => new JsonObject
                            {
                                ["data"] = new JsonArray(new JsonObject { ["month"] = today[..7], ["category"] = "Groceries", ["budget_amount"] = 400, ["actual_amount"] = 50 }),
                            }.ToJsonString(),
                            var other => throw new InvalidOperationException(other),
                        },
                    },
                } : new JsonObject { ["protocolVersion"] = "2025-06-18" };
                var answer = Json(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = rpc["id"]!.DeepClone(), ["result"] = result });
                answer.Headers.Add("Mcp-Session-Id", "session-1");
                return answer;
            }
            if (url == "https://api.monarch.com/.well-known/oauth-protected-resource/mcp")
            {
                return Json(new JsonObject { ["authorization_servers"] = new JsonArray("https://auth.test") });
            }
            if (url == "https://auth.test/.well-known/oauth-authorization-server")
            {
                return Json(new JsonObject
                {
                    ["registration_endpoint"] = "https://auth.test/register",
                    ["authorization_endpoint"] = "https://auth.test/authorize",
                    ["token_endpoint"] = "https://auth.test/token",
                });
            }
            if (url == "https://auth.test/register")
            {
                return Json(new JsonObject { ["client_id"] = "client-1" });
            }
            if (url == "https://auth.test/token")
            {
                var form = System.Web.HttpUtility.ParseQueryString(body);
                if (form["code"] != "the-code" || form["code_verifier"] is not { Length: > 0 } verifier)
                {
                    return Json(new JsonObject { ["error"] = "invalid_grant" }, HttpStatusCode.BadRequest);
                }
                Verifier = verifier;
                return Json(new JsonObject { ["access_token"] = "monarch-access", ["refresh_token"] = "monarch-refresh", ["expires_in"] = 3600 });
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }

    /// <summary>DeltaBridge's control API: who has it, what waits for them.</summary>
    private sealed class FakeBridge : HttpMessageHandler
    {
        public string Owner { get; set; } = "";
        public List<string> Keys { get; } = [];
        public JsonObject? Cookies { get; private set; }
        public int Acked { get; private set; }

        public List<(long Seq, JsonObject Batch)> Waiting { get; } =
        [
            (1, Batch("Pat", "Lunch tomorrow?")),
            (2, Batch("Sam", "Running late")),
        ];

        private static JsonObject Batch(string who, string text) => new()
        {
            ["app"] = "gmessages", ["conversation"] = who, ["isGroup"] = false, ["kind"] = "text",
            ["messages"] = new JsonArray(new JsonObject { ["sender"] = who, ["fromMe"] = false, ["text"] = text, ["time"] = DateTimeOffset.UtcNow.ToString("o"), ["address"] = "+15555550100" }),
        };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Keys.Add(request.Headers.GetValues("X-Bridge-Key").Single());
            var path = request.RequestUri!.PathAndQuery;
            var body = request.Content is null ? null : JsonNode.Parse(await request.Content.ReadAsStringAsync(ct)) as JsonObject;
            static HttpResponseMessage Json(JsonNode node, HttpStatusCode status = HttpStatusCode.OK) =>
                new(status) { Content = new StringContent(node.ToJsonString(), Encoding.UTF8, "application/json") };
            switch (request.Method.Method, path.Split('?')[0])
            {
                case ("GET", "/status"):
                    return Json(new JsonObject { ["gmessages"] = new JsonObject { ["state"] = "connected" }, ["messenger"] = new JsonObject { ["state"] = "needsLogin" } });
                case ("GET", "/consumer"):
                    return Json(new JsonObject { ["owner"] = Owner, ["waiting"] = Waiting.Count });
                case ("POST", "/claim"):
                    if (Owner.Length > 0 && Owner != (string?)body!["owner"])
                    {
                        return Json(new JsonObject { ["error"] = $"the {Owner} workspace has this bridge: remove it there first" }, HttpStatusCode.Conflict);
                    }
                    Owner = (string)body!["owner"]!;
                    return Json(new JsonObject { ["owner"] = Owner });
                case ("POST", "/release"):
                    Owner = "";
                    return Json(new JsonObject { ["owner"] = "" });
                case ("GET", "/pull"):
                    Assert.Contains($"owner={Owner}", path);
                    return Json(new JsonObject { ["items"] = new JsonArray([.. Waiting.Select(w => new JsonObject { ["seq"] = w.Seq, ["batch"] = w.Batch.DeepClone() })]) });
                case ("POST", "/ack"):
                    var seq = (long)body!["seq"]!;
                    Acked += Waiting.RemoveAll(w => w.Seq <= seq);
                    return Json(new JsonObject { ["done"] = Acked });
                case ("POST", "/messenger/cookies"):
                    Cookies = body;
                    return Json(new JsonObject { ["account"] = "Jordan E" });
                default:
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
            }
        }
    }
}
