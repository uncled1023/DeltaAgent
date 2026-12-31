using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using Delta.Door;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Delta.Agent.Tests;

/// <summary>
/// Shared devices when two people have a Delta (docs/architecture/household.md, "Room devices"): Jordan's Delta, Robin's and
/// the front door, over HTTP. What answers is the test's, so it can be seen which Delta was asked what, and as whom.
/// </summary>
public sealed class RoomsTests : IAsyncLifetime
{
    private const string Kitchen = "assist_satellite.kitchen";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "delta-rooms-" + Guid.NewGuid().ToString("N"));
    private readonly Said _jordanHeard = new(), _robinHeard = new();
    private readonly HttpClient _http = new(new SocketsHttpHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(30) };
    private SpokeServer _jordan = null!, _robin = null!;
    private WebApplication _door = null!;
    private string _doorUrl = "", _token = "";

    private sealed class Said : IAnswers
    {
        public List<TurnRequest> All { get; } = [];

        public Task<AskResult> AnswerAsync(TurnRequest request, Func<string, string, Task> onEvent, CancellationToken ct)
        {
            lock (All)
            {
                All.Add(request);
            }
            return Task.FromResult(new AskResult("Done.", 0, 0, 1, []));
        }
    }

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_dir);
        _doorUrl = Free();
        var plan = new DoorPlan(_doorUrl, "http://127.0.0.1:1", []);
        plan.Save(_dir);  // makes the key
        _jordan = await StartAsync(new DeltaOptions { DataDirectory = _dir, Engine = false, OllamaUrl = "http://127.0.0.1:9", You = new You { Name = "Jordan" } }, _jordanHeard);
        _robin = await StartAsync(new DeltaOptions { DataDirectory = Path.Combine(_dir, "people", "robin"), Person = "robin", Engine = false,
            OllamaUrl = "http://127.0.0.1:9", You = new You { Name = "Robin" } }, _robinHeard);
        (plan with { Primary = _jordan.Url, People = [new("robin", "Robin", _robin.Url)] }).Save(_dir);
        _door = DoorProgram.Build([$"--Delta:DataDirectory={_dir}"]);
        await _door.StartAsync();
        var devices = _jordan.Get<Devices>();
        _token = devices.Pair(devices.NewCode("jordan").Code, "Home Assistant", "homeassistant").Token!;
        SharesTheHouse(true);
    }

    public async Task DisposeAsync()
    {
        await _door.DisposeAsync();
        await _robin.DisposeAsync();
        await _jordan.DisposeAsync();
        _http.Dispose();
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_dir, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private Task<SpokeServer> StartAsync(DeltaOptions options, Said said) => SpokeServer.StartAsync(options, s => s.AddSingleton<IAnswers>(said), map: (app, api) =>
    {
        app.UseDoor(DoorPlan.Key(_dir));
        Rooms.Map(app);
        api.MapPost("/ask", async (AskRequest r, Turns turns, HttpContext http, CancellationToken ct) =>
            await Asking.FromAsync(r, http, "api") is { } asked ? await Asking.AnswerAsync(asked, turns, ct) : Results.BadRequest());
    });

    private static string Free()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";
    }

    /// <summary>As Jordan's Delta tells Robin's every few seconds (<see cref="HouseholdShare"/>).</summary>
    private void SharesTheHouse(bool shares) => _robin.Get<HouseholdInvite>().Answer(new HouseholdOffer(shares ? "household" : null, true));

    private async Task<(HttpStatusCode Status, string? Who)> AskAsync(string text, string body = Kitchen, string? token = null, string? key = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, _doorUrl + "/api/ask")
        {
            Content = JsonContent.Create(new { text, area = "Kitchen", body, bodyName = "Kitchen satellite", key }),
        };
        request.Headers.Authorization = new("Bearer", token ?? _token);
        using var answer = await _http.SendAsync(request);
        return (answer.StatusCode, answer.IsSuccessStatusCode ? (string?)JsonNode.Parse(await answer.Content.ReadAsStringAsync())!["who"] : null);
    }

    private Bodies Jordans => _jordan.Get<Bodies>();
    private Bodies Robins => _robin.Get<Bodies>();
    private static SharedBody Only(Bodies bodies) => Assert.Single(bodies.Known());

    [Fact]
    public async Task WhoeverSaysItsThemIsAnsweredByTheirOwnDelta()
    {
        // Nobody's: a guest, answered where the device is paired. Robin's Delta knows of the device, not of what was said.
        Assert.Equal((HttpStatusCode.OK, "guest"), await AskAsync("Turn on the light"));
        Assert.Equal(Who.Guest, Assert.Single(_jordanHeard.All).Who);
        Assert.Empty(_robinHeard.All);
        var key = Only(Robins).Key;
        Assert.Equal(Only(Jordans).Key, key);

        Assert.True(Robins.Claim(key));
        Assert.Equal((HttpStatusCode.OK, "owner"), await AskAsync("What should I get Jordan?", key: "once"));
        Assert.Equal((HttpStatusCode.OK, "owner"), await AskAsync("What should I get Jordan?", key: "once"));  // sent again: the same question
        var asked = Assert.Single(_robinHeard.All);
        Assert.Equal(("What should I get Jordan?", Who.Owner, "Kitchen", true, key), (asked.Text, asked.Who, asked.Area, asked.Aloud, asked.Body));
        Assert.Single(_jordanHeard.All);
        Assert.Equal((true, null, null), (Only(Jordans).Taken, Only(Jordans).AlwaysOf, Only(Jordans).Yours));  // not who

        // Another device is still nobody's.
        Assert.Equal("guest", (await AskAsync("Hello", "assist_satellite.office")).Who);

        // Jordan says it's them there now: the last to say so counts, and Robin's ends with the next question.
        await Task.Delay(20);
        Assert.True(Jordans.Claim(key));
        Assert.Equal("owner", (await AskAsync("What's on today?")).Who);
        Assert.Equal(("What's on today?", Who.Owner), (_jordanHeard.All[^1].Text, _jordanHeard.All[^1].Who));
        Assert.Single(_robinHeard.All);
        Assert.Null(Robins.Known().Single(b => b.Key == key).ClaimedUntil);
        Assert.True(Jordans.Release(key));
        Assert.Equal("guest", (await AskAsync("And now?")).Who);
    }

    [Fact]
    public async Task OneThatsAlwaysSomeonesSaysWhoseItIs()
    {
        await AskAsync("Hello");
        var key = Only(Robins).Key;
        Assert.True(Robins.SetMine(key, true));
        Assert.Equal("owner", (await AskAsync("My day?")).Who);
        Assert.Equal("My day?", Assert.Single(_robinHeard.All).Text);
        Assert.Equal("Robin", Jordans.AlwaysOf(key));
        // Someone else can still say it's them, for as long as they talk.
        Assert.True(Jordans.Claim(key));
        Assert.Equal("owner", (await AskAsync("Mine?")).Who);
        Assert.Equal("Mine?", _jordanHeard.All[^1].Text);

        Assert.True(Jordans.Release(key));
        Assert.True(Robins.SetMine(key, false));
        Assert.Equal("guest", (await AskAsync("Hello")).Who);
        Assert.Null(Jordans.AlwaysOf(key));
    }

    [Fact]
    public async Task SomeoneWhoDoesntShareTheHouseHasNoPartInIt()
    {
        SharesTheHouse(false);
        await AskAsync("Hello");
        Assert.Empty(Robins.Known());
        // Not even with a claim from before.
        SharesTheHouse(true);
        await AskAsync("Hello");
        Assert.True(Robins.Claim(Only(Robins).Key));
        SharesTheHouse(false);
        Assert.Equal("guest", (await AskAsync("Is it me?")).Who);
        Assert.Empty(_robinHeard.All);
    }

    [Fact]
    public async Task WithoutTheirDeltaItsAGuest()
    {
        await AskAsync("Hello");
        Assert.True(Robins.Claim(Only(Robins).Key));
        await _robin.DisposeAsync();
        Assert.Equal((HttpStatusCode.OK, "guest"), await AskAsync("Is it me?"));
    }

    [Fact]
    public async Task OnlyASharedDevicesQuestionGoesAnywhereElse()
    {
        await AskAsync("Hello");
        Assert.True(Robins.Claim(Only(Robins).Key));
        // Jordan's phone, whatever it says about where it is; and a token nobody has.
        var devices = _jordan.Get<Devices>();
        var phone = devices.Pair(devices.NewCode("jordan").Code, "Pixel", "phone").Token!;
        Assert.Equal("owner", (await AskAsync("From my phone", token: phone)).Who);
        Assert.Equal("From my phone", _jordanHeard.All[^1].Text);
        Assert.Equal(HttpStatusCode.Unauthorized, (await AskAsync("Hello", token: "dlt_nobodys")).Status);
        Assert.Empty(_robinHeard.All);

        // What the door asks is only the door's to ask.
        foreach (var path in new[] { "/door/room", "/door/room/ask", "/door/room/device", "/door/room/taken", "/door/room/phone" })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await _http.PostAsJsonAsync(_doorUrl + path, new { })).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await _http.PostAsJsonAsync(_robin.Url + path, new { })).StatusCode);
        }
        // With the key too, a question is answered only while it's Robin there.
        Assert.True(Robins.Release(Only(Robins).Key));
        using var request = new HttpRequestMessage(HttpMethod.Post, _robin.Url + "/door/room/ask")
        {
            Content = JsonContent.Create(new { at = new AtBody(new RoomDevice(1, "Home Assistant", "homeassistant"), Kitchen, null, "Kitchen", true), ask = new { text = "Robin's day?" } }),
        };
        request.Headers.Add(FromDoor.KeyHeader, DoorPlan.Key(_dir));
        request.Headers.Add(FromDoor.PeerHeader, "127.0.0.1");
        Assert.Equal(HttpStatusCode.Conflict, (await _http.SendAsync(request)).StatusCode);
        Assert.Empty(_robinHeard.All);
    }

    [Fact]
    public async Task EveryonesPhoneIsAskedWhetherItsThem()
    {
        await AskAsync("What's on my calendar?");
        var key = Only(Jordans).Key;
        var phones = _jordan.Get<RoomPhones>();
        Assert.Contains("those who live here", await phones.AskAsync(key, CancellationToken.None));
        foreach (var delta in new[] { _jordan, _robin })
        {
            var notice = Assert.Single(delta.Get<Outbox>().Since(DateTimeOffset.MinValue));
            Assert.Equal((Bodies.ClaimAction, Bodies.SubjectPrefix + key), (Assert.Single(notice.Actions).Id, notice.Actions[0].Subject));
        }
        Assert.True(Robins.ClaimSubject(Bodies.SubjectPrefix + key));
        Assert.Equal("owner", (await AskAsync("What's on my calendar?")).Who);
        Assert.Single(_robinHeard.All);

        // Someone who doesn't share the house isn't asked.
        await AskAsync("Hello", "assist_satellite.office");
        SharesTheHouse(false);
        Assert.Contains("The owner's phone was asked", await phones.AskAsync(Jordans.Known().Single(b => b.Key.EndsWith("office", StringComparison.Ordinal)).Key, CancellationToken.None));
        Assert.Single(_robin.Get<Outbox>().Since(DateTimeOffset.MinValue));
    }

    [Fact]
    public void GuestsAreOverForEveryoneWhoSharesTheHouse()
    {
        var (jordans, robins) = (_jordan.Get<DeltaSettings>(), _robin.Get<DeltaSettings>());
        var (jordan, robin) = (_jordan.Get<DeltaOptions>(), _robin.Get<DeltaOptions>());
        var invite = _robin.Get<HouseholdInvite>();
        // What HouseholdShare does each time.
        void Pass(string? house = "household")
        {
            var reply = invite.Answer(new HouseholdOffer(house, true, GuestsSaid.By(jordan)));
            if (reply.Guests is { } said)
            {
                jordans.HeardOfGuests(said.Over, said.Said);
            }
        }
        Assert.Null(jordans.Change(new JsonObject { ["guestsOver"] = true }));
        Pass(null);
        Assert.False(robin.GuestsOver);  // not their house
        Pass();
        Assert.True(robin.GuestsOver);
        Thread.Sleep(5);
        Assert.Null(robins.Change(new JsonObject { ["guestsOver"] = false }));
        Pass();
        Assert.False(jordan.GuestsOver);  // whoever says it last, also about what the other said
        Pass();
        Assert.Equal((false, false), (jordan.GuestsOver, robin.GuestsOver));
        // Another setting says nothing about guests.
        var said = robin.GuestsSaid;
        Assert.Null(robins.Change(new JsonObject { ["onlyMeHome"] = false }));
        Assert.Equal(said, robin.GuestsSaid);
        Assert.True(jordan.OnlyMeHome);
    }

    [Fact]
    public void WhoseItIs()
    {
        var now = DateTimeOffset.UtcNow;
        BodyIs none = new(null, null, ""), mine = new(Bodies.Mine, null, ""), alone = new(Bodies.Alone, null, "");
        BodyIs Claimed(int minutes) => new(Bodies.Claimed, now.AddMinutes(minutes), "");
        Assert.Null(Rooms.Pick([("", none), ("robin", null)]));
        Assert.Equal("robin", Rooms.Pick([("", none), ("robin", alone)]));
        Assert.Null(Rooms.Pick([("", alone), ("robin", alone)]));  // both can't be the only one: one of them is mistaken
        Assert.Equal("", Rooms.Pick([("", mine), ("robin", alone)]));
        Assert.Equal("robin", Rooms.Pick([("", mine), ("robin", Claimed(-3))]));
        Assert.Equal("", Rooms.Pick([("", Claimed(-1)), ("robin", Claimed(-3))]));
        // "Only you are home" goes by each one's own name.
        List<HomePerson> robinHome = [new("Jordan", false), new("Robin", true)];
        Assert.Equal((false, true), (AtHome.Judge(robinHome, ["Jordan"]).Alone, AtHome.Judge(robinHome, ["Robin"]).Alone));
    }

    [Fact]
    public void ASharedDeviceIsPairedOnlyByWhoeverRunsDelta()
    {
        var devices = _robin.Get<Devices>();
        var code = devices.NewCode("robin").Code;
        foreach (var kind in new[] { "homeassistant", Devices.RoomKind })
        {
            Assert.Contains("whoever runs Delta", devices.Pair(code, "Kitchen", kind).Error);
        }
        Assert.NotNull(devices.Pair(code, "Pixel", "phone").Token);  // the code still works
    }
}
