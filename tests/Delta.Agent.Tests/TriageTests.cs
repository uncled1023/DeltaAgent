using Xunit;
using Delta.Agent;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace Delta.Agent.Tests;

/// <summary>
/// Acting on what Delta shows (a notification's buttons, the evening review): Done, Later… to a day and time, Not a thing,
/// and how often a subject was swiped away. Against a scratch delta.db.
/// </summary>
public sealed class TriageTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "delta-triage-" + Guid.NewGuid().ToString("N"));
    private readonly DeltaOptions _options;
    private readonly Loops _loops;
    private readonly Feedback _feedback;
    private readonly Insights _insights;
    private readonly Later _later;
    private readonly Outbox _outbox;
    private readonly Triage _triage;

    public TriageTests()
    {
        Directory.CreateDirectory(_dir);
        _options = new DeltaOptions { DataDirectory = _dir, You = new You { Name = "Jordan" } };
        _loops = new Loops(_options, NullLogger<Loops>.Instance);
        _feedback = new Feedback(_options, NullLogger<Feedback>.Instance);
        _insights = new Insights(_options, _feedback);
        var index = new MemoryIndex(new NoHttp(), new ThreadStore(_options), _options, new Store(_options), NullLogger<MemoryIndex>.Instance);
        var corrections = new Corrections(_options, _loops, index, _feedback, NullLogger<Corrections>.Instance);
        _later = new Later(_options);
        _outbox = new Outbox(_options);
        _triage = new Triage(_loops, _insights, corrections, _feedback, new SourceLinks(_options, null!), _later);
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

    private long Loop(string what, string? due = null, LoopDirection direction = Loops.Mine, DateTimeOffset? since = null) =>
        _loops.Add(direction, LoopSource.Email, "hgc", "Robin", null, what, Days.Parse(due), since ?? DateTimeOffset.Now.AddDays(-3), $"<{Guid.NewGuid():N}@x>")!.Value;

    private static string Day(int offset) => DateTime.Today.AddDays(offset).ToString("yyyy-MM-dd");

    [Fact]
    public void DoneAndNotAThingCloseTheLoop()
    {
        var done = Loop("Send the roster");
        var wrong = Loop("Put Biscuit's food up");

        Assert.True(_triage.Act($"loop:{done}", Triage.Done, null, null, "notification"));
        Assert.True(_triage.Act($"loop:{wrong}", Triage.NotAThing, null, null, "notification"));

        Assert.Equal(LoopStatus.Done, _loops.Source(done)!.Loop.Status);
        Assert.Equal(LoopStatus.NotMine, _loops.Source(wrong)!.Loop.Status);
        Assert.Empty(_loops.List());
    }

    [Fact]
    public void LaterHidesItUntilThatTimeThenItComesBackOnce()
    {
        var id = Loop("Call the vet");
        var at = DateTime.Now.AddHours(2);

        Assert.False(_triage.Act($"loop:{id}", Triage.LaterAction, null, null, "notification"));  // later needs a time
        Assert.True(_triage.Act($"loop:{id}", Triage.LaterAction, at.ToString("yyyy-MM-dd HH:mm"), null, "notification"));

        Assert.Empty(_loops.List());  // hidden till then
        Assert.Empty(_later.Due(DateTime.Now));
        var due = Assert.Single(_later.Due(at.AddMinutes(1)));
        Assert.Equal(($"loop:{id}", "Call the vet"), (due.Subject, due.Title));
        Assert.NotNull(_triage.ActionsFor($"loop:{id}"));  // still open: it comes back with its buttons
    }

    [Fact]
    public void ADayOnlySnoozeStillComesBackAtTheStartOfItsDay()
    {
        var id = Loop("Return the library books");
        _loops.Snooze(id, WallTime.Parse(Day(0)));
        Assert.Single(_loops.List());
        _loops.Snooze(id, WallTime.Parse(Day(1)));
        Assert.Empty(_loops.List());
    }

    [Fact]
    public void SettledMeanwhileHasNoButtons()
    {
        var id = Loop("Book the dentist");
        _triage.Act($"loop:{id}", Triage.LaterAction, DateTime.Now.AddDays(1).ToString("yyyy-MM-dd HH:mm"), null, "review");
        _triage.Act($"loop:{id}", Triage.Done, null, null, "app");

        Assert.Null(_triage.ActionsFor($"loop:{id}"));
        Assert.Empty(_later.Due(DateTime.Now.AddDays(2)));  // done clears the reminder too
    }

    [Fact]
    public void AnInsightCanBeHandledOrPutOff()
    {
        var found = _insights.Report([InsightKind.Money], [
            new Insight("bill:1", InsightKind.Money, InsightSeverity.Urgent, "CPL bill due tomorrow", "$84"),
            new Insight("bill:2", InsightKind.Money, InsightSeverity.Urgent, "Water bill due today", "$40"),
        ]);
        var (power, water) = (found.Single(i => i.Insight.Key == "bill:1").Id, found.Single(i => i.Insight.Key == "bill:2").Id);

        Assert.True(_triage.Act($"insight:{power}", Triage.Done, null, null, "notification"));
        Assert.True(_triage.Act($"insight:{water}", Triage.LaterAction, DateTime.Now.AddHours(3).ToString("yyyy-MM-dd HH:mm"), null, "notification"));

        Assert.Empty(_insights.Active());
        Assert.Equal(InsightStatus.Done, _insights.Get(power)!.Status);
        Assert.Equal(InsightStatus.Active, _insights.Get(water)!.Status);  // only hidden
    }

    [Fact]
    public void SeveralSubjectsAtOnceAndTheTapCountsForTheNotification()
    {
        var a = Loop("Ask Robin about Saturday");
        var b = Loop("Ask Robin for the recipe");
        var note = _outbox.Add(NotificationKind.Nudge, "Talking with Robin", "…", "delta-person-robin", subject: $"loop:{a},loop:{b}");

        Assert.True(_triage.Act($"loop:{a},loop:{b}", Triage.Drop, null, note, "notification"));

        Assert.Equal(LoopStatus.WontDo, _loops.Source(a)!.Loop.Status);
        Assert.Equal(LoopStatus.WontDo, _loops.Source(b)!.Loop.Status);
        Assert.Equal(NotificationReaction.Acted, Assert.Single(_feedback.NotificationReactions(1)).Reaction);
    }

    [Fact]
    public void SwipedAwayCountsEachThingANotificationWasAbout()
    {
        var first = _outbox.Add(NotificationKind.Nudge, "Talking with Robin", "…", "t", subject: "loop:4,loop:7");
        var second = _outbox.Add(NotificationKind.Nudge, "Talking with Robin", "…", "t", subject: "loop:7");
        _feedback.Record(FeedbackKind.Notification, first.ToString(), FeedbackSignal.Dismissed, null, "phone");
        _feedback.Record(FeedbackKind.Notification, second.ToString(), FeedbackSignal.Dismissed, null, "phone");

        Assert.Equal(2, _outbox.Dismissed("loop:7"));
        Assert.Equal(1, _outbox.Dismissed("loop:4"));
        Assert.Equal(0, _outbox.Dismissed("loop:47"));  // not a prefix match
    }

    [Fact]
    public void TheReviewListsWhatsWorthALookBestFirst()
    {
        Loop("Old thing, no date");                                         // not due, not new: left out
        var overdue = Loop("Pay Theo back", Day(-2));
        var today = Loop("Sign the permission slip", Day(0));
        var fresh = Loop("Send the photos", since: DateTimeOffset.Now.AddHours(-2));
        var late = Loop("Send the quote", Day(-3), Loops.Theirs);           // they missed it
        Loop("Text me the address", Day(-30), Loops.Theirs);                // too long ago to chase

        var rows = _triage.Review(DateTime.Today);

        Assert.Equal([$"loop:{overdue}", $"loop:{today}", $"loop:{fresh}", $"loop:{late}"], rows.Select(r => r.Subject));
        Assert.Equal(["done", "later", "notAThing"], rows[0].Actions.Select(a => a.Id));
        Assert.True(rows[0].Actions[1].Opens);
    }

    [Fact]
    public void OnlyWhatCostsSomethingIfMissedInterrupts()
    {
        Assert.True((new Insight("a", InsightKind.Money, InsightSeverity.Urgent, "Bill due today", "")).Interrupts());
        Assert.True((new Insight("b", InsightKind.HomeSafety, InsightSeverity.Urgent, "Garage open", "")).Interrupts());
        Assert.True((new Insight("pickup:9:last", InsightKind.PackagePickup, InsightSeverity.Urgent, "Last day", "")).Interrupts());
        Assert.False((new Insight("pickup:9:new", InsightKind.PackagePickup, InsightSeverity.Urgent, "Waiting", "")).Interrupts());
        Assert.False((new Insight("c", InsightKind.Promise, InsightSeverity.Urgent, "You told Robin you'd…", "")).Interrupts());
        Assert.False((new Insight("d", InsightKind.People, InsightSeverity.Urgent, "Haven't talked to…", "")).Interrupts());
    }

    private sealed class NoHttp : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new Fail()) { BaseAddress = new Uri("http://localhost:1/") };

        private sealed class Fail : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
                throw new HttpRequestException("no network in tests");
        }
    }

    [Fact]
    public void EveryLoopStatusAndInsightActionIsAFeedbackSignal()
    {
        foreach (var status in Enum.GetValues<LoopStatus>())
        {
            Assert.Equal(status == LoopStatus.Open ? FeedbackSignal.Undo : Enum.Parse<FeedbackSignal>(status.ToString()), Feedback.Signal(status, null));
        }
        foreach (var action in Enum.GetValues<InsightAction>())
        {
            Assert.Equal(Enum.Parse<FeedbackSignal>(action.ToString()), Feedback.Signal(action));
        }
    }
}
