using Xunit;
using Delta.Agent;

namespace Delta.Tests;

/// <summary>A specialist runs once a day, and more often while its condition (a trip) holds.</summary>
public class SpecialistScheduleTests
{
    private static readonly SpecialistDefinition Travel = SpecialistDefinition.Parse(
        "---\nname: travel\ntime: 06:50\nbusyWhen: trip\nbusyEvery: 3h\nsources: trips\n---\nThe brief.", "travel.md")!;

    private static DateTimeOffset At(int day, int hour, int minute = 0) => new(2027, 1, day, hour, minute, 0, TimeSpan.FromHours(-7));

    [Fact]
    public void TheBusyFieldsAreRead()
    {
        Assert.Equal(("trip", 3.0), (Travel.BusyWhen, Travel.BusyEvery!.Value));
    }

    [Fact]
    public void OnceADayAtItsTimeAndOnlyOnce()
    {
        Assert.True(Specialists.IsDue(Travel, At(12, 7), null, null, _ => false));
        Assert.False(Specialists.IsDue(Travel, At(12, 7), new DateOnly(2027, 1, 12), null, _ => false));  // already ran today
        Assert.False(Specialists.IsDue(Travel, At(12, 6), null, null, _ => false));  // not its time yet
        Assert.False(Specialists.IsDue(Travel, At(12, 11), new DateOnly(2027, 1, 11), null, _ => false));  // 3 hours past it: tomorrow
    }

    [Fact]
    public void DuringATripEveryFewHoursInTheDay()
    {
        var ranAt = At(13, 9);
        Assert.False(Specialists.IsDue(Travel, At(13, 11), new DateOnly(2027, 1, 13), ranAt, _ => true));  // 2 hours since
        Assert.True(Specialists.IsDue(Travel, At(13, 12), new DateOnly(2027, 1, 13), ranAt, _ => true));  // 3 hours since
        Assert.False(Specialists.IsDue(Travel, At(13, 12), new DateOnly(2027, 1, 13), ranAt, _ => false));  // no trip
        Assert.False(Specialists.IsDue(Travel, At(13, 23), new DateOnly(2027, 1, 13), ranAt, _ => true));  // not at night
    }

    [Fact]
    public void TheBuiltInTravelDeskReadsOnlySourcesThatExist()
    {
        var file = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "Delta.Agent", "specialists", "travel.md");
        var d = SpecialistDefinition.Parse(File.ReadAllText(file), file);

        Assert.NotNull(d);
        Assert.Equal((InsightKind.Travel, "trip"), (d.Kind, d.BusyWhen));
        Assert.All(d.Sources, s => Assert.Contains(s, SpecialistSources.Names));
        Assert.Contains(d.BusyWhen, SpecialistSources.Conditions);
    }
}

/// <summary>What changed for a flight, said once, and only when it matters.</summary>
public class FlightChangeTests
{
    private static FlightState S(FlightStage status, string gate = "", string departs = "") =>
        new(status, gate, "", departs, "", "", FlightNews.Email, new DateTimeOffset(2027, 1, 12, 8, 0, 0, TimeSpan.FromHours(-7)));

    [Fact]
    public void AGateTimeOrStatusChangeIsSaid()
    {
        Assert.Equal("gate B12 → C4", FlightStatus.Change(S(FlightStage.OnTime, "B12"), S(FlightStage.OnTime, "C4")));
        Assert.Equal("Delayed, now leaves 9:40 AM", FlightStatus.Change(S(FlightStage.OnTime, "", "9:05 AM"), S(FlightStage.Delayed, "", "9:40 AM")));
        Assert.Null(FlightStatus.Change(S(FlightStage.OnTime, "B12"), S(FlightStage.OnTime, "B12")));  // nothing that matters changed
    }

    [Fact]
    public void TheFirstStatusHeardIsNewsOnlyWhenItIsAlreadyNews()
    {
        Assert.Null(FlightStatus.Change(null, S(FlightStage.OnTime, "B12")));
        Assert.Equal("Cancelled", FlightStatus.Change(null, S(FlightStage.Cancelled)));
        Assert.True(FlightStatus.Landed(S(FlightStage.Landed)));
    }
}
