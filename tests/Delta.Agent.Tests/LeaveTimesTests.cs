using System.Globalization;
using Xunit;

namespace Delta.Agent.Tests;

/// <summary>"Leave by …" (<see cref="Proactive"/>): whether it's the drive or the walk.</summary>
public sealed class LeaveTimesTests
{
    private static readonly DateTimeOffset ArriveBy = new(2026, 11, 14, 19, 0, 0, TimeSpan.FromHours(-7));

    private static string Clock(DateTimeOffset t) => t.ToString("h:mm tt", CultureInfo.InvariantCulture);

    [Fact]
    public void NearAPlaceItsStillTheDriveWithTheWalkAsTheOtherWay()
    {
        var way = Proactive.WayThere(ArriveBy, 18, new LiveDrive(6, 1.6, true), Clock);
        Assert.Equal((ArriveBy.AddMinutes(-6), "6 min drive with traffic (1 mi), or 18 min on foot if you leave by 6:42 PM"), way);
    }

    [Fact]
    public void AShortWalkIsAWalkAndFarAwayIsOnlyTheDrive()
    {
        Assert.Equal((ArriveBy.AddMinutes(-10), "10 min walk"), Proactive.WayThere(ArriveBy, 10, new LiveDrive(3, 0.8, true), Clock));
        Assert.Equal((ArriveBy.AddMinutes(-75), "1 h 15 min drive (31.1 mi)"), Proactive.WayThere(ArriveBy, null, new LiveDrive(75, 50, false), Clock));
    }

    [Fact]
    public void WithNoDriveTheWalkIsTheWayAndWithNeitherThereIsNone()
    {
        Assert.Equal((ArriveBy.AddMinutes(-18), "18 min walk"), Proactive.WayThere(ArriveBy, 18, null, Clock));
        Assert.Null(Proactive.WayThere(ArriveBy, null, null, Clock));
    }
}
