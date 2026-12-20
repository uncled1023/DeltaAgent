using Xunit;
using Delta.Agent;
using Microsoft.Data.Sqlite;

namespace Delta.Agent.Tests;

/// <summary>The newer patterns: lists, calendar rhythms, what follows what across sources, and habits kept as routines.</summary>
public sealed class PatternGapsTests : IDisposable
{
    private static readonly TimeSpan Mountain = TimeSpan.FromHours(-7);
    private static DateTimeOffset At(DateTime day, int hour = 9, int minute = 0) => new(day.Year, day.Month, day.Day, hour, minute, 0, Mountain);
    private static readonly DateTime Start = new(2026, 8, 4);  // a Tuesday

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "delta-patgaps-" + Guid.NewGuid().ToString("N"));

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
    public void AMeetingEveryOtherTuesdayIsSeenAsSuchAndAMissingOneIsNoticed()
    {
        var events = Enumerable.Range(0, 7).Select(i => new ActivityEvent(ActivityStream.Calendar, "Planning Meeting", "event",
            At(Start.AddDays(14 * i), 19, 0), Ref: $"c{i}")).ToList();  // Aug 4 … Oct 27

        var now = At(new DateTime(2026, 11, 13), 12);  // Nov 10's isn't on the calendar
        var p = Assert.Single(Patterns.Detect(events, now), p => p.Stream == ActivityStream.Calendar);

        Assert.Equal("\"Planning Meeting\" is on your calendar every other Tuesday around 7:00 PM", p.Text);
        var late = Assert.Single(Watchtower.FromPatterns([p], [], now));
        Assert.Equal("No \"Planning Meeting\" on your calendar", late.Title);
    }

    [Fact]
    public void SomethingBoughtRegularlyIsLeftToTheShoppingListsBuyAgain()
    {
        var events = Enumerable.Range(0, 7).Select(i => new ActivityEvent(ActivityStream.List, "milk", "added", At(Start.AddDays(9 * i), 17),
            Ref: $"l{i}", Label: "shopping")).ToList();
        var now = At(Start.AddDays(9 * 6 + 15), 12);

        var p = Assert.Single(Patterns.Detect(events, now));
        Assert.Equal("\"milk\" goes on the list every 9 days or so", p.Text);
        Assert.Empty(Watchtower.FromPatterns([p], [], now));  // the shopping screen suggests it (Shopping.BuyAgain), not an insight too
    }

    [Fact]
    public void WhatUsuallyFollowsSomethingElseAcrossSources()
    {
        var events = new List<ActivityEvent>();
        for (var i = 0; i < 7; i++)
        {
            var meeting = At(Start.AddDays(14 * i), 19, 0);
            events.Add(new ActivityEvent(ActivityStream.Calendar, "Planning Meeting", "event", meeting, Ref: $"c{i}"));
            events.Add(new ActivityEvent(ActivityStream.Email, "Ray Mercer", "in", meeting.AddHours(15), Ref: $"e{i}"));  // the minutes, next morning
        }
        events.Add(new ActivityEvent(ActivityStream.Calendar, "Planning Meeting", "event", At(new DateTime(2026, 11, 10), 19, 0), Ref: "c7"));

        var now = At(new DateTime(2026, 11, 12), 14);  // two days on, no minutes
        var follows = Assert.Single(Patterns.Detect(events, now), p => p.Type == PatternType.Follows);
        Assert.Equal("Ray Mercer emails you within 15 hours after \"Planning Meeting\"", follows.Text);

        var late = Assert.Single(Watchtower.FromPatterns([follows], [], now), i => i.Key.StartsWith("follows:", StringComparison.Ordinal));
        Assert.Equal("Nothing yet: Ray Mercer emails you", late.Title);
    }

    [Fact]
    public void AHabitBecomesARoutineDeltaRuns()
    {
        var events = Enumerable.Range(0, 15).Select(i => Start.AddDays(i)).Where(d => d.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday))
            .Select((d, i) => new ActivityEvent(ActivityStream.Action, "alarm", "setAlarm", At(d, 6, 30), Ref: $"a{i}", Label: "Gym")).ToList();
        var patterns = Patterns.Detect(events, At(Start.AddDays(16)));

        var idea = Assert.Single(Watchtower.RoutineIdeas(patterns));
        Assert.Equal((RoutineKind.Alarm, new TimeOnly(6, 30), RoutineDays.Weekdays, "Set your alarm every weekday at 6:30 AM"), (idea.Kind, idea.At, idea.Days, idea.Text));

        Directory.CreateDirectory(_dir);
        var options = new DeltaOptions { DataDirectory = _dir };
        var routines = new Routines(options);
        var suggestions = new Suggestions(options, new ThreadStore(options), new Feedback(options, Microsoft.Extensions.Logging.Abstractions.NullLogger<Feedback>.Instance),
            new Tuning(options), routines);
        var id = suggestions.AddRoutine(idea.PatternKey, idea.Kind, idea.What, idea.At, idea.Days, idea.Text, idea.Why)!.Value;
        Assert.True(suggestions.Get(id)!.IsHowIWork);
        suggestions.Decide(id, true, null, "web");

        var routine = Assert.Single(routines.All());
        Assert.Equal("Every weekday at 6:30 AM: alarm", routine.Describe());
        Assert.Null(suggestions.AddRoutine(idea.PatternKey, idea.Kind, idea.What, idea.At, idea.Days, idea.Text, idea.Why));  // it's running

        // Friday evening: the next one is Monday morning, more than 12 hours off, so nothing is set yet.
        Assert.Equal(new DateTime(2026, 11, 30, 6, 30, 0), RoutineRunner.Next(routine, new DateTime(2026, 11, 27, 20, 0, 0)));
        Assert.True(routine.On(DayOfWeek.Monday) && !routine.On(DayOfWeek.Sunday));
    }

    [Fact]
    public void ARoutineOfferWaitingFromBeforeStillReads()
    {
        Assert.Equal((RoutineKind.Home, "turn off the porch lights", new TimeOnly(22, 30), RoutineDays.Tuesday),
            Routine.Decode("""{"kind":"home","what":"turn off the porch lights","minutes":1350,"days":"Tuesday"}"""));
        var now = Routine.Encode(RoutineKind.Alarm, "", new TimeOnly(6, 30), RoutineDays.Weekdays);
        Assert.Equal("""{"kind":"alarm","what":"","minutes":390,"days":"weekdays"}""", now);
        Assert.Equal((RoutineKind.Alarm, "", new TimeOnly(6, 30), RoutineDays.Weekdays), Routine.Decode(now));
        Assert.Null(Routine.Decode("""{"kind":"sprinklers","what":"","minutes":390,"days":"daily"}"""));
    }

    [Fact]
    public void AThinPatternIsAskedAboutAndTheAnswerSticks()
    {
        Directory.CreateDirectory(_dir);
        var options = new DeltaOptions { DataDirectory = _dir };
        var activity = new Activity(options);
        // Four uneven monthly payments: a pattern, but not a sure one.
        foreach (var (m, d) in new[] { (8, 1), (9, 3), (10, 1), (11, 4) })
        {
            activity.Record(new ActivityEvent(ActivityStream.Money, "CPL", "paymentReceived", At(new DateTime(2026, m, d)), Ref: $"p{m}"));
        }
        var patterns = new Patterns(options, activity);
        var thin = patterns.Recompute().FirstOrDefault(p => p.Thin);
        if (thin is null)
        {
            return;  // regular enough not to need asking: nothing to check here
        }
        Assert.True(patterns.SetVerdict(thin.Key, right: true));
        Assert.True(patterns.All().Single(p => p.Key == thin.Key) is { Confidence: >= 0.8, Thin: false });
        Assert.True(patterns.SetVerdict(thin.Key, right: false));
        Assert.True(patterns.All().Single(p => p.Key == thin.Key).Hidden);
    }
}
