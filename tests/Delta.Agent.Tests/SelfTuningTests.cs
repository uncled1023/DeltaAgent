using Xunit;
using Delta.Agent;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace Delta.Agent.Tests;

/// <summary>What Delta may change about itself, how it measures that, and undoing it.</summary>
public sealed class SelfTuningTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "delta-tune-" + Guid.NewGuid().ToString("N"));
    private readonly DeltaOptions _options;
    private readonly Tuning _tuning;
    private readonly Suggestions _suggestions;

    public SelfTuningTests()
    {
        Directory.CreateDirectory(_dir);
        _options = new DeltaOptions { DataDirectory = _dir, You = new You { Name = "Jordan" } };
        _tuning = new Tuning(_options);
        var feedback = new Feedback(_options, NullLogger<Feedback>.Instance);
        _suggestions = new Suggestions(_options, new ThreadStore(_options), feedback, _tuning, new Routines(_options));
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

    private static readonly DateTimeOffset Start = new(2026, 11, 1, 7, 30, 0, TimeSpan.FromHours(-7));

    private static List<SelfTuning.Seen> Sent(string kind, int count, NotificationReaction reaction, double openedAfterMinutes = -1) =>
        [.. Enumerable.Range(0, count).Select(i => new SelfTuning.Seen(kind, Start.AddDays(i), reaction,
            openedAfterMinutes >= 0 ? Start.AddDays(i).AddMinutes(openedAfterMinutes) : null))];

    [Fact]
    public void AKindOfNudgeYouKeepIgnoringStopsBeingPushed()
    {
        var seen = Sent("due", 9, NotificationReaction.Dismissed).Concat(Sent("insight:money", 9, NotificationReaction.Opened, 5)).ToList();

        var plan = SelfTuning.PlanDelivery(seen, [], new TimeOnly(7, 30), new TimeOnly(20, 0), _ => true);

        var change = Assert.Single(plan);
        Assert.Equal((Tuning.Muted, "due"), (change.Key, change.Value));
        Assert.Contains("opened 0 of the last 9", change.Why);
    }

    [Fact]
    public void HomeAlarmsWatchesBriefsAndRemindersAreNeverMuted()
    {
        var seen = Sent("insight:home-safety", 10, NotificationReaction.None).Concat(Sent("insight:watch", 10, NotificationReaction.None)).Concat(Sent("person", 10, NotificationReaction.None))
            .Concat(Sent("brief:evening", 10, NotificationReaction.Dismissed)).ToList();
        Assert.Empty(SelfTuning.PlanDelivery(seen, [], new TimeOnly(7, 30), new TimeOnly(20, 0), _ => true));
        Assert.False(Tuning.Mutable("insight:home-open"));
        Assert.True(Tuning.Mutable("insight:birthday"));
    }

    [Fact]
    public void NothingChangesUntilThePhoneReportsReactions()
    {
        Assert.Empty(SelfTuning.PlanDelivery(Sent("due", 12, NotificationReaction.None), [], new TimeOnly(7, 30), new TimeOnly(20, 0), _ => true));
    }

    [Fact]
    public void ABriefYouOpenLateMovesLaterWithinLimits()
    {
        var plan = SelfTuning.PlanDelivery(Sent("brief:morning", 7, NotificationReaction.Opened, 70), [], new TimeOnly(7, 30), new TimeOnly(20, 0), _ => true);
        Assert.Equal((Tuning.MorningBrief, "08:30"), (plan.Single().Key, plan.Single().Value));  // 60 minutes at most at a time

        plan = SelfTuning.PlanDelivery(Sent("brief:morning", 7, NotificationReaction.Opened, 50), [], new TimeOnly(10, 15), new TimeOnly(20, 0), _ => true);
        Assert.Equal("10:30", plan.Single().Value);  // never past 10:30

        Assert.Empty(SelfTuning.PlanDelivery(Sent("brief:morning", 7, NotificationReaction.Opened, 30), [], new TimeOnly(7, 30), new TimeOnly(20, 0), _ => true));  // not late enough
        Assert.Empty(SelfTuning.PlanDelivery(Sent("brief:morning", 4, NotificationReaction.Opened, 90), [], new TimeOnly(7, 30), new TimeOnly(20, 0), _ => true));  // too few
    }

    private static float[] V(params float[] v)
    {
        var n = (float)Math.Sqrt(v.Sum(x => x * x));
        return [.. v.Select(x => x / n)];
    }

    private static LoopLabel Label(long id, bool wrong) =>
        new(id, wrong ? Corrections.Wrong : Corrections.Real, wrong ? LoopReason.SomeoneElse : LoopReason.Done, LoopSource.Email, Loops.Mine, "Someone", "evidence", "item",
            Start.AddDays(id), $"msg-{id}");

    [Fact]
    public void TheReCheckThresholdIsWhereWrongItemsSeparateFromRealOnes()
    {
        // Wrong items sit close together (about 0.8 alike); real ones are about 0.5 alike to them.
        var labels = new List<(LoopLabel, float[]?)>();
        for (var i = 0; i < 8; i++)
        {
            labels.Add((Label(i, wrong: true), V(1, 0.5f + i * 0.02f, 0)));
        }
        for (var i = 8; i < 20; i++)
        {
            labels.Add((Label(i, wrong: false), V(0.6f, 0, 1 + (i % 3) * 0.1f)));
        }

        var r = SelfTuning.BestReviewScore(labels, current: 0.90)!;

        Assert.Equal((8, 0), (r.CaughtBest, r.RealBest));
        Assert.True(r.Best is > 0.6 and <= 0.9, $"best {r.Best}");
        Assert.True(r.F1Best > r.F1Now || r.CaughtNow == 8);
        Assert.Null(SelfTuning.BestReviewScore(labels.Take(10).ToList(), 0.7));  // too few to measure
    }

    [Fact]
    public void RulesAreDraftedAndTriedOnSeparateMessages()
    {
        var labels = Enumerable.Range(0, 40).Select(i => Label(i, i % 3 == 0) with { SourceRef = $"msg-{i / 2}" }).ToList();
        var (train, test) = SelfTuning.Split(labels);

        Assert.Equal(40, train.Count + test.Count);
        Assert.Empty(train.Select(l => l.SourceRef).Intersect(test.Select(l => l.SourceRef)));
        Assert.Equal(train.Select(l => l.LoopId), SelfTuning.Split(labels).Train.Select(l => l.LoopId));  // the same split every time
    }

    [Fact]
    public void ADraftMustBeRightMoreOftenAndMissNoMoreRealItems()
    {
        Assert.True(SelfTuning.Better(new(16, 20, 10, 10), new(13, 20, 10, 10)));
        Assert.False(SelfTuning.Better(new(14, 20, 10, 10), new(13, 20, 10, 10)));   // not by enough
        Assert.False(SelfTuning.Better(new(17, 20, 8, 10), new(13, 20, 9, 10)));    // loses a real item
        Assert.False(SelfTuning.Better(new(7, 7, 3, 3), new(3, 7, 3, 3)));          // too few to tell
    }

    [Fact]
    public void ASettingChangesOnlyWithinItsLimitsAndCanBeUndone()
    {
        Assert.False(_tuning.Set(Tuning.ReviewScore, "0.40", TuningBy.Delta, "too low"));
        Assert.False(_tuning.Set(Tuning.Muted, "insight:home-safety", TuningBy.Delta, "never"));
        Assert.True(_tuning.Set(Tuning.ReviewScore, "0.66", TuningBy.User, "measured"));
        Assert.Equal(0.66, _options.ReviewMinScore);

        // Survives a restart.
        var options = new DeltaOptions { DataDirectory = _dir };
        _ = new Tuning(options);
        Assert.Equal(0.66, options.ReviewMinScore);

        Assert.True(_tuning.Undo(Tuning.ReviewScore));
        Assert.Equal(0.70, _options.ReviewMinScore);
        Assert.True(_tuning.WasUndone(Tuning.ReviewScore, "0.66"));
        Assert.False(_tuning.Undo(Tuning.ReviewScore));  // nothing left to undo
    }

    [Fact]
    public void KeepingAProposedSettingAppliesItAndTheRulesCanBeReworded()
    {
        var id = _suggestions.AddTuning(Tuning.Guidance, "• Asks to a group aren't Jordan's unless Jordan is named.", "• Asks to a group aren't Jordan's unless Jordan is named.",
            "Right on 16 of 20 (now 13).")!.Value;
        Assert.Null(_suggestions.AddTuning(Tuning.Guidance, "• Asks to a group aren't Jordan's unless Jordan is named.", "same", "again"));  // already waiting

        _suggestions.Decide(id, true, "• Group asks aren't Jordan's unless Jordan is named or decides.", "web");

        Assert.Equal("• Group asks aren't Jordan's unless Jordan is named or decides.", _options.ExtractionGuidance);
        Assert.Equal(id, _tuning.Last(Tuning.Guidance)!.SuggestionId);
        Assert.Contains("Group asks", Corrections.GuidanceNote("Jordan", _options.ExtractionGuidance));
        Assert.Equal("", Corrections.GuidanceNote("Jordan", ""));
    }

    [Fact]
    public void ANumberIsKeptAsMeasuredAndATurnedDownChangeIsntOfferedAgainSoon()
    {
        var id = _suggestions.AddTuning(Tuning.ReviewScore, "0.66", "Re-check from 0.66", "Measured.")!.Value;
        _suggestions.Decide(id, true, "0.10", "web");  // a reworded number is ignored
        Assert.Equal(0.66, _options.ReviewMinScore);

        var other = _suggestions.AddTuning(Tuning.ReviewScore, "0.75", "Re-check from 0.75", "Measured.")!.Value;
        _suggestions.Decide(other, false, null, "web");
        Assert.Null(_suggestions.AddTuning(Tuning.ReviewScore, "0.75", "Re-check from 0.75", "Measured again."));
        Assert.Equal(0.66, _options.ReviewMinScore);
    }

    [Fact]
    public void NotificationsAreSortedIntoKinds()
    {
        Assert.Equal("brief:morning", Proactive.NudgeKind("delta-brief", "Good morning"));
        Assert.Equal("brief:evening", Proactive.NudgeKind("delta-brief", "Evening wrap-up"));
        Assert.Equal("place", Proactive.NudgeKind("delta-place-12"));
        Assert.Equal("insight:money", Proactive.NudgeKind("insight-7", insightKind: id => id == 7 ? "money" : null));
        Assert.Equal("due", Proactive.NudgeKind("delta-due"));
    }

    [Fact]
    public async Task EachSealedWorkspaceWritesItsOwnPartOfTheBrief()
    {
        var asked = new List<(string Name, string Question)>();
        Task<Delta.Workspaces.WorkspaceAnswer> Ask(string name, string question, CancellationToken ct)
        {
            lock (asked)
            {
                asked.Add((name, question));
            }
            return Task.FromResult(name switch
            {
                "work" => new Delta.Workspaces.WorkspaceAnswer("a heavy day, 5 meetings, out at 6", "work:abc", null),
                "lab" => new Delta.Workspaces.WorkspaceAnswer("", null, "The lab workspace didn't answer within 2 minutes."),
                _ => throw new InvalidOperationException("down"),
            });
        }
        var parts = await Proactive.BriefPartsAsync(["work", "lab", "broken"], Ask, BriefKind.Morning,
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, CancellationToken.None);

        // Asked together, each the same fixed question; one that can't answer just has no part.
        Assert.Equal(["broken", "lab", "work"], asked.Select(a => a.Name).Order());
        Assert.All(asked, a => Assert.Contains("morning brief", a.Question));
        var part = Assert.Single(parts);
        Assert.Equal(new BriefPart("work", "a heavy day, 5 meetings, out at 6", "work:abc"), part);

        // Kept with the brief, so a rewrite of today's copy doesn't ask again, and Today shows the sealed part.
        var brief = new Brief(BriefKind.Morning, DateTimeOffset.Now, "A full day.", [], parts);
        var back = System.Text.Json.JsonSerializer.Deserialize<Brief>(System.Text.Json.JsonSerializer.Serialize(brief))!;
        Assert.Equal(part, Assert.Single(back.Parts!));
    }
}
