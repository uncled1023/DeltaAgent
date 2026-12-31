using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Delta.Agent.Data;
using Delta.Agent.Picture;
using Delta.Workspaces;
using Delta.Workspaces.Spoke;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Delta.Agent.Tests;

/// <summary>
/// Someone's own calendars shared at home: each of the others sees what they were given of it (busy, details, or details and
/// changes) and no more, it follows the original, and a change is made by its owner's Delta.
/// </summary>
public sealed partial class HouseholdMembersTests
{
    /// <summary>A made-up Google Calendar: two events a page.</summary>
    private sealed class GoogleStub : HttpMessageHandler
    {
        public List<JsonObject> Events { get; } = [];

        public bool Down { get; set; }

        public JsonObject Add(string id, string title, DateTimeOffset start, int minutes, string location = "")
        {
            var e = new JsonObject
            {
                ["id"] = id, ["summary"] = title, ["location"] = location,
                ["start"] = new JsonObject { ["dateTime"] = start.ToString("o") }, ["end"] = new JsonObject { ["dateTime"] = start.AddMinutes(minutes).ToString("o") },
            };
            lock (Events)
            {
                Events.Add(e);
            }
            return e;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            static HttpResponseMessage Ok(JsonNode body) => new(HttpStatusCode.OK) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
            if (Down)
            {
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            }
            if (request.RequestUri!.AbsoluteUri == GoogleWork.TokenUrl)
            {
                return Ok(new JsonObject { ["access_token"] = "made-up", ["expires_in"] = 3600 });
            }
            var body = request.Content is null ? null : JsonNode.Parse(await request.Content.ReadAsStringAsync(ct)) as JsonObject;
            var id = request.RequestUri.AbsolutePath.Split('/')[^1];
            lock (Events)
            {
                switch (request.Method.Method)
                {
                    case "GET":
                        var from = request.RequestUri.Query.Split("pageToken=") is [_, var token] ? int.Parse(token) : 0;
                        var page = new JsonObject { ["items"] = new JsonArray([.. Events.Skip(from).Take(2).Select(e => e.DeepClone())]) };
                        if (from + 2 < Events.Count)
                        {
                            page["nextPageToken"] = $"{from + 2}";
                        }
                        return Ok(page);
                    case "POST":
                        body!["id"] = $"new{Events.Count}";
                        Events.Add(body);
                        return Ok(body.DeepClone());
                    case "PATCH":
                        var its = Events.Single(e => (string?)e["id"] == id);
                        foreach (var (name, value) in body!)
                        {
                            its[name] = value?.DeepClone();
                        }
                        return Ok(its.DeepClone());
                    default:
                        Events.RemoveAll(e => (string?)e["id"] == id);
                        return new HttpResponseMessage(HttpStatusCode.NoContent);
                }
            }
        }
    }

    [Fact]
    public async Task ACalendarOfSomeonesOwnIsSeenAtHomeAsFarAsTheySayAndFollowsTheirs()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = cts.Token;
        var google = new GoogleStub();
        var day = new DateTimeOffset(DateTime.UtcNow.Date.AddDays(3).AddHours(17), TimeSpan.Zero);
        google.Add("e1", "Dentist", day, 60, "12 Elm St");
        google.Add("e2", "Ring fitting", day.AddDays(1), 30, "Silver & Co");
        google.Add("e3", "Choir", day.AddDays(2), 90);

        await using var jordan = await APersonsDelta.StartAsync(Path.Combine(_dir, "jordan"));
        await using var robin = await APersonsDelta.StartAsync(Path.Combine(_dir, "robin"), "robin");
        await using var household = await AWorkspace.StartAsync(Path.Combine(_dir, "household"), "household", jordan, ct);
        var own = new WorkspaceSecrets(new WorkspaceInstance(robin.Options.DefaultWorkspace, Path.Combine(_dir, "robins"), machineScope: false));
        own.Set(GoogleCalendar.ClientSecret, new GoogleWork.Client("1234-abc.apps.googleusercontent.com", "stand-in").ToJson());
        own.Set(GoogleCalendar.RefreshSecret, "stand-in");
        await using var robins = await AWorkspace.StartAsync(Path.Combine(_dir, "robins"), robin.Options.DefaultWorkspace, robin, ct,
            services => services.AddSingleton(sp => new GoogleCalendar(sp.GetRequiredService<DeltaOptions>(), new HttpClient(google))));
        var mine = robin.Options.DefaultWorkspace;
        robin.Sign(robins.Instance, new WorkspaceSettings { Out = "full", Actions = "act" }, mine);
        jordan.Sign(household.Instance, new WorkspaceSettings
        {
            Out = "full", Actions = "act",
            Members = new Dictionary<string, IReadOnlyDictionary<string, string>> { ["robin"] = new Dictionary<string, string> { [Areas.Calendars] = "see" } },
        });
        var share = new Delta.Door.HouseholdShare(jordan.Options, jordan.Hub, jordan.Http, NullLogger<Delta.Door.HouseholdShare>.Instance);
        Delta.Door.DoorPerson[] people = [new("robin", "Robin", robin.Url)];
        await Until(() => household.Instance.Settings.AccessOf("robin").Any, ct);
        await share.PassAsync(people, "", ct);
        Assert.Null(robin.Invite.Join("robin", Delta.Sealing.SealFormat.OwnerCheck(robin.OwnerPub, "household")));
        await share.PassAsync(people, "", ct);
        await Until(() => robin.Hub.Online("household"), ct);
        robin.Approve(household.Identity);
        robin.Sign(null, new WorkspaceSettings { Out = "full", Actions = "act" });
        await Until(() => robin.Sharing.Among("household", Areas.Calendars).Count > 0, ct);
        // It started before Robin's Delta had its settings, which may have left out the events of its first batch: all of it again.
        robins.Get<Publisher>().Resend();
        await Until(() => robin.Picture.Records(RecordKinds.Event, mine).Count(r => !r.Deleted) == 3, ct);  // every page of it

        var shares = robin.Get<CalendarShares>();
        List<PictureRecord> Theirs() => [.. jordan.Picture.Records(RecordKinds.Shared, "household").Where(r => !r.Deleted && (string?)r.Structure["kind"] == "event")];
        List<string> Seen() => [.. Theirs().OrderBy(r => (long?)r.Structure["startUtc"]).Select(r => (string?)r.Content?["title"] ?? "")];
        Task<(string? Error, bool Moving)> Share(string? level) => shares.ChooseAsync(new CalendarShareRequest(mine,
            level is null ? [] : [new CalendarChoice(CalendarSource.Google, new() { [""] = level })]), ct);

        // ---- nothing until it's picked
        var state = await shares.StateAsync(ct);
        Assert.Equal((CalendarSource.Google, true, null), ((string?)state["workspaces"]![0]!["calendars"]![0]!["id"], (bool)state["workspaces"]![0]!["calendars"]![0]!["edits"]!, (string?)state["why"]));
        Assert.Empty(Theirs());
        Assert.Contains("isn't one of your own", (await shares.ChooseAsync(new CalendarShareRequest("household", []), ct)).Error);
        Assert.Contains("isn't someone at home", (await shares.ChooseAsync(new CalendarShareRequest(mine, [new(CalendarSource.Google, new() { ["sam"] = "busy" })]), ct)).Error);
        Assert.Contains("Say for each", (await Share("all")).Error);

        // ---- busy: when, and nothing else; not even the house has more. Someone who may only look at the house's shares theirs too
        Assert.Null((await Share("busy")).Error);
        await Until(() => Theirs().Count == 3, ct);
        Assert.Equal(["Busy", "Busy", "Busy"], Seen());
        Assert.Equal(["Robin"], jordan.Get<Others>().SharedNames());
        using (var db = EngineDb.Open(household.Get<DeltaOptions>()))
        {
            Assert.All(db.SharedCalendarEvents.AsNoTracking().ToList(), e => Assert.Equal(("", "", ""), (e.Title, e.Location, e.Key)));
        }
        Assert.Empty(robin.Picture.Records(RecordKinds.Shared, "household").Where(r => !r.Deleted));  // never one's own
        Assert.False(jordan.Get<CalendarShares>().MayChangeTheirs);
        Assert.Contains("nobody shares", (await jordan.Get<CalendarShares>().ChangeTheirsAsync("Robin", "add", null, null, "X", DateTime.Now, null, null, null, ct)).Text, StringComparison.OrdinalIgnoreCase);

        // ---- details, and one of them kept from Jordan
        var ring = robin.Picture.Records(RecordKinds.Event, mine).Single(r => (string?)r.Content!["title"] == "Ring fitting").Id.ToString();
        var hides = robin.Get<Hides>();
        Assert.Equal(new HousePerson("", "Jordan").Id, Assert.Single(hides.Of(ring)!.Others).Id);
        Assert.Null((await hides.AskAsync(ring, new HideAsk([""]), ct)).Error);
        Assert.Null((await Share("details")).Error);
        await Until(() => Seen().SequenceEqual(["Dentist", "Choir"]), ct);
        Assert.Equal("12 Elm St", (string?)Theirs().Single(r => (string?)r.Content!["title"] == "Dentist").Content!["location"]);
        Assert.True(hides.Of(ring)!.Mine);
        Assert.StartsWith("Hidden from", shares.Seen()(ring));
        Assert.StartsWith("Shared with", shares.Seen()(robin.Picture.Records(RecordKinds.Event, mine).Single(r => (string?)r.Content!["title"] == "Choir").Id.ToString()));
        using (var db = EngineDb.Open(household.Get<DeltaOptions>()))
        {
            Assert.DoesNotContain("Ring", string.Join("|", db.SharedCalendarEvents.AsNoTracking().Select(e => e.Title)));
        }

        // Only looking: the house refuses a change, whoever asks it.
        var key = new JsonObject { ["person"] = "robin", ["calendar"] = "x", ["do"] = "remove", ["key"] = "y" };
        Assert.Equal(400, (await jordan.Forward.SendAsync("household", "POST", "/api/shared-calendars/ask", key, ct)).Status);
        Assert.Equal(400, (await robin.Forward.SendAsync("household", "POST", "/api/shared-calendars/ask", key.DeepClone(), ct)).Status);
        // Its owner says who may change it, not what they may do with the house's own.
        Assert.Null(household.Instance.Settings.AccessOf("robin").RefusesPage("POST", "/api/shared-calendars/ask"));

        // ---- it follows: one goes, another moves; while the calendar can't be read it stays as it was
        google.Down = true;
        robins.Poke();
        await Task.Delay(1000, ct);
        await shares.PassAsync(ct, force: true);
        Assert.Equal(["Dentist", "Choir"], Seen());
        google.Down = false;
        lock (google.Events)
        {
            google.Events.RemoveAll(e => (string?)e["id"] == "e1");
        }
        robins.Poke();
        await Until(() => robin.Picture.Records(RecordKinds.Event, mine).Count(r => !r.Deleted) == 2, ct);
        await shares.PassAsync(ct, force: true);
        await Until(() => Seen().SequenceEqual(["Choir"]), ct);

        // ---- and changes: Robin's Delta makes them, in Robin's calendar
        Assert.Null((await Share("change")).Error);
        var asking = jordan.Get<CalendarShares>();
        await Until(() => asking.MayChangeTheirs && Theirs().Any(r => r.Content!["key"] is not null), ct);
        using var listening = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var listener = Task.Run(async () =>
        {
            while (!listening.IsCancellationRequested)
            {
                await shares.ChangesAsync(ct);
                await Task.Delay(100, CancellationToken.None);
            }
        }, ct);
        var at = DateTime.Today.AddDays(6).AddHours(19);
        var added = await asking.ChangeTheirsAsync("Robin's calendar", "add", null, null, "Dinner at Kai's", at, null, "4 Oak Ave", null, ct);
        Assert.True(added.Done, added.Text);
        JsonObject Event(string title)
        {
            lock (google.Events)
            {
                return (JsonObject)google.Events.Single(e => (string?)e["summary"] == title).DeepClone();
            }
        }
        Assert.Contains("through Delta", (string?)Event("Dinner at Kai's")["description"]);
        var was = DateTimeOffset.Parse((string)Event("Choir")["start"]!["dateTime"]!);
        var moved = await asking.ChangeTheirsAsync("Robin", "change", "choir", null, "Choir practice", at.AddDays(1), null, null, null, ct);
        Assert.True(moved.Done, moved.Text);
        var choir = Event("Choir practice");
        var (from, to) = (DateTimeOffset.Parse((string)choir["start"]!["dateTime"]!), DateTimeOffset.Parse((string)choir["end"]!["dateTime"]!));
        Assert.NotEqual(was, from);
        Assert.Equal(TimeSpan.FromMinutes(90), to - from);  // as long as it was
        await Until(() => robin.Picture.Records(RecordKinds.Event, mine).Any(r => !r.Deleted && (string?)r.Content!["title"] == "Choir practice"), ct);
        await shares.PassAsync(ct, force: true);
        await Until(() => Seen().Contains("Choir practice"), ct);
        Assert.False((await asking.ChangeTheirsAsync("Robin", "remove", "ring", null, null, null, null, null, null, ct)).Done);  // hidden: Jordan's Delta doesn't know it
        // In chat: offered to whoever may change one, and not to its owner.
        var chat = jordan.Get<DeltaTools>();
        Assert.True(Offered(chat));
        Assert.False(Offered(robin.Get<DeltaTools>()));
        Assert.StartsWith("Failed", await chat.RunAsync(DeltaTools.TheirCalendarTool, Input(new { name = "Robin", action = "add", title = "Walk" }), ct));
        Assert.Equal("Removed it from Robin's calendar.", await chat.RunAsync(DeltaTools.TheirCalendarTool, Input(new { name = "Robin", action = "remove", @event = "choir practice" }), ct));
        lock (google.Events)
        {
            Assert.Equal(["Dinner at Kai's", "Ring fitting"], google.Events.Select(e => (string?)e["summary"]).Order());
        }
        using (var db = DeltaDb.Open(robin.Options))
        {
            Assert.Equal(3, db.CalendarChanges.Count());
        }

        // ---- taken back in Robin's Delta counts, whatever the house still says
        listening.Cancel();
        await listener;
        using (var db = DeltaDb.Open(robin.Options))
        {
            db.CalendarShares.ExecuteUpdate(s => s.SetProperty(x => x.Level, "details"));
        }
        var late = asking.ChangeTheirsAsync("Robin", "add", null, null, "Too late", at, null, null, null, ct);
        while (!late.IsCompleted)
        {
            await shares.ChangesAsync(ct);
            await Task.Delay(100, ct);
        }
        Assert.Contains("isn't shared with you to change any more", (await late).Text);

        // ---- and all of it goes when it's stopped
        Assert.Null((await Share(null)).Error);
        await Until(() => Theirs().Count == 0 && jordan.Get<Others>().SharedNames().Count == 0, ct);
        using var gone = EngineDb.Open(household.Get<DeltaOptions>());
        Assert.Equal((0, 0), (gone.SharedCalendars.Count(), gone.SharedCalendarEvents.Count()));
    }

    private static bool Offered(DeltaTools tools) => tools.Definitions.Any(t => t.TryPickTool(out var tool) && tool.Name == DeltaTools.TheirCalendarTool);

    private static HandedEvent At(string? title, int hour, int hours = 1, string? key = null, List<string>? without = null) =>
        new(key, title, null, Noon(hour), Noon(hour + hours), false, without);

    private static DateTimeOffset Noon(int hour) => new(DateTime.SpecifyKind(DateTime.Today.AddDays(2).AddHours(hour), DateTimeKind.Local));

    private HouseCalendars SomeonesCalendars(DeltaOptions options, TimeSpan? reach = null) =>
        new(options, () => ["robin", "sam"], p => p switch { "" => "Jordan", "robin" => "Robin", "sam" => "Sam", _ => null }) { Reach = reach ?? TimeSpan.FromMilliseconds(300) };

    [Fact]
    public void EachPersonSeesWhatTheyWereGivenOfItAndTheHouseItselfOnlyWhatAllDo()
    {
        var options = new DeltaOptions { DataDirectory = _dir, Engine = true, You = new() { TimeZone = TimeZoneInfo.Local.Id } };
        var house = SomeonesCalendars(options);
        Assert.Null(house.Take("robin", new SharedCalendarsRequest([
            new("c1", "Mine", new() { [""] = "details", ["sam"] = "busy", ["robin"] = "change" }, true, [At("Dentist", 9), At("Gift for Sam", 11, without: ["sam"])]),
            new("c2", "Work", new() { ["sam"] = "busy" }, false, [At(null, 9, 2), At(null, 14)]),
        ])));
        List<string> Sees(string? who) => [.. house.For(who, DateTime.Today, DateTime.Today.AddDays(9)).SelectMany(c => c.Events)
            .Select(e => $"{e.Event.Title} {e.Event.Start.Hour}-{e.Event.End.Hour}")];
        Assert.Equal(["Dentist 9-10", "Gift for Sam 11-12"], Sees(""));
        Assert.Equal(["Busy 9-11", "Busy 14-15"], Sees("sam"));  // two at once are one, and nothing of the one that's hidden
        Assert.Empty(Sees("robin"));
        Assert.Equal(["Busy 9-10"], Sees(null));  // the first calendar only, as Sam has it; and nothing Sam doesn't see
        Assert.Equal(["Robin"], house.Names("sam"));

        // What someone new at home sees is nothing, until they're given it.
        Assert.Empty(house.For("tam", DateTime.Today, DateTime.Today.AddDays(9)));
        house.Keep(["sam"]);
        Assert.Empty(Sees(""));
    }

    [Fact]
    public void AnAllDayEventIsTheSameDayWhereverTheHouseIs()
    {
        var options = new DeltaOptions { DataDirectory = _dir, Engine = true, You = new() { TimeZone = "Pacific/Auckland" } };
        var house = SomeonesCalendars(options);
        var day = DateTime.SpecifyKind(DateTime.Today.AddDays(2), DateTimeKind.Unspecified);
        house.Take("robin", new SharedCalendarsRequest([new("c1", "Mine", new() { [""] = "details" }, true,
            [new(null, "Away", null, new DateTimeOffset(day, TimeSpan.FromHours(-7)), new DateTimeOffset(day.AddDays(1), TimeSpan.FromHours(-7)), true)])]));
        Assert.Equal(day, Assert.Single(house.EventsOf("", "Robin", DateTime.Today, DateTime.Today.AddDays(9))).Start);
    }

    [Fact]
    public async Task AChangeNobodyTakesIsNeverMadeLater()
    {
        var options = new DeltaOptions { DataDirectory = _dir, Engine = true };
        var house = SomeonesCalendars(options);
        house.Take("robin", new SharedCalendarsRequest([new("c1", "Mine", new() { [""] = "change", ["sam"] = "details" }, true, [At("Dentist", 9, key: "k1")])]));
        CalendarAskRequest Remove(string? key) => new("robin", "c1", "remove", key);
        Assert.Contains("isn't shared", await house.AskAsync("sam", Remove("k1"), default));
        Assert.Contains("isn't there", await house.AskAsync("", Remove("k2"), default));

        var asked = house.AskAsync("", Remove("k1"), default);
        var id = Assert.Single(house.Asks.Asked("robin"));
        Assert.Null(house.Asks.Start("sam", id));  // not Sam's to take
        Assert.Contains("nothing was changed", await asked);
        Assert.Null(house.Asks.Start("robin", id));

        // Taken, it's made once, and whoever asked hears how it went.
        asked = house.AskAsync("", Remove("k1"), default);
        id = Assert.Single(house.Asks.Asked("robin"));
        Assert.Equal("Jordan", house.Asks.Start("robin", id)!.ByName);
        Assert.Null(house.Asks.Start("robin", id));
        Assert.True(house.Asks.Answer("robin", id, "No."));
        Assert.Equal("No.", await asked);
    }

    [Fact]
    public async Task HomeAssistantOnlyAddsAndAnIcalAddressIsReadOnly()
    {
        var options = new DeltaOptions { DataDirectory = _dir, Engine = true, HomeAssistantUrl = "http://ha.test", Calendars = ["calendar.robin", "ical:club"] };
        File.WriteAllText(options.DataPath("ha-token.txt"), "stand-in");
        var calls = new List<string>();
        var ha = new HomeAssistant(new HttpClient(new Answers(r =>
        {
            calls.Add($"{r.Method} {r.RequestUri!.AbsolutePath}");
            return """{ "attributes": { "friendly_name": "Robin's" } }""";
        })) { BaseAddress = new Uri("http://ha.test/") }, options, new Secrets(options));
        var source = new CalendarSource(options, ha, new GoogleCalendar(options), new ServiceCollection().BuildServiceProvider());
        var list = await source.ListAsync(default);
        Assert.Equal([("calendar.robin", true, false), ("ical:club", false, false)], list.Select(c => (c.Id, c.Adds, c.Edits)));
        CalendarChange Do(string calendar, string what) => new(calendar, what, "e1", "Dinner", Noon(18), null, null, "Jordan");
        Assert.Null(await source.ChangeAsync(Do("calendar.robin", "add"), default));
        Assert.Contains(calls, c => c == "POST /api/services/calendar/create_event");
        Assert.Contains("not moved or removed", await source.ChangeAsync(Do("calendar.robin", "remove"), default));
        Assert.Contains("only be read", await source.ChangeAsync(Do("ical:club", "add"), default));
        Assert.Contains("only be read", await source.ChangeAsync(Do("calendar.other", "add"), default));
    }

    private sealed class Answers(Func<HttpRequestMessage, string> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(answer(request), Encoding.UTF8, "application/json") });
    }
}
