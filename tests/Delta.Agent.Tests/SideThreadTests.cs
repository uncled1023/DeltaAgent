using Delta.Agent;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Delta.Agent.Tests;

/// <summary>A notice's own chat keeps to itself: the main chat never shows it.</summary>
public sealed class SideThreadTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "delta-side-" + Guid.NewGuid().ToString("N"));
    private readonly ThreadStore _thread;

    public SideThreadTests()
    {
        Directory.CreateDirectory(_dir);
        _thread = new ThreadStore(new DeltaOptions { DataDirectory = _dir, You = new You { Name = "Jordan" } });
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
    public void ANoticesChatStaysOutOfTheMainThread()
    {
        var topic = _thread.OpenTopicId();
        _thread.AddMessage(topic, MessageRole.User, "What's on today?", [], "app");
        _thread.AddSideMessage(NoticeTalk.Key(1631), MessageRole.User, "The council's parking notices don't affect me", []);
        _thread.AddSideMessage(NoticeTalk.Key(1631), MessageRole.Assistant, "Dismissed it.", ["noticed"]);
        _thread.AddSideMessage(NoticeTalk.Key(7), MessageRole.User, "Something else", []);

        Assert.Equal(["What's on today?"], _thread.Page(null, 50).Select(m => m.Text));
        Assert.Equal(["What's on today?"], _thread.TopicMessages(topic).Select(m => m.Text));
        Assert.Equal(1, _thread.MessagesSince(DateTimeOffset.MinValue, 50).Count);
        var side = _thread.SideMessages(NoticeTalk.Key(1631));
        Assert.Equal([MessageRole.User, MessageRole.Assistant], side.Select(m => m.Role));
        Assert.Equal(["noticed"], side[1].Tools);
    }
}
