using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Delta.Agent;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Delta.Agent.Tests;

/// <summary>
/// The Actions page (stage B): how far Delta may go is followed, each thing is done once, what starts a playbook really does,
/// and the routes the pages use. Its days are fixed ones: what waits is asked as of then, since it expires after 48 hours.
/// </summary>
public sealed class PlaybookTests : IDisposable
{
    private static readonly DateTimeOffset Noon = new(2026, 12, 21, 12, 0, 0, TimeSpan.FromHours(-8));

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "delta-playbooks-" + Guid.NewGuid().ToString("N"));
    private readonly DeltaOptions _options;
    private readonly Feedback _feedback;
    private readonly Outbox _outbox;
    private readonly Suggestions _suggestions;
    private readonly Insights _insights;
    private readonly Executor _exec = new();
    private readonly Actions _actions;
    private readonly MailOutbox _mail;
    private readonly Playbooks _playbooks;

    public PlaybookTests()
    {
        Directory.CreateDirectory(_dir);
        _options = new DeltaOptions
        {
            DataDirectory = _dir, Engine = true, PictureOut = "full", DryRunTools = true, QuietStart = "22:00", QuietEnd = "07:00",
            You = new You { Name = "Jordan", TimeZone = "America/Los_Angeles" },
        };
        _feedback = new Feedback(_options, NullLogger<Feedback>.Instance);
        _outbox = new Outbox(_options);
        _suggestions = new Suggestions(_options, new ThreadStore(_options), _feedback, new Tuning(_options), new Routines(_options));
        _insights = new Insights(_options, _feedback);
        _actions = new Actions(_options, _feedback, _suggestions, _outbox, _exec, NullLogger<Actions>.Instance);
        _mail = new MailOutbox(_options, _actions, _outbox);
        _playbooks = new Playbooks(_options, _actions, _mail, NullLogger<Playbooks>.Instance, _outbox);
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

    // ---- how far Delta may go ----

    private List<StoredInsight> Found(string key, InsightKind kind, string title, string detail = "") =>
        _insights.Report([kind], [new Insight(key, kind, InsightSeverity.Soon, title, detail)]);

    [Theory]
    [InlineData(AutonomyTier.Inform, null, 0, 0)]
    [InlineData(AutonomyTier.Stage, ActionStatus.Staged, 0, 0)]
    [InlineData(AutonomyTier.ActAndNotify, ActionStatus.Executed, 1, 1)]
    [InlineData(AutonomyTier.Autonomous, ActionStatus.Executed, 1, 0)]
    public async Task AFindingIsHandledAsFarAsTheUserLetsIt(AutonomyTier tier, ActionStatus? status, int done, int told)
    {
        _actions.SetTier("ha:lockDoor", tier);
        var before = _outbox.Since(DateTimeOffset.MinValue).Count;
        await _actions.ForInsightsAsync(Found("open:lock.front:1", InsightKind.HomeOpen, "Front door is unlocked"), CancellationToken.None);
        Assert.Equal(status, _actions.Recent(5).SingleOrDefault()?.Status);
        Assert.Equal(done, _exec.Executed.Count);
        Assert.Equal(told, _outbox.Since(DateTimeOffset.MinValue).Count - before);
        if (done > 0)
        {
            Assert.Equal("lock Front door", (string?)JsonNode.Parse(_exec.Executed[0].PayloadJson)!["command"]);
        }
    }

    [Fact]
    public async Task OneThatBreaksStaysWaitingAndSaysWhy()
    {
        _actions.SetTier("ha:lockDoor", AutonomyTier.Autonomous);
        _exec.Break = true;
        await _actions.ForInsightsAsync(Found("open:lock.front:1", InsightKind.HomeOpen, "Front door is unlocked"), CancellationToken.None);
        var left = Assert.Single(_actions.Active());
        Assert.Equal(ActionStatus.Staged, left.Status);
        Assert.Contains("out of touch", left.ResultNote);
    }

    [Fact]
    public async Task AnActionTappedTwiceIsDoneOnce()
    {
        var action = _actions.Stage("k", "ha:x", "Lights off", "", ActionKind.HomeControl, "{}");
        _exec.Hold = new TaskCompletionSource();
        var first = _actions.ApproveAsync(action.Id, "web", CancellationToken.None);
        var second = await _actions.ApproveAsync(action.Id, "phone", CancellationToken.None);
        Assert.False(second.Ok);
        Assert.False(_actions.DismissOrCancel(action.Id, "phone"));  // too late: it's being done
        _exec.Hold.SetResult();
        Assert.True((await first).Ok);
        Assert.Single(_exec.Executed);
    }

    [Fact]
    public async Task AnUndoThatFailsIsntCalledUndone()
    {
        _actions.SetTier("ha:x", AutonomyTier.ActAndNotify);
        var action = _actions.Stage("k", "ha:x", "Lights off", "", ActionKind.HomeControl, "{}", undoPayloadJson: """{"command":"on"}""");
        await _actions.ApproveAsync(action.Id, "web", CancellationToken.None);
        _exec.Break = true;
        Assert.False((await _actions.UndoAsync(action.Id, "web", CancellationToken.None)).Ok);
        Assert.Equal(ActionStatus.Executed, _actions.Get(action.Id)!.Status);
        Assert.Equal(AutonomyTier.Stage, _actions.Policy("ha:x").Tier);  // it wasn't wanted, all the same
        _exec.Break = false;
        Assert.True((await _actions.UndoAsync(action.Id, "web", CancellationToken.None)).Ok);
        Assert.Equal(ActionStatus.Undone, _actions.Get(action.Id)!.Status);
    }

    [Fact]
    public async Task APlaybookHasOneTierWhicheverWayItsChanged()
    {
        var pb = Lights(PlaybookTriggerKind.Schedule, """{"time":"12:00"}""", steps: 2);
        for (var i = 0; i < Actions.ApprovalsForUpgrade; i++)
        {
            await _playbooks.ExecutePlaybookAsync(pb, "test", Noon.AddHours(i), CancellationToken.None);
            foreach (var step in _actions.Active(Noon.AddHours(i)))
            {
                await _actions.ApproveAsync(step.Id, "web", CancellationToken.None);
            }
            // Two steps, one approval.
            Assert.Equal(i + 1, _actions.Policy(Actions.PlaybookPattern(pb.Id)).ConsecutiveApprovals);
        }
        var offer = Assert.Single(_suggestions.Pending(), s => s.IsAutonomyUpgrade);
        _suggestions.Decide(offer.Id, true, null, null, "web");
        Assert.Equal(AutonomyTier.ActAndNotify, _playbooks.Get(pb.Id)!.Tier);

        // By itself now; undoing one is asking first again.
        _exec.Executed.Clear();
        await _playbooks.ExecutePlaybookAsync(_playbooks.Get(pb.Id)!, "test", Noon.AddDays(1), CancellationToken.None);
        Assert.Equal(2, _exec.Executed.Count);
        await _actions.UndoAsync(_exec.Executed[0].Id, "web", CancellationToken.None);
        Assert.Equal(AutonomyTier.Stage, _playbooks.Get(pb.Id)!.Tier);
    }

    [Fact]
    public async Task APlaybookThatOnlyTellsDoesNothing()
    {
        var pb = Lights(PlaybookTriggerKind.Schedule, """{"time":"12:00"}""", AutonomyTier.Inform);
        await _playbooks.ExecutePlaybookAsync(pb, "test", Noon, CancellationToken.None);
        Assert.Empty(_exec.Executed);
        Assert.Empty(_actions.Active(Noon));
        Assert.Contains("Lights off 1?", Assert.Single(_outbox.Since(DateTimeOffset.MinValue)).Message);
    }

    // ---- what starts one ----

    private Playbook Lights(PlaybookTriggerKind trigger, string config, AutonomyTier tier = AutonomyTier.Stage, int steps = 1, PlaybookConditions? conditions = null) =>
        _playbooks.Create("Lights", "", trigger, config,
            [.. Enumerable.Range(1, steps).Select(i => new PlaybookStep(ActionKind.HomeControl, $"Lights off {i}", new JsonObject { ["command"] = "turn off the lights" }))],
            tier, conditions, cooldownMinutes: 1);

    [Fact]
    public void HomeAssistantRestartingIsNobodyArriving()
    {
        var watch = new StateWatch();
        List<PlaybookSignal> Pass(string? state, int minute) =>
            PlaybookSignals.Presence([("Jordan", state, Noon.AddMinutes(minute))], watch, Noon.AddMinutes(minute));

        Assert.DoesNotContain(Pass("home", 0), s => s.Values["event"] == "arrivedHome");  // was home when first seen
        Assert.Empty(Pass("unavailable", 1));
        Assert.Empty(Pass("home", 2));
        Assert.Contains(Pass("not_home", 3), s => s.Values["event"] == "leftHome");
        for (var minute = 4; minute < 23; minute++)
        {
            Pass("not_home", minute);  // it looks every minute
        }
        Assert.Contains(Pass("Work", 23), s => s.Values["event"] == "nobodyHomeFor" && s.Values["minutes"] == "20");  // away, wherever
        // Restarted: Home Assistant says it changed just now, but it's been away since minute 3.
        Assert.Contains(Pass(null, 24), s => s.Values["event"] == "nobodyHomeFor" && s.Values["minutes"] == "21");
        Assert.Contains(Pass("home", 30), s => s.Values["event"] == "arrivedHome");
    }

    [Fact]
    public void NobodyIsHomeOnlyWhenItsKnownOfEveryone()
    {
        Assert.Empty(PlaybookSignals.Presence([("Jordan", "not_home", Noon), ("Robin", "unknown", Noon)], new StateWatch(), Noon));
        Assert.Single(PlaybookSignals.Presence([("Jordan", "not_home", Noon), ("Robin", "not_home", Noon)], new StateWatch(), Noon));
    }

    [Fact]
    public async Task AThingLeftSoRunsOnceForEachTime()
    {
        var pb = Lights(PlaybookTriggerKind.HomeState, """{"entity":"front door","state":"unlocked","minutes":"15"}""", AutonomyTier.Autonomous);
        var watch = new StateWatch();
        async Task<int> Pass(string state, DateTimeOffset since, int minute)
        {
            var states = new JsonArray(new JsonObject
            {
                ["entity_id"] = "lock.front", ["state"] = state, ["last_changed"] = since.ToString("o"), ["attributes"] = new JsonObject { ["friendly_name"] = "Front Door" },
            });
            var ran = 0;
            foreach (var s in PlaybookSignals.House(states, ["front door"], watch, Noon.AddMinutes(minute)))
            {
                ran += (await _playbooks.FireEventAsync(s.Kind, s.Values, Noon.AddMinutes(minute), CancellationToken.None, occurrence: s.Occurrence, detail: s.Detail)).Count;
            }
            return ran;
        }
        Assert.Equal(0, await Pass("unlocked", Noon, 10));
        Assert.Equal(1, await Pass("unlocked", Noon, 16));
        Assert.Equal(0, await Pass("unlocked", Noon, 60));                     // still that time
        Assert.Equal(0, await Pass("unlocked", Noon.AddMinutes(61), 62));      // Home Assistant restarted
        Assert.Equal(0, await Pass("unlocked", Noon.AddMinutes(61), 77));
        Assert.Equal(0, await Pass("unlocked", Noon.AddMinutes(61), 90));
        Assert.Equal(0, await Pass("locked", Noon.AddMinutes(100), 100));
        Assert.Equal(1, await Pass("unlocked", Noon.AddMinutes(110), 130));    // again
        Assert.Equal("Front Door unlocked for 20 min", _playbooks.RecentRuns(pb.Id)[0].TriggerDetail);
    }

    [Theory]
    [InlineData("20:25", "8:25 PM", 0)]
    [InlineData("20:25", "9:10 PM", 45)]
    [InlineData("23:30", "12:45 AM", 75)]
    [InlineData("00:20", "11:55 PM", -25)]
    [InlineData("20:25", "", null)]
    public void AFlightsDelayCrossesMidnight(string booked, string departs, int? minutes) =>
        Assert.Equal(minutes, PlaybookSignals.Delay(new DateTime(2026, 12, 21).Add(TimeSpan.Parse(booked, System.Globalization.CultureInfo.InvariantCulture)), departs));

    [Fact]
    public void ACancelledFlightCounts()
    {
        var state = new FlightState(FlightStage.Cancelled, "", "", "", "", "", FlightNews.App, Noon);
        var change = PlaybookSignals.Flight(7, "UA 123", Noon.DateTime, state)!;
        Assert.True(Playbooks.MatchesEvent(Lights(PlaybookTriggerKind.FlightChange, """{"minDelayMinutes":30,"cancelled":true}"""), change.Kind, change.Values));
        Assert.False(Playbooks.MatchesEvent(Lights(PlaybookTriggerKind.FlightChange, """{"minDelayMinutes":30,"cancelled":false}"""), change.Kind, change.Values));
    }

    [Fact]
    public async Task TimeBeforeAnEventEndsWhenItStarts()
    {
        _playbooks.Create("Prep", "", PlaybookTriggerKind.BeforeEvent, """{"titleContains":"review","leadMinutes":30}""",
            [new PlaybookStep(ActionKind.CalendarBlock, "Prep", new JsonObject { ["durationMinutes"] = 15 })]);
        var signals = PlaybookSignals.Events([("Budget review", Noon.AddMinutes(25)), ("Lunch", Noon.AddMinutes(5)), ("Old review", Noon.AddMinutes(-5))], Noon);
        foreach (var s in signals.Concat(signals))  // two passes
        {
            await _playbooks.FireEventAsync(s.Kind, s.Values, Noon, CancellationToken.None, occurrence: s.Occurrence, detail: s.Detail);
        }
        Assert.Equal("2026-12-21 12:10", (string?)JsonNode.Parse(Assert.Single(_actions.Active(Noon)).PayloadJson)!["start"]);
    }

    [Fact]
    public async Task APassRunsWhatsDueAndWaitsForHomeWhenAsked()
    {
        var due = Lights(PlaybookTriggerKind.Schedule, """{"time":"12:00","days":"weekdays"}""");
        Lights(PlaybookTriggerKind.Schedule, """{"time":"12:00"}""", conditions: new PlaybookConditions(AtHomeOnly: true));  // nobody says who's home
        var noticed = Lights(PlaybookTriggerKind.InsightKind, """{"kind":"homeOpen"}""");
        Found("open:lock.front:1", InsightKind.HomeOpen, "Front door is unlocked");
        var runner = new PlaybookRunner(_playbooks, _options, NullLogger<PlaybookRunner>.Instance, insights: _insights);

        var now = new DateTimeOffset(DateTimeOffset.Now.Date.AddHours(12), DateTimeOffset.Now.Offset);
        while (now.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
        {
            now = now.AddDays(1);
        }
        var ran = await runner.PassAsync(now, CancellationToken.None);
        Assert.Contains(ran, r => r.PlaybookId == due.Id);
        Assert.DoesNotContain(ran, r => r.PlaybookId != due.Id && r.PlaybookId != noticed.Id);
        Assert.DoesNotContain(await runner.PassAsync(now.AddMinutes(5), CancellationToken.None), r => r.PlaybookId == due.Id);
    }

    [Fact]
    public void WhatHappenedWhileNobodyLookedIsntNews()
    {
        List<PlaybookSignal> Pass(StateWatch watch, string state, int minute, DateTimeOffset? changed = null) =>
            PlaybookSignals.Presence([("Jordan", state, changed)], watch, Noon.AddMinutes(minute));

        // Delta restarting (it doesn't know since when they've been out) is still the same absence.
        var before = new StateWatch(_options);
        var first = Assert.Single(Pass(before, "not_home", 0));
        before.Save(Noon);
        var after = new StateWatch(_options);
        Assert.Equal(first.Occurrence, Assert.Single(Pass(after, "not_home", 10)).Occurrence);
        // Home hours ago, with nobody looking: not "just got home".
        Assert.Empty(Pass(after, "home", 200));
        // Out and back and out meanwhile: another absence, from when it began.
        Pass(after, "not_home", 201);
        var again = Assert.Single(Pass(after, "not_home", 400, Noon.AddMinutes(380)));
        Assert.Equal("20", again.Values["minutes"]);
    }

    [Fact]
    public async Task TwoEventsCloseTogetherBothCount()
    {
        _playbooks.Create("Leave", "", PlaybookTriggerKind.BeforeEvent, """{"leadMinutes":30}""",
            [new PlaybookStep(ActionKind.Notify, "Go", new JsonObject { ["message"] = "Go" })], AutonomyTier.Autonomous, cooldownMinutes: 60);
        async Task<int> Pass(DateTimeOffset now)
        {
            var ran = 0;
            foreach (var s in PlaybookSignals.Events([("Standup", Noon), ("Review", Noon.AddMinutes(30))], now))
            {
                ran += (await _playbooks.FireEventAsync(s.Kind, s.Values, now, CancellationToken.None, occurrence: s.Occurrence, detail: s.Detail)).Count;
            }
            return ran;
        }
        Assert.Equal(1, await Pass(Noon.AddMinutes(-30)));
        Assert.Equal(1, await Pass(Noon));
        Assert.Equal(0, await Pass(Noon.AddMinutes(1)));
    }

    [Fact]
    public async Task ARunCutOffIsNotDoneOver()
    {
        var pb = Lights(PlaybookTriggerKind.Schedule, """{"time":"12:00"}""", AutonomyTier.Autonomous);
        using var stop = new CancellationTokenSource();
        _exec.Throw = () =>
        {
            stop.Cancel();
            return new OperationCanceledException(stop.Token);
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _playbooks.ExecutePlaybookAsync(pb, "test", Noon, stop.Token, occurrence: "o"));
        Assert.True(_playbooks.RanFor(pb.Id, "o"));
        Assert.Contains("stopped before", Assert.Single(_playbooks.RecentRuns(pb.Id)).Result);
    }

    [Fact]
    public async Task ARequestOutOfTimeIsAFailureNotAStop()
    {
        var pb = Lights(PlaybookTriggerKind.Schedule, """{"time":"12:00"}""", AutonomyTier.Autonomous);
        _exec.Throw = () => new TaskCanceledException("timed out");
        var run = await _playbooks.ExecutePlaybookAsync(pb, "test", Noon, CancellationToken.None);
        Assert.Equal("partial", run.Status);
        Assert.Contains("no answer in time", run.Result);
    }

    [Fact]
    public void OnlyTheLightThatWasOnGoesBackOn()
    {
        string? Undo(string detail) => Actions.BuildInsightAction(Found($"lights:{detail}", InsightKind.HomeAwayLights, "Lights on with nobody home", detail).Single())!.Value.UndoPayloadJson;
        Assert.Equal("""{"command":"turn on Porch"}""", Undo("Porch. Ask Delta to turn them off."));
        Assert.Null(Undo("Kitchen, Porch. Ask Delta to turn them off."));
    }

    // ---- the form ----

    [Fact]
    public void ATimeOrAChoiceIsKeptAsTheFormHasIt()
    {
        var pb = _playbooks.Create("Early", "", PlaybookTriggerKind.Schedule, """{"time":"8:00 AM","days":"Weekdays"}""",
            [new PlaybookStep(ActionKind.Notify, "Up", new JsonObject { ["message"] = "Up" })]);
        Assert.Equal("""{"time":"08:00","days":"weekdays"}""", pb.TriggerConfigJson);
        Assert.True(Playbooks.MatchesSchedule(pb, new DateTime(2026, 12, 21, 8, 1, 0)));
        pb.TriggerConfigJson = """{"time":"8:00 AM"}""";  // as one made before may have it
        Assert.True(Playbooks.MatchesSchedule(pb, new DateTime(2026, 12, 21, 8, 1, 0)));
    }

    [Fact]
    public void EveryTriggerAndStepIsOnTheForm()
    {
        Assert.Equal(Enum.GetValues<PlaybookTriggerKind>().Select(k => k.Name()).Order(), PlaybookForm.Triggers.Select(t => t.Kind).Order());
        Assert.Equal(Enum.GetValues<ActionKind>().Select(k => k.Name()).Order(), PlaybookForm.Steps.Select(t => t.Kind).Order());
    }

    [Fact]
    public void WhatCantWorkIsRefused()
    {
        List<PlaybookStep> fine = [new(ActionKind.Notify, "Tell me", new JsonObject { ["message"] = "Hi" })];
        string? Check(PlaybookTriggerKind trigger, string config, List<PlaybookStep> steps, bool canSend = true) => PlaybookForm.Problem(trigger, config, steps, canSend);
        Assert.Null(Check(PlaybookTriggerKind.Schedule, """{"time":"07:30","days":"weekdays"}""", fine));
        Assert.Contains("Time", Check(PlaybookTriggerKind.Schedule, "{}", fine));
        Assert.Contains("Days", Check(PlaybookTriggerKind.Schedule, """{"time":"07:30","days":"someday"}""", fine));
        Assert.Contains("isn't written right", Check(PlaybookTriggerKind.Schedule, "{", fine));
        Assert.Contains("at least one step", Check(PlaybookTriggerKind.Schedule, """{"time":"07:30"}""", []));
        Assert.Contains("What to say", Check(PlaybookTriggerKind.Schedule, """{"time":"07:30"}""", [new(ActionKind.Notify, "Tell me", [])]));
        List<PlaybookStep> text = [new(ActionKind.SendText, "Text", new JsonObject { ["contactName"] = "Robin", ["to"] = "555-0100", ["body"] = "Late" })];
        Assert.Null(Check(PlaybookTriggerKind.Schedule, """{"time":"07:30"}""", text));
        Assert.Contains("can't be sent", Check(PlaybookTriggerKind.Schedule, """{"time":"07:30"}""", text, canSend: false));
    }

    // ---- sending ----

    [Fact]
    public void AMessageGoesOnlyWhereItsAllowedAndACancelledOneIsInTheLog()
    {
        _mail.Allow("Robin", "text", "+15550100", "playbook:1", 2);
        Assert.False(_mail.QueueAutonomousSend("Robin", "text", "+15559999", "playbook:1", "", "Late", now: Noon).Ok);
        var queued = _mail.QueueAutonomousSend("Robin", "text", "+15550100", "playbook:1", "", "Late", now: Noon);
        Assert.True(_actions.DismissOrCancel(queued.ActionId!.Value, "web"));
        Assert.Equal("cancelled", Assert.Single(_mail.RecentLog(5)).Status);
    }

    [Fact]
    public async Task AMessageItMaySendGoesByItselfAndAnyOtherWaitsForATap()
    {
        var pb = _playbooks.Create("Late", "", PlaybookTriggerKind.Schedule, """{"time":"12:00"}""",
            [new PlaybookStep(ActionKind.SendText, "Text Robin", new JsonObject { ["contactName"] = "Robin", ["to"] = "+15550100", ["body"] = "Late" })], AutonomyTier.Autonomous);
        var run = await _playbooks.ExecutePlaybookAsync(pb, "test", Noon, CancellationToken.None);
        Assert.Equal("done", run.Status);
        Assert.Contains("waiting for your tap", run.Result);
        Assert.Equal(ActionStatus.Staged, Assert.Single(_actions.Active(Noon)).Status);

        _mail.Allow("Robin", "text", "+15550100", Actions.PlaybookPattern(pb.Id));
        await _playbooks.ExecutePlaybookAsync(pb, "test", Noon.AddHours(1), CancellationToken.None);
        Assert.Contains(_actions.Active(Noon.AddHours(1)), a => a.Status == ActionStatus.PendingSend);
        Assert.Empty(_exec.Executed);
    }

    private long Queue(DateTimeOffset? now = null, string to = "Robin", string number = "+15550100", int part = 0)
    {
        var queued = _mail.QueueAutonomousSend(to, "text", number, "late", "", $"Late {part}", now: now ?? Noon, part: part);
        Assert.True(queued.Ok, queued.Message);
        return queued.ActionId!.Value;
    }

    [Fact]
    public async Task AMessageThatMayHaveGoneIsntSentAgain()
    {
        _mail.Allow("Robin", "text", "+15550100", "late");
        var id = Queue();
        _exec.Throw = () => new TaskCanceledException("timed out");
        Assert.Equal(0, await _actions.DispatchDuePendingSendsAsync(Noon.AddSeconds(61), CancellationToken.None));
        Assert.Equal(ActionStatus.Unsure, _actions.Get(id)!.Status);
        _exec.Throw = null;
        Assert.Equal(0, await _actions.DispatchDuePendingSendsAsync(Noon.AddSeconds(80), CancellationToken.None));
        Assert.False((await _actions.ApproveAsync(id, "web", CancellationToken.None)).Ok);
        Assert.Empty(_exec.Executed);
    }

    [Fact]
    public async Task AMessageIsMarkedBeforeItGoesAndCantBeStoppedThen()
    {
        _mail.Allow("Robin", "text", "+15550100", "late");
        var id = Queue();
        _exec.Hold = new TaskCompletionSource();
        var sending = _actions.DispatchDuePendingSendsAsync(Noon.AddSeconds(61), CancellationToken.None);
        Assert.Equal(ActionStatus.Unsure, _actions.Get(id)!.Status);  // what a crash now would leave
        Assert.False(_actions.DismissOrCancel(id, "web"));
        _exec.Hold.SetResult();
        Assert.Equal(1, await sending);
        Assert.Equal(ActionStatus.Executed, _actions.Get(id)!.Status);
    }

    [Fact]
    public async Task AMessageNoLongerAllowedOrLongOverdueWaitsForATap()
    {
        var allowed = _mail.Allow("Robin", "text", "+15550100", "late", 5);
        var off = Queue();
        _mail.ChangeAllowed(allowed.Id, false, null, null);
        Assert.Equal(0, await _actions.DispatchDuePendingSendsAsync(Noon.AddSeconds(61), CancellationToken.None));
        Assert.Equal((ActionStatus.Staged, "You turned that off under Sending."), (_actions.Get(off)!.Status, _actions.Get(off)!.ResultNote));
        _mail.ChangeAllowed(allowed.Id, true, null, null);
        var late = Queue(Noon.AddHours(1));
        Assert.Equal(0, await _actions.DispatchDuePendingSendsAsync(Noon.AddHours(5), CancellationToken.None));
        Assert.Equal(ActionStatus.Staged, _actions.Get(late)!.Status);
        Assert.Empty(_exec.Executed);
    }

    [Fact]
    public void TheDaysLimitIsForEachPersonAndCountsWhatsAboutToGo()
    {
        _mail.Allow("Robin", "text", "+15550100", "late", 2);
        _mail.Allow("Sam", "text", "+15550111", "late", 1);
        Assert.NotEqual(Queue(part: 0), Queue(part: 1));  // two messages of one run are two
        Assert.Contains("limit", _mail.QueueAutonomousSend("Robin", "text", "+15550100", "late", "", "Late", now: Noon.AddMinutes(1)).Message);
        Queue(to: "Sam", number: "+15550111");
    }

    // ---- the routes ----

    [Fact]
    public async Task ThePagesRoutes()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        builder.Services.AddSingleton(_options).AddSingleton(_actions).AddSingleton(_insights).AddSingleton(_suggestions).AddSingleton(_playbooks)
            .AddSingleton(_mail).AddSingleton(new GoogleCalendar(_options, new HttpClient()))
            .AddSingleton(new PlaybookRunner(_playbooks, _options, NullLogger<PlaybookRunner>.Instance, insights: _insights));
        await using var app = builder.Build();
        ActionsApi.MapEngine(app.MapGroup("/api"));
        await app.StartAsync();
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.First() + "/api/") };
        async Task<JsonNode> Get(string path) => (await http.GetFromJsonAsync<JsonNode>(path))!;
        async Task<(HttpStatusCode, JsonNode?)> Send(HttpMethod method, string path, object? body = null)
        {
            using var request = new HttpRequestMessage(method, path) { Content = body is null ? null : JsonContent.Create(body) };
            using var response = await http.SendAsync(request);
            var text = await response.Content.ReadAsStringAsync();
            return (response.StatusCode, text.Length > 0 ? JsonNode.Parse(text) : null);
        }

        // The queue.
        _actions.StageForInsights(Found("open:lock.front:1", InsightKind.HomeOpen, "Front door is unlocked", "Since 11 PM"));
        var active = Assert.Single((await Get("actions"))["active"]!.AsArray())!;
        Assert.Equal(("Lock Front door", "Since 11 PM"), ((string?)active["title"], (string?)active["because"]));
        Assert.Equal(1, (int?)(await Get("actions/waiting"))["waiting"]);
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Post, $"actions/{active["id"]}/approve")).Item1);
        Assert.Equal(HttpStatusCode.Conflict, (await Send(HttpMethod.Post, $"actions/{active["id"]}/cancel")).Item1);
        Assert.Equal("executed", (string?)(await Get("actions"))["recent"]![0]!["status"]);

        // How far it may go: the ones not come up yet are there too.
        var autonomy = (await Get("actions"))["autonomy"]!.AsArray();
        Assert.Contains(autonomy, a => (string?)a!["pattern"] == "cal:travelBuffer" && !(bool)a["used"]!);
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Post, "autonomy", new { pattern = "cal:travelBuffer", tier = "autonomous" })).Item1);
        Assert.Equal(AutonomyTier.Autonomous, _actions.Policy("cal:travelBuffer").Tier);
        Assert.Equal(HttpStatusCode.BadRequest, (await Send(HttpMethod.Post, "autonomy", new { pattern = "playbook:1", tier = "autonomous" })).Item1);
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Delete, "autonomy?pattern=cal:travelBuffer")).Item1);
        Assert.Equal(AutonomyTier.Stage, _actions.Policy("cal:travelBuffer").Tier);

        // Playbooks.
        var form = await Get("playbooks/form");
        Assert.Contains("Home Assistant", (string?)form["triggers"]!.AsArray().Single(t => (string?)t!["kind"] == "homeState")!["unavailable"]);
        var steps = new[] { new { kind = "sendText", title = "Text Robin", payload = new { contactName = "Robin", to = "+15550100", body = "Late" } } };
        var (bad, why) = await Send(HttpMethod.Post, "playbooks", new { name = "Late", triggerKind = "schedule", trigger = new { }, steps });
        Assert.Equal(HttpStatusCode.BadRequest, bad);
        Assert.Contains("Time", (string?)why!["error"]);
        var (made, pb) = await Send(HttpMethod.Post, "playbooks", new { name = "Late", triggerKind = "schedule", trigger = new { time = "17:30", days = "weekdays" }, steps });
        Assert.Equal(HttpStatusCode.OK, made);
        Assert.Equal(("Weekdays at 5:30 PM", "stage"), ((string?)pb!["when"], (string?)pb["tier"]));
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Put, $"playbooks/{pb["id"]}", new { enabled = false })).Item1);
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Post, $"playbooks/{pb["id"]}/run")).Item1);
        var after = (await Get("playbooks"))["playbooks"]![0]!;
        Assert.Equal((false, "You ran it", "17:30"), ((bool)after["enabled"]!, (string?)after["last"]!["triggerDetail"], (string?)after["trigger"]!["time"]));
        var message = Assert.Single((await Get("actions"))["active"]!.AsArray())!["message"]!;
        Assert.Equal(("+15550100", "Late"), ((string?)message["to"], (string?)message["body"]));

        // Sending.
        var rule = (await Get("outbox"))["rules"]![0]!;
        Assert.Equal(("Late", "Robin"), ((string?)rule["title"], (string?)rule["to"]![0]!["contactName"]));
        var (_, allowed) = await Send(HttpMethod.Post, "outbox/allowlist", new { contactName = "Robin", channel = "text", recipient = "+15550100", ruleKey = (string?)rule["key"], maxPerDay = 2 });
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Put, $"outbox/allowlist/{allowed!["id"]}", new { enabled = false })).Item1);
        Assert.False((bool)(await Get("outbox"))["allowed"]![0]!["enabled"]!);
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Delete, $"outbox/allowlist/{allowed["id"]}")).Item1);
        Assert.Empty((await Get("outbox"))["allowed"]!.AsArray());

        Assert.False((bool)(await Get("calendar/blocks"))["connected"]!);
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Delete, $"playbooks/{pb["id"]}")).Item1);
        Assert.Empty((await Get("playbooks"))["playbooks"]!.AsArray());
    }

    private sealed class Executor : IActionExecutor
    {
        public List<ProposedAction> Executed { get; } = [];

        public bool Break { get; set; }

        public TaskCompletionSource? Hold { get; set; }

        public Func<Exception>? Throw { get; set; }

        public async Task<ActionExecutionResult> ExecuteAsync(ProposedAction action, CancellationToken ct)
        {
            await (Hold?.Task ?? Task.CompletedTask);
            if (Throw is not null)
            {
                throw Throw();
            }
            if (Break)
            {
                throw new HttpRequestException("Home Assistant is out of touch");
            }
            Executed.Add(action);
            return new ActionExecutionResult(true, "Done", action.UndoPayloadJson);
        }

        public Task<ActionExecutionResult> UndoAsync(ProposedAction action, CancellationToken ct) =>
            Break ? throw new HttpRequestException("Home Assistant is out of touch") : Task.FromResult(new ActionExecutionResult(true, "Undone"));
    }
}
