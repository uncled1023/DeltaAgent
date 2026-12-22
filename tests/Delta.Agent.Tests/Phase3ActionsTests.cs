using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Delta.Agent;
using Delta.Agent.Compartments;
using Delta.Agent.Picture;
using Delta.Workspaces.Spoke;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Delta.Agent.Tests;

/// <summary>Phase 3 proactive action engine: 4-tier autonomy ladder, playbooks, Sealed workspace actions, 60s delayed sends, IMAP drafts, and Google Calendar blocks.</summary>
public sealed class Phase3ActionsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "delta-p3-" + Guid.NewGuid().ToString("N"));
    private readonly DeltaOptions _options;
    private readonly Feedback _feedback;
    private readonly Outbox _outbox;
    private readonly Suggestions _suggestions;

    public Phase3ActionsTests()
    {
        Directory.CreateDirectory(_dir);
        _options = new DeltaOptions
        {
            DataDirectory = _dir,
            Engine = true,
            PictureOut = "full",
            You = new You { Name = "Jordan", TimeZone = "America/Los_Angeles" },
            DryRunTools = true,
        };
        _feedback = new Feedback(_options, NullLogger<Feedback>.Instance);
        _outbox = new Outbox(_options);
        _suggestions = new Suggestions(_options, new ThreadStore(_options), _feedback, new Tuning(_options), new Routines(_options));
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

    // ---- 3.1 Autonomy Ladder & Insight Action Staging -------------------------------------------------------

    [Fact]
    public async Task AutonomyLadderProposesUpgradeAfterFourApprovalsNeverSilentlyAndDowngradesOnUndo()
    {
        var exec = new StubExecutor();
        var actions = new Actions(_options, _feedback, _suggestions, _outbox, exec, NullLogger<Actions>.Instance);

        // Approve 4 consecutive times -> NEVER silently promoted; proposes SuggestionKind.AutonomyUpgrade instead.
        long lastId = 0;
        for (var i = 1; i <= 4; i++)
        {
            var staged = actions.Stage($"lights:{i}", "ha:lightsOffWhenEmpty", "Turn off lights", "Nobody home",
                ActionKind.HomeControl, """{"command":"turn off lights"}""", undoPayloadJson: """{"command":"turn on lights"}""");
            var res = await actions.ApproveAsync(staged.Id, "web", CancellationToken.None);
            Assert.True(res.Ok);
            lastId = staged.Id;
        }

        // Still Tier 1 (Stage) until the user explicitly approves the suggestion!
        Assert.Equal(AutonomyTier.Stage, actions.Policy("ha:lightsOffWhenEmpty").Tier);
        Assert.Equal(4, actions.Policy("ha:lightsOffWhenEmpty").ConsecutiveApprovals);
        var upgrade = Assert.Single(_suggestions.Pending(), s => s.Kind == SuggestionKind.AutonomyUpgrade);
        Assert.Contains("4 times in a row", upgrade.Text);

        // User explicitly approves -> graduates to Tier 2 (ActAndNotify).
        var (found, _, error) = _suggestions.Decide(upgrade.Id, keep: true, text: null, detail: null, via: "web");
        Assert.True(found);
        Assert.Null(error);
        Assert.Equal(AutonomyTier.ActAndNotify, actions.Policy("ha:lightsOffWhenEmpty").Tier);
        Assert.Equal(0, actions.Policy("ha:lightsOffWhenEmpty").ConsecutiveApprovals);

        // Undo immediately downgrades Tier 2 back to Tier 1 (Stage) and increments TotalUndos.
        var undo = await actions.UndoAsync(lastId, "web", CancellationToken.None);
        Assert.True(undo.Ok);
        Assert.Single(exec.Undone);
        var afterUndo = actions.Policy("ha:lightsOffWhenEmpty");
        Assert.Equal(AutonomyTier.Stage, afterUndo.Tier);
        Assert.Equal(1, afterUndo.TotalUndos);
        Assert.Equal(0, afterUndo.ConsecutiveApprovals);

        // Actionable insights stage concrete 1-tap actions.
        var insights = new Insights(_options, _feedback);
        var fresh = insights.Report([InsightKind.HomeAwayLights, InsightKind.TravelTime],
        [
            new Insight("lights:1", InsightKind.HomeAwayLights, InsightSeverity.Soon, "Porch light on while away", "Nobody home"),
            new Insight("tight:standup@1797870600|airport", InsightKind.TravelTime, InsightSeverity.Soon, "Not enough time to get to Airport",
                "Standup ends 8:30 AM and Airport starts 8:45 AM (15 min between), but it's about 40 min from Downtown to Airport."),
        ]);
        var stagedFromInsights = actions.StageForInsights(fresh);
        Assert.Equal(2, stagedFromInsights.Count);
        Assert.Contains(stagedFromInsights, a => a.PatternKey == "ha:lightsOffWhenEmpty");
        // The drive, right after the first plan ends, for as long as it takes.
        var drive = Assert.Single(stagedFromInsights, a => a.PatternKey == "cal:travelBuffer");
        var block = JsonNode.Parse(drive.PayloadJson)!;
        Assert.Equal(("Drive to Airport", "2026-12-21 08:30", 40), ((string?)block["title"], (string?)block["start"], (int?)block["durationMinutes"]));
    }

    // ---- 3.2 Event-Driven Playbooks & Sealed Workspace Support ----------------------------------------------

    [Fact]
    public async Task PlaybooksFireOnEventTriggersRespectCooldownAndWorkSafelyInSealedWorkspaces()
    {
        // Configure a Sealed workspace engine (PictureOut = "structure").
        var sealedOpts = new DeltaOptions
        {
            DataDirectory = Path.Combine(_dir, "work"),
            Engine = true,
            Compartment = "work",
            PictureOut = "structure",
            You = new You { Name = "Jordan", TimeZone = "America/Los_Angeles" },
            QuietStart = "22:00",
            QuietEnd = "07:00",
        };
        Directory.CreateDirectory(sealedOpts.DataDirectory);

        var fb = new Feedback(sealedOpts, NullLogger<Feedback>.Instance);
        var outbox = new Outbox(sealedOpts);
        var exec = new StubExecutor();
        var actions = new Actions(sealedOpts, fb, null, outbox, exec, NullLogger<Actions>.Instance);
        var mailOutbox = new MailOutbox(sealedOpts, actions, outbox);
        var playbooks = new Playbooks(sealedOpts, actions, mailOutbox, NullLogger<Playbooks>.Instance);

        // Playbook with a local non-messaging step (CalendarBlock) AND a forbidden outbound step (SendText).
        var pb = playbooks.Create(
            name: "Prep before exec review",
            description: "Block 15m prep time before exec reviews.",
            triggerKind: PlaybookTriggerKind.BeforeEvent,
            triggerConfigJson: """{"titleContains":"Exec Review","leadMinutes":30}""",
            steps:
            [
                new PlaybookStep(ActionKind.CalendarBlock, "Add prep block", new JsonObject { ["title"] = "Prep: Exec Review", ["durationMinutes"] = 15 }),
                new PlaybookStep(ActionKind.SendText, "Text team", new JsonObject { ["to"] = "555-0100", ["body"] = "Starting soon" }),
            ],
            tier: AutonomyTier.ActAndNotify,
            cooldownMinutes: 120);

        var noon = new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.FromHours(-8));
        var runs = await playbooks.FireEventAsync(PlaybookTriggerKind.BeforeEvent,
            new Dictionary<string, string> { ["title"] = "Q4 Exec Review", ["minutesUntil"] = "20" }, noon, CancellationToken.None, overrideExecutor: exec);

        var run = Assert.Single(runs);
        Assert.Equal("partial", run.Status);
        // Local CalendarBlock executed cleanly inside the Sealed workspace!
        Assert.Single(exec.Executed);
        Assert.Equal(ActionKind.CalendarBlock, exec.Executed[0].ActionKind);
        // Outbound SendText was strictly refused inside the Sealed workspace!
        Assert.Contains("disabled in Sealed workspaces", run.Result);

        // Cooldown prevents re-firing 10 minutes later.
        var tooSoon = await playbooks.FireEventAsync(PlaybookTriggerKind.BeforeEvent,
            new Dictionary<string, string> { ["title"] = "Q4 Exec Review", ["minutesUntil"] = "10" }, noon.AddMinutes(10), CancellationToken.None, overrideExecutor: exec);
        Assert.Empty(tooSoon);

        // Sealed workspace ActionProjector emits structure only (Content == null) so content never leaks to Delta.
        var stagedAction = actions.Stage("sealed:1", "work:prep", "Block focus time", "Sensitive project details", ActionKind.CalendarBlock, """{"title":"Project X"}""");
        var projector = new ActionProjector(Owners.For(sealedOpts), actions, new RecordShape(sealedOpts));
        var records = await projector.ProjectAsync(CancellationToken.None);
        Assert.NotNull(records);
        var rec = Assert.Single(records!, r => r.Id.Local == stagedAction.Id.ToString());
        Assert.Null(rec.Content);
        Assert.Equal("staged", (string?)rec.Structure["status"]);
    }

    // ---- 3.3 Guardrailed Outbound Messaging & 60-Second Cancel Window ---------------------------------------

    [Fact]
    public async Task AutonomousSendRequiresAllowlistOpenWorkspaceAndSupportsSixtySecondCancelWindow()
    {
        var exec = new StubExecutor();
        var actions = new Actions(_options, _feedback, _suggestions, _outbox, exec, NullLogger<Actions>.Instance);
        var mailOutbox = new MailOutbox(_options, actions, _outbox);
        var now = new DateTimeOffset(2026, 12, 20, 14, 0, 0, TimeSpan.FromHours(-8));

        // 1) Not allowlisted -> refused.
        var denied = mailOutbox.QueueAutonomousSend("Robin", "text", "+15551234567", "flightDelay", "", "Flight delayed 45m", now: now);
        Assert.False(denied.Ok);
        Assert.Contains("Not allowlisted", denied.Message);

        // 2) Explicitly allowlist (Robin, text, flightDelay, max 2/day).
        mailOutbox.Allow("Robin", "text", "+15551234567", "flightDelay", maxPerDay: 2);

        // 3) Queue autonomous send -> PendingSend with 60s Cancel window + notification with [Send now] and [Cancel].
        var queued1 = mailOutbox.QueueAutonomousSend("Robin", "text", "", "flightDelay", "", "Flight delayed 45m", now: now);
        Assert.True(queued1.Ok);
        Assert.NotNull(queued1.ActionId);
        var pending1 = actions.Get(queued1.ActionId!.Value)!;
        Assert.Equal(ActionStatus.PendingSend, pending1.Status);
        Assert.Equal(now.AddSeconds(60), pending1.ExecuteAt);
        var notice = Assert.Single(_outbox.Since(now.AddMinutes(-1)), n => n.Tag == $"delta-send-{pending1.Id}");
        Assert.NotNull(notice.Actions);
        Assert.Contains(notice.Actions!, a => a.Id == Triage.CancelSend);
        Assert.Contains(notice.Actions!, a => a.Id == Triage.ApproveAction);

        // 4) Tapping Cancel before 60s aborts dispatch cleanly!
        Assert.True(actions.DismissOrCancel(pending1.Id, "phone"));
        Assert.Equal(ActionStatus.Dismissed, actions.Get(pending1.Id)!.Status);
        Assert.Equal(0, await actions.DispatchDuePendingSendsAsync(now.AddSeconds(90), CancellationToken.None, exec));
        Assert.Empty(exec.Executed);

        // 5) Untouched send waits until 60s elapses, then dispatches!
        var queued2 = mailOutbox.QueueAutonomousSend("Robin", "text", "", "flightDelay", "", "Landed safely", now: now);
        Assert.True(queued2.Ok);
        Assert.Equal(0, await actions.DispatchDuePendingSendsAsync(now.AddSeconds(30), CancellationToken.None, exec));  // too early
        Assert.Equal(1, await actions.DispatchDuePendingSendsAsync(now.AddSeconds(61), CancellationToken.None, exec));  // dispatched!
        Assert.Single(exec.Executed);
        Assert.Equal(ActionStatus.Executed, actions.Get(queued2.ActionId!.Value)!.Status);

        // 6) Sealed workspace strictly throws on Allow / Send.
        var sealedOpts = new DeltaOptions { DataDirectory = Path.Combine(_dir, "sealed-out"), Engine = true, PictureOut = "structure" };
        Directory.CreateDirectory(sealedOpts.DataDirectory);
        var sealedOutbox = new MailOutbox(sealedOpts, new Actions(sealedOpts, new Feedback(sealedOpts, NullLogger<Feedback>.Instance)), new Outbox(sealedOpts));
        Assert.Throws<InvalidOperationException>(() => sealedOutbox.Allow("Robin", "text", "+15551234567", "flightDelay"));
        Assert.False(sealedOutbox.QueueAutonomousSend("Robin", "text", "+15551234567", "flightDelay", "", "hi").Ok);
    }

    // ---- 3.4 IMAP Gmail Draft MIME Threading ----------------------------------------------------------------

    [Fact]
    public void GmailDraftMimeMessagePreservesReplyThreadingHeadersAndSmtpEndpoint()
    {
        var mime = MailOutbox.BuildMimeMessage("Jordan", "jordan@gmail.com", "ray@example.com", "Budget review", "Looks good for Thursday.",
            inReplyTo: "<msg-123@example.com>", references: "<root-1@example.com>");

        Assert.Equal("Re: Budget review", mime.Subject);
        Assert.Equal("msg-123@example.com", mime.InReplyTo);
        Assert.Contains("root-1@example.com", mime.References);
        Assert.Contains("msg-123@example.com", mime.References);
        Assert.Equal(("smtp.gmail.com", 587), MailOutbox.SmtpEndpoint(new MailAccountOptions { ImapHost = "imap.gmail.com" }));
        Assert.Equal(("smtp.fastmail.com", 587), MailOutbox.SmtpEndpoint(new MailAccountOptions { ImapHost = "imap.fastmail.com" }));
    }

    // ---- 3.5 Direct Personal Google Calendar OAuth & Managed Blocks -----------------------------------------

    [Fact]
    public async Task GoogleCalendarManagesDeltaOwnedBlocksCleanlyAndSupportsCrudAndRsvp()
    {
        var secrets = new Dictionary<string, string>
        {
            [GoogleCalendar.ClientSecret] = new GoogleWork.Client("test-client.apps.googleusercontent.com", "GOCSPX-testsecret123").ToJson(),
            [GoogleCalendar.RefreshSecret] = "refresh-tok-123",
        };
        _options.UseSecrets(k => secrets.GetValueOrDefault(k));

        var calls = new List<(HttpMethod Method, string Url, string Body)>();
        var handler = new StubHttpHandler(async req =>
        {
            var body = req.Content is not null ? await req.Content.ReadAsStringAsync() : "";
            calls.Add((req.Method, req.RequestUri!.ToString(), body));

            if (req.RequestUri.ToString() == GoogleWork.TokenUrl)
            {
                return JsonResp("""{"access_token":"acc-xyz","expires_in":3600}""");
            }
            if (req.Method == HttpMethod.Get && req.RequestUri.AbsolutePath.EndsWith("/events", StringComparison.Ordinal))
            {
                return JsonResp("""
                    {"items":[{"id":"evt-1","summary":"Dentist","start":{"dateTime":"2026-12-21T15:00:00-08:00"},"end":{"dateTime":"2026-12-21T16:00:00-08:00"},"location":"Main St"}]}
                    """);
            }
            if (req.Method == HttpMethod.Post && req.RequestUri.AbsolutePath.EndsWith("/events", StringComparison.Ordinal))
            {
                return JsonResp("""{"id":"gcal-managed-42"}""");
            }
            if (req.Method == HttpMethod.Patch || req.Method == HttpMethod.Delete)
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"id":"gcal-managed-42"}""", Encoding.UTF8, "application/json") };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var gcal = new GoogleCalendar(_options, new HttpClient(handler));
        Assert.True(gcal.Connected);

        // 1) Read events
        var events = await gcal.ListEventsAsync(new DateTime(2026, 12, 21, 0, 0, 0), new DateTime(2026, 12, 22, 0, 0, 0), CancellationToken.None);
        var evt = Assert.Single(events);
        Assert.Equal(("Dentist", "evt-1"), (evt.Title, evt.Gid));

        // 2) Create Delta-managed block (tagged deltaManaged=true)
        var start1 = new DateTime(2026, 12, 22, 13, 0, 0);
        var block1 = await gcal.UpsertManagedBlockAsync("flight:UA123", "Travel to airport (UA123)", start1, start1.AddMinutes(45));
        Assert.NotNull(block1);
        Assert.Equal("gcal-managed-42", block1!.GoogleEventId);
        Assert.Contains(calls, c => c.Method == HttpMethod.Post && c.Body.Contains("\"deltaManaged\":\"true\"") && c.Body.Contains("\"deltaSourceKey\":\"flight:UA123\""));

        // 3) Flight moves -> UpsertManagedBlockAsync PATCHes the existing Delta block instead of creating a duplicate!
        var start2 = start1.AddHours(1);
        var block2 = await gcal.UpsertManagedBlockAsync("flight:UA123", "Travel to airport (UA123)", start2, start2.AddMinutes(45));
        Assert.Equal("gcal-managed-42", block2!.GoogleEventId);
        Assert.Equal(start2, block2.Start);
        Assert.Contains(calls, c => c.Method == HttpMethod.Patch && c.Url.EndsWith("/events/gcal-managed-42", StringComparison.Ordinal));
        Assert.Single(gcal.ManagedBlocks());

        // 4) RSVP support
        Assert.True(await gcal.RespondToEventAsync("evt-1", "accepted", "jordan@gmail.com"));

        // 5) Flight cancelled -> RemoveManagedBlockAsync deletes ONLY Delta's tracked block
        Assert.True(await gcal.RemoveManagedBlockAsync("flight:UA123"));
        Assert.Contains(calls, c => c.Method == HttpMethod.Delete && c.Url.EndsWith("/events/gcal-managed-42", StringComparison.Ordinal));
        Assert.Empty(gcal.ManagedBlocks());
    }

    // ---- To-do actions go on a list the user has ---------------------------------------------------------------

    [Theory]
    [InlineData("""{"item":"Pick up the parcel"}""", "todo.reminders")]  // as Delta stages one now
    [InlineData("""{"list":"Tasks","item":"Pick up the parcel"}""", "todo.reminders")]  // staged (or saved in a playbook) before
    [InlineData("""{"list":"Notes","item":"Pick up the parcel"}""", "todo.notes")]
    [InlineData("""{"list":"garage","item":"Pick up the parcel"}""", null)]
    public async Task ATodoActionGoesOnAListTheUserHas(string payload, string? entity)
    {
        var free = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        free.Start();
        var url = $"http://127.0.0.1:{((IPEndPoint)free.LocalEndpoint).Port}";
        free.Stop();
        using var home = new HttpListener();
        home.Prefixes.Add(url + "/");
        home.Start();
        var asked = new System.Collections.Concurrent.ConcurrentQueue<(string Path, string Body)>();
        _ = Task.Run(async () =>
        {
            while (home.IsListening)
            {
                var c = await home.GetContextAsync();
                using var body = new StreamReader(c.Request.InputStream);
                asked.Enqueue((c.Request.Url!.AbsolutePath, await body.ReadToEndAsync()));
                await c.Response.OutputStream.WriteAsync("[]"u8.ToArray());
                c.Response.Close();
            }
        });
        var options = new DeltaOptions
        {
            DataDirectory = Path.Combine(_dir, "todo"), Engine = true, HomeAssistantUrl = url, You = new You { Name = "Jordan", TimeZone = "America/Denver" },
        };
        Directory.CreateDirectory(options.DataDirectory);
        File.WriteAllText(options.DataPath("anthropic-key.txt"), "sk-test");
        File.WriteAllText(options.DataPath("ha-token.txt"), "ha-test");
        var services = new ServiceCollection();
        services.AddLogging(l => l.ClearProviders());
        DeltaServices.Add(services, options);
        await using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<MailTriage>().EnsureReady();

        var result = await new LocalActionExecutor(provider.GetRequiredService<DeltaTools>).ExecuteAsync(
            new ProposedAction { Key = "insight:1:todo", PatternKey = "todo:insight:packagePickup", Title = "Add pickup to list", ActionKind = ActionKind.TodoAdd, PayloadJson = payload },
            CancellationToken.None);

        var added = asked.Where(a => a.Path == "/api/services/todo/add_item").ToList();
        if (entity is null)
        {
            Assert.False(result.Ok);
            Assert.Contains("Unknown list 'garage'", result.Message);
            Assert.Empty(added);
            return;
        }
        Assert.True(result.Ok, result.Message);
        Assert.Contains($"to {entity["todo.".Length..]}.", result.Message);
        Assert.Equal(entity, (string?)JsonNode.Parse(Assert.Single(added).Body)!["entity_id"]);
    }

    [Fact]
    public void WithNoRemindersListATodoGoesOnTheFirstThereIs()
    {
        Assert.Equal(("errands", "todo.errands"), new DeltaOptions { TodoLists = new() { ["errands"] = "todo.errands" } }.TodoList(""));
        Assert.Equal(("tasks", "todo.tasks"), new DeltaOptions { TodoLists = new() { ["reminders"] = "todo.reminders", ["tasks"] = "todo.tasks" } }.TodoList("Tasks"));
        Assert.Null(new DeltaOptions { TodoLists = [] }.TodoList("Tasks"));
    }

    private static HttpResponseMessage JsonResp(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class StubExecutor : IActionExecutor
    {
        public List<ProposedAction> Executed { get; } = [];
        public List<ProposedAction> Undone { get; } = [];

        public Task<ActionExecutionResult> ExecuteAsync(ProposedAction action, CancellationToken ct)
        {
            Executed.Add(action);
            return Task.FromResult(new ActionExecutionResult(true, $"Executed {action.Title}", action.UndoPayloadJson));
        }

        public Task<ActionExecutionResult> UndoAsync(ProposedAction action, CancellationToken ct)
        {
            Undone.Add(action);
            return Task.FromResult(new ActionExecutionResult(true, $"Undid {action.Title}"));
        }
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handle) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => handle(request);
    }
}
