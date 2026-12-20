using Xunit;
using Delta.Agent;
using Microsoft.Data.Sqlite;

namespace Delta.Agent.Tests;

/// <summary>The memory threshold measured on near misses, and nudges held to one a day.</summary>
public sealed class SelfTuningGapsTests : IDisposable
{
    private static readonly DateTimeOffset T = new(2026, 11, 20, 9, 0, 0, TimeSpan.FromHours(-7));
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "delta-tunegaps-" + Guid.NewGuid().ToString("N"));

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
    public void AMemoryJustMissedAndThenSearchedForCountsAgainstTheThreshold()
    {
        var log = new List<MemoryIndex.Retrieved>();
        for (var i = 0; i < 6; i++)
        {
            var at = T.AddDays(i);
            log.Add(new(at, RetrievalPhase.Context, MemoryKind.Fact, 10 + i, 0.18 + i * 0.005, false));     // just under 0.22: not used
            log.Add(new(at.AddMinutes(1), RetrievalPhase.Search, MemoryKind.Fact, 10 + i, 0.2, true));       // the model had to look for it
            log.Add(new(at, RetrievalPhase.Context, MemoryKind.Topic, 99, 0.15, false));                      // a near miss nobody needed
        }
        log.Add(new(T.AddDays(9), RetrievalPhase.Search, MemoryKind.Fact, 10, 0.2, true));                    // a search days later isn't about that reply

        var misses = SelfTuning.MemoryMisses(log);

        Assert.Equal(6, misses.Count);
        Assert.Equal(0.18, SelfTuning.BetterMemoryScore(misses, 0.22));
        Assert.Null(SelfTuning.BetterMemoryScore(misses.Take(4).ToList(), 0.22));       // too few to say
        Assert.Null(SelfTuning.BetterMemoryScore(misses, 0.19));                        // already about there
    }

    [Fact]
    public void OffTopicMemoriesRaiseTheThresholdWhileTheRelevantStay()
    {
        // At 0.22: the off-topic ones came up at 0.22-0.26, the relevant ones mostly well above.
        var judged = new List<(double, bool)>();
        judged.AddRange(Enumerable.Range(0, 8).Select(i => (0.22 + i * 0.005, false)));
        judged.AddRange(Enumerable.Range(0, 18).Select(i => (0.30 + i * 0.01, true)));
        judged.Add((0.25, true));  // one relevant one low down

        var raise = SelfTuning.HigherMemoryScore(judged, 0.22);

        Assert.NotNull(raise);
        Assert.Equal(0.26, raise!.To);  // leaves out the most off-topic ones and keeps 9 in 10 of the relevant
        Assert.Equal(8, raise.Cut);
        Assert.True(raise.Kept >= 0.9);

        // Too few judged, or the off-topic ones as close as the relevant ones: no change.
        Assert.Null(SelfTuning.HigherMemoryScore(judged.Take(15).ToList(), 0.22));
        var mixed = Enumerable.Range(0, 30).Select(i => (0.22 + i * 0.01, i % 3 == 0)).ToList();
        Assert.Null(SelfTuning.HigherMemoryScore(mixed, 0.22));
        // Never past 0.40.
        Assert.Null(SelfTuning.HigherMemoryScore(judged, 0.40));
    }

    [Fact]
    public void ANudgeOpenedNowAndThenIsHeldToOneADay()
    {
        var seen = new List<SelfTuning.Seen>();
        for (var d = 0; d < 6; d++)
        {
            for (var n = 0; n < 2; n++)
            {
                seen.Add(new("insight:money", T.AddDays(d).AddHours(n * 3), d < 2 && n == 0 ? NotificationReaction.Opened : NotificationReaction.Dismissed, null));
            }
        }

        var plan = SelfTuning.PlanDelivery(seen, [], new TimeOnly(7, 30), new TimeOnly(20, 0), _ => true, []);

        var change = Assert.Single(plan);
        Assert.Equal((Tuning.Limited, "insight:money"), (change.Key, change.Value));
        Assert.Empty(SelfTuning.PlanDelivery(seen, [], new TimeOnly(7, 30), new TimeOnly(20, 0), _ => true, ["insight:money"]));   // already held
    }

    [Fact]
    public void TheMemoryThresholdChangesOnlyWithinItsLimits()
    {
        Directory.CreateDirectory(_dir);
        var options = new DeltaOptions { DataDirectory = _dir };
        var tuning = new Tuning(options);
        Assert.False(tuning.Set(Tuning.MemoryScore, "0.05", TuningBy.User, "too low"));
        Assert.True(tuning.Set(Tuning.MemoryScore, "0.18", TuningBy.User, "measured"));
        Assert.Equal(0.18, options.MemoryMinScore);
        Assert.True(tuning.Set(Tuning.Limited, "insight:money", TuningBy.Delta, "opened 2 of 12"));
        Assert.Equal(["insight:money"], options.NudgeLimits);
    }
}
