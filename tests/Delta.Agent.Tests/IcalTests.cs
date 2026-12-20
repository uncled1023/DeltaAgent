using System.Net;
using System.Text.Json.Nodes;
using Delta.Agent;
using Delta.Workspaces.Spoke;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Delta.Agent.Tests;

/// <summary>A calendar read from its secret iCal address (docs/workspaces.md, "The work sources"), and set up from a device.</summary>
public sealed class IcalTests : IDisposable
{
    private static readonly TimeZoneInfo Denver = TimeZoneInfo.FindSystemTimeZoneById("America/Denver");

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "delta-ical-" + Guid.NewGuid().ToString("N"));

    public IcalTests()
    {
        Directory.CreateDirectory(_dir);
        IcalFeeds.Clear();
    }

    public void Dispose()
    {
        IcalFeeds.Clear();
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_dir, true);
        }
        catch (IOException)
        {
        }
    }

    private const string Feed = """
        BEGIN:VCALENDAR
        PRODID:-//Google Inc//Google Calendar 70.9054//EN
        VERSION:2.0
        X-WR-CALNAME:jordan@work.test
        BEGIN:VTIMEZONE
        TZID:America/Denver
        END:VTIMEZONE
        BEGIN:VEVENT
        UID:standup@test
        DTSTART;TZID=America/Denver:20270301T090000
        DTEND;TZID=America/Denver:20270301T093000
        RRULE:FREQ=WEEKLY;WKST=SU;COUNT=8;BYDAY=MO,WE
        EXDATE;TZID=America/Denver:20270303T090000
        SUMMARY:Standup
        BEGIN:VALARM
        ACTION:DISPLAY
        DESCRIPTION:Not this
        END:VALARM
        END:VEVENT
        BEGIN:VEVENT
        UID:standup@test
        RECURRENCE-ID;TZID=America/Denver:20270308T090000
        DTSTART;TZID=America/Denver:20270308T100000
        DTEND;TZID=America/Denver:20270308T103000
        SUMMARY:Standup (moved)
        END:VEVENT
        BEGIN:VEVENT
        UID:standup@test
        RECURRENCE-ID;TZID=America/Denver:20270310T090000
        DTSTART;TZID=America/Denver:20270310T090000
        STATUS:CANCELLED
        SUMMARY:Standup
        END:VEVENT
        BEGIN:VEVENT
        UID:review@test
        DTSTART;TZID=America/New_York:20270302T110000
        DTEND;TZID=America/New_York:20270302T120000
        SUMMARY:Design review
        LOCATION:Room 4\, east wing
        DESCRIPTION:Agenda:\nfirst the API\, then the
          rollout
        END:VEVENT
        BEGIN:VEVENT
        UID:declined@test
        DTSTART:20270302T200000Z
        DTEND:20270302T210000Z
        SUMMARY:Optional all-hands
        ATTENDEE;CN=Jordan;PARTSTAT=DECLINED:mailto:jordan@work.test
        ATTENDEE;CN=Pat;PARTSTAT=ACCEPTED:mailto:pat@work.test
        END:VEVENT
        BEGIN:VEVENT
        UID:offsite@test
        DTSTART;VALUE=DATE:20270305
        DTEND;VALUE=DATE:20270308
        SUMMARY:Offsite
        END:VEVENT
        BEGIN:VEVENT
        UID:demo@test
        DTSTART:20270129T150000Z
        DURATION:PT1H
        RRULE:FREQ=MONTHLY;BYDAY=-1FR
        SUMMARY:Sprint demo
        END:VEVENT
        BEGIN:VEVENT
        UID:oncall@test
        DTSTART;TZID=America/Denver:20270101T080000
        DTEND;TZID=America/Denver:20270101T090000
        RRULE:FREQ=MONTHLY;BYMONTHDAY=31
        SUMMARY:Month-end close
        END:VEVENT
        BEGIN:VEVENT
        UID:sprint@test
        DTSTART;TZID=America/Denver:20270301T130000
        DTEND;TZID=America/Denver:20270301T133000
        RRULE:FREQ=DAILY;UNTIL=20270303T235959Z
        SUMMARY:Planning
        END:VEVENT
        END:VCALENDAR
        """;

    private static List<CalendarEvent> Read(DateTime from, DateTime to) =>
        IcalCalendar.Parse(Feed.Replace("\n", "\r\n")).Events(from, to, Denver, "ical:work");

    [Fact]
    public void RepeatingEventsKeepTheirClockAcrossAChangeWithTheirExceptions()
    {
        var events = Read(new DateTime(2027, 3, 1), new DateTime(2027, 3, 20)).Where(e => e.Title.StartsWith("Standup")).ToList();
        // Mon/Wed at 9:00 Denver, 8 of them from Mar 1: the 3rd left out, the 8th moved to 10:00, the 10th cancelled; the clocks
        // change on the 14th and it's still 9:00.
        Assert.Equal([
            (new DateTime(2027, 3, 1, 9, 0, 0), "Standup"),
            (new DateTime(2027, 3, 8, 10, 0, 0), "Standup (moved)"),
            (new DateTime(2027, 3, 15, 9, 0, 0), "Standup"),
            (new DateTime(2027, 3, 17, 9, 0, 0), "Standup"),
        ], events.Select(e => (e.Start, e.Title)));
        Assert.All(events, e => Assert.Equal("ical:work", e.Calendar));
        Assert.Equal(new DateTime(2027, 3, 15, 9, 30, 0), events[2].End);
        Assert.Equal(new DateTime(2027, 3, 24, 9, 0, 0), Read(new DateTime(2027, 3, 1), new DateTime(2027, 4, 30)).Last(e => e.Title == "Standup").Start);
    }

    [Fact]
    public void OneOffsAllDayDeclinedAndTextAreReadAsTheCalendarMeansThem()
    {
        var events = Read(new DateTime(2027, 3, 2), new DateTime(2027, 3, 8));
        var review = Assert.Single(events, e => e.Title == "Design review");
        Assert.Equal(new DateTime(2027, 3, 2, 9, 0, 0), review.Start);  // 11:00 in New York
        Assert.Equal("Room 4, east wing", review.Location);
        Assert.Equal("Agenda:\nfirst the API, then the rollout", review.Description);
        Assert.DoesNotContain(events, e => e.Title == "Optional all-hands");  // the calendar's owner declined it

        var offsite = Assert.Single(events, e => e.Title == "Offsite");
        Assert.True(offsite.AllDay);
        Assert.Equal((new DateTime(2027, 3, 5), new DateTime(2027, 3, 8)), (offsite.Start, offsite.End));
        // Still there on its last day, from a window that starts then.
        Assert.Single(Read(new DateTime(2027, 3, 7, 12, 0, 0), new DateTime(2027, 3, 9)), e => e.Title == "Offsite");

        Assert.Equal([new DateTime(2027, 3, 1, 13, 0, 0), new DateTime(2027, 3, 2, 13, 0, 0), new DateTime(2027, 3, 3, 13, 0, 0)],
            Read(new DateTime(2027, 2, 1), new DateTime(2027, 4, 1)).Where(e => e.Title == "Planning").Select(e => e.Start));
    }

    [Fact]
    public void MonthlyRulesPickTheRightDays()
    {
        var events = Read(new DateTime(2027, 1, 1), new DateTime(2027, 8, 1));
        // The last Friday, at 15:00 UTC: 8:00 in winter, 9:00 in summer.
        Assert.Equal([
            new DateTime(2027, 1, 29, 8, 0, 0), new DateTime(2027, 2, 26, 8, 0, 0), new DateTime(2027, 3, 26, 9, 0, 0),
            new DateTime(2027, 4, 30, 9, 0, 0), new DateTime(2027, 5, 28, 9, 0, 0), new DateTime(2027, 6, 25, 9, 0, 0),
            new DateTime(2027, 7, 30, 9, 0, 0),
        ], events.Where(e => e.Title == "Sprint demo").Select(e => e.Start));
        Assert.All(events.Where(e => e.Title == "Sprint demo"), e => Assert.Equal(TimeSpan.FromHours(1), e.End - e.Start));
        // The 31st: only the months that have one.
        Assert.Equal([1, 3, 5, 7], events.Where(e => e.Title == "Month-end close").Select(e => e.Start.Month));
    }

    [Fact]
    public void WhatIsntACalendarIsSaidSo()
    {
        Assert.Throws<FormatException>(() => IcalCalendar.Parse("<html>Sign in</html>"));
        Assert.Null(IcalFeeds.Address("http://calendar.test/private/basic.ics"));  // never in the clear
        Assert.Equal("https://calendar.test/x.ics", IcalFeeds.Address("webcal://calendar.test/x.ics")?.ToString());
        Assert.Equal(TimeSpan.FromMinutes(90), IcalCalendar.Duration("PT1H30M"));
        Assert.Equal(TimeSpan.FromDays(15), IcalCalendar.Duration("P2W1D"));
        var parsed = IcalCalendar.Parse(Feed);
        Assert.Equal(("jordan@work.test", 7), (parsed.Name, parsed.Count));
    }

    [Fact]
    public async Task AWorkspaceSetsItUpFromADeviceAndItsEngineReadsIt()
    {
        const string address = "https://calendar.google.test/calendar/ical/jordan%40work.test/private-5ecret/basic.ics";
        var calendar = new Calendar(address);
        var instance = new WorkspaceInstance("work", Path.Combine(_dir, "work"), machineScope: false);
        var secrets = new WorkspaceSecrets(instance);
        var setup = new WorkspaceSetup(instance, secrets, () => "running", calendar);
        async Task<JsonObject> Run(JsonObject request) => (await setup.RunAsync(request, CancellationToken.None)).Reply;

        Assert.Contains("isn't an iCal address", (string?)(await Run(new JsonObject { ["op"] = "ical-save", ["url"] = "http://calendar.google.test/basic.ics" }))["error"]);
        var wrong = await Run(new JsonObject { ["op"] = "ical-save", ["url"] = address.Replace("5ecret", "old") });
        Assert.Contains("reset or isn't allowed", (string?)wrong["error"]);
        Assert.DoesNotContain("old", (string?)wrong["error"]);  // the address is a secret: never said back
        Assert.Empty(instance.Config.Connectors.Ical);

        var saved = await setup.RunAsync(new JsonObject { ["op"] = "ical-save", ["url"] = address }, CancellationToken.None);
        Assert.True(saved.Restart);
        Assert.Equal(("work", "jordan@work.test", 7), ((string?)saved.Reply["found"]!["name"], (string?)saved.Reply["found"]!["calendar"], (int)saved.Reply["found"]!["events"]!));
        Assert.Equal([("work", "mine")], ((JsonArray)saved.Reply["ical"]!).Select(i => ((string)i!["name"]!, (string)i["whose"]!)));
        Assert.DoesNotContain("5ecret", saved.Reply.ToJsonString());
        Assert.Equal(address, secrets.Get("ical-work"));

        // Its engine reads it as the user's own calendar, through the secret.
        var options = WorkspaceEngine.Options(instance, secrets);
        options.You = options.You with { TimeZone = "America/Denver" };
        Assert.Contains("ical:work", options.Calendars);
        IcalFeeds.Clear();
        var reader = new CalendarReader(null!, options, http: new HttpClient(calendar));
        var events = await reader.EventsAsync(new DateTime(2027, 3, 2), new DateTime(2027, 3, 3), CancellationToken.None);
        Assert.Equal(["Design review", "Planning"], events.Select(e => e.Title));

        // Someone else's: shared, never the user's plans; its whose changes without the address again.
        await Run(new JsonObject { ["op"] = "ical-save", ["name"] = "work", ["whose"] = "Pat" });
        options = WorkspaceEngine.Options(instance, secrets);
        Assert.DoesNotContain("ical:work", options.Calendars);
        Assert.Equal(["ical:work"], options.SharedCalendars["Pat"]);

        await Run(new JsonObject { ["op"] = "ical-remove", ["name"] = "work" });
        Assert.Empty(instance.Config.Connectors.Ical);
        Assert.Null(secrets.Get("ical-work"));
    }

    /// <summary>A calendar server that gives the feed at one secret address only.</summary>
    private sealed class Calendar(string address) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(request.RequestUri?.ToString() == address
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Feed, System.Text.Encoding.UTF8, "text/calendar") }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
    }
}
