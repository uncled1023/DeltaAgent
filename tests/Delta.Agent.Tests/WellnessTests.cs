using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Delta.Agent.Data;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Delta.Agent.Tests;

/// <summary>Wellness: what's typed in beside what a watch says, fetching from a source, and the pages' routes.</summary>
public sealed class WellnessTests : IDisposable
{
    private static readonly DateOnly Today = DateOnly.FromDateTime(DateTime.Today);

    private readonly string _dir = Directory.CreateTempSubdirectory("delta-wellness-").FullName;
    private readonly DeltaOptions _options;
    private readonly HealthStore _health;
    private readonly Watch _watch;
    private readonly HealthSync _sync;

    public WellnessTests()
    {
        _options = new DeltaOptions { DataDirectory = _dir, Compartment = "personal" };
        _health = new HealthStore(_options);
        _watch = new Watch(_health);
        _sync = new HealthSync(_health, [_watch], NullLogger<HealthSync>.Instance);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private List<StoredChange> Logged()
    {
        using var db = EngineDb.Open(_options);
        return [.. db.Changes.OrderBy(c => c.Id)];
    }

    [Fact]
    public void WhatsTypedFillsInButNeverReplacesAWatch()
    {
        _health.UpsertDaily(Today, HealthSource.Garmin, new HealthDailyPatch(SleepMinutes: 430, RestingHr: 52));
        var (row, kept) = _health.SetByHand(Today, new HealthDailyPatch(SleepMinutes: 600, Steps: 5000), []);
        Assert.Equal((430, 5000), (row!.SleepMinutes, row.Steps));
        Assert.Equal(["sleepMinutes"], kept);

        // Taken away again, and only that.
        (row, _) = _health.SetByHand(Today, new HealthDailyPatch(), ["steps", "sleepMinutes"]);
        Assert.Equal((430, null), (row!.SleepMinutes, row.Steps));

        // The watch's own number replaces a typed one, when it comes.
        _health.SetByHand(Today, new HealthDailyPatch(Steps: 5000), []);
        Assert.Equal(7000, _health.UpsertDaily(Today, HealthSource.Garmin, new HealthDailyPatch(Steps: 7000)).Steps);

        // A day with nothing left of it is gone.
        var before = Today.AddDays(-3);
        _health.SetByHand(before, new HealthDailyPatch(Steps: 1), []);
        Assert.Null(_health.SetByHand(before, new HealthDailyPatch(), ["steps"]).Day);
        Assert.Null(_health.Day(before));
    }

    [Fact]
    public void TheLogHasWhatYouTypedNotWhatAWatchSent()
    {
        _health.UpsertDaily(Today, HealthSource.Garmin, new HealthDailyPatch(SleepMinutes: 430));
        _health.UpsertWorkout("g1", HealthSource.Garmin, DateTimeOffset.Now.AddHours(-5), 40, "running");
        _health.UpdateConnectorState("watch", lastSync: DateTimeOffset.Now);
        Assert.Empty(Logged());

        _health.SetByHand(Today, new HealthDailyPatch(Steps: 5000), []);
        var yoga = _health.UpsertWorkout("m1", HealthSource.Manual, DateTimeOffset.Now.AddHours(-2), 30, "Yoga");
        _health.SetEnabled("watch", false);
        Assert.True(_health.DeleteWorkout(yoga.Id));
        Assert.Equal([("healthDay", ChangeAction.Changed), ("workout", ChangeAction.Created), ("healthSource", ChangeAction.Changed), ("workout", ChangeAction.Deleted)],
            Logged().Select(c => (c.Kind, c.Action)));
    }

    private ChangeLog Log()
    {
        var services = new ServiceCollection().AddSingleton(_health).AddSingleton<IChangeReverter, HealthDayReverter>().AddSingleton<IChangeGuard, WorkoutGuard>().BuildServiceProvider();
        return new ChangeLog(_options, new Feedback(_options, NullLogger<Feedback>.Instance), NullLogger<ChangeLog>.Instance, services);
    }

    [Fact]
    public void UndoingWhatYouTypedLeavesTheWatchsNumbers()
    {
        var log = Log();
        // A day that began as yours, and the watch filled in after.
        _health.SetByHand(Today, new HealthDailyPatch(Steps: 5000), []);
        _health.UpsertDaily(Today, HealthSource.Garmin, new HealthDailyPatch(SleepMinutes: 430, RestingHr: 52));
        Assert.True(log.Revert(Logged()[^1].Id).Ok);
        var row = _health.Day(Today)!;
        Assert.Equal((430, 52, null), (row.SleepMinutes, row.RestingHr, row.Steps));

        // The watch's still can't be typed over: whose they are wasn't put back with it.
        Assert.Equal(["restingHr"], _health.SetByHand(Today, new HealthDailyPatch(RestingHr: 99), []).Kept);

        // Undoing the undo brings yours back; the watch having it by then stands.
        Assert.True(log.Revert(Logged()[^1].Id).Ok);
        Assert.Equal(5000, _health.Day(Today)!.Steps);
        _health.UpsertDaily(Today, HealthSource.Garmin, new HealthDailyPatch(Steps: 7100));
        Assert.False(log.Revert(Logged()[^1].Id, force: true).Ok);
        Assert.Equal(7100, _health.Day(Today)!.Steps);
    }

    [Fact]
    public void UndoingATypedDaySaysWhatWasTypedSince()
    {
        var log = Log();
        var day = Today.AddDays(-2);
        _health.SetByHand(day, new HealthDailyPatch(Steps: 5000, HrvMs: 60.5), []);
        var first = Logged()[^1].Id;
        _health.SetByHand(day, new HealthDailyPatch(Steps: 6000), []);
        var asked = log.Revert(first);
        Assert.False(asked.Ok);
        Assert.Contains("6000", Assert.Single(asked.Conflicts!));
        Assert.Equal(6000, _health.Day(day)!.Steps);
        Assert.True(log.Revert(Logged()[^1].Id).Ok);
        Assert.Equal((5000, 60.5), (_health.Day(day)!.Steps, _health.Day(day)!.HrvMs));
        // Taken away altogether, and brought back.
        _health.SetByHand(day, new HealthDailyPatch(), ["steps", "hrvMs"]);
        Assert.Null(_health.Day(day));
        Assert.True(log.Revert(Logged()[^1].Id).Ok);
        Assert.Equal((5000, 60.5), (_health.Day(day)!.Steps, _health.Day(day)!.HrvMs));
    }

    [Fact]
    public void UndoingAWorkoutTheWatchHasTooLeavesIt()
    {
        var log = Log();
        var start = DateTimeOffset.Now.AddHours(-3);
        var typed = _health.UpsertWorkout("m1", HealthSource.Manual, start, 40, "Run");
        var added = Logged()[^1].Id;
        _health.UpsertWorkout("g1", HealthSource.Garmin, start.AddMinutes(1), 41, "running");
        Assert.False(log.Revert(added, force: true).Ok);
        Assert.Equal(typed.Id, Assert.Single(_health.RecentWorkouts()).Id);

        // Deleted, and the watch has it since: not brought back beside it.
        var yoga = _health.UpsertWorkout("m2", HealthSource.Manual, start.AddDays(-1), 30, "Yoga");
        _health.DeleteWorkout(yoga.Id);
        var deleted = Logged()[^1].Id;
        _health.UpsertWorkout("g2", HealthSource.Garmin, start.AddDays(-1), 30, "yoga");
        Assert.False(log.Revert(deleted).Ok);
        Assert.Equal(2, _health.RecentWorkouts().Count);
        var row = _health.UpsertWorkout("m3", HealthSource.Manual, start.AddDays(-2), 30, "Rowing");
        _health.DeleteWorkout(row.Id);
        Assert.True(log.Revert(Logged()[^1].Id).Ok);
        Assert.Equal(3, _health.RecentWorkouts().Count);
    }

    [Fact]
    public void ADayNothingIsKnownOfIsNotADay()
    {
        _health.UpsertDaily(Today.AddDays(-1), HealthSource.Garmin, new HealthDailyPatch(Steps: 900));
        _health.UpsertDaily(Today, HealthSource.Garmin, new HealthDailyPatch(HrvStatus: "NONE"));
        Assert.Null(_health.Day(Today));
        Assert.Equal(Today.AddDays(-1), Assert.Single(_health.RecentDays()).Day);
    }

    [Fact]
    public async Task TypingWhileItFetchesLosesNeither()
    {
        for (var i = 0; i < 15; i++)
        {
            var day = Today.AddDays(-i);
            await Task.WhenAll(
                Task.Run(() => _health.SetByHand(day, new HealthDailyPatch(Steps: 5000), [])),
                Task.Run(() => _health.UpsertDaily(day, HealthSource.Garmin, new HealthDailyPatch(RestingHr: 52))));
            var sources = JsonNode.Parse(_health.Day(day)!.SourceSummaryJson)!;
            Assert.Equal(("manual", "garmin"), ((string?)sources["steps"], (string?)sources["restingHr"]));
        }
    }

    [Fact]
    public async Task WhatItDidntAnswerForIsAskedForAgain()
    {
        var old = Today.AddDays(-17);
        _watch.Missed = [old];
        await _sync.Start(_watch);
        var state = _health.Connector("watch")!;
        Assert.NotNull(state.LastSync);
        Assert.Contains("1 of 30 days", state.LastError);
        _watch.Missed = [];
        await _sync.Start(_watch);
        Assert.Equal([Today, Today.AddDays(-1), Today.AddDays(-2), old], _watch.Days);
        Assert.Equal(("", ""), (_health.Connector("watch")!.Cursor, _health.Connector("watch")!.LastError));
        // One too long ago is let go.
        Assert.Equal(3, HealthSync.Days(new HealthConnectorState { Connector = "watch", LastSync = DateTimeOffset.Now, Cursor = $"{Today.AddDays(-40):yyyy-MM-dd}" }, DateTimeOffset.Now).Count);
        Assert.Equal([new DateOnly(2026, 12, 3)], GarminConnector.Missed("""{"days":[],"missed":["2026-12-03"]}"""));
    }

    [Fact]
    public void AnEveningIsNotLowRecovery()
    {
        Assert.False(HealthStore.IsLowReadiness(new HealthDaily { SleepMinutes = 460, BodyBatteryHigh = 88, BodyBatteryNow = 12 }));
        Assert.True(HealthStore.IsLowReadiness(new HealthDaily { SleepMinutes = 460, BodyBatteryHigh = 31, BodyBatteryNow = 12 }));
        Assert.True(HealthStore.IsLowReadiness(new HealthDaily { HrvStatus = "POOR" }));
        var none = new HealthDaily { SleepMinutes = 460, HrvStatus = "NONE" };
        Assert.Null(HealthStore.Hrv(none));
        Assert.DoesNotContain("HRV", HealthStore.ComputeReadinessNote(none));
        Assert.Equal("Unbalanced", HealthStore.Hrv(new HealthDaily { HrvStatus = "UNBALANCED" }));
    }

    [Fact]
    public void TwoFromOneSourceAreTwoAndDistancesAreRight()
    {
        var start = DateTimeOffset.Now.AddHours(-3);
        _health.UpsertWorkout("a", HealthSource.Garmin, start, 5, "running", distanceMeters: 1609.344 * 5.26);
        _health.UpsertWorkout("b", HealthSource.Garmin, start.AddMinutes(6), 5, "running");
        Assert.Equal(2, _health.RecentWorkouts().Count);
        Assert.Contains("5.3 mi", _health.Summary());
    }

    [Fact]
    public void ItAsksForWhatItMissed()
    {
        var now = DateTimeOffset.Now;
        Assert.Equal(HealthSync.MostDays, HealthSync.Lookback(null, now));
        Assert.Equal(3, HealthSync.Lookback(now.AddHours(-2), now));
        Assert.Equal(12, HealthSync.Lookback(now.AddDays(-9.5), now));
        Assert.Equal(HealthSync.MostDays, HealthSync.Lookback(now.AddDays(-200), now));
    }

    [Fact]
    public async Task OneFetchAtATimeAndAFailedOneSaysWhy()
    {
        _watch.Hold = new TaskCompletionSource();
        var first = _sync.Start(_watch);
        Assert.Same(first, _sync.Start(_watch));
        Assert.True(_sync.Syncing("watch"));
        _watch.Hold.SetResult();
        await first;
        Assert.False(_sync.Syncing("watch"));
        Assert.Equal([30], _watch.Asked);
        var last = _health.Connector("watch")!.LastSync;
        Assert.NotNull(last);

        _watch.Fails = new InvalidOperationException("Sign in again.");
        await _sync.Start(_watch);
        Assert.Equal(("Sign in again.", last), (_health.Connector("watch")!.LastError, _health.Connector("watch")!.LastSync));
        _watch.Fails = null;
        await _sync.Start(_watch);
        Assert.Equal("", _health.Connector("watch")!.LastError);
    }

    [Fact]
    public async Task ThePagesRoutes()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        builder.Services.AddSingleton(_options).AddSingleton(_health).AddSingleton(_sync);
        await using var app = builder.Build();
        HealthApi.MapEngine(app.MapGroup("/api"));
        await app.StartAsync();
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.First() + "/api/") };
        async Task<JsonNode> Get(string path) => (await http.GetFromJsonAsync<JsonNode>(path))!;
        async Task<(HttpStatusCode Status, JsonNode? Body)> Send(HttpMethod method, string path, object? body = null)
        {
            using var request = new HttpRequestMessage(method, path) { Content = body is null ? null : JsonContent.Create(body) };
            using var response = await http.SendAsync(request);
            var text = await response.Content.ReadAsStringAsync();
            return (response.StatusCode, text.Length > 0 ? JsonNode.Parse(text) : null);
        }

        // The range counts days, today among them.
        _health.UpsertDaily(Today, HealthSource.Garmin, new HealthDailyPatch(SleepMinutes: 300, HrvStatus: "BALANCED"));
        _health.UpsertDaily(Today.AddDays(-6), HealthSource.Garmin, new HealthDailyPatch(Steps: 1));
        _health.UpsertDaily(Today.AddDays(-7), HealthSource.Garmin, new HealthDailyPatch(Steps: 1));
        Assert.Equal(2, (await Get("wellness?days=7"))["days"]!.AsArray().Count);
        var page = await Get("wellness?days=90");
        Assert.Equal(3, page["days"]!.AsArray().Count);
        var day = page["days"]![0]!;
        Assert.Equal((true, "Balanced", "garmin"), ((bool)day["low"]!, (string?)day["hrvStatus"], (string?)day["sources"]!["sleepMinutes"]));
        Assert.StartsWith("5h", (string?)day["note"]);
        Assert.Contains(page["fields"]!.AsArray(), f => (string?)f!["name"] == "steps");

        // Typing in a day.
        var path = $"health/days/{Today:yyyy-MM-dd}";
        var (status, saved) = await Send(HttpMethod.Put, path, new { values = new { sleepMinutes = 480, steps = 6000 } });
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal((300, 6000, "Sleep"), ((int)saved!["day"]!["sleepMinutes"]!, (int)saved["day"]!["steps"]!, (string?)saved["kept"]![0]));
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Put, path, new { values = new Dictionary<string, int?> { ["steps"] = null } })).Status);
        Assert.Null((await Get("wellness"))["days"]![0]!["steps"]);
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(HttpMethod.Put, path, new { values = new { restingHr = 900 } })).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(HttpMethod.Put, path, new { values = new { bodyBatteryNow = 50 } })).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(HttpMethod.Put, path, new { values = new { sleepMinutes = 300, deepMinutes = 200, remMinutes = 200 } })).Status);
        // The watch says 5 hours: what's typed has to fit in that, sent with it or not.
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(HttpMethod.Put, path, new { values = new { deepMinutes = 360 } })).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(HttpMethod.Put, path, new { values = new { sleepMinutes = 480, deepMinutes = 360 } })).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(HttpMethod.Put, $"health/days/{Today.AddDays(1):yyyy-MM-dd}", new { values = new { steps = 1 } })).Status);

        // Workouts: one the watch has isn't added twice, and only a typed one can be deleted.
        var start = DateTimeOffset.Now.AddHours(-4);
        var run = _health.UpsertWorkout("g1", HealthSource.Garmin, start, 40, "running");
        var (_, same) = await Send(HttpMethod.Post, "health/workouts", new { activityType = "Run", start = start.AddMinutes(3), durationMinutes = 41 });
        Assert.Equal((run.Id, "garmin"), ((long)same!["id"]!, (string?)same["source"]));
        Assert.Equal(HttpStatusCode.Conflict, (await Send(HttpMethod.Delete, $"health/workouts/{run.Id}")).Status);
        var (_, yoga) = await Send(HttpMethod.Post, "health/workouts", new { activityType = "Yoga", start = start.AddHours(2), durationMinutes = 30 });
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Delete, $"health/workouts/{yoga!["id"]}")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Delete, $"health/workouts/{yoga["id"]}")).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(HttpMethod.Post, "health/workouts", new { activityType = "Yoga", start, durationMinutes = 0 })).Status);

        // Fetching: once it's on and connected.
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Post, "health/connectors/watch/sync")).Status);
        await _sync.Start(_watch);
        Assert.NotNull((await Get("wellness"))["sources"]![0]!["lastSync"]);
        var (_, off) = await Send(HttpMethod.Put, "health/connectors/watch", new { enabled = false });
        Assert.False((bool)off!["enabled"]!);
        Assert.Equal(HttpStatusCode.Conflict, (await Send(HttpMethod.Post, "health/connectors/watch/sync")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(HttpMethod.Post, "health/connectors/other/sync")).Status);

        // The phone's: taken until it's turned off.
        var sent = new { source = "healthConnect", days = new[] { new { day = $"{Today.AddDays(-20):yyyy-MM-dd}", steps = 10 } } };
        Assert.Equal(1, (int)(await Send(HttpMethod.Post, "health/ingest", sent)).Body!["ingested"]!);
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Put, "health/connectors/healthConnect", new { enabled = false })).Status);
        Assert.Equal(0, (int)(await Send(HttpMethod.Post, "health/ingest", sent)).Body!["ingested"]!);
    }

    private sealed class Watch(HealthStore health) : IHealthConnector
    {
        public List<int> Asked { get; } = [];

        public IReadOnlyList<DateOnly> Days { get; private set; } = [];

        public IReadOnlyList<DateOnly> Missed { get; set; } = [];

        public TaskCompletionSource? Hold { get; set; }

        public Exception? Fails { get; set; }

        public string Name => "watch";

        public string Title => "Watch";

        public HealthSource Source => HealthSource.Garmin;

        public string Unavailable => "";

        public async Task<HealthFetch> SyncAsync(IReadOnlyList<DateOnly> days, CancellationToken ct)
        {
            Asked.Add(days.Count);
            Days = days;
            await (Hold?.Task ?? Task.CompletedTask);
            if (Fails is not null)
            {
                throw Fails;
            }
            health.UpsertDaily(Today, HealthSource.Garmin, new HealthDailyPatch(RestingHr: 50));
            return new HealthFetch(1, Missed);
        }
    }
}
