using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Delta.Agent;
using Delta.Agent.Compartments;
using Delta.Agent.Picture;
using Delta.Workspaces;
using Delta.Workspaces.Spoke;
using Xunit;

namespace Delta.Agent.Tests;

/// <summary>A calendar of the household's given to one person (docs/architecture/household.md, "Giving someone a calendar").</summary>
public sealed class GivenCalendarTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("delta-given").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    /// <summary>Home Assistant with one event on each calendar, named after it.</summary>
    private sealed class House : HttpMessageHandler
    {
        public HashSet<string> Read { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            JsonNode reply;
            if (request.RequestUri!.AbsolutePath.EndsWith("/api/states", StringComparison.Ordinal))
            {
                reply = new JsonArray([.. new[] { "calendar.family", "calendar.robin", "calendar.birthdays" }.Select(id => (JsonNode)new JsonObject
                {
                    ["entity_id"] = id, ["state"] = "off", ["attributes"] = new JsonObject { ["friendly_name"] = id["calendar.".Length..] },
                })]);
            }
            else
            {
                var asked = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!;
                var day = DateTime.Today.AddDays(3).ToString("yyyy-MM-dd");
                var events = new JsonObject();
                foreach (var id in (asked["entity_id"] as JsonArray ?? []).Select(n => (string)n!))
                {
                    Read.Add(id);
                    events[id] = new JsonObject { ["events"] = new JsonArray(new JsonObject
                    {
                        ["summary"] = $"On {id}", ["start"] = $"{day}T18:00:00-07:00", ["end"] = $"{day}T19:00:00-07:00",
                    }) };
                }
                reply = new JsonObject { ["service_response"] = events };
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(reply.ToJsonString(), Encoding.UTF8, "application/json") };
        }
    }

    private (WorkspaceInstance Instance, WorkspaceSecrets Secrets, WorkspaceSetup Setup, House House) Household(string robinsLevel = "see")
    {
        var instance = new WorkspaceInstance("household", Path.Combine(_dir, "household"), machineScope: false);
        TestSettings.Put(instance, new WorkspaceSettings
        {
            Out = "full", Actions = "act",
            Members = new Dictionary<string, IReadOnlyDictionary<string, string>> { ["robin"] = new Dictionary<string, string> { [Areas.Calendars] = robinsLevel } },
        });
        var secrets = new WorkspaceSecrets(instance);
        secrets.Set(WorkspaceSecrets.HomeAssistant, "ha-test");
        instance.Update(c => c with
        {
            Members = [new MemberLink("robin", "Robin", "http://127.0.0.1:1"), new MemberLink("sam", "Sam", "http://127.0.0.1:1")],
            Connectors = c.Connectors with { HomeAssistantUrl = "http://ha.test", Calendars = ["calendar.family", "calendar.robin"], Birthdays = ["calendar.birthdays"] },
        });
        var house = new House();
        return (instance, secrets, new WorkspaceSetup(instance, secrets, () => "running", handler: house), house);
    }

    private static JsonObject Give(params (string Calendar, string? Person, bool Seen)[] give) => new()
    {
        ["op"] = "calendars-give",
        ["give"] = new JsonArray([.. give.Select(g => (JsonNode)new JsonObject { ["calendar"] = g.Calendar, ["person"] = g.Person, ["seen"] = g.Seen })]),
    };

    private static async Task<(List<string> Plans, List<string> Others)> SentToAsync(string person, WorkspaceInstance instance, WorkspaceSecrets secrets, House house)
    {
        var options = WorkspaceEngine.Options(instance, secrets);
        options.Engine = true;
        var calendar = new CalendarReader(new HomeAssistant(new HttpClient(house, disposeHandler: false) { BaseAddress = new Uri("http://ha.test/") }, options, new Secrets(options)), options);
        var (owners, shape) = (new Owners(options), new RecordShape(options));
        var plans = await new EventProjector(options, owners, calendar, shape).ProjectForAsync(person, CancellationToken.None);
        var others = await new SharedEventProjector(options, owners, calendar, shape).ProjectForAsync(person, CancellationToken.None);
        return ([.. plans!.Select(r => (string)r.Content!["title"]!)], [.. others!.Where(r => (string?)r.Structure["kind"] != "birthday")
            .Select(r => $"{(string?)r.Content!["whose"]}: {(string?)r.Content["title"]}")]);
    }

    [Fact]
    public async Task ACalendarGivenToSomeoneIsTheirsAndNobodyElseHasIt()
    {
        var (instance, secrets, setup, house) = Household();
        var saved = await setup.RunAsync(Give(("calendar.robin", "robin", false)), CancellationToken.None);
        Assert.True((bool?)saved.Reply["ok"], (string?)saved.Reply["error"]);
        Assert.True(saved.Restart);

        Assert.Equal(["On calendar.family", "On calendar.robin"], (await SentToAsync("robin", instance, secrets, house)).Plans.Order());
        foreach (var other in new[] { "", "sam" })
        {
            var (plans, others) = await SentToAsync(other, instance, secrets, house);
            Assert.Equal(["On calendar.family"], plans);
            Assert.Empty(others);
        }

        // What the workspace works out for itself never reads it, so nothing it says to the others can tell of it.
        house.Read.Clear();
        var options = WorkspaceEngine.Options(instance, secrets);
        options.Engine = true;
        var reader = new CalendarReader(new HomeAssistant(new HttpClient(house, disposeHandler: false) { BaseAddress = new Uri("http://ha.test/") }, options, new Secrets(options)), options);
        await reader.EventsAsync(DateTime.Today, DateTime.Today.AddDays(9), CancellationToken.None);
        Assert.Equal(["calendar.family"], house.Read);
        Assert.Empty(reader.SharedNames);
    }

    [Fact]
    public async Task OneTheOthersMaySeeIsThatPersonsCalendarToThem()
    {
        var (instance, secrets, setup, house) = Household();
        await setup.RunAsync(Give(("calendar.robin", "robin", true)), CancellationToken.None);

        var (plans, others) = await SentToAsync("", instance, secrets, house);
        Assert.Equal(["On calendar.family"], plans);
        Assert.Contains("Robin: On calendar.robin", others);
        (plans, others) = await SentToAsync("robin", instance, secrets, house);
        Assert.Contains("On calendar.robin", plans);
        Assert.Empty(others);  // not someone else's to them
    }

    [Fact]
    public async Task TakenBackItsWhatItWas()
    {
        var (instance, secrets, setup, house) = Household();
        await setup.RunAsync(Give(("calendar.robin", "robin", false), ("calendar.birthdays", "", false)), CancellationToken.None);
        Assert.Empty(WorkspaceEngine.Options(instance, secrets).BirthdayCalendars);
        await setup.RunAsync(Give(("calendar.robin", null, false), ("calendar.birthdays", null, false)), CancellationToken.None);
        Assert.Equal(["calendar.birthdays"], WorkspaceEngine.Options(instance, secrets).BirthdayCalendars);
        Assert.Equal(["On calendar.family", "On calendar.robin"], (await SentToAsync("", instance, secrets, house)).Plans.Order());
    }

    [Fact]
    public async Task SomeoneWhoLeftTakesNoneAndTheirsDoesntBecomeEveryones()
    {
        var (instance, secrets, setup, house) = Household();
        await setup.RunAsync(Give(("calendar.robin", "robin", true)), CancellationToken.None);
        instance.Update(c => c with { Members = [.. c.Members.Where(m => m.Id != "robin")] });
        var (plans, others) = await SentToAsync("", instance, secrets, house);
        Assert.Equal(["On calendar.family"], plans);
        Assert.Empty(others);
    }

    [Fact]
    public async Task OnlySomeoneHereWhoMaySeeCalendarsIsGivenOne()
    {
        var (instance, _, setup, _) = Household();
        async Task<string?> Refused(string calendar, string? person) =>
            (string?)(await setup.RunAsync(Give(("calendar.family", "robin", true), (calendar, person, false)), CancellationToken.None)).Reply["error"];
        Assert.Contains("Sam may not see calendars", await Refused("calendar.robin", "sam"));
        Assert.Contains("aren't in this workspace", await Refused("calendar.robin", "alex"));
        Assert.Contains("no such calendar", await Refused("calendar.secret", "robin"));
        Assert.Empty(instance.Config.Connectors.Given);  // all or none

        var here = (await setup.RunAsync(new JsonObject { ["op"] = "calendars" }, CancellationToken.None)).Reply;
        Assert.Equal(["family", "robin", "birthdays"], here["calendars"]!.AsArray().Select(c => (string?)c!["name"]));
        Assert.Equal([true, true, false], here["people"]!.AsArray().Select(p => (bool)p!["sees"]!));
    }
}
