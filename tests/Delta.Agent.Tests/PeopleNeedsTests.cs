using Xunit;
using Delta.Agent;

namespace Delta.Agent.Tests;

/// <summary>What someone usually needs from the user: when it comes, and the heads-up before it does.</summary>
public class PeopleNeedsTests
{
    private static CalendarEvent E(string title, DateTime start) => new(title, start, start.AddHours(1), false, "", "");

    private static readonly CalendarEvent[] PlanningMeetings =
        [.. Enumerable.Range(0, 6).Select(i => E("Planning Meeting", new DateTime(2026, 6, 30, 18, 30, 0).AddDays(28 * i)))];

    [Fact]
    public void AskedDaysBeforeARecurringMeetingIsTiedToIt()
    {
        // Two days before four of the six planning meetings.
        DateTime[] asked = [new(2026, 6, 28), new(2026, 7, 26), new(2026, 8, 23), new(2026, 10, 18)];

        var (before, lead, every) = People.Timing(asked, PlanningMeetings);

        Assert.Equal("Planning Meeting", before);
        Assert.Equal(2, lead);
        Assert.Null(every);
    }

    [Fact]
    public void AskedOnARhythmWithoutAMeetingIsHowOften()
    {
        DateTime[] asked = [new(2026, 5, 1), new(2026, 6, 2), new(2026, 7, 1), new(2026, 7, 30), new(2026, 9, 1)];

        var (before, _, every) = People.Timing(asked, PlanningMeetings);

        Assert.Null(before);  // these fall weeks from the meetings, not before them
        Assert.InRange(every!.Value, 29, 32);
        Assert.Contains("about every month", new PersonNeed(1, "Wes Sutton", "the committee write-up", 5, DateTimeOffset.Now, null, null, every, [], PersonNeedStatus.Kept,
            DateTimeOffset.Now).Text);
    }

    [Fact]
    public void AsksScatteredBeforeAMonthlyMeetingAreNotTiedToIt()
    {
        // 13, 7 and 0 days before: any date is within 3 weeks of a monthly meeting.
        DateTime[] asked = [new(2026, 6, 17), new(2026, 9, 1), new(2026, 9, 8)];
        CalendarEvent[] meetings = [E("Planning Meeting", new DateTime(2026, 6, 30)), E("Planning Meeting", new DateTime(2026, 7, 28)),
            E("Planning Meeting", new DateTime(2026, 8, 25)), E("Planning Meeting", new DateTime(2026, 9, 8))];

        Assert.Null(People.Timing(asked, meetings).Before);
    }

    [Fact]
    public void AsksBunchedBeforeOneDateAreNotTiedToTheSeries()
    {
        // Four asks in one week, all 19 days before the same vet visit.
        DateTime[] asked = [new(2026, 10, 27), new(2026, 10, 28), new(2026, 10, 29), new(2026, 10, 30)];
        CalendarEvent[] vet = [E("Biscuit vet", new DateTime(2026, 9, 1)), E("Biscuit vet", new DateTime(2026, 10, 1)),
            E("Biscuit vet", new DateTime(2026, 11, 17)), E("Biscuit vet", new DateTime(2026, 11, 18))];

        Assert.Null(People.Timing(asked, vet).Before);
    }

    [Fact]
    public void ScatteredAsksHaveNoTiming()
    {
        DateTime[] asked = [new(2026, 5, 1), new(2026, 5, 9), new(2026, 8, 20)];

        Assert.Equal((null, null, null), People.Timing(asked, []));
    }

    [Fact]
    public void AHeadsUpComesBeforeTheMeetingUnlessTheyAlreadyAsked()
    {
        var now = new DateTimeOffset(2026, 12, 26, 9, 0, 0, TimeSpan.FromHours(-7));
        var need = new PersonNeed(4, "Ray Mercer", "the budget numbers", 4, now.AddDays(-30), "Planning Meeting", 2, null, [], PersonNeedStatus.Kept, now);
        CalendarEvent[] ahead = [E("Planning Meeting", new DateTime(2026, 12, 29, 19, 0, 0))];

        var insight = Assert.Single(Watchtower.NeedsAhead([need], ahead, [], now));
        Assert.Equal("Ray usually needs the budget numbers before Planning Meeting", insight.Title);
        Assert.Equal(InsightKind.TheirNeed, insight.Kind);
        Assert.StartsWith("Ray Mercer has asked for it 4 times, about 2 days before. Planning Meeting is Tue Dec 29 7:00 PM.", insight.Detail);

        // Too early: more than lead + 2 days out.
        Assert.Empty(Watchtower.NeedsAhead([need], ahead, [], now.AddDays(-3)));
        // He already asked: the open loop is the reminder.
        var asked = new Loop(9, Loops.Mine, LoopSource.Email, "hgc", "Ray Mercer", "Send the budget numbers", null, now.AddDays(-1), LoopStatus.Open, null, "Budget");
        Assert.Empty(Watchtower.NeedsAhead([need], ahead, [asked], now));
    }

    [Fact]
    public void AnotherWorkspacesNeedIsRaisedHereOnlyBeforeAMeetingOnSomeoneElsesCalendar()
    {
        var now = new DateTimeOffset(2026, 12, 26, 9, 0, 0, TimeSpan.FromHours(-7));
        var need = new PersonNeed(4, "Ray Mercer", "the budget numbers", 4, now.AddDays(-30), "Planning Meeting", 2, null, [], PersonNeedStatus.Kept, now);
        var rhythm = new PersonNeed(5, "Ray Mercer", "the minutes", 4, now.AddDays(-14), null, null, 14, [], PersonNeedStatus.Kept, now);
        var onMine = E("Planning Meeting", new DateTime(2026, 12, 29, 19, 0, 0));
        var onTheirs = onMine with { Calendar = "workspace:hgc" };

        var insight = Assert.Single(Watchtower.NeedsAhead([("hgc", need), ("hgc", rhythm)], [onMine], [], now));
        Assert.Equal("their-need:hgc-4:20261229", insight.Key);  // never the same key as Delta's own need 4
        // HGC's own checks raise it before its own meeting, and on its rhythm.
        Assert.Empty(Watchtower.NeedsAhead([("hgc", need), ("hgc", rhythm)], [onTheirs], [], now));
    }

    [Fact]
    public void ARhythmicNeedComesUpAroundItsDay()
    {
        var now = new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.FromHours(-7));
        var need = new PersonNeed(5, "Wes Sutton", "the committee write-up", 5, now.AddDays(-29), null, null, 30, [], PersonNeedStatus.Kept, now);

        Assert.Equal("Wes usually needs the committee write-up about now", Assert.Single(Watchtower.NeedsAhead([need], [], [], now)).Title);
        Assert.Empty(Watchtower.NeedsAhead([need], [], [], now.AddDays(-10)));
    }
}
