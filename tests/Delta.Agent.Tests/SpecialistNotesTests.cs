using Xunit;
using Delta.Agent;
using Microsoft.Data.Sqlite;

namespace Delta.Agent.Tests;

/// <summary>
/// What the user tells a specialist is kept for it, newest first, until forgotten, with their own words next to the chat's
/// summary of them: a summary once named the other dinner
/// for 6 on the trip, and the trip page kept warning about the one the user meant.
/// </summary>
public sealed class SpecialistNotesTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "delta-notes-" + Guid.NewGuid().ToString("N"));
    private readonly DeltaOptions _options;

    public SpecialistNotesTests()
    {
        Directory.CreateDirectory(_dir);
        _options = new DeltaOptions { DataDirectory = _dir, You = new You { Name = "Jordan" } };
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
    public void ACorrectionIsKeptForItsSpecialistAndCanBeForgotten()
    {
        var notes = new SpecialistNotes(_options);

        var first = notes.Add("travel", "The other four have annual passes.", "orlando-party-size-mismatch", "A table for 6 but 2 tickets");
        notes.Add("travel", "We're getting a ride; skip the parking.");
        notes.Add("finance", "Don't count Robin's December transfer.");

        var travel = notes.For("travel");
        Assert.Equal(["We're getting a ride; skip the parking.", "The other four have annual passes."], travel.Select(n => n.Note));
        Assert.Equal(("orlando-party-size-mismatch", "A table for 6 but 2 tickets"), (travel[1].AboutKey, travel[1].AboutTitle));
        Assert.Single(notes.For("finance"));
        Assert.Equal(["travel", "travel", "finance"], notes.All().Select(n => n.Specialist).Reverse());  // every desk sees them all

        Assert.True(notes.Remove(first.Id));
        Assert.Single(notes.For("travel"));
        Assert.False(notes.Remove(first.Id));
    }

    [Fact]
    public void ACorrectionKeepsTheUsersWordsAndTheyWin()
    {
        var notes = new SpecialistNotes(_options);
        var said = "the riverside cafe booking is for the whole family, they're joining us there. so skip the warning about the table for 6";
        notes.Add("travel", "The 6-person Boathouse Grill booking on Monday is the Riverside Cafe reservation.", said: said);

        var note = Assert.Single(notes.For("travel"));
        Assert.Equal(said, note.Said);
        Assert.Contains(said, note.Text);
        Assert.Contains("win", note.Text);
    }

    [Fact]
    public void WordsTheSameAsTheNoteAreNotRepeated()
    {
        var notes = new SpecialistNotes(_options);
        notes.Add("travel", "The dinner for 6 is on purpose", said: "the dinner for 6 is on purpose");
        Assert.Equal("The dinner for 6 is on purpose", Assert.Single(notes.For("travel")).Text);
    }
}
