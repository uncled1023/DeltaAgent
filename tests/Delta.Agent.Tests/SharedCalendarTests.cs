using Xunit;
using Delta.Agent;

namespace Delta.Agent.Tests;

/// <summary>The user's two calendars read as one, and Robin's kept as hers.</summary>
public class SharedCalendarTests
{
    private static CalendarEvent E(string title, DateTime start, double hours = 1, string location = "") =>
        new(title, start, start.AddHours(hours), false, location, "");

    private static CalendarEvent AllDay(string title, DateTime day, int days = 1) => new(title, day, day.AddDays(days), true, "", "");

    [Fact]
    public void AnInviteOnBothCalendarsCountsOnce()
    {
        var at = new DateTime(2026, 12, 29, 19, 0, 0);
        var list = CalendarReader.Distinct([E("Planning Meeting", at), E("Planning meeting", at, location: "Zoom"), E("Planning Meeting", at.AddDays(7))]);

        Assert.Equal(2, list.Count);
        Assert.Equal("Zoom", list[0].Location);
    }

    [Fact]
    public void FreeEveningsCountTimedPlansNotAllDayReminders()
    {
        var mine = new[] { E("Planting Committee", new DateTime(2026, 12, 8, 18, 0, 0), 1.5), E("Lunch", new DateTime(2026, 12, 9, 12, 0, 0)) };
        var theirs = new[]
        {
            E("Choir practice", new DateTime(2026, 12, 9, 18, 0, 0), 3),
            E("Ends just as the evening starts", new DateTime(2026, 12, 10, 16, 0, 0), 1.1),
            AllDay("Garden show", new DateTime(2026, 12, 10)),
        };

        var slots = CalendarReader.Slots(mine, theirs, new DateOnly(2026, 12, 8), 3, new TimeOnly(17, 0), new TimeOnly(22, 0));

        Assert.Equal(["Planting Committee 6:00 PM-7:30 PM"], slots[0].Mine);
        Assert.Empty(slots[0].Theirs);
        Assert.Empty(slots[1].Mine);  // lunch isn't in the evening
        Assert.Equal(["Choir practice 6:00 PM-9:00 PM"], slots[1].Theirs);
        Assert.True(slots[2].BothFree);  // 6 minutes into the evening isn't busy
        Assert.Equal(["Garden show"], slots[2].AllDay);
    }

    [Fact]
    public void APlanWithRobinThatClashesWithHerCalendarIsRaised()
    {
        var now = new DateTimeOffset(2026, 11, 27, 9, 0, 0, TimeSpan.FromHours(-7));
        var dinner = E("Dinner with Robin", new DateTime(2026, 12, 3, 18, 0, 0), 2);
        var mine = new[] { dinner, E("Board meeting", new DateTime(2026, 12, 1, 19, 0, 0)), E("Movie with Robin", new DateTime(2026, 12, 4, 19, 0, 0), 2) };
        var theirs = new Dictionary<string, List<CalendarEvent>>
        {
            ["Robin"] = [E("Study group", new DateTime(2026, 12, 3, 19, 0, 0), 2), E("Movie with Robin", new DateTime(2026, 12, 4, 19, 0, 0), 2),
                E("Board meeting", new DateTime(2026, 12, 1, 19, 0, 0))],
        };

        var found = Watchtower.TheirClashes(mine, e => e.Title.Contains("Robin") ? [("Robin", false)] : [], theirs, now);

        var clash = Assert.Single(found);  // the movie is the same event on both; the board meeting doesn't name her
        Assert.Equal(InsightKind.TheirClash, clash.Kind);
        Assert.Equal("Robin has something else during Dinner with Robin", clash.Title);
        Assert.Contains("Study group (7:00 PM-9:00 PM)", clash.Detail);
    }

    [Fact]
    public void HgcMeetingsAreSeenAgainstTheCouncilsCalendar()
    {
        // As the calendars have it: the council's are all-day items, its "HGC" on the board meeting's day.
        var now = new DateTimeOffset(2026, 11, 27, 9, 0, 0, TimeSpan.FromHours(-7));
        const string hgc = "calendar.jordan_hillsidegardens_org";
        var mine = new[]
        {
            E("HGC Board Meeting", new DateTime(2026, 12, 3, 18, 30, 0)) with { Calendar = hgc },
            E("HGC Outreach Meeting", new DateTime(2026, 12, 15, 19, 30, 0)) with { Calendar = hgc },
            E("Planting Committee", new DateTime(2026, 12, 7, 18, 0, 0)) with { Calendar = hgc },
            E("Planetarium show", new DateTime(2026, 12, 15, 19, 0, 0)) with { Calendar = "calendar.jordan_example_com" },
        };
        var theirs = new Dictionary<string, List<CalendarEvent>>
        {
            ["the council"] = [AllDay("HGC", new DateTime(2026, 12, 3)), AllDay("Building Cleanup Day", new DateTime(2026, 12, 15)),
                AllDay("Vacation", new DateTime(2026, 12, 21), 3)],
        };
        var options = new DeltaOptions
        {
            SharedCalendars = new() { ["the council"] = ["calendar.the_council"] },
            SharedCalendarsAgainst = new() { ["the council"] = [hgc] },
        };
        var reader = new CalendarReader(null!, options);

        var found = Watchtower.TheirClashes(mine, e => reader.Against(e).Select(w => (w, true)), theirs, now);

        var clash = Assert.Single(found);  // the council's "HGC" is the board meeting; the planetarium show isn't on the HGC calendar
        Assert.Equal("The council has Building Cleanup Day the day of HGC Outreach Meeting", clash.Title);
        Assert.Equal("HGC Outreach Meeting is Tue Dec 15 7:30 PM, and the council's calendar has Building Cleanup Day (all day) that day.", clash.Detail);
    }

    [Fact]
    public void AnInviteOnBothCalendarsIsOnBoth()
    {
        var at = new DateTime(2026, 12, 29, 19, 0, 0);
        var e = Assert.Single(CalendarReader.Distinct([E("Planning Meeting", at) with { Calendar = "calendar.a" }, E("Planning Meeting", at) with { Calendar = "calendar.b" }]));
        Assert.True(e.On(["calendar.b"]));
        Assert.True(e.On(["calendar.a"]));
    }

    [Fact]
    public void ANameFindsTheCalendarItsSharedUnder()
    {
        var options = new DeltaOptions { SharedCalendars = new() { ["Robin"] = ["calendar.robin"], ["the council"] = ["calendar.council"] } };
        var reader = new CalendarReader(null!, options);

        Assert.Equal("Robin", reader.Whose("robin"));
        Assert.Equal("Robin", reader.Whose("Robin Vale"));
        Assert.Equal("Robin", reader.Whose("Robin's"));
        Assert.Equal("the council", reader.Whose("council"));
        Assert.Equal("the council", reader.Whose("The Council"));
        Assert.Null(reader.Whose("the dentist"));
        Assert.Null(reader.Whose("Ray"));
        Assert.Null(reader.Whose(""));
    }
}
