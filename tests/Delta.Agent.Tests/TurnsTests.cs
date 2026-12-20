using System.Text;
using System.Text.Json.Nodes;
using Delta.Agent;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Delta.Agent.Tests;

/// <summary>
/// A question belongs to Delta, not to the screen that asked (docs/presence.md): it's saved as it arrives, answered whoever
/// is listening, and followed from anywhere.
/// </summary>
public sealed class TurnsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "delta-turns-" + Guid.NewGuid().ToString("N"));
    private readonly ThreadStore _thread;
    private readonly ThreadLock _locks = new();
    private readonly Scripted _agent;
    private readonly Turns _turns;

    public TurnsTests()
    {
        Directory.CreateDirectory(_dir);
        _thread = new ThreadStore(new DeltaOptions { DataDirectory = _dir, You = new You { Name = "Jordan" } });
        _agent = new Scripted(_thread, _locks);
        _turns = new Turns(_thread, _agent, NullLogger<Turns>.Instance);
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

    /// <summary>Answers as DeltaAgent does (one at a time in a conversation, the exchange saved at the end), when the test says so.</summary>
    private sealed class Scripted(ThreadStore thread, ThreadLock locks) : IAnswers
    {
        private readonly Dictionary<string, TaskCompletionSource> _go = [];
        public List<string> Asked { get; } = [];

        private TaskCompletionSource Go(string question)
        {
            lock (_go)
            {
                return _go.TryGetValue(question, out var go) ? go : _go[question] = new(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }

        public void Finish(string question) => Go(question).TrySetResult();
        public void Break(string question) => Go(question).TrySetException(new InvalidOperationException("the model is down"));

        public async Task<AskResult> AnswerAsync(TurnRequest request, Func<string, string, Task> onEvent, CancellationToken ct)
        {
            var gate = locks.For(request.Side?.Key ?? request.Conversation);
            await gate.WaitAsync(ct);
            try
            {
                lock (Asked)
                {
                    Asked.Add(request.Text);
                }
                await onEvent("text", "Let me look.");
                await onEvent("tool", "getCalendarEvents");
                await onEvent("reset", "");
                await onEvent("text", "You're ");
                await Go(request.Text).Task.WaitAsync(ct);
                await onEvent("text", "free.");
                var answer = $"You're free. ({request.Text})";
                if (request.Side is { } side)
                {
                    thread.AddSideMessage(side.Key, MessageRole.User, request.Text, []);
                    return new AskResult(answer, thread.AddSideMessage(side.Key, MessageRole.Assistant, answer, []), 0, 5, []);
                }
                var topic = thread.OpenTopicId(request.Conversation);
                var id = thread.AddExchange(topic, request.Text, answer, ["getCalendarEvents"], request.Source);
                return new AskResult(answer, id, topic, 5, ["getCalendarEvents"]);
            }
            finally
            {
                gate.Release();
            }
        }
    }

    private static TurnRequest Ask(string text, string? key = null, string conversation = ThreadStore.Main) =>
        new(text, "app", Key: key, Conversation: conversation, Who: Who.Owner);

    private async Task<List<TurnEvent>> All(long turn, long after = 0)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var events = new List<TurnEvent>();
        await foreach (var e in _turns.FollowAsync(turn, after, limit.Token))
        {
            events.Add(e);
        }
        return events;
    }

    private static string Word(TurnEvent e, string name) => (string?)JsonNode.Parse(e.Data)![name] ?? "";

    private static async Task Until(Func<bool> so)
    {
        for (var i = 0; i < 500 && !so(); i++)
        {
            await Task.Delay(10);
        }
        Assert.True(so());
    }

    [Fact]
    public async Task TheAnswerIsWrittenAfterTheScreenThatAskedIsGone()
    {
        var turn = _turns.Start(Ask("Am I free?"));
        using (var connection = new CancellationTokenSource())
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            {
                await foreach (var e in _turns.FollowAsync(turn, 0, connection.Token))
                {
                    if (e.Kind == "text")
                    {
                        connection.Cancel();  // the phone goes into a tunnel mid-answer
                    }
                }
            });
        }
        // Kept from the moment it arrived: another screen sees it's being answered.
        Assert.Equal("Am I free?", Assert.Single(_thread.OpenTurns(DateTimeOffset.Now.AddHours(-1))).Text);

        _agent.Finish("Am I free?");
        Assert.Equal("done", (await All(turn))[^1].Kind);
        Assert.Equal(["Am I free?", "You're free. (Am I free?)"], _thread.Page(null, 10).Select(m => m.Text));
        Assert.Empty(_thread.OpenTurns(DateTimeOffset.Now.AddHours(-1)));
    }

    [Fact]
    public async Task AClientPicksUpWhereItsConnectionDropped()
    {
        var turn = _turns.Start(Ask("Am I free?"));
        TurnEvent last = null!;
        await foreach (var e in _turns.FollowAsync(turn))
        {
            last = e;
            if (e.Kind == "text" && Word(e, "value") == "You're ")
            {
                break;
            }
        }
        _agent.Finish("Am I free?");
        var rest = await All(turn, last.Seq);
        Assert.Equal(["text", "done"], rest.Select(e => e.Kind));
        Assert.Equal("free.", Word(rest[0], "value"));
        Assert.Equal(last.Seq + 1, rest[0].Seq);
        Assert.Equal("done", Assert.Single(await All(turn, 99)).Kind);  // however far it says it is, it hears the end
    }

    [Fact]
    public async Task OneJoiningLateSkipsWhatWasDropped()
    {
        var turn = _turns.Start(Ask("Am I free?"));
        _agent.Finish("Am I free?");
        await All(turn);
        // "Let me look." was dropped by the reset before the answer.
        Assert.Equal(["reset", "text", "text", "done"], (await All(turn)).Select(e => e.Kind));
    }

    [Fact]
    public async Task TheSameQuestionSentTwiceIsAskedOnce()
    {
        var turn = _turns.Start(Ask("Set an alarm for 7", "1:abc"));
        Assert.Equal(turn, _turns.Start(Ask("Set an alarm for 7", "1:abc")));
        Assert.NotEqual(turn, _turns.Start(Ask("Set an alarm for 7", "2:abc")));  // another device's key is another question
        _agent.Finish("Set an alarm for 7");
        await All(turn);
        Assert.Equal(turn, _turns.Start(Ask("Set an alarm for 7", "1:abc")));  // also once it's answered
        await Until(() => _thread.OpenTurns(DateTimeOffset.Now.AddHours(-1)).Count == 0);
        Assert.Equal(2, _agent.Asked.Count);
    }

    [Fact]
    public async Task OnlyStopEndsAnAnswerEarly()
    {
        var turn = _turns.Start(Ask("Am I free?"));
        await Until(() => _agent.Asked.Count == 1);
        Assert.True(_turns.Stop(turn));
        var end = (await All(turn))[^1];
        Assert.Equal(("error", "stopped"), (end.Kind, Word(end, "status")));
        Assert.False(_turns.Stop(turn));
        Assert.Empty(_thread.Page(null, 10));
        Assert.Empty(_thread.OpenTurns(DateTimeOffset.Now.AddHours(-1)));  // the user knows: nothing to ask again

        var next = _turns.Start(Ask("And tomorrow?"));  // the conversation isn't held up by it
        _agent.Finish("And tomorrow?");
        Assert.Equal("done", (await All(next))[^1].Kind);
    }

    [Fact]
    public async Task AFailedQuestionStaysUntilTheNextAnswer()
    {
        var turn = _turns.Start(Ask("Am I free?"));
        _agent.Break("Am I free?");
        var end = (await All(turn))[^1];
        Assert.Equal(("error", "failed"), (end.Kind, Word(end, "status")));
        Assert.DoesNotContain("model", Word(end, "error"));  // what went wrong inside goes to the log
        Assert.Equal(("Am I free?", TurnStatus.Failed), _thread.OpenTurns(DateTimeOffset.Now.AddHours(-1)).Select(t => (t.Text, t.Status)).Single());

        var next = _turns.Start(Ask("Is Friday free?"));
        _agent.Finish("Is Friday free?");
        await All(next);
        Assert.Empty(_thread.OpenTurns(DateTimeOffset.Now.AddHours(-1)));
    }

    [Fact]
    public async Task OneThatHangsIsGivenUpOn()
    {
        var turns = new Turns(_thread, _agent, NullLogger<Turns>.Instance) { Longest = TimeSpan.FromMilliseconds(100) };
        var turn = turns.Start(Ask("Am I free?"));
        TurnEvent? last = null;
        await foreach (var e in turns.FollowAsync(turn))
        {
            last = e;
        }
        Assert.Contains("too long", Word(last!, "error"));
    }

    [Fact]
    public async Task ARestartKeepsTheQuestionAndDoesntRunItAgain()
    {
        var turn = _turns.Start(Ask("Set an alarm for 7"));
        await Until(() => _agent.Asked.Count == 1);
        var following = All(turn);
        await _turns.StopAsync(CancellationToken.None);
        Assert.Equal("interrupted", Word((await following)[^1], "status"));

        var restarted = new Turns(_thread, _agent, NullLogger<Turns>.Instance);
        await restarted.StartAsync(CancellationToken.None);
        Assert.Single(_agent.Asked);
        Assert.Equal(("Set an alarm for 7", TurnStatus.Interrupted), _thread.OpenTurns(DateTimeOffset.Now.AddHours(-1)).Select(t => (t.Text, t.Status)).Single());
        await foreach (var e in restarted.FollowAsync(turn, 41))  // the phone comes back to it
        {
            Assert.Equal(("error", "interrupted"), (e.Kind, Word(e, "status")));
        }
    }

    [Fact]
    public async Task OneCutOffByACrashIsFoundAtTheNextStart()
    {
        var turn = _thread.AddTurn(ThreadStore.Main, "app", "Am I free?", null, side: false);
        await _turns.StartAsync(CancellationToken.None);
        Assert.Equal(TurnStatus.Interrupted, _thread.Turn(turn)!.Status);
        Assert.Contains("restarted", Word(Assert.Single(await All(turn, 5)), "error"));  // a crash had no time to say why
        Assert.Single(_thread.OpenTurns(DateTimeOffset.Now.AddHours(-1)));
    }

    [Fact]
    public async Task AfterARestartAnAnswerStillComesWhole()
    {
        var turn = _turns.Start(Ask("Am I free?"));
        _agent.Finish("Am I free?");
        await All(turn);
        var side = _turns.Start(new TurnRequest("Not mine", "app", Side: new SideThread("notice:7", ""), Who: Who.Owner));
        _agent.Finish("Not mine");
        await All(side);

        var restarted = new Turns(_thread, _agent, NullLogger<Turns>.Instance);
        foreach (var (id, reply) in new[] { (turn, "You're free. (Am I free?)"), (side, "You're free. (Not mine)") })
        {
            await foreach (var e in restarted.FollowAsync(id, 3))
            {
                Assert.Equal(("done", reply), (e.Kind, Word(e, "reply")));
            }
        }
    }

    [Fact]
    public async Task TwoConversationsAreAnsweredSideBySide()
    {
        var mine = _turns.Start(Ask("Am I free?"));
        var theirs = _turns.Start(Ask("What's the weather?", conversation: "kitchen"));
        var notice = _turns.Start(new TurnRequest("Not mine", "app", Side: new SideThread("notice:7", ""), Who: Who.Owner));
        var queued = _turns.Start(Ask("And tomorrow?"));
        await Until(() => _agent.Asked.Count == 3);
        Assert.DoesNotContain("And tomorrow?", _agent.Asked);  // one at a time within a conversation

        _agent.Finish("What's the weather?");
        _agent.Finish("Not mine");
        await All(theirs);
        await All(notice);
        Assert.Equal(["Am I free?", "And tomorrow?"], _thread.OpenTurns(DateTimeOffset.Now.AddHours(-1)).Select(t => t.Text));
        _agent.Finish("Am I free?");
        _agent.Finish("And tomorrow?");
        await All(mine);
        await All(queued);

        Assert.Equal(["Am I free?", "And tomorrow?"], _thread.Page(null, 10).Where(m => m.Role == MessageRole.User).Select(m => m.Text));
        Assert.Equal(["What's the weather?"], _thread.Page(null, 10, "kitchen").Where(m => m.Role == MessageRole.User).Select(m => m.Text));
        Assert.NotEqual(_thread.OpenTopicId(), _thread.OpenTopicId("kitchen"));
        var kitchen = _thread.CloseOpenTopic("kitchen");
        Assert.NotNull(kitchen);
        Assert.Equal(2, _thread.TopicMessages(_thread.OpenTopicId()).Count / 2);  // closing one leaves the other open
    }

    [Fact]
    public async Task AQuestionAndItsAnswerStayNextToEachOther()
    {
        // What reads the pair back (a correction's reply, a desk's question) counts on the answer's id being the next one.
        var topics = Enumerable.Range(0, 4).Select(i => _thread.OpenTopicId($"c{i}")).ToList();
        await Task.WhenAll(topics.Select(t => Task.Run(() =>
        {
            for (var i = 0; i < 20; i++)
            {
                _thread.AddExchange(t, $"q{t}.{i}", $"a{t}.{i}", [], "app");
            }
        })));
        foreach (var t in topics)
        {
            var messages = _thread.TopicMessages(t);
            for (var i = 0; i < messages.Count; i += 2)
            {
                Assert.Equal(messages[i].Id + 1, messages[i + 1].Id);
                Assert.Equal(messages[i].Text[1..], messages[i + 1].Text[1..]);
            }
        }
    }

    [Fact]
    public async Task TheStreamSaysWhichTurnItIsAndNumbersItsEvents()
    {
        var turn = _turns.Start(Ask("Am I free?"));
        _agent.Finish("Am I free?");
        await All(turn);
        var http = new DefaultHttpContext();
        using var body = new MemoryStream();
        http.Response.Body = body;
        await TurnStream.WriteAsync(http, _turns, turn, 5, CancellationToken.None);
        var blocks = Encoding.UTF8.GetString(body.ToArray()).Split("\n\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal($"event: turn\ndata: {{\"id\":{turn}}}", blocks[0]);
        Assert.StartsWith("id: 6\nevent: done\ndata: {\"reply\":", blocks[1]);
        Assert.Equal(2, blocks.Length);
    }
}
