using Delta.Agent;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Delta.Agent.Tests;

/// <summary>
/// The same task found in two places becoming one loop (Loops.Merge: origins, combined wording, closing through any origin,
/// separating); which pairs are the same is LoopMerge's model check.
/// </summary>
public sealed class LoopMergeTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "delta-merge-" + Guid.NewGuid().ToString("N"));
    private readonly Loops _loops;

    public LoopMergeTests()
    {
        Directory.CreateDirectory(_dir);
        _loops = new Loops(new DeltaOptions { DataDirectory = _dir }, NullLogger<Loops>.Instance);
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
            // a temp folder
        }
    }

    private long Add(string what, string? due, string source, string sourceRef, LoopDirection direction = Loops.Mine, string person = "Hazel Wynn") =>
        _loops.Add(direction, EnumText.Parse<LoopSource>(source)!.Value, "", person, null, what, Days.Parse(due), DateTimeOffset.Now.AddMinutes(-5), sourceRef)!.Value;

    private Loop Get(long id) => _loops.Source(id)!.Loop;

    [Fact]
    public void TwoBecomeOneLoopShowingBothOrigins()
    {
        var email = Add("Write and send the Year-End Newsletter to Hazel", null, "email", "<reminder@mail>");
        var meeting = Add("Send the newsletter to Hazel", "2026-12-09", "meeting", "capture:1", person: "Neil Lockhart");

        Assert.True(_loops.Merge(meeting, email, "Write and send the Year-End Newsletter to Hazel", "Hazel Wynn", null));

        var open = _loops.FromSource("<reminder@mail>").Single();
        Assert.Equal(LoopStatus.Open, open.Status);
        Assert.Equal(Days.Parse("2026-12-09"), open.Due);  // the meeting's date, taken over
        Assert.Equal("Hazel Wynn", open.Person);
        Assert.Equal(LoopStatus.Merged, Get(meeting).Status);  // an origin, not closed and not done
        Assert.Equal([meeting], _loops.Origins()[email].Select(o => o.Id));
        Assert.Equal(email, _loops.MergedInto(meeting));
        Assert.Null(_loops.CloseReason(meeting));
    }

    [Fact]
    public void TheCombinedWordingReplacesDeltasButNotTheUsers()
    {
        var a = Add("Send invoices to Ray", null, "email", "<a@mail>", person: "Ray");
        var b = Add("Send Ray the seed invoices for this season", null, "meeting", "capture:2", person: "Ray Mercer");
        Assert.True(_loops.Merge(b, a, "Send Ray the seed invoices for the whole season", "Ray Mercer", Days.Parse("2026-12-31")));
        Assert.Equal("Send Ray the seed invoices for the whole season", Get(a).What);
        Assert.Equal("Ray Mercer", Get(a).Person);
        Assert.Equal(Days.Parse("2026-12-31"), Get(a).Due);

        var mine = Add("Call the venue", null, "email", "<c@mail>");
        _loops.Edit(mine, "Call the venue about moving the deposit", null, null);  // the user's own wording
        var other = Add("Phone the venue about the deposit", null, "meeting", "capture:3");
        Assert.True(_loops.Merge(other, mine, "Call the venue to move the fundraiser deposit", "Venue", null));
        Assert.Equal("Call the venue about moving the deposit", Get(mine).What);
    }

    [Fact]
    public void AnOriginNeverShowsOnItsOwn()
    {
        var a = Add("Send the hosting invoices to Ray", null, "email", "<a@mail>");
        var b = Add("Send Ray the hosting invoices", null, "meeting", "capture:2");
        _loops.Merge(b, a);
        _loops.SetStatus(a, LoopStatus.Done);
        Assert.DoesNotContain(_loops.List(includeClosed: true), l => l.Id == b);
        Assert.Contains(_loops.List(includeClosed: true), l => l.Id == a);
    }

    [Fact]
    public void AReplyThroughAnyOriginClosesTheLoop()
    {
        var meeting = Add("Confirm the roll-up doors funding", null, "meeting", "capture:1", Loops.Theirs, "Owen Stone");
        var email = Add("Confirm funding for the roll-up doors", null, "email", "<ask@mail>", Loops.Theirs, "Owen Stone");
        Assert.True(_loops.Merge(email, meeting));

        // Owen answers the email the second one came from.
        _loops.ResolveFromPerson("hgc", "Owen Stone", "", "", "<reply@mail>", "<ask@mail>", DateTimeOffset.Now);

        Assert.Equal(LoopStatus.Resolved, Get(meeting).Status);
        Assert.Equal(LoopStatus.Merged, Get(email).Status);  // still its origin
    }

    [Fact]
    public void NothingMergesIntoOrFromAClosedLoop()
    {
        var a = Add("Send the hosting invoices to Ray", null, "email", "<a@mail>");
        var b = Add("Send Ray the hosting invoices", null, "meeting", "capture:2");
        _loops.SetStatus(a, LoopStatus.Done);
        Assert.False(_loops.Merge(b, a));
        Assert.Equal(LoopStatus.Open, Get(b).Status);
        Assert.False(_loops.Merge(a, b));
        Assert.Equal(LoopStatus.Done, Get(a).Status);
    }

    [Fact]
    public void SeparatingGivesTheOriginItsOwnLoopBack()
    {
        var a = Add("Get cleanup day signups ready", null, "meeting", "capture:1");
        var b = Add("Plan cleanup day food with Greta", null, "email", "<b@mail>");
        _loops.Merge(b, a);
        Assert.True(_loops.Separate(b));
        Assert.Equal(LoopStatus.Open, Get(b).Status);
        Assert.False(_loops.Origins().ContainsKey(a));
        Assert.False(_loops.Separate(b));  // not merged any more
    }

    [Fact]
    public void ReReadingTheKeptOnesSourceGivesItsOriginsBack()
    {
        var meeting = Add("Send the newsletter to Hazel", null, "meeting", "capture:1");
        var email = Add("Write and send the Year-End Newsletter", null, "email", "<reminder@mail>");
        _loops.Merge(email, meeting);

        _loops.Forget("capture:1");  // the note is read again: its loops go

        Assert.Equal(LoopStatus.Open, Get(email).Status);  // back on its own, for LoopMerge to join again
        Assert.Equal(email, _loops.MergedInto(email));
    }

    [Fact]
    public void ALoopAddedSaysSo()
    {
        var added = 0;
        _loops.Added += () => added++;
        Add("Call the venue about the deposit", null, "note", "capture:3");
        Assert.Null(_loops.Add(Loops.Mine, LoopSource.Note, "", "Hazel Wynn", null, "Call the venue about the deposit", null, DateTimeOffset.Now, "capture:3"));
        Assert.Equal(1, added);  // the same item again isn't added, so nothing to look at
    }
}
