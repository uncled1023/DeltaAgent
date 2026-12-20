using Xunit;
using Delta.Agent;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace Delta.Agent.Tests;

/// <summary>A loop's two days: when it's meant to happen, and the latest it can (only overdue after that).</summary>
public sealed class LoopDatesTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "delta-loopdates-" + Guid.NewGuid().ToString("N"));
    private readonly Loops _loops;

    public LoopDatesTests()
    {
        Directory.CreateDirectory(_dir);
        var options = new DeltaOptions { DataDirectory = _dir };
        _loops = new Loops(options, NullLogger<Loops>.Instance);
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

    private static DateOnly D(string day) => DateOnly.Parse(day, System.Globalization.CultureInfo.InvariantCulture);

    private static DateOnly? Day(string? day) => day is null ? null : D(day);

    private static Loop Make(string? due, string? deadline) =>
        new(1, Loops.Mine, LoopSource.Text, "", "Robin", "Help Robin with the insurance", Day(due), DateTimeOffset.Now, LoopStatus.Open, null, "",
            Deadline: Day(deadline));

    [Fact]
    public void TonightThenTheDeadlineRollsOn()
    {
        var help = Make("2026-12-02", "2026-12-17");

        Assert.Equal((Day("2026-12-02"), false), help.Next(D("2026-12-02")));  // tonight
        Assert.Equal((Day("2026-12-17"), true), help.Next(D("2026-12-03")));   // tonight passed: the deadline, not overdue
        Assert.False(help.Overdue(D("2026-12-17")));
        Assert.True(help.Overdue(D("2026-12-18")));
        Assert.Equal("due Wed Dec 2, deadline Thu Dec 17", help.DatesText());
    }

    [Fact]
    public void ASingleDayIsBothAsBefore()
    {
        var old = Make("2026-12-02", null);

        Assert.Equal((Day("2026-12-02"), false), old.Next(D("2026-12-05")));
        Assert.True(old.Overdue(D("2026-12-03")));
        Assert.Equal("deadline Thu Dec 17", Make(null, "2026-12-17").DatesText());
        Assert.Equal("", Make(null, null).DatesText());
    }

    [Fact]
    public void ADeadlineOnOrBeforeWhenIsJustOneDay()
    {
        Assert.Equal((Day("2026-12-02"), (DateOnly?)null), Loops.Dates(D("2026-12-02"), D("2026-12-02")));
        Assert.Equal((Day("2026-12-01"), (DateOnly?)null), Loops.Dates(D("2026-12-05"), D("2026-12-01")));
        Assert.Equal((Day("2026-12-02"), Day("2026-12-17")), Loops.Dates(D("2026-12-02"), D("2026-12-17")));
        Assert.Equal(((DateOnly?)null, Day("2026-12-17")), Loops.Dates(null, D("2026-12-17")));
    }

    [Fact]
    public void ALoopSettledBeforeItsDayOpensAgain()
    {
        var friday = Days.Today.AddDays(2);
        var ride = _loops.Add(Loops.Mine, LoopSource.Text, "", "Robin", null, "Give Robin a ride Friday", friday, DateTimeOffset.Now, "text:1")!.Value;
        var past = _loops.Add(Loops.Mine, LoopSource.Text, "", "Robin", null, "Pick up the cake", Days.Today.AddDays(-1),
            DateTimeOffset.Now, "text:2")!.Value;
        var done = _loops.Add(Loops.Mine, LoopSource.Text, "", "Robin", null, "Book the table", friday, DateTimeOffset.Now, "text:3")!.Value;
        _loops.SetStatus(ride, LoopStatus.Resolved);                           // the reader took "sure I can" as done
        _loops.SetStatus(past, LoopStatus.Resolved);                           // its day is over: done, as far as anyone knows
        _loops.SetStatus(done, LoopStatus.Done, closedBy: LoopCloser.User);    // the user said so

        Assert.Equal(1, _loops.ReopenSettledEarly(LoopSource.Text, TimeSpan.FromDays(7)));
        Assert.Equal(LoopStatus.Open, _loops.Source(ride)!.Loop.Status);
        Assert.Equal(LoopStatus.Resolved, _loops.Source(past)!.Loop.Status);
        Assert.Equal(LoopStatus.Done, _loops.Source(done)!.Loop.Status);
    }

    [Fact]
    public void BothDaysAreStoredAndARecheckLeavesTheUsersAlone()
    {
        var id = _loops.Add(Loops.Mine, LoopSource.Text, "", "Robin", null, "Help Robin with the insurance", D("2026-12-02"), DateTimeOffset.Now, "text:1",
            deadline: D("2026-12-17"))!.Value;
        var stored = _loops.Source(id)!.Loop;
        Assert.Equal((Day("2026-12-02"), Day("2026-12-17")), (stored.Due, stored.Deadline));

        Assert.True(_loops.Redate(id, D("2026-12-03"), D("2026-12-17")));      // a reader saw it differently
        Assert.False(_loops.Redate(id, D("2026-12-03"), D("2026-12-17")));     // nothing new
        Assert.True(_loops.SetDeadline(id, D("2026-12-20")));                  // the user's own
        Assert.False(_loops.Redate(id, D("2026-12-04"), D("2026-12-17")));     // never over what the user set
        Assert.Equal((Day("2026-12-03"), Day("2026-12-20")), (_loops.Source(id)!.Loop.Due, _loops.Source(id)!.Loop.Deadline));
    }
}
