using Xunit;
using Delta.Agent;
using Microsoft.Data.Sqlite;

namespace Delta.Agent.Tests;

/// <summary>"When we're near a pharmacy this weekend, remind me…": which stores and when a location reminder fires.</summary>
public sealed class PlaceRemindersTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "delta-place-reminders-" + Guid.NewGuid().ToString("N"));
    private readonly PlaceReminders _reminders;

    private static readonly DateTime Sat = new(2026, 11, 28, 22, 40, 0);
    private static readonly Place Kroger = new(1, "Kroger", PlaceKind.Grocery, 39.8, -89.6, 80);
    private static readonly Place Target = new(2, "Target", PlaceKind.General, 39.8, -89.6, 120);
    private static readonly Place HomeDepot = new(3, "The Home Depot", PlaceKind.Hardware, 39.8, -89.6, 120);
    private static readonly Place Cvs = new(4, "CVS Pharmacy", PlaceKind.Pharmacy, 39.8, -89.6, 60);

    public PlaceRemindersTests()
    {
        Directory.CreateDirectory(_dir);
        _reminders = new PlaceReminders(new DeltaOptions { DataDirectory = _dir, Engine = false });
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

    [Fact]
    public void TomorrowAtAGroceryStoreFiresOnlyTomorrowAndOnlyThere()
    {
        var sun = Sat.Date.AddDays(1);
        var sunday = new WallTime(DateOnly.FromDateTime(sun));  // the whole day: from its start, until its end
        var r = _reminders.Add("get cheese and crackers", ["grocery", "general"], null, sunday, sunday, Sat)!;
        Assert.Equal((sun, sun.AddDays(1).AddSeconds(-1)), (r.From, r.Until));
        Assert.Equal("a grocery or general store", r.Where);

        Assert.Empty(_reminders.Due(Kroger, Sat));                      // not tonight
        Assert.Empty(_reminders.Due(Cvs, sun.AddHours(13)));          // not a pharmacy
        Assert.Single(_reminders.Due(Target, sun.AddHours(13)));      // Target sells groceries
        Assert.Single(_reminders.Due(Kroger, sun.AddHours(13)));
        Assert.Empty(_reminders.Due(Kroger, sun.AddDays(1).AddHours(9)));  // Monday: over

        _reminders.Done([r.Id], Kroger.Name);  // once
        Assert.Empty(_reminders.Due(Target, sun.AddHours(14)));
        Assert.Equal("Kroger", _reminders.Get(r.Id)!.DonePlace);
    }

    [Fact]
    public void ANamedStoreIsThatStoreWhateverItsKind()
    {
        var r = _reminders.Add("get furnace filters", [], "Home Depot", null, null, Sat)!;

        Assert.Single(_reminders.Due(HomeDepot, Sat));
        Assert.Empty(_reminders.Due(new Place(5, "Lowe's", PlaceKind.Hardware, 0, 0, 100), Sat));
        Assert.Equal(Sat.AddDays(PlaceReminders.DefaultDays), r.Until);  // waits a month unless told
        Assert.True(PlaceReminders.SameStore("Trader Joe's", "Trader Joes #123"));
        Assert.False(PlaceReminders.SameStore("Target", "Targeted Marketing"));
    }

    [Fact]
    public void NothingToFireAtIsntSavedAndACancelledOneIsGone()
    {
        Assert.Null(_reminders.Add("get cheese", ["supermarkets"], null, null, null, Sat));  // no kind it knows, no store
        Assert.Null(_reminders.Add(" ", ["grocery"], null, null, null, Sat));

        var r = _reminders.Add("drop off the return", ["Post Office"], null, null, null, Sat)!;
        Assert.Equal([PlaceKind.PostOffice], r.Kinds);
        Assert.Equal("a post office", r.Where);
        Assert.True(_reminders.Cancel(r.Id));
        Assert.False(_reminders.Cancel(r.Id));
        Assert.Empty(_reminders.Active(Sat));
    }

    private static readonly Place Home = new(5, "Home", PlaceKind.Home, 39.84, -89.66, 100);

    [Fact]
    public void WhenWeGetHomeFiresAtHomeAndNowhereElse()
    {
        var r = _reminders.Add("remind Robin to put the lasagna in the oven", ["home"], null, null, null, Sat)!;
        Assert.Equal("home", r.Where);
        Assert.Empty(_reminders.Due(Kroger, Sat.AddMinutes(20)));
        Assert.Single(_reminders.Due(Home, Sat.AddMinutes(40)));
    }

    [Fact]
    public void HomeIsOnePlaceSoAStoreOrKindNamedWithItIsDropped()
    {
        var r = _reminders.Add("take the trash out", ["home", "grocery"], "Kroger", null, null, Sat)!;
        Assert.Equal([PlaceKind.Home], r.Kinds);
        Assert.Equal("", r.Store);
        Assert.Empty(_reminders.Due(Kroger, Sat));
        Assert.Single(_reminders.Due(Home, Sat));
    }
}
