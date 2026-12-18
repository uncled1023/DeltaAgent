using Delta.Phone.Voice;
using Xunit;

namespace Delta.Phone.Tests;

/// <summary>Room mode (docs/presence.md): a room device's conversations and its own timers.</summary>
public sealed class RoomTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 17, 18, 0, 0, TimeSpan.Zero);

    // ---- timers ---------------------------------------------------------------------------------

    [Theory]
    [InlineData("Set a timer for ten minutes.", 600)]
    [InlineData("set a 10 minute timer", 600)]
    [InlineData("Set a timer for 1 hour and 15 minutes", 4500)]
    [InlineData("start a timer for an hour and a half", 5400)]
    [InlineData("set a timer for two and a half minutes", 150)]
    [InlineData("timer for twenty-five minutes", 1500)]
    [InlineData("timer 90 seconds", 90)]
    [InlineData("hey Delta, can you please set a timer for half an hour", 1800)]
    [InlineData("Give me another five minute timer please", 300)]
    public void SetsATimer(string said, int seconds)
    {
        var timers = new RoomTimers();
        Assert.StartsWith("Timer set for", timers.Handle(said, Now));
        Assert.Equal((Now.AddSeconds(seconds), seconds), (timers.Running.Single().Ends, timers.Running.Single().Seconds));
    }

    [Theory]
    [InlineData("What's the weather?")]
    [InlineData("turn off the lights in ten minutes")]
    [InlineData("set the thermostat to 70")]
    [InlineData("how long is the Golden Gate Bridge")]
    [InlineData("how long does a marathon take")]
    [InlineData("stop the music")]
    [InlineData("set a timer")]
    [InlineData("set a timer for pasta")]
    [InlineData("what is a timer")]
    public void LeavesTheRestToDelta(string said)
    {
        var timers = new RoomTimers();
        timers.Handle("set a timer for ten minutes", Now);
        Assert.Null(timers.Handle(said, Now));
        Assert.Single(timers.Running);
    }

    [Theory]
    [InlineData("how much time is left on the timer")]
    [InlineData("how long is left")]
    [InlineData("How much longer on my timer?")]
    [InlineData("check the timer")]
    public void SaysWhatsLeft(string said)
    {
        var timers = new RoomTimers();
        Assert.Equal("No timer is running.", timers.Handle(said, Now));
        timers.Handle("set a timer for ten minutes", Now);
        Assert.Equal("7 minutes and 30 seconds left.", timers.Handle(said, Now.AddSeconds(150)));
    }

    [Fact]
    public void CancelsTheOneYouMean()
    {
        var timers = new RoomTimers();
        Assert.Equal("No timer is running.", timers.Handle("cancel the timer", Now));
        timers.Handle("set a timer for ten minutes", Now);
        timers.Handle("set a timer for an hour", Now);
        Assert.Contains("Say which one", timers.Handle("cancel the timer", Now));
        Assert.Equal(2, timers.Running.Count);
        Assert.Equal("The 10 minute timer is cancelled.", timers.Handle("cancel the ten minute timer", Now));
        Assert.Contains("no timer for 5 minutes", timers.Handle("cancel the 5 minute timer", Now));
        timers.Handle("set a timer for ten minutes", Now);
        Assert.Equal("2 timers are cancelled.", timers.Handle("cancel all timers", Now));
        Assert.Empty(timers.Running);
    }

    [Fact]
    public void TimersRingOnceAndOutliveTheApp()
    {
        string? saved = null;
        var timers = new RoomTimers(null, s => saved = s);
        timers.Handle("set a timer for ten minutes", Now);
        timers.Handle("set a timer for an hour", Now);
        var after = new RoomTimers(saved, s => saved = s);
        Assert.Empty(after.TakeDue(Now.AddMinutes(9)));
        Assert.Equal(600, after.TakeDue(Now.AddMinutes(11)).Single().Seconds);
        Assert.Empty(after.TakeDue(Now.AddMinutes(12)));
        Assert.Equal(3600, new RoomTimers(saved).Running.Single().Seconds);
        Assert.Empty(new RoomTimers("not json").Running);
    }

    // ---- talking --------------------------------------------------------------------------------

    private sealed class Room
    {
        public readonly Queue<string?> Says = new();
        public readonly List<string> Asked = [], Spoken = [];
        public readonly List<RoomState> States = [];
        public Func<string, RoomAnswer> Delta = _ => new("Okay.");
        public readonly RoomTimers Timers = new();
        public readonly RoomTalk Talk;

        public Room()
        {
            Talk = new RoomTalk(() => Task.FromResult(Says.Count > 0 ? Says.Dequeue() : null), () => { },
                (text, _) =>
                {
                    Asked.Add(text);
                    return Task.FromResult(Delta(text));
                },
                text =>
                {
                    Spoken.Add(text);
                    return Task.CompletedTask;
                }, () => { }, Timers);
            Talk.Changed += () => States.Add(Talk.State);
        }
    }

    [Fact]
    public async Task AsksAnswersAloudAndGoesQuiet()
    {
        var room = new Room();
        room.Says.Enqueue("turn on the lights");
        await room.Talk.StartAsync();
        Assert.Equal(["turn on the lights"], room.Asked);
        Assert.Equal(["Okay."], room.Spoken);
        Assert.Equal([RoomState.Listening, RoomState.Thinking, RoomState.Speaking, RoomState.Idle], room.States);
        Assert.False(room.Talk.Yours);
    }

    [Fact]
    public async Task AQuestionBackIsListenedTo()
    {
        var room = new Room();
        room.Says.Enqueue("turn on the lights");
        room.Says.Enqueue("the lamp");
        room.Delta = text => text == "the lamp" ? new("The lamp is on.", true) : new("Which ones?");
        await room.Talk.StartAsync();
        Assert.Equal(["turn on the lights", "the lamp"], room.Asked);
        Assert.True(room.Talk.Yours);

        // Nothing but questions (a TV answering it): it stops by itself.
        var loop = new Room { Delta = _ => new("What?") };
        for (var i = 0; i < 20; i++)
        {
            loop.Says.Enqueue("hm");
        }
        await loop.Talk.StartAsync();
        Assert.Equal(1 + RoomTalk.MostFollowUps, loop.Asked.Count);
        Assert.Equal(RoomState.Idle, loop.Talk.State);
    }

    [Fact]
    public async Task ATimerNeverReachesDelta()
    {
        var room = new Room();
        room.Says.Enqueue("set a timer for ten minutes");
        await room.Talk.StartAsync();
        Assert.Empty(room.Asked);
        Assert.Equal(["Timer set for 10 minutes."], room.Spoken);
        Assert.Single(room.Timers.Running);
    }

    [Fact]
    public async Task SilenceSaysNothingAndTroubleIsSaid()
    {
        var silent = new Room();
        await silent.Talk.StartAsync();
        Assert.Empty(silent.Spoken);

        var away = new Room { Delta = _ => throw new HttpRequestException("no route") };
        away.Says.Enqueue("hello");
        await away.Talk.StartAsync();
        Assert.Equal(["I can't reach Delta right now."], away.Spoken);
        away.Says.Enqueue("hello again");
        away.Delta = _ => new("Hi.");
        await away.Talk.StartAsync();  // and it works again after
        Assert.Equal("Hi.", away.Spoken[^1]);

        var unpaired = new Room { Delta = _ => throw new SpeechProblem("This device isn't paired any more.") };
        unpaired.Says.Enqueue("hello");
        await unpaired.Talk.StartAsync();
        Assert.Equal(["This device isn't paired any more."], unpaired.Spoken);
    }

    [Fact]
    public async Task ATapStopsItListening()
    {
        var mic = new TaskCompletionSource<string?>();
        var asked = 0;
        var talk = new RoomTalk(() => mic.Task, () => mic.TrySetResult(null), (_, _) =>
        {
            asked++;
            return Task.FromResult(new RoomAnswer("Hi."));
        }, _ => Task.CompletedTask, () => { }, new RoomTimers());
        var going = talk.TapAsync();
        Assert.Equal(RoomState.Listening, talk.State);
        await talk.StartAsync();  // "hey Delta" meanwhile changes nothing
        await talk.TapAsync();
        await going;
        Assert.Equal((RoomState.Idle, 0), (talk.State, asked));
    }
}
