using Delta.Agent;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Delta.Agent.Tests;

/// <summary>An email the user settled through its loops no longer waits for a reply.</summary>
public sealed class MailSettledTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "delta-settled-" + Guid.NewGuid().ToString("N"));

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
    public void AnEmailWaitsForAReplyOnlyWhileALoopOfYoursIsOpen()
    {
        Directory.CreateDirectory(_dir);
        var loops = new Loops(new DeltaOptions { DataDirectory = _dir }, NullLogger<Loops>.Instance);
        var now = DateTimeOffset.Now;
        long Loop(LoopDirection direction, string email, string what, LoopStatus status = LoopStatus.Open)
        {
            var id = loops.Add(direction, LoopSource.Email, "me", "Ray Mercer", null, what, null, now, email)!.Value;
            if (status != LoopStatus.Open)
            {
                loops.SetStatus(id, status);
            }
            return id;
        }
        Loop(Loops.Mine, "quillworks", "Reply about the grid", LoopStatus.WontDo);
        Loop(Loops.Mine, "quillworks", "Send the grid numbers", LoopStatus.WontDo);
        Loop(Loops.Mine, "ray", "Reply to Ray");
        Loop(Loops.Mine, "half", "Reply about half", LoopStatus.Done);
        Loop(Loops.Mine, "half", "Send the other half");
        Loop(Loops.Theirs, "old", "Ray sends the old notes", LoopStatus.Resolved);

        // Quillworks: both its loops dismissed, so settled. Half: one still open. Old: no loop of the user's to go by. Ray: open.
        Assert.Equal([("me", "quillworks")], loops.SettledEmails());
    }
}
