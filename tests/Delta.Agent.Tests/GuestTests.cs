using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Anthropic.Models.Messages;
using Delta.Agent;
using Delta.Agent.Compartments;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Delta.Agent.Tests;

/// <summary>
/// Who's asking (docs/presence.md, P2): whoever speaks to a shared device is a guest until you claim it, and a guest's question
/// is answered with nothing of yours.
/// </summary>
public sealed class GuestTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "delta-guest-" + Guid.NewGuid().ToString("N"));
    private readonly DeltaOptions _options;

    /// <summary>Delta's own process, where devices are paired; <see cref="_options"/> is the house's engine.</summary>
    private readonly DeltaOptions _delta;
    private readonly Clock _clock = new();

    public GuestTests()
    {
        Directory.CreateDirectory(_dir);
        _options = new DeltaOptions { DataDirectory = _dir, Provider = "ollama", OllamaModel = "fake", You = new You { Name = "Jordan" } };
        _delta = new DeltaOptions { DataDirectory = Path.Combine(_dir, "delta"), Engine = false, You = new You { Name = "Jordan" } };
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

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 16, 20, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
        public void Pass(double minutes) => Now += TimeSpan.FromMinutes(minutes);
    }

    private Devices NewDevices() => new(_delta, NullLogger<Devices>.Instance);

    private static HttpContext Call(string token, string method, string path)
    {
        var http = new DefaultHttpContext();
        http.Request.Headers.Authorization = "Bearer " + token;
        (http.Request.Method, http.Request.Path) = (method, path);
        http.Connection.RemoteIpAddress = IPAddress.Parse("10.0.0.5");
        return http;
    }

    // ---- whose a device is ----------------------------------------------------------------------

    [Fact]
    public void APhoneIsYoursAndAVoiceDeviceIsNobodys()
    {
        var devices = NewDevices();
        Who Paired(string kind) => devices.Authenticate(devices.Pair(devices.NewCode("jordan").Code, kind, kind).Token!)!.Who;
        Assert.Equal(Who.Owner, Paired("phone"));
        Assert.Equal(Who.Guest, Paired("homeassistant"));
        Assert.Equal(Who.Guest, Paired("something-new"));  // a kind this doesn't know is never taken for you
        Assert.Equal(Who.Owner, devices.CreateSession("Chrome", "jordan").Device.Who);
        Assert.Equal([Who.Owner, Who.Guest, Who.Guest, Who.Owner], NewDevices().List().Select(d => d.Who));  // kept
    }

    [Theory]
    [InlineData("POST", "/api/ask", true)]
    [InlineData("GET", "/api/me", true)]
    [InlineData("GET", "/api/thread", false)]
    [InlineData("POST", "/api/ask/stream", false)]
    [InlineData("GET", "/api/turns/1/events", false)]
    [InlineData("POST", "/api/bodies/claim", false)]  // it can't make itself yours
    [InlineData("POST", "/api/act", false)]
    [InlineData("GET", "/api/ask", false)]
    public void AVoiceDevicesTokenOnlyAsks(string method, string path, bool allowed)
    {
        var devices = NewDevices();
        var auth = new DeviceAuth(devices, _options, NullLogger<DeviceAuth>.Instance);
        var shared = devices.Pair(devices.NewCode("jordan").Code, "Home Assistant", "homeassistant").Token!;
        var phone = devices.Pair(devices.NewCode("jordan").Code, "Pixel", "phone").Token!;
        Assert.Equal(allowed, auth.Authorize(Call(shared, method, path)) is not null);
        Assert.NotNull(auth.Authorize(Call(phone, method, path)));
    }

    [Theory]
    [InlineData("POST", "/api/ask", true)]
    [InlineData("GET", "/api/me", true)]
    [InlineData("GET", "/api/wakeword/model", true)]   // what it listens with
    [InlineData("GET", "/api/wakeword/status", true)]
    [InlineData("POST", "/api/wakeword/retrain", false)]
    [InlineData("GET", "/api/wakeword/recordings", false)]
    [InlineData("GET", "/api/thread", false)]
    [InlineData("GET", "/api/events", false)]          // your notifications
    [InlineData("POST", "/api/ask/stream", false)]
    [InlineData("POST", "/api/bodies/mine", false)]
    public void ARoomPhonesTokenAsksAndListens(string method, string path, bool allowed)
    {
        var devices = NewDevices();
        var auth = new DeviceAuth(devices, _options, NullLogger<DeviceAuth>.Instance);
        var room = devices.Pair(devices.NewCode("jordan").Code, "Kitchen", "room");
        Assert.Equal(Who.Guest, room.Device!.Who);
        Assert.Equal(allowed, auth.Authorize(Call(room.Token!, method, path)) is not null);
    }

    [Fact]
    public void ARoomPhoneUnpairsItselfAndNothingElse()
    {
        var devices = NewDevices();
        var auth = new DeviceAuth(devices, _options, NullLogger<DeviceAuth>.Instance);
        var phone = devices.Pair(devices.NewCode("jordan").Code, "Pixel", "phone").Device!;
        var room = devices.Pair(devices.NewCode("jordan").Code, "Kitchen", "room");
        Assert.NotNull(auth.Authorize(Call(room.Token!, "DELETE", $"/api/devices/{room.Device!.Id}")));
        Assert.Null(auth.Authorize(Call(room.Token!, "DELETE", $"/api/devices/{phone.Id}")));
        var house = devices.Pair(devices.NewCode("jordan").Code, "Home Assistant", "homeassistant");
        Assert.Null(auth.Authorize(Call(house.Token!, "DELETE", $"/api/devices/{house.Device!.Id}")));
        Assert.Null(auth.Authorize(Call(house.Token!, "GET", "/api/wakeword/model")));
    }

    [Theory]
    [InlineData("192.168.1.140", null, true)]
    [InlineData("::ffff:192.168.1.140", null, true)]
    [InlineData("172.16.0.9", null, true)]
    [InlineData("172.40.0.9", null, false)]
    [InlineData("203.0.113.7", null, false)]
    [InlineData("127.0.0.1", "203.0.113.7", false)]      // in through the proxy
    [InlineData("192.168.1.140", "192.168.1.140", false)]  // a proxy's word isn't enough either way
    public void FromHomeIsTheHomeNetworkAndNotTheProxy(string peer, string? forwarded, bool home)
    {
        var http = new DefaultHttpContext();
        http.Connection.RemoteIpAddress = IPAddress.Parse(peer);
        if (forwarded is not null)
        {
            http.Request.Headers["X-Forwarded-For"] = forwarded;
        }
        Assert.Equal(home, DeviceAuth.IsFromHome(http));
    }

    [Fact]
    public void ARoomPhoneIsOneBodyInTheRoomItWasPairedFor()
    {
        var bodies = NewBodies();
        var phone = new PairedDevice(7, "Kitchen", "room", DateTimeOffset.UtcNow, null, "jordan");
        var heard = bodies.Heard(phone, "assist_satellite.office", "Office", "Office", fromHome: true);  // whatever it says
        Assert.Equal(("7:room", "Kitchen", true, true), (heard.Key, heard.Name, heard.InRoom, heard.Claimable));
        Assert.Null(heard.Yours);
        Assert.False(bodies.Heard(phone, null, null, null).InRoom);  // from outside, it isn't in the house for all Delta knows
        Assert.Single(bodies.Known());
        Assert.True(bodies.Claim("7:room"));
        Assert.Equal(Bodies.Claimed, bodies.Heard(phone, null, null, null).Yours);
    }

    // ---- claiming one ---------------------------------------------------------------------------

    private static PairedDevice House => new(5, "Home Assistant", "homeassistant", DateTimeOffset.UtcNow, null, "jordan");

    private Bodies NewBodies(Outbox? outbox = null) => new(outbox ?? new Outbox(_options), NullLogger<Bodies>.Instance, _clock);

    [Fact]
    public void AClaimIsForThatDeviceAndEndsWhenItsQuiet()
    {
        var bodies = NewBodies();
        var kitchen = bodies.Heard(House, "assist_satellite.kitchen", "Kitchen satellite", "Kitchen");
        var office = bodies.Heard(House, "assist_satellite.office", null, "Office");
        Assert.Equal(("Kitchen", null), (kitchen.Name, kitchen.ClaimedUntil));
        Assert.True(bodies.Claim(kitchen.Key));
        Assert.Null(bodies.Heard(House, "assist_satellite.office", null, "Office").ClaimedUntil);

        _clock.Pass(4);
        Assert.NotNull(bodies.Heard(House, "assist_satellite.kitchen", null, "Kitchen").ClaimedUntil);  // still talking: it goes on
        _clock.Pass(4);
        Assert.NotNull(bodies.Heard(House, "assist_satellite.kitchen", null, "Kitchen").ClaimedUntil);
        _clock.Pass(5);
        Assert.Null(bodies.Heard(House, "assist_satellite.kitchen", null, "Kitchen").ClaimedUntil);  // quiet for 5 minutes: nobody's again
        Assert.Null(bodies.Heard(House, "assist_satellite.kitchen", null, "Kitchen").ClaimedUntil);  // and asking again doesn't bring it back

        Assert.True(bodies.Claim(office.Key));
        Assert.True(bodies.Release(office.Key));
        Assert.Null(bodies.Heard(House, "assist_satellite.office", null, "Office").ClaimedUntil);
    }

    [Fact]
    public void ADeviceThatDoesntSayWhichItIsCantBeClaimed()
    {
        var bodies = NewBodies();
        var some = bodies.Heard(House, null, null, null);
        Assert.False(some.Claimable);
        Assert.False(bodies.Claim(some.Key));  // it would be everyone who uses the app
        Assert.False(bodies.Claim("5:neverHeardFrom"));
        Assert.Contains("can't be claimed", bodies.AskOwner(some.Key));
        Assert.True(bodies.Heard(House, null, null, "Kitchen").Claimable);  // an older integration: its room tells it apart
    }

    [Fact]
    public async Task YourPhoneIsAskedQuietlyAndNotOverAndOver()
    {
        var outbox = new Outbox(_options);
        var bodies = NewBodies(outbox);
        var kitchen = bodies.Heard(House, "assist_satellite.kitchen,odd", null, "Kitchen");
        Assert.Contains("It's me", bodies.AskOwner(kitchen.Key));
        bodies.AskOwner(kitchen.Key);  // a moment later: not again
        var sent = Assert.Single((await outbox.WaitAsync(0, TimeSpan.Zero, CancellationToken.None)).Items);
        Assert.Equal(NotificationKind.Alert, sent.Kind);  // the quiet channel: not one of the day's interruptions
        Assert.Contains("Kitchen", sent.Title);
        var button = Assert.Single(sent.Actions!);
        Assert.Equal((Bodies.ClaimAction, "It's me"), (button.Id, button.Label));
        Assert.DoesNotContain(',', button.Subject);  // several subjects are joined with commas

        Assert.False(bodies.ClaimSubject("loop:4"));
        Assert.True(bodies.ClaimSubject(button.Subject));
        Assert.NotNull(Assert.Single(bodies.Known()).ClaimedUntil);

        for (var i = 0; i < 30; i++)
        {
            _clock.Pass(11);
            bodies.AskOwner(kitchen.Key);
        }
        Assert.Equal(Bodies.MostAsksADay, outbox.Since(DateTimeOffset.MinValue).Count);
    }

    // ---- yours without a tap ----------------------------------------------------------------------

    /// <summary>Bodies with the settings behind them, and a Home Assistant that says who's home (<paramref name="people"/>: its states).</summary>
    private (Bodies Bodies, FakeHouse House) WithHome(string people)
    {
        File.WriteAllText(_options.DataPath("ha-token.txt"), "ha-token");
        var house = new FakeHouse { People = people };
        var ha = new HomeAssistant(new HttpClient(house) { BaseAddress = new Uri("http://ha.local:8123/") }, _options, new Secrets(_options));
        var home = new Home(_options, ha, new ServiceCollection().BuildServiceProvider(), NullLogger<Home>.Instance);
        return (new Bodies(new Outbox(_options), NullLogger<Bodies>.Instance, _clock, _options, new DeltaSettings(_options),
            new AtHome(home, _options, NullLogger<AtHome>.Instance, _clock)), house);
    }

    private static string People(string you, string robin) => $$"""
        [{"entity_id":"person.jordan","state":"{{you}}","attributes":{"friendly_name":"Jordan"} },
         {"entity_id":"person.robin","state":"{{robin}}","attributes":{"friendly_name":"Robin"} },
         {"entity_id":"light.kitchen","state":"on","attributes":{"friendly_name":"Kitchen"} }]
        """;

    private static Task<SharedBody> Kitchen(Bodies bodies, string id = "assist_satellite.kitchen", string? room = "Kitchen") =>
        bodies.AskedAsync(House, id, "Kitchen", room, CancellationToken.None);

    [Fact]
    public async Task WhileOnlyYouAreHomeAVoiceDeviceIsYours()
    {
        var (bodies, house) = WithHome(People("home", "not_home"));
        Assert.Equal(Bodies.Alone, (await Kitchen(bodies)).Yours);
        // Home Assistant's app may be used from anywhere, so who's home says nothing about who's using it.
        Assert.Null((await Kitchen(bodies, "user.8d2", null)).Yours);
        Assert.Null((await Kitchen(bodies, "a1b2c3", "Kitchen")).Yours);
        Assert.Null((await Kitchen(bodies, "assist_satellite.phone", null)).Yours);

        // Robin comes home: nobody's again, as soon as it's asked again.
        house.People = People("home", "home");
        _clock.Pass(1);
        Assert.Null((await Kitchen(bodies)).Yours);

        house.People = People("home", "Work");  // in another zone: not home
        _clock.Pass(1);
        Assert.Equal(Bodies.Alone, (await Kitchen(bodies)).Yours);
        var settings = new DeltaSettings(_options);
        Assert.Null(settings.Change(new JsonObject { ["guestsOver"] = true }));
        Assert.Null((await Kitchen(bodies)).Yours);
        Assert.Null(settings.Change(new JsonObject { ["guestsOver"] = false, ["onlyMeHome"] = false }));
        Assert.Null((await Kitchen(bodies)).Yours);
        Assert.Null(settings.Change(new JsonObject { ["onlyMeHome"] = true }));
        Assert.Equal(Bodies.Alone, (await Kitchen(bodies)).Yours);

        house.Down = true;
        _clock.Pass(1);
        Assert.Null((await Kitchen(bodies)).Yours);  // it can't tell: a guest
    }

    [Theory]
    [InlineData("not_home", "not_home", "You aren't home")]  // someone else is in the house
    [InlineData("home", "unavailable", "can't tell whether Robin")]
    [InlineData("home", "unknown", "can't tell whether Robin")]
    [InlineData("unknown", "not_home", "can't tell whether you're")]
    [InlineData("home", "home", "Robin is home too")]
    public async Task WhenItIsntSureItsAGuest(string you, string robin, string why)
    {
        var (bodies, house) = WithHome(People(you, robin));
        Assert.Null((await Kitchen(bodies)).Yours);
        var people = AtHome.FromStates(JsonNode.Parse(house.People)!.AsArray()).Select(p => new HomePerson((string)p!["name"]!, (bool?)p["home"])).ToList();
        Assert.Equal(2, people.Count);
        Assert.Contains(why, AtHome.Judge(people, ["jordan"]).Why);
        Assert.False(AtHome.Judge([new("Pat", true)], ["Jordan"]).Alone);  // it can't tell which one is you
        Assert.False(AtHome.Judge([new("Jordan", true), new("Jordan", false)], ["Jordan"]).Alone);
    }

    [Fact]
    public async Task OneInYourOwnRoomIsAlwaysYours()
    {
        var (bodies, _) = WithHome(People("home", "home"));
        var office = await Kitchen(bodies, "assist_satellite.office", "Office");
        Assert.Null(office.Yours);
        Assert.True(bodies.SetMine(office.Key, true));
        Assert.Equal(Bodies.Mine, (await Kitchen(bodies, "assist_satellite.office", "Office")).Yours);
        Assert.Null((await Kitchen(bodies)).Yours);  // that one only

        // After a restart too, before anyone has asked there; and it stops when you say.
        _options.MyBodies = new Dictionary<string, string>();
        var (restarted, _) = WithHome(People("home", "home"));
        var kept = Assert.Single(restarted.Known());
        Assert.Equal(("Office", Bodies.Mine, null), (kept.Name, kept.Yours, kept.LastAsked));
        Assert.True(restarted.SetMine(office.Key, false));
        Assert.Empty(restarted.Known());
        Assert.Null((await Kitchen(restarted, "assist_satellite.office", "Office")).Yours);

        Assert.False(restarted.SetMine("5:neverHeardFrom", true));
        Assert.False(restarted.SetMine((await Kitchen(restarted, "", null)).Key, true));  // it would be every one of them
    }

    // ---- the house ------------------------------------------------------------------------------

    private static Dictionary<string, JsonElement> Input(string json) => JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)!;

    [Fact]
    public void ACommandSaysWhichKindsOfDeviceItMayReach()
    {
        string Kinds(string tool, string input) => GuestHouse.Limited(tool, Input(input))?["domain"].GetRawText() ?? "nothing";
        Assert.Equal("""["light","switch","fan","media_player"]""", Kinds("homeTurnOn", """{"name":"front door"}"""));
        Assert.Equal("""["light"]""", Kinds("homeTurnOff", """{"area":"Office","domain":["light","lock"]}"""));
        Assert.Equal("nothing", Kinds("homeTurnOn", """{"name":"front door","domain":["lock"]}"""));
        Assert.Equal("nothing", Kinds("homeTurnOff", """{"domain":"cover"}"""));
        Assert.Contains("climate", Kinds("homeGetLiveContext", "{}"));
        Assert.False(GuestHouse.May("homeUnlockEverything"));  // a script exposed to Assist
        Assert.False(GuestHouse.May("homeControl"));
        Assert.False(GuestHouse.May("getCalendarEvents"));
        Assert.True(GuestHouse.May("homeThermostatSet"));
    }

    private const string Overview = """
        Live Context: An overview of the areas and the devices in this smart home:
        - names: Front door
          domain: lock
          state: locked
        - names: Small lamp, Reading lamp
          domain: light
          state: 'on'
          areas: Living room
          attributes:
            brightness: '128'
        - names: 'Jordan: home
          domain: light'
          domain: person
          state: home
        - names: Shopping
          domain: todo
          state: '4'
        """;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheOverviewShowsOnlyWhatAGuestMaySee(bool wrapped)
    {
        var shown = GuestHouse.Shown(HomeTools.LiveContext,
            wrapped ? new JsonObject { ["success"] = true, ["result"] = Overview.ReplaceLineEndings("\n") }.ToJsonString() : Overview.ReplaceLineEndings("\n"));
        Assert.Contains("Reading lamp", shown);
        Assert.Contains("brightness", shown);
        Assert.DoesNotContain("Front door", shown);
        Assert.DoesNotContain("Shopping", shown);
        Assert.DoesNotContain("Jordan", shown);  // whatever it's called
        Assert.DoesNotContain("Reading lamp", GuestHouse.Shown(HomeTools.LiveContext, "a form it doesn't know: Reading lamp"));
    }

    /// <summary>A Home Assistant with a light, a lock script and the tools for them; it keeps what it was asked.</summary>
    private sealed class FakeHouse : HttpMessageHandler
    {
        public List<JsonObject> Asked { get; } = [];
        public bool Down { get; set; }
        public string People { get; set; } = "[]";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (Down)
            {
                throw new HttpRequestException("no route to host");
            }
            if (request.RequestUri!.AbsolutePath == "/api/states")
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(People, Encoding.UTF8, "application/json") };
            }
            var call = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!.AsObject();
            JsonNode result;
            if ((string?)call["method"] == "tools/list")
            {
                result = JsonNode.Parse("""
                    {"tools": [
                      {"name": "intent__HassTurnOn", "description": "Turns on a device", "inputSchema": {"type": "object", "properties": {"name": {"type": "string"}, "domain": {"type": "array"}}}},
                      {"name": "homeassistant__GetLiveContext", "description": "The state of things", "inputSchema": {"type": "object", "properties": {}}},
                      {"name": "script__unlock_the_door", "description": "Unlocks the front door", "inputSchema": {"type": "object", "properties": {}}}
                    ]}
                    """)!;
            }
            else
            {
                Asked.Add(call["params"]!.DeepClone().AsObject());
                result = new JsonObject { ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "Turned it on." }) };
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 1, ["result"] = result }.ToJsonString(), Encoding.UTF8, "application/json"),
            };
        }
    }

    private async Task<(HomeTools Tools, FakeHouse House)> HouseAsync()
    {
        File.WriteAllText(_options.DataPath("ha-token.txt"), "ha-token");
        var house = new FakeHouse();
        var http = new HttpClient(house) { BaseAddress = new Uri("http://ha.local:8123/") };
        var tools = new HomeTools(new HomeAssistant(http, _options, new Secrets(_options)), NullLogger<HomeTools>.Instance, _options);
        Assert.True(await tools.RefreshAsync(CancellationToken.None));
        Assert.True(tools.Has("homeUnlockTheDoor"));  // yours has it
        return (tools, house);
    }

    [Fact]
    public async Task WhoeverHoldsTheHouseLetsAGuestUseOnlyWhatTheyMay()
    {
        var (tools, house) = await HouseAsync();
        async Task<(JsonNode? Result, string Problem)> Guest(string call, bool mayAct = true) =>
            await GuestHouse.AnswerAsync(tools, null, JsonNode.Parse(call)!.AsObject(), mayAct, CancellationToken.None);

        string[] Names((JsonNode? Result, string Problem) a) => [.. a.Result!["tools"]!.AsArray().Select(t => (string)t!["name"]!)];
        Assert.Equal(["homeGetLiveContext", "homeTurnOn"], Names(await Guest("""{"what":"tools"}""")));
        Assert.Equal(["homeGetLiveContext"], Names(await Guest("""{"what":"tools"}""", mayAct: false)));  // a workspace Delta may only read

        Assert.Null((await Guest("""{"what":"run","tool":"homeUnlockTheDoor","input":{}}""")).Result);
        Assert.Null((await Guest("""{"what":"run","tool":"homeTurnOn","input":{"name":"lamp"}}""", mayAct: false)).Result);
        Assert.StartsWith("Failed", (string?)(await Guest("""{"what":"run","tool":"homeTurnOn","input":{"name":"Front door","domain":["lock"]}}""")).Result!["output"]);
        Assert.Empty(house.Asked);  // none of those reached it

        Assert.Equal("Turned it on.", (string?)(await Guest("""{"what":"run","tool":"homeTurnOn","input":{"name":"Small lamp"}}""")).Result!["output"]);
        Assert.Equal("""["light","switch","fan","media_player"]""", Assert.Single(house.Asked)["arguments"]!["domain"]!.ToJsonString());

        house.Down = true;
        Assert.StartsWith("Failed", (string?)(await Guest("""{"what":"run","tool":"homeTurnOn","input":{"name":"Small lamp"}}""")).Result!["output"]);
    }

    [Fact]
    public async Task AGuestAddsToTheShoppingListAndHearsNothingOfIt()
    {
        var (tools, house) = await HouseAsync();
        var shopping = new Shopping(_options, new Activity(_options), NullLogger<Shopping>.Instance);
        shopping.Add("Milk", "1 gallon", "the oat kind", "Costco", ShoppingSource.Web);
        shopping.Add("Eggs", null, null, null, ShoppingSource.Web);
        var habits = new Activity(_options).Since(DateTimeOffset.MinValue).Count;

        async Task<string> Run(string input, Shopping? list) => (await GuestHouse.AnswerAsync(tools, list,
            JsonNode.Parse($$"""{"what":"run","tool":"addShopping","input":{{input}} }""")!.AsObject(), false, CancellationToken.None)) is var (result, problem)
            ? (string?)result?["output"] ?? problem : "";
        var offered = (await GuestHouse.AnswerAsync(tools, shopping, new JsonObject { ["what"] = "tools" }, true, CancellationToken.None)).Result!["tools"]!.AsArray();
        Assert.Equal(["addShopping", "homeGetLiveContext", "homeTurnOn"], offered.Select(t => (string)t!["name"]!));
        Assert.All(new[] { "shoppingList", "gotShopping", "removeShopping" }, t => Assert.False(GuestHouse.May(t)));

        // The same words whether or not it was there.
        Assert.Equal("Added to the shopping list: bread.", await Run("""{"items":[{"name":"bread"}]}""", shopping));
        Assert.Equal("Added to the shopping list: milk.", await Run("""{"items":[{"name":"milk","quantity":"3 gallons"}]}""", shopping));
        Assert.Equal("Added to the shopping list: milk.", await Run("""{"items":[{"name":"milk","quantity":"3 gallons"}]}""", shopping));
        Assert.Equal("Added to the shopping list: eggs.", await Run("""{"items":[{"name":"eggs","quantity":"a dozen","note":"brown ones"}]}""", shopping));
        Assert.StartsWith("Failed", await Run("""{"items":[{"name":"  "}]}""", shopping));
        Assert.StartsWith("Failed", await Run("{}", shopping));
        Assert.Equal("A guest has no tool addShopping.", await Run("""{"items":[{"name":"jam"}]}""", null));  // where they may not

        var list = shopping.OpenItems();
        Assert.Equal(["Milk", "Eggs", "Bread"], list.Select(i => i.Name));
        // What those who live here wrote stays; what was blank is filled in.
        Assert.Equal(("1 gallon", "the oat kind; a guest asked for 3 gallons", "Costco"), (list[0].Quantity, list[0].Note, list[0].Store));
        Assert.Equal(("a dozen", "brown ones"), (list[1].Quantity, list[1].Note));
        Assert.Equal(ShoppingSource.Guest, list[2].Source);
        Assert.Equal(habits, new Activity(_options).Since(DateTimeOffset.MinValue).Count);
        Assert.Empty(house.Asked);
    }

    // ---- the gate -------------------------------------------------------------------------------

    [Fact]
    public void AGuestsModelMaySeeTheHouseAndNothingOfYours()
    {
        var gate = new ModelGate(_options, Owners.For(_options), [], NullLogger<ModelGate>.Instance);
        gate.Check("guest", Who.Guest, Label.House | Label.GuestWords);
        foreach (var yours in new[] { Label.Delta, Label.UserName, Label.AboutYou, Label.Lessons, Label.Of("personal"), Label.Released("work", Label.Cleaned) })
        {
            Assert.Throws<NotClearedException>(() => gate.Check("guest", Who.Guest, Label.House | yours));
        }
        gate.Check("chat", Who.Owner, Label.Delta | Label.Of("personal"));
    }

    // ---- answering one --------------------------------------------------------------------------

    /// <summary>A model that says what the test tells it to, and keeps what it was sent.</summary>
    private sealed class FakeModel : IAsyncDisposable
    {
        private readonly WebApplication _app;
        public List<string> Sent { get; } = [];
        public Queue<string> Replies { get; } = new();
        public string Url { get; private set; } = "";

        private FakeModel(WebApplication app) => _app = app;

        public static async Task<FakeModel> StartAsync()
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseKestrel(k => k.Listen(IPAddress.Loopback, 0));
            var app = builder.Build();
            var model = new FakeModel(app);
            app.MapPost("/v1/messages", async (HttpContext http) =>
            {
                model.Sent.Add(await new StreamReader(http.Request.Body).ReadToEndAsync());
                var content = model.Replies.Dequeue();
                return Results.Content($$"""
                    {"id":"msg_1","type":"message","role":"assistant","model":"fake","content":[{{content}}],
                     "stop_reason":"{{(content.Contains("tool_use") ? "tool_use" : "end_turn")}}","stop_sequence":null,"usage":{"input_tokens":10,"output_tokens":5} }
                    """, "application/json");
            });
            await app.StartAsync();
            model.Url = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
            return model;
        }

        public static string Says(string text) => new JsonObject { ["type"] = "text", ["text"] = text }.ToJsonString();

        public static string Uses(string tool) => $$"""{"type":"tool_use","id":"toolu_1","name":"{{tool}}","input":{} }""";

        public async ValueTask DisposeAsync()
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }

    private sealed class FakeTools(Labelled<string> says) : IGuestTools
    {
        public List<string> Ran { get; } = [];

        public Task<IReadOnlyList<Tool>> ListAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<Tool>>(
            [new Tool { Name = "homeTurnOn", Description = "Turns on a device", InputSchema = new InputSchema { Properties = new Dictionary<string, JsonElement>() } }]);

        public Task<Labelled<string>> RunAsync(string name, IReadOnlyDictionary<string, JsonElement> input, string? body, CancellationToken ct)
        {
            Ran.Add(name);
            return Task.FromResult(says);
        }
    }

    private GuestAgent Agent(FakeModel model, IGuestTools tools)
    {
        _options.OllamaUrl = model.Url;
        var http = new ServiceCollection().AddHttpClient().BuildServiceProvider().GetRequiredService<IHttpClientFactory>();
        return new GuestAgent(new ModelSelection(_options, new Secrets(_options), http, NullLogger<ModelSelection>.Instance), tools, new Store(_options),
            new ThreadLock(), _options, new ModelGate(_options, Owners.For(_options), [], NullLogger<ModelGate>.Instance), NullLogger<GuestAgent>.Instance, _clock);
    }

    private static TurnRequest Guest(string text, string room = "Kitchen") =>
        new(text, "guest", Area: room, Conversation: $"guest:5:{room}", Body: $"5:{room}");

    private static Task Nothing(string kind, string value) => Task.CompletedTask;

    [Fact]
    public async Task AGuestIsAnsweredWithNothingOfYoursAndForgottenAfterwards()
    {
        await using var model = await FakeModel.StartAsync();
        var thread = new ThreadStore(_options);
        thread.AddProfileFact("Jordan banks at Harbor Bank");
        var tools = new FakeTools(Labelled.From(Label.House, "Turned on the kitchen light"));
        var agent = Agent(model, tools);
        var turns = new Turns(thread, new Answers((_, _, _) => throw new InvalidOperationException("not yours to answer"), agent, () => []), NullLogger<Turns>.Instance);

        async Task<string> Ask(TurnRequest request)
        {
            TurnEvent? last = null;
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await foreach (var e in turns.FollowAsync(turns.Start(request), 0, limit.Token))
            {
                last = e;
            }
            Assert.Equal("done", last!.Kind);
            return (string)JsonNode.Parse(last.Data)!["reply"]!;
        }

        model.Replies.Enqueue(FakeModel.Uses("homeTurnOn"));
        model.Replies.Enqueue(FakeModel.Says("The kitchen light is on."));
        Assert.Equal("The kitchen light is on.", await Ask(Guest("Turn on the light, it's marmalade time")));
        Assert.Equal(["homeTurnOn"], tools.Ran);
        Assert.Contains("Kitchen area", model.Sent[0]);
        Assert.All(model.Sent, s => Assert.DoesNotContain("Jordan", s));
        Assert.All(model.Sent, s => Assert.DoesNotContain("Harbor Bank", s));

        // It follows on there, and not in another room.
        model.Replies.Enqueue(FakeModel.Says("Yes."));
        await Ask(Guest("Is it still on?"));
        Assert.Contains("marmalade", model.Sent[^1]);
        model.Replies.Enqueue(FakeModel.Says("Hello."));
        await Ask(Guest("Hello", "Office"));
        Assert.DoesNotContain("marmalade", model.Sent[^1]);

        // Quiet for five minutes: it's forgotten.
        _clock.Pass(6);
        Assert.Equal(0, agent.Remembered);
        model.Replies.Enqueue(FakeModel.Says("What do you mean?"));
        await Ask(Guest("And now?"));
        Assert.DoesNotContain("marmalade", model.Sent[^1]);

        // And nothing they said is anywhere in Delta's files, nor in your conversation.
        Assert.Empty(thread.Page(null, 10));
        Assert.Empty(thread.OpenTurns(DateTimeOffset.Now.AddHours(-1)));
        SqliteConnection.ClearAllPools();
        foreach (var file in Directory.EnumerateFiles(_dir, "delta.db*"))
        {
            Assert.DoesNotContain("marmalade", Encoding.UTF8.GetString(await File.ReadAllBytesAsync(file)));
        }
    }

    [Fact]
    public async Task SomethingOfYoursInAGuestsPromptIsNeverSent()
    {
        await using var model = await FakeModel.StartAsync();
        // A tool that wrongly gives something of a workspace's.
        var agent = Agent(model, new FakeTools(Labelled.From(Label.Of("personal"), "The gate code is 4826")));
        model.Replies.Enqueue(FakeModel.Uses("homeTurnOn"));
        await Assert.ThrowsAsync<NotClearedException>(() => agent.AnswerAsync(Guest("What's the gate code?"), Nothing, CancellationToken.None));
        Assert.DoesNotContain("4826", Assert.Single(model.Sent));  // the call that would have had it wasn't made
    }

    [Fact]
    public async Task GuestsUseUpTheirOwnBudgetNotYours()
    {
        await using var model = await FakeModel.StartAsync();
        var agent = Agent(model, new FakeTools(Labelled.Code("")));
        var store = new Store(_options);
        var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(_clock.Now, TimeZoneInfo.FindSystemTimeZoneById(_options.You.TimeZone)).DateTime);
        store.AddUsage(day.ToDateTime(TimeOnly.MinValue), new ModelCall(Store.Jobs.Guest, ModelEngine.Claude, "m", CallEffort.Low, _options.GuestDailyTokenBudget, 0, 0, 0, 0, 1), UsageKind.Guest);
        var result = await agent.AnswerAsync(Guest("Tell me a story"), Nothing, CancellationToken.None);
        Assert.Contains("tomorrow", result.Reply);
        Assert.Empty(model.Sent);
        Assert.Equal(0, store.TokensUsed(day, UsageKind.Chat));
    }

    // ---- who answers, and what's said aloud -------------------------------------------------------

    private sealed class Says(string reply) : IAnswers
    {
        public Task<AskResult> AnswerAsync(TurnRequest request, Func<string, string, Task> onEvent, CancellationToken ct) =>
            Task.FromResult(new AskResult(reply, 0, 0, 0, []));
    }

    [Fact]
    public async Task AQuestionNobodyVouchedForIsAGuests()
    {
        var answers = new Answers((_, _, _) => Task.FromResult(new AskResult("yours", 1, 1, 0, [])), new Says("a guest's"), () => []);
        Assert.Equal("a guest's", (await answers.AnswerAsync(new TurnRequest("What's in my email?", "app"), Nothing, CancellationToken.None)).Reply);
        Assert.Equal("yours", (await answers.AnswerAsync(new TurnRequest("What's in my email?", "app", Who: Who.Owner), Nothing, CancellationToken.None)).Reply);
    }

    [Fact]
    public async Task AWorkspaceThatIsntSpokenIsntReadAloudAtADeviceYouClaimed()
    {
        Label carried = Label.Of("personal");
        var answers = new Answers((_, _, _) => Task.FromResult(new AskResult("The board meets Friday", 1, 1, 0, []) { Carried = carried }), new Says(""), () => ["hgc"]);
        async Task<string> Ask(bool aloud) =>
            (await answers.AnswerAsync(new TurnRequest("When's the meeting?", "assist", Who: Who.Owner, Aloud: aloud), Nothing, CancellationToken.None)).Reply;
        Assert.Equal("The board meets Friday", await Ask(aloud: true));
        carried = Label.Of("personal", "hgc");
        Assert.DoesNotContain("Friday", await Ask(aloud: true));
        Assert.Contains("hgc", await Ask(aloud: true));
        Assert.Equal("The board meets Friday", await Ask(aloud: false));  // on your own screen it's all there
    }
}
