using Xunit;
using Delta.Agent;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace Delta.Agent.Tests;

/// <summary>Learning from the user's corrections of loops, against a scratch delta.db (no network: no embeddings).</summary>
public sealed class CorrectionsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "delta-learn-" + Guid.NewGuid().ToString("N"));
    private readonly DeltaOptions _options;
    private readonly Loops _loops;
    private readonly Feedback _feedback;
    private readonly Corrections _corrections;

    public CorrectionsTests()
    {
        Directory.CreateDirectory(_dir);
        _options = new DeltaOptions { DataDirectory = _dir, You = new You { Name = "Jordan" } };
        using (var db = Delta.Agent.Data.EngineDb.Open(_options))
        {
            db.Emails.Add(new StoredEmail
            {
                Account = "personal", Uid = 1, MessageId = "<m1@x>", Person = "Owen Stone", FromName = "Owen Stone", Subject = "Previous Meeting Minutes",
                Summary = "Owen asks Caleb to review the minutes", Addressed = Addressee.SomeoneElse, Date = DateTimeOffset.Now,
            });
            db.SaveChanges();
        }
        _loops = new Loops(_options, NullLogger<Loops>.Instance);
        _feedback = new Feedback(_options, NullLogger<Feedback>.Instance);
        var thread = new ThreadStore(_options);
        var index = new MemoryIndex(new NoHttp(), thread, _options, new Store(_options), NullLogger<MemoryIndex>.Instance);
        _corrections = new Corrections(_options, _loops, index, _feedback, NullLogger<Corrections>.Instance);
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

    private long Email(string what = "Review the minutes", string person = "Owen Stone", string reference = "<m1@x>") =>
        _loops.Add(Loops.Mine, LoopSource.Email, "hgc", person, null, what, null, DateTimeOffset.Now, reference, context: "Previous Meeting Minutes")!.Value;

    [Fact]
    public void DoneMeansRealAndNotForMeMeansWrong()
    {
        var real = Email("Send the roster", reference: "<m2@x>");
        var wrong = Email();

        Assert.True(_corrections.ApplyUserStatus(real, LoopStatus.Done, null, "app"));
        Assert.True(_corrections.ApplyUserStatus(wrong, LoopStatus.NotMine, LoopReason.SomeoneElse, "app"));

        var labels = _corrections.Labels().Select(l => l.Label).ToDictionary(l => l.LoopId);
        Assert.Equal((Corrections.Real, LoopReason.Done), (labels[real].Verdict, labels[real].Reason));
        Assert.Equal((Corrections.Wrong, LoopReason.SomeoneElse), (labels[wrong].Verdict, labels[wrong].Reason));
        Assert.Equal(LoopStatus.NotMine, _loops.Source(wrong)!.Loop.Status);
        // The email's own fields describe it, so similar emails find it.
        Assert.Contains("Email from Owen Stone", labels[wrong].Evidence);
        Assert.Equal("Jordan owes Owen Stone: Review the minutes", labels[wrong].Item);
    }

    [Fact]
    public void UndoTakesTheLessonBackAndWontDoTeachesNothing()
    {
        var id = Email();
        _corrections.ApplyUserStatus(id, LoopStatus.NotMine, LoopReason.NoAsk, "app");
        _corrections.ApplyUserStatus(id, LoopStatus.Open, null, "app");  // the undo bar
        Assert.Empty(_corrections.Labels());
        Assert.Equal(LoopStatus.Open, _loops.Source(id)!.Loop.Status);

        _corrections.ApplyUserStatus(id, LoopStatus.WontDo, null, "app");
        Assert.Empty(_corrections.Labels());
        Assert.Equal([FeedbackSignal.WontDo, FeedbackSignal.Undo, FeedbackSignal.NotMine], _feedback.List(1, FeedbackKind.Loop).Select(f => f.Signal));
    }

    [Fact]
    public void ThingsTheUserAddedByHandAreNeverExamples()
    {
        var id = _loops.Add(Loops.Mine, LoopSource.Manual, "", "Sam", null, "Call Sam", null, DateTimeOffset.Now, null)!.Value;
        _corrections.ApplyUserStatus(id, LoopStatus.Done, null, "app");

        Assert.Empty(_corrections.Labels());
        Assert.Single(_feedback.List(1, FeedbackKind.Loop));
    }

    [Fact]
    public void ConfirmingDeltasClosureLearnsItsReason()
    {
        var id = Email();
        _loops.CloseByDelta(id, LoopReason.SomeoneElse, "Asked of Caleb");
        Assert.Single(_loops.DeltaClosures());
        Assert.Empty(_corrections.Labels());  // Delta's own guess teaches nothing on its own

        _corrections.ApplyUserStatus(id, LoopStatus.NotMine, LoopReason.Confirm, "app");

        Assert.Empty(_loops.DeltaClosures());
        Assert.Equal(LoopStatus.NotMine, _loops.Source(id)!.Loop.Status);
        var label = Assert.Single(_corrections.Labels()).Label;
        Assert.Equal((Corrections.Wrong, LoopReason.SomeoneElse), (label.Verdict, label.Reason));
    }

    [Fact]
    public void ReopeningDeltasClosureIsARealItem()
    {
        var id = Email();
        _loops.CloseByDelta(id, LoopReason.NoAsk, "Just an FYI");

        _corrections.ApplyUserStatus(id, LoopStatus.Open, LoopReason.Reopened, "app");

        Assert.Empty(_loops.DeltaClosures());
        Assert.Equal(LoopStatus.Open, _loops.Source(id)!.Loop.Status);
        Assert.Equal((Corrections.Real, LoopReason.Reopened), (_corrections.Labels().Single().Label.Verdict, _corrections.Labels().Single().Label.Reason));
        Assert.Equal(Corrections.Real, _corrections.VerdictOf(id));  // so the email recheck leaves it alone
    }

    [Fact]
    public void DeletingOneDeltaMadeIsAWrongLabelAndEditsAreLogged()
    {
        var id = Email();
        var before = _loops.Source(id)!.Loop;
        Assert.True(_loops.Edit(id, "Review the minutes by Friday", null, Loops.Theirs));
        _corrections.LearnFromEdit(before, "Review the minutes by Friday", null, Loops.Theirs, "web");
        Assert.Empty(_corrections.Labels());  // an edited loop is still real

        _corrections.LearnFromDelete(id, "web");
        Assert.True(_loops.Delete(id));

        var label = Assert.Single(_corrections.Labels()).Label;
        Assert.Equal((Corrections.Wrong, LoopReason.Other), (label.Verdict, label.Reason));
        var log = _feedback.List(1, FeedbackKind.Loop);
        Assert.Equal([FeedbackSignal.Deleted, FeedbackSignal.Edited], log.Select(f => f.Signal));
        Assert.Contains("direction: mine → theirs", log[1].Detail);
    }

    [Fact]
    public void LoopsClosedBeforeLabelsExistedAreNotExamples()
    {
        var id = Email();
        _loops.SetStatus(id, LoopStatus.Done);  // closed the old way (cleanups used Done for junk too)

        Assert.Empty(_corrections.Labels());
    }

    [Theory]
    [InlineData("done", null, true)]
    [InlineData("wont_do", null, true)]
    [InlineData("open", null, true)]
    [InlineData("open", "reopened", true)]
    [InlineData("not_mine", "someone_else", true)]
    [InlineData("not_mine", "in_the_moment", true)]
    [InlineData("not_mine", "confirm", true)]
    [InlineData("not_mine", "nope", false)]
    [InlineData("notMine", "someoneElse", true)]
    [InlineData("wontDo", null, true)]
    [InlineData("resolved", null, false)]
    [InlineData("done", "someone_else", false)]
    public void OnlyTheStatusesTheAppSendsAreAcceptedInEitherSpelling(string status, string? reason, bool ok) =>
        Assert.Equal(ok, Corrections.ValidStatus(status, reason));

    [Fact]
    public async Task WithoutTheEmbeddingModelTheSamePersonsJudgementsAreUsed()
    {
        var wrong = Email();
        var real = Email("Send the budget", reference: "<m2@x>");
        var other = Email("Call the venue", person: "Dana", reference: "<m3@x>");
        _corrections.ApplyUserStatus(wrong, LoopStatus.NotMine, LoopReason.SomeoneElse, "app");
        _corrections.ApplyUserStatus(real, LoopStatus.Done, null, "app");
        _corrections.ApplyUserStatus(other, LoopStatus.Done, null, "app");

        var similar = await _corrections.SimilarAsync("Email from Owen Stone: can Caleb look at this?", LoopSource.Email, "Owen Stone", CancellationToken.None);

        Assert.Equal([wrong, real], similar.Select(s => s.Label.LoopId).Order());
        var block = Corrections.Format(similar, "Jordan");
        Assert.Contains("WRONG, not Jordan's: it was asked of someone else", block);
        Assert.Contains("RIGHT: a real item (Jordan did it)", block);
        Assert.StartsWith("--- Jordan's own judgements", block);
    }

    [Fact]
    public async Task NoLabelsNoBlock()
    {
        Assert.Equal("", await _corrections.PromptBlockAsync("anything", LoopSource.Email, "Owen Stone", CancellationToken.None));
    }

    [Fact]
    public void WrongWayRoundSaysWhichWay()
    {
        var mine = new LoopLabel(1, Corrections.Wrong, LoopReason.WrongDirection, LoopSource.Email, Loops.Mine, "Ana", "", "", DateTimeOffset.Now);
        var theirs = mine with { Direction = Loops.Theirs };
        Assert.Contains("the other person owed this to Jordan", Corrections.Judgement(mine, "Jordan"));
        Assert.Contains("Jordan owed this", Corrections.Judgement(theirs, "Jordan"));
    }

    [Fact]
    public void NotificationReactionsAreMatchedToTheOutbox()
    {
        var outbox = new Outbox(_options);
        var before = outbox.Add(NotificationKind.Brief, "Yesterday", "…", "brief-0");
        Thread.Sleep(5);
        _feedback.Record(FeedbackKind.Notification, "0", FeedbackSignal.Opened, via: "phone");  // the phone starts reporting
        var opened = outbox.Add(NotificationKind.Brief, "Morning", "…", "brief-1");
        var ignored = outbox.Add(NotificationKind.Nudge, "Due today", "…", "due-1");
        _feedback.Record(FeedbackKind.Notification, opened.ToString(), FeedbackSignal.Dismissed, via: "phone");
        _feedback.Record(FeedbackKind.Notification, opened.ToString(), FeedbackSignal.Opened, via: "phone");

        var reactions = _feedback.NotificationReactions(1).ToDictionary(r => r.Id, r => r.Reaction);
        Assert.Equal(NotificationReaction.Opened, reactions[opened]);  // opened beats dismissed
        Assert.Equal(NotificationReaction.None, reactions[ignored]);
        Assert.Equal(NotificationReaction.Untracked, reactions[before]);  // sent before the phone reported anything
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
}
