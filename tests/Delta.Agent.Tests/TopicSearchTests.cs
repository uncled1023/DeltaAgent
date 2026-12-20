using Delta.Agent;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Delta.Agent.Tests;

/// <summary>The topic search follows the topics: packaged, edited, withheld or forgotten, whatever changed them.</summary>
public sealed class TopicSearchTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "delta-search-" + Guid.NewGuid().ToString("N"));
    private readonly ThreadStore _thread;

    public TopicSearchTests()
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
    public void ATopicIsFoundOnceItsPackagedByWhatItSaysNow()
    {
        var topic = _thread.OpenTopicId();
        _thread.AddExchange(topic, "When does Robin land?", "At 4.", ["getCalendarEvents"], "app");
        Assert.Equal(topic, _thread.CloseOpenTopic());
        Assert.Empty(_thread.SearchTopics("Robin", 5));  // closed, not packaged yet

        _thread.SavePackage(topic, "Robin's visit", "Robin visits in December.", ["Robin likes window seats"], ["Book the airport ride"]);
        Assert.Equal([topic], _thread.SearchTopics("window", 5).Select(t => t.Id));
        Assert.Equal([topic], _thread.SearchTopics("airport ride", 5).Select(t => t.Id));

        Assert.True(_thread.UpdateTopic(topic, "Robin's visit", "Robin visits in January.", ["Robin likes aisle seats"], []));
        Assert.Empty(_thread.SearchTopics("window", 5));
        Assert.Empty(_thread.SearchTopics("airport", 5));
        Assert.Equal([topic], _thread.SearchTopics("aisle", 5).Select(t => t.Id));

        Assert.True(_thread.DeleteTopic(topic));
        Assert.Empty(_thread.SearchTopics("aisle", 5));
        Assert.Empty(_thread.TopicMessages(topic));  // its messages went with it
    }

    [Fact]
    public void TheOpenTopicCantBeForgotten()
    {
        var topic = _thread.OpenTopicId();
        _thread.AddMessage(topic, MessageRole.User, "hello", [], "app");

        Assert.False(_thread.DeleteTopic(topic));
        Assert.Single(_thread.TopicMessages(topic));
    }
}
