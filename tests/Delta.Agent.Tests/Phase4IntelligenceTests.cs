using Delta.Agent;
using Delta.Agent.Compartments;
using Delta.Agent.Data;
using Delta.Agent.Picture;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Delta.Agent.Tests;

/// <summary>Phase 4: Living State of Life, multi-step Goals, upgraded People intelligence, multi-source Health System, and Desktop presence.</summary>
public sealed class Phase4IntelligenceTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "delta-p4-" + Guid.NewGuid().ToString("N"));
    private readonly DeltaOptions _deltaOptions;
    private readonly DeltaOptions _engineOptions;

    public Phase4IntelligenceTests()
    {
        Directory.CreateDirectory(_dir);
        Directory.CreateDirectory(Path.Combine(_dir, "personal"));
        _deltaOptions = new DeltaOptions
        {
            DataDirectory = _dir,
            Engine = false,
            You = new You { Name = "Jordan", TimeZone = "America/Los_Angeles" },
        };
        _engineOptions = new DeltaOptions
        {
            DataDirectory = Path.Combine(_dir, "personal"),
            Engine = true,
            Compartment = "personal",
            PictureOut = "full",
            You = new You { Name = "Jordan", TimeZone = "America/Los_Angeles" },
        };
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

    // ---- 4.1 Living State of Life & Multi-Step Goals --------------------------------------------------------

    [Fact]
    public void LifeProfilePreservesUserEditsAcrossAutomatedSynthesisAndFormatsPromptBlock()
    {
        var thread = new ThreadStore(_deltaOptions);
        var feedback = new Feedback(_deltaOptions, NullLogger<Feedback>.Instance);
        var suggestions = new Suggestions(_deltaOptions, thread, feedback, new Tuning(_deltaOptions), new Routines(_deltaOptions));
        var store = new Store(_deltaOptions);
        var gate = new ModelGate(_deltaOptions, Owners.For(_deltaOptions), [], NullLogger<ModelGate>.Instance);
        var quarantine = new Quarantine(_deltaOptions, new DummyHttp(),
            new ModelSelection(_deltaOptions, new Secrets(_deltaOptions), new DummyHttp(), NullLogger<ModelSelection>.Instance),
            store, gate, NullLogger<Quarantine>.Instance);
        var profile = new LifeProfile(_deltaOptions, thread, suggestions, quarantine, NullLogger<LifeProfile>.Instance);

        // User edits DecisionHeuristics manually.
        var edited = profile.Update(decisionHeuristics: "Protect Sunday family mornings; keep $500 checking cushion.", byUser: true);
        Assert.Contains("decisionHeuristics", edited.UserEditedFields);

        // Automated synthesis updates all fields EXCEPT user-edited DecisionHeuristics!
        var refreshed = profile.Update(
            activePriorities: "Finish Q1 home remodel and prepare for spring marathon.",
            currentLoad: "Moderate workweek, good sleep recovery.",
            decisionHeuristics: "SHOULD NOT OVERWRITE USER EDIT",
            communicationPreferences: "Keep briefs crisp and plain-text.",
            byUser: false);

        Assert.Equal("Protect Sunday family mornings; keep $500 checking cushion.", refreshed.DecisionHeuristics);
        Assert.Contains("home remodel", refreshed.ActivePriorities);
        Assert.Contains("State of life for Jordan", profile.PromptBlock("Jordan"));
        Assert.Contains("Protect Sunday family mornings", profile.PromptBlock("Jordan"));
        Assert.Equal(BackgroundPriority.Learning, Quarantine.PriorityOf(Store.Jobs.LifeProfile));
    }

    [Fact]
    public void GoalsTracksMilestonesCrossWorkspaceLinksAndWeeklyChiefOfStaffReview()
    {
        var goals = new Goals(_deltaOptions);
        var g = goals.Create("Run spring half marathon", "Build aerobic base", new DateOnly(2027, 4, 15), GoalPriority.High);
        var m1 = goals.AddMilestone(g.Id, "Complete 10-mile long run", new DateOnly(2026, 12, 10))!;  // overdue
        var m2 = goals.AddMilestone(g.Id, "Register for race", new DateOnly(2027, 1, 15))!;
        Assert.True(goals.SetMilestoneStatus(g.Id, m2.Id, MilestoneStatus.Done));
        var link = goals.Link(g.Id, "personal:loop:42", "Book travel hotel");
        Assert.NotNull(link);

        var loaded = goals.Get(g.Id)!;
        Assert.Equal(2, loaded.Milestones.Count);
        Assert.Single(loaded.Links);

        var review = goals.WeeklyReviewSummary(new DateOnly(2026, 12, 20));
        Assert.Contains("Run spring half marathon", review);
        Assert.Contains("1/2 milestones done", review);
        Assert.Contains("1 OVERDUE (Complete 10-mile long run)", review);
        Assert.Contains("1 linked items", review);
    }

    // ---- 4.2 Upgraded People Intelligence (Group Chat Attribution, Graph, Style, Role Resolution) -----------

    [Fact]
    public void PeopleAttributesGroupChatsBuildsRelationGraphTracksStyleAndResolvesByRole()
    {
        var contacts = new Contacts(_engineOptions, NullLogger<Contacts>.Instance);
        contacts.Upload([
            new UploadedContact("c1", "Ray Mercer", null, null, null, ["ray@hgc.org"], ["+15550001111"], null, null, null, false),
            new UploadedContact("c2", "Paige Ellis", null, null, null, ["paige@example.com"], ["+15550002222"], null, null, null, false),
            new UploadedContact("c3", "Milo Ellis", null, null, null, [], [], null, null, null, false),
        ]);

        var loops = new Loops(_engineOptions, NullLogger<Loops>.Instance);
        var patterns = new Patterns(_engineOptions, new Activity(_engineOptions));
        var store = new Store(_engineOptions);
        var gate = new ModelGate(_engineOptions, Owners.For(_engineOptions), [], NullLogger<ModelGate>.Instance);
        var quarantine = new Quarantine(_engineOptions, new DummyHttp(),
            new ModelSelection(_engineOptions, new Secrets(_engineOptions), new DummyHttp(), NullLogger<ModelSelection>.Instance),
            store, gate, NullLogger<Quarantine>.Instance);
        var people = new People(_engineOptions, contacts, quarantine, patterns, loops, NullLogger<People>.Instance);

        // Seed 3 group-chat messages from Ray Mercer in "HGC Board" group (previously excluded by !t.IsGroup!).
        using (var db = EngineDb.Open(_engineOptions))
        {
            var t0 = DateTimeOffset.Now.AddHours(-2);
            for (var i = 0; i < 3; i++)
            {
                db.Texts.Add(new StoredText
                {
                    Hash = $"hgc-board-{i}",
                    App = "gmessages",
                    ThreadKey = "g:hgc-board",
                    Conversation = "HGC Board",
                    IsGroup = true,
                    Sender = "Ray Mercer",
                    FromMe = false,
                    Body = $"Budget note {i + 1} for next week.",
                    Time = t0.AddMinutes(i),
                    Kind = TextKind.Text,
                    Processed = true,
                });
            }
            db.SaveChanges();
        }

        // Group chat messages are strictly attributed to Ray Mercer with [group: HGC Board] tag!
        var exchanges = people.NewExchanges();
        var rayExchange = Assert.Single(exchanges, e => e.Person == "Ray Mercer");
        Assert.Equal(3, rayExchange.Texts.Count);
        Assert.All(rayExchange.Texts, t => Assert.StartsWith("[group: HGC Board] ", t.Text, StringComparison.Ordinal));

        // Person-to-Person Relationship Graph: User edges auto-keep; external edges wait for approval.
        var keptRel = people.AddRelation("Milo Ellis", "childOf", "Paige Ellis", PersonNoteSource.User)!;
        Assert.Equal(PersonRelationStatus.Kept, keptRel.Status);
        var pendingRel = people.AddRelation("Ray Mercer", "boardMemberWith", "Paige Ellis", PersonNoteSource.Email)!;
        Assert.Equal(PersonRelationStatus.Pending, pendingRel.Status);
        Assert.Single(people.RelationsOf("Milo Ellis"));
        Assert.Empty(people.RelationsOf("Ray Mercer"));  // pending until approved!
        Assert.True(people.DecideRelation(pendingRel.Id, keep: true));
        Assert.Single(people.RelationsOf("Ray Mercer"));

        // Per-person communication style + role-based semantic resolution.
        people.AddFact("Ray Mercer", "Ray Mercer is HGC's treasurer and handles the annual budget.");
        people.SetStyle("Ray Mercer", warmth: "concise and friendly", responseNorm: "prefers email for board topics", preferredChannel: "email");

        var described = people.Describe("Ray Mercer");
        Assert.Contains("Ray Mercer (boardMemberWith) Paige Ellis", described);
        Assert.Contains("prefers email", described);

        // Asking about "the treasurer" resolves Ray Mercer even without naming him!
        var byRole = people.ResolveByRole("What did the treasurer say about the budget?");
        Assert.Contains("Ray Mercer", byRole);
    }

    // ---- 4.3 Unified Multi-Source Health System (Priority Merge, Workout Dedup, Garmin JSON, Projection) ----

    [Fact]
    public async Task HealthStoreMergesByPriorityDeduplicatesWorkoutsIngestsGarminJsonAndProjectsWellness()
    {
        var health = new HealthStore(_engineOptions);
        var day = DateOnly.FromDateTime(DateTime.Today);

        // 1) Health Connect arrives first with sleep + steps.
        health.UpsertDaily(day, HealthSource.HealthConnect, new HealthDailyPatch(SleepMinutes: 390, Steps: 8200, ActiveMinutes: 40));
        // 2) Garmin Connect arrives later -> higher priority overwrites sleep/steps and adds Body Battery & HRV; keeps Health Connect's activeMinutes!
        var merged = health.UpsertDaily(day, HealthSource.Garmin, new HealthDailyPatch(SleepMinutes: 320, SleepScore: 54, BodyBatteryNow: 30, BodyBatteryHigh: 65, RestingHr: 58, HrvStatus: "Low", HrvMs: 42, Steps: 8500));

        Assert.Equal(320, merged.SleepMinutes);         // Garmin won
        Assert.Equal(8500, merged.Steps);               // Garmin won
        Assert.Equal(40, merged.ActiveMinutes);         // Health Connect gap-fill preserved!
        Assert.True(HealthStore.IsLowReadiness(merged));
        Assert.Contains("Low recovery", merged.ReadinessNote);

        // 3) Lower-priority Health Connect update later does NOT overwrite Garmin's higher-priority sleep!
        var afterHc = health.UpsertDaily(day, HealthSource.HealthConnect, new HealthDailyPatch(SleepMinutes: 480, Steps: 9000));
        Assert.Equal(320, afterHc.SleepMinutes);
        Assert.Equal(8500, afterHc.Steps);

        // 4) Workout deduplication: Health Connect logs a 45m run; Garmin logs the same run 4 minutes shifted -> single deduplicated workout with Garmin source + training load!
        var runStart = DateTimeOffset.Now.AddHours(-3);
        health.UpsertWorkout("hc-run-1", HealthSource.HealthConnect, runStart, 45.0, "running", distanceMeters: 8000, calories: 520);
        health.UpsertWorkout("garmin-12345", HealthSource.Garmin, runStart.AddMinutes(4), 46.0, "running", distanceMeters: 8050, avgHr: 154, trainingLoad: 92.5);
        var workouts = health.RecentWorkouts(7);
        var single = Assert.Single(workouts);
        Assert.Equal(HealthSource.Garmin, single.Source);
        Assert.Equal(154, single.AvgHr);
        Assert.Equal(520, single.Calories);  // preserved from Health Connect!
        Assert.Equal(92.5, single.TrainingLoad);

        // 5) Garmin JSON parser ingests normalized payload cleanly.
        var prevDay = day.AddDays(-1).ToString("yyyy-MM-dd");
        var count = GarminConnector.IngestJson(health, $$"""
            {
              "days": [{"day":"{{prevDay}}","sleepMinutes":465,"sleepScore":84,"bodyBatteryNow":82,"steps":11200}],
              "workouts": [{"externalId":"g-99","start":"{{DateTimeOffset.Now.AddDays(-1):o}}","durationMinutes":30,"activityType":"cycling","avgHr":138}],
              "samples": [{"metric":"weightKg","value":76.4,"unit":"kg","recordedAt":"{{DateTimeOffset.Now:o}}"}]
            }
            """);
        Assert.Equal(3, count);
        Assert.Contains("11,200 steps", health.Day(day.AddDays(-1))!.ReadinessNote);
        Assert.Single(health.RecentSamples("weightKg", 7));
        Assert.Contains("running", health.Summary(7));

        // 6) WellnessProjector projects daily health into Picture.
        var projector = new WellnessProjector(Owners.For(_engineOptions), health, new RecordShape(_engineOptions));
        var projected = await projector.ProjectAsync(CancellationToken.None);
        Assert.NotNull(projected);
        Assert.Equal(2, projected!.Count);
        Assert.Contains(projected, r => r.Kind == RecordKinds.Wellness && (bool?)r.Structure["lowReadiness"] == true);
    }

    // ---- 4.4 Windows Desktop Ambient Focus Presence ---------------------------------------------------------

    [Fact]
    public void DesktopPresenceHoldsNonUrgentNudgesDuringMeetingsAndExpiresStaleHeartbeats()
    {
        var presence = new DesktopPresence();
        var t0 = DateTimeOffset.Now;

        Assert.Equal(DesktopFocusState.Available, presence.CurrentState(t0));
        Assert.False(presence.ShouldHoldNonUrgent(t0));

        presence.Report("work-pc", DesktopFocusState.InMeeting, t0);
        Assert.Equal(DesktopFocusState.InMeeting, presence.CurrentState(t0.AddMinutes(1)));
        Assert.True(presence.ShouldHoldNonUrgent(t0.AddMinutes(1)));

        // Presenting outranks InMeeting across multiple PCs.
        presence.Report("home-pc", DesktopFocusState.Presenting, t0.AddMinutes(1));
        Assert.Equal(DesktopFocusState.Presenting, presence.CurrentState(t0.AddMinutes(2)));
        Assert.True(presence.ShouldHoldNonUrgent(t0.AddMinutes(2)));

        // Stale heartbeats (>5 minutes old) expire back to Available automatically!
        Assert.Equal(DesktopFocusState.Available, presence.CurrentState(t0.AddMinutes(10)));
        Assert.False(presence.ShouldHoldNonUrgent(t0.AddMinutes(10)));
    }

    // ---- 4.5 UI-Driven Workspace Connector Setup (Garmin Connect + Personal Google Calendar) ----------------

    [Fact]
    public async Task WorkspaceSetupConfiguresGarminWithMfaAndDisconnectsCleanly()
    {
        var machine = Path.Combine(_dir, "machine-garmin");
        var wsDir = Path.Combine(_dir, "ws-personal-garmin");
        var defaults = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Delta:DataDirectory"] = machine }).Build();
        var instance = new Delta.Workspaces.Spoke.WorkspaceInstance("personal", wsDir, machineScope: false);
        var secrets = new Delta.Workspaces.Spoke.WorkspaceSecrets(instance);

        // WorkspaceEngine inherits Delta's shared WakeWordWork so workspaces find the read-only Python venv.
        var engineOpts = Delta.Workspaces.Spoke.WorkspaceEngine.Options(instance, secrets, defaults);
        Assert.Equal(Path.Combine(machine, "wakeword-training"), engineOpts.WakeWordWork);

        var setup = new Delta.Workspaces.Spoke.WorkspaceSetup(instance, secrets, () => "running", defaults: defaults)
        {
            GarminLogin = (opts, email, password, mfaCode, oauth1, oauth2, _) =>
            {
                if (!string.IsNullOrWhiteSpace(mfaCode))
                {
                    var dir = GarminConnector.TokenDirectory(opts);
                    Directory.CreateDirectory(dir);
                    File.WriteAllText(Path.Combine(dir, "oauth1_token.json"), """{"oauth_token":"t1"}""");
                    File.WriteAllText(Path.Combine(dir, "oauth2_token.json"), """{"access_token":"t2"}""");
                    return Task.FromResult(new GarminLoginResult(true, MfaRequired: false, Account: "runner@example.com"));
                }
                Assert.Equal("runner@example.com", email);
                Assert.Equal("secret-pass", password);
                return Task.FromResult(new GarminLoginResult(true, MfaRequired: true, Account: email));
            },
        };

        // Step 1: Email + password returns mfaRequired without restarting yet.
        var step1 = await setup.RunAsync(new System.Text.Json.Nodes.JsonObject
        {
            ["op"] = "garmin-login",
            ["email"] = "runner@example.com",
            ["password"] = "secret-pass",
        }, CancellationToken.None);
        Assert.True((bool?)step1.Reply["ok"]);
        Assert.True((bool?)step1.Reply["mfaRequired"]);
        Assert.False(step1.Restart);
        Assert.Null(instance.Config.Connectors.GarminAccount);

        // Step 2: MFA verification saves tokens, records GarminAccount, and restarts the workspace.
        var step2 = await setup.RunAsync(new System.Text.Json.Nodes.JsonObject
        {
            ["op"] = "garmin-login",
            ["mfaCode"] = "654321",
        }, CancellationToken.None);
        Assert.True((bool?)step2.Reply["ok"]);
        Assert.False((bool?)step2.Reply["mfaRequired"]);
        Assert.True(step2.Restart);
        Assert.Equal("runner@example.com", instance.Config.Connectors.GarminAccount);
        Assert.Equal("runner@example.com", (string?)step2.Reply["garmin"]?["account"]);
        Assert.True(GarminConnector.HasTokens(engineOpts));

        // Disconnect removes tokens and clears GarminAccount.
        var removed = await setup.RunAsync(new System.Text.Json.Nodes.JsonObject { ["op"] = "garmin-remove" }, CancellationToken.None);
        Assert.True(removed.Restart);
        Assert.Null(instance.Config.Connectors.GarminAccount);
        Assert.Null(removed.Reply["garmin"]);
        Assert.False(GarminConnector.HasTokens(engineOpts));
    }

    [Fact]
    public async Task WorkspaceSetupConfiguresPersonalGoogleCalendarOAuthAndRemovesCleanly()
    {
        var wsDir = Path.Combine(_dir, "ws-personal-gcal");
        var instance = new Delta.Workspaces.Spoke.WorkspaceInstance("personal", wsDir, machineScope: false);
        var secrets = new Delta.Workspaces.Spoke.WorkspaceSecrets(instance);
        var fakeGoogle = new StubHttpHandler(req =>
        {
            if (req.RequestUri!.ToString().Contains("token"))
            {
                var idPayload = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("""{"email":"jordan@gmail.com"}"""))
                    .TrimEnd('=').Replace('+', '-').Replace('/', '_');
                var json = $$"""{"refresh_token":"gcal-refresh-123","scope":"https://www.googleapis.com/auth/calendar.events","id_token":"hdr.{{idPayload}}.sig"}""";
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json"),
                };
            }
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK);
        });
        var setup = new Delta.Workspaces.Spoke.WorkspaceSetup(instance, secrets, () => "running", fakeGoogle);

        var started = await setup.RunAsync(new System.Text.Json.Nodes.JsonObject
        {
            ["op"] = "gcal-start",
            ["kind"] = "web",
            ["clientId"] = "1234567890-abc.apps.googleusercontent.com",
            ["clientSecret"] = "GOCSPX-secret123456",
            ["redirect"] = "https://delta.example.com/api/google/callback",
        }, CancellationToken.None);
        Assert.True((bool?)started.Reply["ok"]);
        Assert.True((bool?)started.Reply["web"]);
        Assert.Contains("calendar.events", (string?)started.Reply["url"]);
        var state = (string)started.Reply["state"]!;

        var done = await setup.RunAsync(new System.Text.Json.Nodes.JsonObject
        {
            ["op"] = "gcal-complete",
            ["state"] = state,
            ["code"] = "auth-code-xyz",
        }, CancellationToken.None);
        Assert.True((bool?)done.Reply["ok"]);
        Assert.True(done.Restart);
        Assert.Equal("jordan@gmail.com", instance.Config.Connectors.GoogleCalendarAccount);
        Assert.Equal("gcal-refresh-123", secrets.Get(GoogleCalendar.RefreshSecret));
        Assert.Equal("jordan@gmail.com", (string?)done.Reply["googleCalendar"]?["account"]);

        var removed = await setup.RunAsync(new System.Text.Json.Nodes.JsonObject { ["op"] = "gcal-remove" }, CancellationToken.None);
        Assert.True(removed.Restart);
        Assert.Null(instance.Config.Connectors.GoogleCalendarAccount);
        Assert.Null(secrets.Get(GoogleCalendar.RefreshSecret));
        Assert.Null(removed.Reply["googleCalendar"]);
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(respond(request));
    }

    private sealed class DummyHttp : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }
}
