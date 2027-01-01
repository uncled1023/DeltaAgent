using System.Text.Json;
using System.Text.Json.Nodes;
using Delta.Agent;
using Delta.Sealing;
using Delta.Workspaces;
using Delta.Workspaces.Spoke;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Delta.Agent.Tests;

/// <summary>
/// A workspace running Delta's own engine (docs/workspaces.md): it reads only its own connections, its agent gets only the
/// tools that read, and moving what Delta has from the workspace's mailboxes and calendar takes exactly those rows (by rule)
/// and nothing of the user's personal data.
/// </summary>
public sealed class WorkspaceEngineTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "delta-wse-" + Guid.NewGuid().ToString("N"));

    public WorkspaceEngineTests() => Directory.CreateDirectory(_dir);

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

    /// <summary>Delta's own settings, as appsettings.json gives them: its calendars, mailboxes, lists and shared calendars.</summary>
    private static IConfiguration DeltaDefaults() => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["Delta:Calendars:0"] = "calendar.personal",
        ["Delta:Calendars:1"] = "calendar.board",
        ["Delta:SharedCalendars:partner:0"] = "calendar.partner",
        ["Delta:MailAccounts:0:Name"] = "personal",
        ["Delta:MailAccounts:0:Address"] = "me@gmail.com",
        ["Delta:MailAccounts:0:PasswordFile"] = "gmail-personal-app-password.txt",
        ["Delta:TimeZone"] = "America/Denver",
        ["Delta:UserName"] = "Sam",
    }).Build();

    private (WorkspaceInstance Instance, WorkspaceSecrets Secrets) Workspace()
    {
        var instance = new WorkspaceInstance("board", Path.Combine(_dir, "board"), machineScope: false);
        instance.Update(c => c with
        {
            Connectors = new WorkspaceConnectors
            {
                Mail = [new MailConnector("board", "sam@board.org")],
                HomeAssistantUrl = "http://ha.local:8123",
                Calendars = ["calendar.board"],
            },
        });
        var secrets = new WorkspaceSecrets(instance);
        secrets.Set(WorkspaceSecrets.Anthropic, "sk-test");
        secrets.Set("mail-board", "board-app-password");
        return (instance, secrets);
    }

    [Fact]
    public void AWorkspaceReadsOnlyItsOwnConnections()
    {
        var (instance, secrets) = Workspace();
        File.WriteAllText(Path.Combine(_dir, "board", "gmail-personal-app-password.txt"), "personal-password");

        var options = WorkspaceEngine.Options(instance, secrets, DeltaDefaults());

        Assert.Equal(instance.DataDirectory, options.DataDirectory);
        // Whisper's models in its own folder, not the cache Delta's account writes.
        Assert.Equal(Path.Combine(instance.DataDirectory, "hf-cache"), options.TranscribeCachePath);
        Assert.Equal(["calendar.board"], options.Calendars);
        Assert.Empty(options.SharedCalendars);
        Assert.Empty(options.TodoLists);
        Assert.Equal("http://ha.local:8123", options.HomeAssistantUrl);
        // Who the user is comes only from Delta (WhoYouAreComesFromDelta), never from the install's defaults.
        Assert.Equal(You.Unnamed, options.You.Name);
        var mail = Assert.Single(options.MailAccounts);
        Assert.Equal(("board", "sam@board.org"), (mail.Name, mail.Address));
        // Its secrets come from its own store, never from files: not even one sitting in its folder.
        Assert.Equal("board-app-password", options.ReadSecret(mail.PasswordFile));
        Assert.Equal("sk-test", options.ReadSecret(options.AnthropicKeyFile));
        Assert.Null(options.ReadSecret("gmail-personal-app-password.txt"));
        Assert.Null(options.ReadSecret(options.HomeAssistantTokenFile));
        Assert.Contains("sam@board.org", options.MyAddresses());
    }

    [Fact]
    public void WhoYouAreComesFromDelta()
    {
        // What Delta knows of the user, as it sends it with the context; the workspace's own app carries none of it.
        var delta = new DeltaOptions
        {
            You = new You
            {
                Name = "Robin", FullName = "Robin Vale", Nicknames = ["Rob"], TimeZone = "America/Chicago", Emails = ["robin@example.com", "robin@work.example"],
                Mailing = PostalAddress.Parse("PO Box 118, Ridgeview, CO 80000"), Shipping = PostalAddress.Parse("410 Maple Dr #118, Ridgeview, CO 80000"),
                PostOffice = new PostOffice { Name = "Ridgeview Post Office", Address = PostalAddress.Parse("410 Maple Dr, Ridgeview, CO 80000") },
                CarriersDeliverToBox = true,
            },
        };
        var you = Delta.Agent.Picture.WorkspaceContext.You(delta);
        var (instance, secrets) = Workspace();
        var bare = new ConfigurationBuilder().Build();

        Assert.Equal(You.Unnamed, WorkspaceEngine.Options(instance, secrets, bare).You.Name);  // before Delta says

        var user = You.From(you);
        Assert.NotNull(user);
        instance.Update(c => c with { You = user });
        var options = WorkspaceEngine.Options(instance, secrets, bare);
        Assert.Equal(("Robin", "Robin Vale", "America/Chicago"), (options.You.Name, options.You.FullName, options.You.TimeZone));
        Assert.Equal(["Rob"], options.You.Nicknames);
        Assert.Contains("robin@example.com", options.MyAddresses());
        Assert.Contains("robin@work.example", options.MyAddresses());
        // The engine gets the box, where packages go and the post office: it flags a package sent where it won't arrive.
        Assert.Equal(("118", "Ridgeview Post Office", true), (options.You.Box?.Box, options.You.PostOfficeName, options.You.CarriersDeliverToBox));
        Assert.Equal("410 Maple Dr #118, Ridgeview, CO 80000", options.You.Shipping?.ToString());
        Assert.True(user.Same(You.From(Delta.Agent.Picture.WorkspaceContext.You(delta))));
        // Its own mailbox isn't one of the others; one it adds is.
        instance.Update(c => c with { Connectors = c.Connectors with { OwnAddresses = ["robin@hgc.example", "sam@board.org"] } });
        Assert.Equal(["robin@example.com", "robin@work.example", "robin@hgc.example"], WorkspaceEngine.Options(instance, secrets, bare).You.Emails);

        // What isn't one is left out: an unknown time zone, a name that's far too long.
        var odd = You.From(new JsonObject { ["name"] = new string('x', 500), ["timeZone"] = "Nowhere/Here", ["nicknames"] = new JsonArray(new string('y', 300), "Rob") });
        Assert.Equal((You.Unnamed, DeltaOptions.MachineTimeZone()), (odd!.Name, odd.TimeZone));
        Assert.Equal(["Rob"], odd.Nicknames);
        Assert.Null(You.From(new JsonObject { ["nicknames"] = 3 }));  // not one at all
        Assert.Null(You.From(null));
    }

    [Fact]
    public async Task ItsAgentGetsOnlyTheToolsThatRead()
    {
        var (instance, secrets) = Workspace();
        var services = new ServiceCollection();
        services.AddLogging(b => b.ClearProviders());
        var options = WorkspaceEngine.Options(instance, secrets, DeltaDefaults());
        DeltaServices.Add(services, options);
        services.AddSingleton<EngineSource>();
        await using var provider = services.BuildServiceProvider();

        var source = provider.GetRequiredService<EngineSource>();
        var names = source.Tools.Select(t => t.Name).ToHashSet();

        Assert.NotEmpty(names);
        // Every tool that only reads (ToolAccess), not a short list: what you'd ask of the workspace's own data is there.
        Assert.All(names, n => Assert.True(ToolAccess.OnlyReads(n), n));
        foreach (var reads in new[] { "aboutPerson", "findPerson", "packages", "spending", "trips", "upcomingBirthdays", "recentTexts", "searchNotes" })
        {
            Assert.Contains(reads, names);
        }
        Assert.Contains("searchEmails", names);
        Assert.Contains("openLoops", names);
        // "What's on my todos?" is the To-dos page, not a list in Home Assistant: each tool says which it is.
        Assert.Contains("To-dos page", source.Tools.Single(t => t.Name == "openLoops").Description);
        Assert.Contains("Not their to-dos", source.Tools.Single(t => t.Name == "getTodos").Description);
        foreach (var acting in new[] { "setAlarm", "createCalendarEvent", "addTodo", "closeLoop", "draftReply", "homeControl", "askWorkspace", "saveNote" })
        {
            Assert.DoesNotContain(acting, names);
            Assert.StartsWith("Unknown tool", await source.RunAsync(acting, new Dictionary<string, JsonElement>(), CancellationToken.None));
        }
    }

    [Fact]
    public async Task AClaudeAccountIsEnoughForItsEngine()
    {
        // A new workspace (the laptop's, at first) answers, keeps notes and remembers before anything is connected.
        var instance = new WorkspaceInstance("work", Path.Combine(_dir, "work"), machineScope: false);
        var secrets = new WorkspaceSecrets(instance);
        Assert.Equal("no-key", WorkspaceEngine.State(instance, secrets));
        Assert.False(WorkspaceEngine.Add(new ServiceCollection(), instance, secrets));
        secrets.Set(WorkspaceSecrets.Anthropic, "sk-test");
        Assert.Equal("running", WorkspaceEngine.State(instance, secrets));
        var services = new ServiceCollection();
        services.AddLogging(b => b.ClearProviders());
        Assert.True(WorkspaceEngine.Add(services, instance, secrets));
        await using var provider = services.BuildServiceProvider();
        var source = provider.GetRequiredService<EngineSource>();
        Assert.Contains("searchNotes", source.Tools.Select(t => t.Name));
        Assert.Empty(provider.GetRequiredService<DeltaOptions>().MailAccounts);
    }

    [Fact]
    public async Task ItsEnginePublishesToDeltaAndTakesTheUsersCommands()
    {
        var (instance, secrets) = Workspace();
        var services = new ServiceCollection();
        services.AddLogging(b => b.ClearProviders());
        Assert.True(WorkspaceEngine.Add(services, instance, secrets));
        await using var provider = services.BuildServiceProvider();

        // Everything a workspace's records and commands need resolves from its own engine's services.
        Assert.IsType<HubSink>(provider.GetRequiredService<Delta.Agent.Picture.IPictureSink>());
        Assert.NotNull(provider.GetRequiredService<Delta.Agent.Picture.CommandApplier>());
        Assert.NotNull(provider.GetRequiredService<Delta.Agent.Picture.Publisher>());
        // Its background work, re-checks (its own and Delta's) and links to your loops included.
        var hosted = provider.GetServices<Microsoft.Extensions.Hosting.IHostedService>().ToList();
        Assert.Contains(hosted, s => s is LoopReview);
        Assert.Contains(hosted, s => s is LoopLinks);
        Assert.Contains(hosted, s => s is SelfTuning);  // its own rules when Sealed (Delta tunes an Open one's)
        Assert.Contains(hosted, s => s is Reflection);  // its own reflection: what it proposes goes to the Notebook
        Assert.Contains(hosted, s => s is People);  // and everything else Delta's engine ran: people, desks, plans, trips, quotes
        Assert.Contains(hosted, s => s is Specialists);
        Assert.Contains(hosted, s => s is TripPlanner);
        Assert.DoesNotContain(hosted, s => s is HomeTools);  // the house only when it runs it
        Assert.DoesNotContain(hosted, s => s is Proactive);  // only Delta notifies
        Assert.Empty(provider.GetRequiredService<Specialists>().All());  // no desks until chosen
        Assert.Contains(provider.GetServices<Delta.Agent.Picture.IProjector>(), p => p is Delta.Agent.Picture.OutboxProjector);
        Assert.Contains(provider.GetServices<Delta.Agent.Picture.IProjector>(), p => p is Delta.Agent.Picture.SuggestionProjector);
        Assert.Contains(provider.GetServices<Delta.Agent.Picture.IProjector>(), p => p is Delta.Agent.Picture.HealthProjector);
        Assert.Contains(provider.GetServices<Delta.Agent.Picture.IProjector>(), p => p is Delta.Agent.Picture.PatternProjector);
        Assert.Contains(provider.GetServices<Delta.Agent.Picture.IProjector>(), p => p is Delta.Agent.Picture.ActionProjector);
        Assert.Contains(provider.GetServices<Delta.Agent.Picture.IProjector>(), p => p is Delta.Agent.Picture.WellnessProjector);
        Assert.Contains(provider.GetServices<Delta.Agent.Picture.IProjector>(), p => p is Delta.Agent.Picture.UsageProjector);
        Assert.Contains(provider.GetServices<Delta.Agent.Picture.IProjector>(), p => p is Delta.Agent.Picture.HouseFactProjector);
        Assert.Contains(provider.GetServices<Delta.Agent.Picture.IProjector>(), p => p is Delta.Agent.Picture.SharingProjector);
        Assert.Contains(provider.GetServices<Delta.Agent.Picture.IProjector>(), p => p is HouseCalendarProjector);
        Assert.Equal(26, provider.GetServices<Delta.Agent.Picture.IProjector>().Count());
        var loops = provider.GetRequiredService<Loops>();
        var id = loops.Add(Loops.Mine, LoopSource.Email, "board", "Pat", "pat@board.org", "Send the minutes", null, DateTimeOffset.Now, "m1@board.org")!.Value;
        var applier = provider.GetRequiredService<Delta.Agent.Picture.CommandApplier>();

        // Its own item: applied, once, however often it's sent.
        var done = Delta.Agent.Picture.ItemCommand.New(Delta.Agent.Picture.ItemId.Of("board", "loop", id), "status", new() { ["status"] = "done" });
        // It waited as text for the workspace to take it, with who asked: the workspace's change log says so.
        using (ChangeScope.Begin(ChangeBy.You, "phone", "Pixel"))
        {
            done = done with { By = ChangeScope.ToJson() };
        }
        done = Delta.Agent.Picture.ItemCommand.FromJson(System.Text.Json.Nodes.JsonNode.Parse(done.ToJson().ToJsonString()))!;
        var first = applier.Apply(done);
        Assert.True(first.Ok, first.Error);
        var logged = provider.GetRequiredService<ChangeLog>().List(new ChangeQuery("loop", $"{id}"))[0];
        Assert.Equal((ChangeBy.You, "phone", "Pixel"), (logged.By, logged.Via, logged.Device));
        Assert.Contains(logged.Changes.Single(c => c.Kind == "loop").Fields, f => f.Field == "Status");
        Assert.Equal(LoopStatus.Done, loops.Source(id)!.Loop.Status);
        loops.SetStatus(id, LoopStatus.Open);
        Assert.True(applier.Apply(done).Ok);
        Assert.Equal(LoopStatus.Open, loops.Source(id)!.Loop.Status);
        // Not its item, not a verb, no such item.
        Assert.False(applier.Apply(Delta.Agent.Picture.ItemCommand.New(Delta.Agent.Picture.ItemId.Of("personal", "loop", id), "status", new() { ["status"] = "done" })).Ok);
        Assert.False(applier.Apply(Delta.Agent.Picture.ItemCommand.New(Delta.Agent.Picture.ItemId.Of("board", "loop", id), "send-email")).Ok);
        Assert.True(applier.Apply(Delta.Agent.Picture.ItemCommand.New(Delta.Agent.Picture.ItemId.Of("board", "loop", 9999), "snooze", new() { ["until"] = "2026-12-30" })).Missing);
        // A booking changed by hand from Delta's trips page, then taken off.
        var itineraries = provider.GetRequiredService<Itineraries>();
        var booking = itineraries.Add(new BookingEdit(BookingKind.Restaurant, BookingStatus.Confirmed, "", "Dinner at Boathouse Grill", "", "2026-12-20T19:00", null, null, null, "", ""));
        var renamed = applier.Apply(Delta.Agent.Picture.ItemCommand.New(Delta.Agent.Picture.ItemId.Of("board", "booking", booking), "edit",
            new() { ["title"] = "Dinner at Boathouse Grill", ["toPlace"] = null }));
        Assert.True(renamed.Ok, renamed.Error);
        Assert.Equal("Dinner at Boathouse Grill", itineraries.Get(booking)!.Title);
        Assert.True(applier.Apply(Delta.Agent.Picture.ItemCommand.New(Delta.Agent.Picture.ItemId.Of("board", "booking", booking), "remove")).Ok);
        Assert.Null(itineraries.Get(booking));  // one added by hand is deleted

        // Answered from another workspace's account: the email is replied, and the loop it made is done.
        var mail = provider.GetRequiredService<MailTriage>();
        mail.EnsureReady();
        using (var db = Delta.Agent.Data.EngineDb.Open(new DeltaOptions { DataDirectory = instance.DataDirectory }))
        {
            db.Emails.Add(new StoredEmail
            {
                Account = "board-mail", UidValidity = 3, Uid = 7, Date = DateTimeOffset.Now.AddHours(-2), FromAddress = "pat@board.org", Subject = "Minutes?",
                NeedsReply = true, MessageId = "q1@board.org",
            });
            db.SaveChanges();
        }
        var asked = loops.Add(Loops.Mine, LoopSource.Email, "board-mail", "Pat", "pat@board.org", "Answer Pat about the minutes", null, DateTimeOffset.Now.AddHours(-2), "q1@board.org")!.Value;
        var answered = applier.Apply(Delta.Agent.Picture.ItemCommand.New(Delta.Agent.Picture.ItemId.Of("board", "message", "board-mail-3-7"), "answered", new() { ["via"] = "personal" }));
        Assert.True(answered.Ok, answered.Error);
        Assert.Equal(LoopStatus.Resolved, loops.Source(asked)!.Loop.Status);
        Assert.True(applier.Apply(Delta.Agent.Picture.ItemCommand.New(Delta.Agent.Picture.ItemId.Of("board", "message", "board-mail-3-99"), "answered")).Missing);

        // They wrote back to another workspace: what the user was waiting on is done; a "mine" loop isn't touched.
        var waiting = loops.Add(Loops.Theirs, LoopSource.EmailSent, "board-mail", "Pat", "pat@board.org", "Pat sends the agenda", null, DateTimeOffset.Now.AddDays(-1), "s1@board.org")!.Value;
        Assert.True(applier.Apply(Delta.Agent.Picture.ItemCommand.New(Delta.Agent.Picture.ItemId.Of("board", "loop", waiting), "touch", new() { ["at"] = DateTimeOffset.Now.ToString("o") })).Ok);
        Assert.Equal(LoopStatus.Resolved, loops.Source(waiting)!.Loop.Status);
        Assert.True(applier.Apply(Delta.Agent.Picture.ItemCommand.New(Delta.Agent.Picture.ItemId.Of("board", "loop", id), "touch", new() { ["at"] = DateTimeOffset.Now.ToString("o") })).Missing);

        // A correction in another workspace: queued for this one's review, with the user's judgement; not for a judged loop.
        var promo = loops.Add(Loops.Mine, LoopSource.Email, "board-mail", "Shop", "deals@shop.com", "Use the 20% coupon", null, DateTimeOffset.Now, "p1@shop.com")!.Value;
        Delta.Agent.Picture.ItemCommand Recheck(long loop, string reason) => Delta.Agent.Picture.ItemCommand.New(Delta.Agent.Picture.ItemId.Of("board", "loop", loop), "recheck",
            new() { ["reason"] = reason, ["source"] = "email", ["direction"] = "mine", ["person"] = "Store", ["evidence"] = "Email from Store · \"Sale\"", ["item"] = "Alex owes Store: Use the coupon" });
        Assert.False(applier.Apply(Recheck(promo, "spam")).Ok);
        Assert.True(applier.Apply(Recheck(promo, "noAsk")).Ok);
        var queued = Assert.Single(provider.GetRequiredService<Corrections>().Rechecks());
        Assert.Equal((promo, LoopReason.NoAsk, "Alex owes Store: Use the coupon"), (queued.LoopId, queued.Example.Reason, queued.Example.Item));
        Assert.True(applier.Apply(Recheck(id, "noAsk")).Missing);  // the user judged it (done) already

        // Later… from Delta's review: hidden until a day and time.
        Assert.True(applier.Apply(Delta.Agent.Picture.ItemCommand.New(Delta.Agent.Picture.ItemId.Of("board", "loop", id), "later", new() { ["until"] = "2026-12-20 18:00" })).Ok);
        Assert.Equal(WallTime.Parse("2026-12-20T18:00"), loops.Source(id)!.Loop.SnoozedUntil);
        Assert.False(applier.Apply(Delta.Agent.Picture.ItemCommand.New(Delta.Agent.Picture.ItemId.Of("board", "loop", id), "later", new() { ["until"] = "soon" })).Ok);
    }

    [Theory]
    [MemberData(nameof(SpokeServer.Transports), MemberType = typeof(SpokeServer))]
    public async Task ACommandFromTheUsersDevicesReachesTheWorkspaceThatOwnsTheItem(string transport)
    {
        // The workspace: its engine and its link to Delta (one, shared, as the host runs them).
        var (instance, secrets) = Workspace();
        var services = new ServiceCollection();
        services.AddLogging(b => b.ClearProviders());
        using var connection = new HubConnection(instance, secrets, SpokeServer.Open(transport));
        Assert.True(WorkspaceEngine.Add(services, instance, secrets, connection: connection));
        await using var workspace = services.BuildServiceProvider();
        var boardLoops = workspace.GetRequiredService<Loops>();
        var boardLoop = boardLoops.Add(Loops.Mine, LoopSource.Email, "board", "Pat", "pat@board.org", "Send the minutes", null, DateTimeOffset.Now, "m1@board.org")!.Value;

        // Delta: its own engine, its picture, and the router.
        var deltaOptions = new DeltaOptions { DataDirectory = Path.Combine(_dir, "delta"), You = new You { TimeZone = "America/Denver", Name = "Sam" } };
        Directory.CreateDirectory(deltaOptions.DataDirectory);
        File.WriteAllText(deltaOptions.DataPath("anthropic-key.txt"), "sk-test");
        var delta = new ServiceCollection();
        delta.AddLogging(b => b.ClearProviders());
        DeltaServices.Add(delta, deltaOptions);
        delta.AddSingleton<Delta.Agent.Compartments.ICompartmentDirectory>(new OneWorkspace("board"));
        // The picture and the commands waiting in it are Delta's process's own, in its own folder.
        delta.AddSingleton(sp => ActivatorUtilities.CreateInstance<Delta.Agent.Picture.PictureStore>(sp, deltaOptions.AsDelta()));
        delta.AddSingleton<Delta.Agent.Picture.IPictureSink, Delta.Agent.Picture.InProcessSink>();
        delta.AddSingleton<Delta.Agent.Picture.ICommandQueue>(new OneWorkspace("board"));
        delta.AddSingleton(sp => ActivatorUtilities.CreateInstance<Delta.Agent.Picture.WorkspaceCommands>(sp, deltaOptions.AsDelta()));
        await using var hub = delta.BuildServiceProvider();
        var commands = hub.GetRequiredService<Delta.Agent.Picture.WorkspaceCommands>();
        var deltaLoops = hub.GetRequiredService<Loops>();
        hub.GetRequiredService<MailTriage>().EnsureReady();
        var personalLoop = deltaLoops.Add(Loops.Mine, LoopSource.Text, "", "Pat", null, "Bring the chairs", null, DateTimeOffset.Now, "text:1")!.Value;

        // Delta's own item: applied at once.
        var (mine, queuedHere) = commands.Send(Delta.Agent.Picture.ItemCommand.New(Delta.Agent.Picture.ItemId.Of("personal", "loop", personalLoop), "snooze",
            new() { ["until"] = "2026-12-30" }));
        Assert.True(mine.Ok, mine.Error);
        Assert.False(queuedHere);
        // Not linked: refused; the board's: queued, and shown as pending.
        Assert.False(commands.Send(Delta.Agent.Picture.ItemCommand.New(Delta.Agent.Picture.ItemId.Of("nowhere", "loop", 1), "snooze")).Result.Ok);
        var target = Delta.Agent.Picture.ItemId.Of("board", "loop", boardLoop);
        var (theirs, queued) = commands.Send(Delta.Agent.Picture.ItemCommand.New(target, "status", new() { ["status"] = "done" }));
        Assert.True(theirs.Ok && queued);
        Assert.Contains(target.ToString(), commands.Pending());

        // The workspace's next poll takes it, applies it, and says so.
        // Delta's server, in its own folder: the loops above are a workspace's data, its devices and pairings Delta's own.
        await using var server = await SpokeServer.StartAsync(new DeltaOptions { DataDirectory = Path.Combine(_dir, "hub"), Engine = false, You = new You { TimeZone = "America/Denver" } },
            s => s.AddSingleton(commands).AddSingleton(hub.GetRequiredService<Delta.Agent.Picture.PictureStore>()));
        using var identity = WorkspaceIdentity.Load(secrets);
        server.PairWith(instance, secrets);
        using var link = new HubLink(instance, secrets, identity, new WorkspaceStore(instance), () => null, [], Microsoft.Extensions.Logging.Abstractions.NullLogger<HubLink>.Instance, connection)
        {
            Commands = workspace.GetRequiredService<Delta.Agent.Picture.CommandApplier>(),
        };
        // As the engine runs it: the change is published before the command is reported done, so it stays pending on Delta
        // until the records that carry it are there (never shown as it was in between).
        WorkspaceEngine.Wire(connection, workspace.GetRequiredService<Delta.Agent.Picture.Publisher>());
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await link.StartAsync(cts.Token);
        while (commands.Pending().Any())
        {
            await Task.Delay(50, cts.Token);
        }
        SpokeServer.AssertWent(connection, transport);
        await link.StopAsync(CancellationToken.None);

        Assert.Equal(LoopStatus.Done, boardLoops.Source(boardLoop)!.Loop.Status);
        Assert.Empty(commands.Pending());
        // Delta has the loop as it is now: closed.
        var record = Assert.Single(server.Get<Delta.Agent.Picture.PictureStore>().Records(Delta.Agent.Picture.RecordKinds.Loop, "board"));
        Assert.Equal(target, record.Id);
        Assert.NotEqual("open", (string?)record.Structure["status"]);
        Assert.Empty(commands.Waiting("board"));
    }

    private sealed class OneWorkspace(string name) : Delta.Agent.Compartments.ICompartmentDirectory, Delta.Agent.Picture.ICommandQueue
    {
        public IEnumerable<Delta.Agent.Compartments.LinkedCompartment> Linked() => [new(name, Open: true)];

        public bool Has(string workspace) => workspace == name;

        public void Wake(string workspace)
        {
        }
    }

    [Fact]
    public void ASealedWorkspacesCardsGoSealedForTheUsersDevicesOnly()
    {
        var (instance, secrets) = Workspace();  // Sealed by default: structure and cleaned answers
        var id = Delta.Agent.Picture.ItemId.Of("board", "loop", 7);
        var structure = new System.Text.Json.Nodes.JsonObject { ["status"] = "open" };
        var content = new System.Text.Json.Nodes.JsonObject { ["what"] = "Send the budget", ["person"] = "Pat Board", ["context"] = "Budget vote" };

        // Content never goes to Delta from it; a card does, for the devices.
        var record = new Delta.Agent.Picture.RecordShape(WorkspaceEngine.Options(instance, secrets)).Make(id, structure, content);
        Assert.Null(record.Content);
        Assert.StartsWith(Delta.Agent.Picture.SealedCards.PlainPrefix, record.Card);
        Assert.Null(new Delta.Agent.Picture.RecordShape(new DeltaOptions { PictureOut = "full" }).Make(id, structure, content).Card);
        Assert.False(Delta.Agent.Picture.SealedCards.Allowed(record));  // Delta refuses a plain one

        // Sealed as it's sent, only once it knows the user's devices; until then it isn't sent at all.
        using var identity = WorkspaceIdentity.Load(secrets);
        var cards = new CardSealer(instance, identity);
        var (none, nothing) = cards.Seal(record);
        Assert.Null(none.Card);
        Assert.Null(nothing);
        using var phone = new SealingTests.TestDevice("phone");
        var changed = 0;
        cards.RecipientsChanged += () => changed++;
        cards.Trust(new SealTrust([phone.Entry()], null));
        cards.Trust(new SealTrust([phone.Entry()], null));
        Assert.Equal(1, changed);  // a change of devices seals everything again; the same ones don't

        var (sealedRecord, envelope) = cards.Seal(record);
        Assert.Equal(Delta.Agent.Picture.SealedCards.Ref("board", id), sealedRecord.Card);
        Assert.True(Delta.Agent.Picture.SealedCards.Allowed(sealedRecord));
        Assert.False(Delta.Agent.Picture.SealedCards.Allowed(sealedRecord with { Card = Delta.Agent.Picture.SealedCards.Ref("work", id) }));
        Assert.Equal(sealedRecord.Card, envelope!.Ref);
        var opened = System.Text.Json.Nodes.JsonNode.Parse(SealFormat.Open(envelope, identity.SignPub, phone)!)!;
        Assert.Equal("Send the budget", (string?)opened["title"]);
        Assert.Contains(opened["fields"]!.AsArray(), f => (string?)f!["label"] == "Who" && (string?)f["value"] == "Pat Board");
        Assert.Null(opened["renew"]);
        // A person's card carries what the workspace keeps about them.
        var person = new Delta.Agent.Picture.RecordShape(WorkspaceEngine.Options(instance, secrets)).Make(
            Delta.Agent.Picture.ItemId.Of("board", "person", "p1"), [], new System.Text.Json.Nodes.JsonObject
            {
                ["name"] = "Pat Board",
                ["facts"] = new System.Text.Json.Nodes.JsonArray(new System.Text.Json.Nodes.JsonObject { ["text"] = "Chairs the budget committee" }),
                ["now"] = new System.Text.Json.Nodes.JsonArray(new System.Text.Json.Nodes.JsonObject { ["text"] = "Away until Monday" }),
            });
        var personCard = System.Text.Json.Nodes.JsonNode.Parse(Delta.Agent.Picture.SealedCards.Plaintext(person.Card)!)!;
        Assert.Equal("Pat Board", (string?)personCard["title"]);
        Assert.Equal("- Chairs the budget committee\n- Lately: Away until Monday", (string?)personCard["body"]);
        using var stranger = new SealingTests.TestDevice("stranger");
        Assert.Null(SealFormat.Open(envelope, identity.SignPub, stranger));
    }

    [Fact]
    public void TheAuditLogGoesToYourDevicesSealedADayAtATime()
    {
        var (instance, secrets) = Workspace();
        var store = new WorkspaceStore(instance);
        using var identity = WorkspaceIdentity.Load(secrets);
        var cards = new CardSealer(instance, identity);
        var audits = new AuditSealer(instance, store, cards);
        var now = DateTimeOffset.Now;

        store.Audit("a1", "Is Thursday 2-4 free?\n[conflict job; sent: {\"busy\":{}}]", "a meeting until 3", AuditOutcome.Passed, [], "board:x1");
        store.Audit("a2", "Who's waiting on me?", "", AuditOutcome.Held, ["name: Acme"], null);
        var context = new System.Text.Json.Nodes.JsonObject
        {
            ["busy"] = new System.Text.Json.Nodes.JsonArray(new System.Text.Json.Nodes.JsonObject(), new System.Text.Json.Nodes.JsonObject()),
            ["aboutYou"] = new System.Text.Json.Nodes.JsonArray("likes mornings"),  // not let in by default: not listed
        };
        store.AuditIn("Delta's context", HubLink.Describe(context, instance.Settings));

        // Nothing until it knows the user's devices.
        Assert.Empty(audits.Changed(now));
        using var phone = new SealingTests.TestDevice("phone");
        cards.Trust(new SealTrust([phone.Entry()], null));
        var (day, hash, envelope) = Assert.Single(audits.Changed(now));
        Assert.Equal(AuditSealer.Ref("board", DateOnly.FromDateTime(now.LocalDateTime)), envelope.Ref);
        var card = System.Text.Json.Nodes.JsonNode.Parse(SealFormat.Open(envelope, identity.SignPub, phone)!)!;
        var body = (string)card["body"]!;
        Assert.Contains("Delta asked: \"Is Thursday 2-4 free?", body);
        Assert.Contains("To Delta (passed): \"a meeting until 3\"", body);
        Assert.Contains("[conflict job; sent:", body);
        Assert.Contains("Held for: name: Acme", body);
        Assert.Contains("came in: Delta's context: busy (2)", body);
        Assert.DoesNotContain("aboutYou", body);

        // Sent once; again when the day changes, or the devices do.
        store.MarkAuditSealed(day, hash);
        Assert.Empty(audits.Changed(now));
        store.AuditIn("a note from your device", "note 5");
        Assert.Single(audits.Changed(now));
        using var laptop = new SealingTests.TestDevice("laptop");
        cards.Trust(new SealTrust([phone.Entry(), laptop.Entry()], null));
        var again = Assert.Single(audits.Changed(now));
        Assert.NotNull(SealFormat.Open(again.Envelope, identity.SignPub, laptop));
    }

    [Fact]
    public void ItsTextIsEmbeddedOnItsOwnMachineWhenSealedWithDeltasModel()
    {
        var (instance, secrets) = Workspace();
        var defaults = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Delta:OllamaUrl"] = "http://192.168.1.50:11434",
            ["Delta:EmbeddingModel"] = "embeddinggemma",
            ["Delta:DataDirectory"] = Path.Combine(_dir, "delta"),
        }).Build();
        // Open: the machine's Ollama, and the machine's queue for the GPU, shared with Delta.
        TestSettings.Put(instance, new WorkspaceSettings { Out = "full" });
        var open = WorkspaceEngine.Options(instance, secrets, defaults);
        Assert.Equal("http://192.168.1.50:11434", open.OllamaUrl);
        Assert.Equal(Path.Combine(_dir, "delta", "machine"), open.MachinePath);
        // Sealed: never another machine. Its local model's Ollama, else this machine's own.
        instance.Update(c => c with { Settings = new WorkspaceSettings { Out = "structure" }.ToJson() });
        Assert.Equal("http://127.0.0.1:11434", WorkspaceEngine.Options(instance, secrets, defaults).OllamaUrl);
        instance.Update(c => c with { LocalModel = new LocalModel("http://localhost:11500", "gemma") });
        Assert.Equal("http://localhost:11500", WorkspaceEngine.Options(instance, secrets, defaults).OllamaUrl);
        // The model Delta set wins over the machine's default.
        Assert.Equal("embeddinggemma", WorkspaceEngine.Options(instance, secrets, defaults).EmbeddingModel);
        instance.Update(c => c with { EmbeddingModel = "nomic-embed-text" });
        Assert.Equal("nomic-embed-text", WorkspaceEngine.Options(instance, secrets, defaults).EmbeddingModel);

        // A change in what its records carry restarts the engine; one in what may come in doesn't.
        var structure = new WorkspaceSettings { Out = "structure" };
        Assert.True(WorkspaceEngine.EngineChanges(structure, new WorkspaceSettings { Out = "full" }));
        Assert.True(WorkspaceEngine.EngineChanges(structure, structure with { KeepDays = 7 }));
        Assert.False(WorkspaceEngine.EngineChanges(structure, structure with { In = ["busy"] }));
    }

    [Fact]
    public async Task TheGpuIsUsedByOneProcessOnTheMachineAtATime()
    {
        var machine = Path.Combine(_dir, "machine");
        var first = await MachineQueue.TakeAsync(machine, MachineQueue.Gpu, CancellationToken.None);
        var waited = false;
        var second = MachineQueue.TakeAsync(machine, MachineQueue.Gpu, CancellationToken.None, () => waited = true);
        await Task.Delay(300);
        Assert.False(second.IsCompleted);
        Assert.True(waited);
        // Another queue on the machine isn't held up.
        (await MachineQueue.TakeAsync(machine, "other", CancellationToken.None)).Dispose();
        first.Dispose();
        (await second.WaitAsync(TimeSpan.FromSeconds(10))).Dispose();
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        using (await MachineQueue.TakeAsync(machine, MachineQueue.Gpu, CancellationToken.None))
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => MachineQueue.TakeAsync(machine, MachineQueue.Gpu, cancel.Token));
        }
    }

    [Fact]
    public async Task ItsPeopleCarryTheirCardAndWhatWaitsForTheUsersOk()
    {
        var (instance, secrets) = Workspace();
        TestSettings.Put(instance, new WorkspaceSettings { Out = "full" });  // Open: its content reaches Delta
        var services = new ServiceCollection();
        services.AddLogging(b => b.ClearProviders());
        Assert.True(WorkspaceEngine.Add(services, instance, secrets));
        await using var provider = services.BuildServiceProvider();
        var contacts = provider.GetRequiredService<Contacts>();
        contacts.Upload(
        [
            new UploadedContact("people/me", "Jordan Doe", null, null, [new UploadedRelation("Sam Doe", "brother")], ["jordan@example.org"], null, "Springfield", "Acme", null, true),
            new UploadedContact("people/c2", "Sam Doe", null, "1990-03-04", null, ["sam@example.org"], null, "Denver", "Rivet Co", "Allergic to peanuts", false),
        ]);
        var people = provider.GetRequiredService<People>();
        Assert.True(people.Propose("Sam Doe", "Sam is training for a marathon", "said in a text", "text"));
        var projector = provider.GetServices<Delta.Agent.Picture.IProjector>().Single(p => p.Kind == Delta.Agent.Picture.RecordKinds.Person);
        var sam = (await projector.ProjectAsync(CancellationToken.None))!.Single(r => (string?)r.Content!["name"] == "Sam Doe");
        Assert.Equal(("brother", "Rivet Co", "Denver", "Allergic to peanuts"),
            ((string?)sam.Content!["relation"], (string?)sam.Content["organization"], (string?)sam.Content["city"], (string?)sam.Content["notes"]));
        Assert.Equal(1, (int?)sam.Structure["pending"]);
        Assert.NotNull((string?)sam.Structure["last"]);
        var note = sam.Content["pending"]!.AsArray().Single()!;
        Assert.Equal("Sam is training for a marathon", (string?)note["text"]);

        // Kept from Delta (a command on their record, by the note's id), in the user's words.
        var applier = provider.GetRequiredService<Delta.Agent.Picture.CommandApplier>();
        var kept = applier.Apply(Delta.Agent.Picture.ItemCommand.New(sam.Id, "keep-note", new() { ["note"] = (long?)note["id"], ["text"] = "Sam runs marathons" }));
        Assert.True(kept.Ok, kept.Error);
        Assert.Equal("Sam runs marathons", Assert.Single(people.Profile("Sam Doe").Facts).Text);
        var none = applier.Apply(Delta.Agent.Picture.ItemCommand.New(sam.Id, "drop-note", new() { ["note"] = 9999 }));
        Assert.True(none.Missing, none.Error);
        Assert.False(applier.Apply(Delta.Agent.Picture.ItemCommand.New(sam.Id, "drop-note")).Ok);  // which note?
    }

    [Fact]
    public async Task ItsTravelNoticesGoToDeltaAsCandidatesAndItsFlightsCarryTheirStatus()
    {
        var (instance, secrets) = Workspace();
        var services = new ServiceCollection();
        services.AddLogging(b => b.ClearProviders());
        Assert.True(WorkspaceEngine.Add(services, instance, secrets));
        await using var provider = services.BuildServiceProvider();
        Assert.Contains(provider.GetServices<Microsoft.Extensions.Hosting.IHostedService>(), s => s is TravelNotices);
        var itineraries = provider.GetRequiredService<Itineraries>();
        var now = DateTimeOffset.Now;
        var zone = TimeZoneInfo.FindSystemTimeZoneById(provider.GetRequiredService<DeltaOptions>().You.TimeZone);
        var leaves = TimeZoneInfo.ConvertTime(now.AddHours(5), zone).ToString("yyyy-MM-ddTHH:mm", System.Globalization.CultureInfo.InvariantCulture);
        var flight = itineraries.Add(new BookingEdit(BookingKind.Flight, BookingStatus.Confirmed, "Alaska", "Flight to Seattle", "ABC123", leaves, null, "LAX", "SEA", "", ""));
        var options = provider.GetRequiredService<DeltaOptions>();
        using (var db = Delta.Agent.Data.EngineDb.Open(options))
        {
            db.Flights.Add(new TrackedFlight
            {
                BookingId = flight, Heard = new FlightState(FlightStage.Delayed, "B12", "6", "", "", "Delayed 40 minutes", FlightNews.App, now),
            });
            db.BookingChanges.Add(new BookingChange { Starts = now.AddDays(5), Title = "Dinner moved", Message = "Boathouse Grill moved you to 8:00", Created = now });
            db.SaveChanges();
        }

        var notices = provider.GetRequiredService<TravelNotices>();
        Assert.Equal(2, notices.Pass(now));
        Assert.Equal(0, notices.Pass(now));  // each once
        var outbox = provider.GetRequiredService<Outbox>().Since(now.AddMinutes(-1));
        Assert.Contains(outbox, i => i.Kind == NotificationKind.Nudge && i.Title == "Dinner moved");  // days away: Delta's caps decide
        Assert.Contains(outbox, i => i.Kind == NotificationKind.Interrupt && i.Message.Contains("Delayed 40 minutes"));  // leaving soon

        // Its booking record carries the status, so Delta's trip pages show it.
        var projector = provider.GetServices<Delta.Agent.Picture.IProjector>().OfType<Delta.Agent.Picture.BookingProjector>().Single();
        var record = (await projector.ProjectAsync(CancellationToken.None))!.Single();
        Assert.Equal(("delayed", "B12"), ((string?)record.Structure["flightStatus"]!["status"], (string?)record.Structure["flightStatus"]!["gate"]));
    }

    [Fact]
    public async Task ItRunsTheDesksItsGivenOnItsOwnData()
    {
        var (instance, secrets) = Workspace();
        var setup = new WorkspaceSetup(instance, secrets, () => "running");
        var shown = (await setup.RunAsync(new JsonObject { ["op"] = "connectors" }, CancellationToken.None)).Reply["desks"]!.AsArray();
        Assert.Contains(shown, d => (string?)d?["name"] == "finance" && (bool?)d?["on"] == false);
        // Chosen from a device (one it doesn't have is left out); its engine restarts to run them.
        var saved = await setup.RunAsync(new JsonObject { ["op"] = "desks-save", ["desks"] = new JsonArray("Finance", "astrology") }, CancellationToken.None);
        Assert.True(saved.Restart);
        Assert.Equal(["finance"], instance.Config.Desks);
        Assert.Contains(saved.Reply["desks"]!.AsArray(), d => (string?)d?["name"] == "finance" && (bool?)d?["on"] == true);
        var services = new ServiceCollection();
        services.AddLogging(b => b.ClearProviders());
        Assert.True(WorkspaceEngine.Add(services, instance, secrets));
        await using var provider = services.BuildServiceProvider();
        Assert.Equal(["finance"], provider.GetRequiredService<Specialists>().All().Select(d => d.Name));
        // Delta (no list) runs every desk there is.
        Assert.Null(new DeltaOptions().Desks);
        Assert.True(SpecialistDefinition.Load(new DeltaOptions { DataDirectory = _dir }).Count >= 4);
    }

    [Fact]
    public async Task ItsModelAndBudgetAreChosenFromADevice()
    {
        var (instance, secrets) = Workspace();
        var setup = new WorkspaceSetup(instance, secrets, () => "running");
        var shown = (await setup.RunAsync(new JsonObject { ["op"] = "connectors" }, CancellationToken.None)).Reply;
        Assert.Equal(instance.Config.Model, (string?)shown["model"]);
        Assert.Contains(shown["models"]!.AsArray(), m => (string?)m?["model"] == "claude-opus-5-5");
        Assert.Null((long?)shown["budget"]);

        var saved = await setup.RunAsync(new JsonObject { ["op"] = "model-save", ["model"] = "claude-opus-5-5", ["cleaner"] = "claude-haiku-5-5", ["budget"] = 500_000 },
            CancellationToken.None);
        Assert.True(saved.Restart);
        Assert.Equal(("claude-opus-5-5", "claude-haiku-5-5", 500_000L), (instance.Config.Model, instance.Config.CleanerModel, instance.Config.Budget));
        Assert.Equal(500_000, WorkspaceEngine.Options(instance, secrets).BackgroundDailyTokenBudget);
        // Empty: Delta's budget again. A model it doesn't know, or a budget that isn't one, is refused.
        await setup.RunAsync(new JsonObject { ["op"] = "model-save", ["model"] = "claude-opus-5-5" }, CancellationToken.None);
        Assert.Null(instance.Config.Budget);
        Assert.Equal(new DeltaOptions().BackgroundDailyTokenBudget, WorkspaceEngine.Options(instance, secrets).BackgroundDailyTokenBudget);
        Assert.False((bool?)(await setup.RunAsync(new JsonObject { ["op"] = "model-save", ["model"] = "gpt-9" }, CancellationToken.None)).Reply["ok"] ?? true);
        Assert.False((bool?)(await setup.RunAsync(new JsonObject { ["op"] = "model-save", ["model"] = "claude-opus-5-5", ["budget"] = "lots" }, CancellationToken.None)).Reply["ok"] ?? true);
    }

    [Fact]
    public async Task HowUsefulItsFindingsAreReachesDeltaAndANoteOnOneGoesToItsDesk()
    {
        var (instance, secrets) = Workspace();
        instance.Update(c => c with { Desks = ["finance"] });
        var services = new ServiceCollection();
        services.AddLogging(b => b.ClearProviders());
        Assert.True(WorkspaceEngine.Add(services, instance, secrets));
        await using var provider = services.BuildServiceProvider();
        var insights = provider.GetRequiredService<Insights>();
        var found = insights.Report([InsightKind.Finance],
        [
            new Insight("finance:card", InsightKind.Finance, InsightSeverity.Soon, "Pay the Visa", "Due Friday"),
            new Insight("finance:old", InsightKind.Finance, InsightSeverity.Fyi, "Old one", "Settled"),
        ]);
        var old = found.Single(f => f.Insight.Key == "finance:old");
        Assert.True(insights.React(old.Id, InsightAction.NotUseful, "web"));
        Assert.True(insights.React(old.Id, InsightAction.Dismiss, "web"));

        // The settled one isn't sent, but what the user thought of it is: Delta ranks every workspace's findings with it.
        var projector = provider.GetServices<Delta.Agent.Picture.IProjector>().OfType<Delta.Agent.Picture.InsightProjector>().Single();
        var records = (await projector.ProjectAsync(CancellationToken.None))!;
        Assert.DoesNotContain(records, r => r.Id.Local == old.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var scores = records.Single(r => r.Id.Local == Delta.Agent.Picture.InsightProjector.ScoresLocal);
        Assert.Equal("scores", (string?)scores.Structure["kind"]);
        Assert.Equal([0, 1], scores.Structure["counts"]!["finance"]!.AsArray().Select(n => (int)n!));
        Assert.Null(scores.Content);

        // A note from Delta's chat on it: kept for the desk that found it, which looks again.
        var card = found.Single(f => f.Insight.Key == "finance:card");
        var applier = provider.GetRequiredService<Delta.Agent.Picture.CommandApplier>();
        var gid = Delta.Agent.Picture.ItemId.Of("board", Delta.Agent.Picture.RecordKinds.Insight, card.Id);
        Assert.False(applier.Apply(Delta.Agent.Picture.ItemCommand.New(gid, "note", new JsonObject())).Ok);  // says nothing
        Assert.True(applier.Apply(Delta.Agent.Picture.ItemCommand.New(gid, "note",
            new JsonObject { ["text"] = "Autopay covers it", ["said"] = "it's on autopay" })).Ok);
        var note = Assert.Single(provider.GetRequiredService<SpecialistNotes>().For("finance"));
        Assert.Equal(("Autopay covers it", "Pay the Visa"), (note.Note, note.AboutTitle));
    }

    [Fact]
    public async Task HowItsDoingReachesDeltasTodayAndOneOutOfTouchIsSaid()
    {
        // Its record: the bridge it has (here not running: offline) and its reading budget, structure only.
        var (instance, secrets) = Workspace();
        instance.Update(c => c with { Connectors = c.Connectors with { Bridge = true } });
        var services = new ServiceCollection();
        services.AddLogging(b => b.ClearProviders());
        Assert.True(WorkspaceEngine.Add(services, instance, secrets));
        await using var provider = services.BuildServiceProvider();
        Assert.Single(provider.GetServices<Delta.Agent.Picture.IProjector>().OfType<Delta.Agent.Picture.HealthProjector>());
        // (Its bridge here answers nothing, whatever runs on this machine.)
        var projector = new Delta.Agent.Picture.HealthProjector(provider.GetRequiredService<Delta.Agent.Compartments.Owners>(),
            provider.GetRequiredService<Quarantine>(), Microsoft.Extensions.Logging.Abstractions.NullLogger<Delta.Agent.Picture.HealthProjector>.Instance,
            new BridgeLink(provider.GetRequiredService<DeltaOptions>(), new Unreachable()));
        var record = Assert.Single((await projector.ProjectAsync(CancellationToken.None))!);
        Assert.Equal("board:health:now", record.Id.ToString());
        Assert.Equal(("offline", false), ((string?)record.Structure["bridges"], (bool?)record.Structure["overBudget"]));
        Assert.Null(record.Content);

        // Delta's Today: each workspace's bridge and budget, and one that hasn't been in touch; each opens its connectors.
        var now = DateTimeOffset.UtcNow;
        var zone = TimeZoneInfo.FindSystemTimeZoneById(new DeltaOptions().You.TimeZone);
        WorkspaceLink Link(string name, DateTimeOffset? seen) => new(name, 1, now.AddDays(-30), seen, null, null);
        var alerts = TodaySummary.WorkspaceAlerts(
            [Link("personal", now.AddMinutes(-1)), Link("hgc", now.AddHours(-3)), Link("work", now.AddMinutes(-20))],
            name => name == "personal",
            [
                ("personal", new JsonObject { ["bridges"] = new JsonObject { ["gmessages"] = "needsPairing", ["messenger"] = "connected" }, ["overBudget"] = true }),
                ("hgc", new JsonObject { ["bridges"] = "offline", ["overBudget"] = true }),  // out of touch: what it said last may be old
            ],
            zone, now);
        Assert.Equal(
        [
            "Hgc is out of touch since " + TimeZoneInfo.ConvertTime(now.AddHours(-3), zone).ToString("ddd MMM d, h:mm tt", System.Globalization.CultureInfo.InvariantCulture),
            "Work is out of touch since " + TimeZoneInfo.ConvertTime(now.AddMinutes(-20), zone).ToString("ddd MMM d, h:mm tt", System.Globalization.CultureInfo.InvariantCulture),
            "Google Messages in Personal needs re-pairing",
            "Background reading is paused in Personal",
        ], alerts.Select(a => (string?)a["title"]));
        Assert.All(alerts, a => Assert.Equal("workspace", (string?)a["target"]));
        Assert.Equal("personal", (string?)alerts[2]["workspace"]);
        // Just restarted (seen minutes ago): not out of touch yet.
        Assert.Empty(TodaySummary.WorkspaceAlerts([Link("work", now.AddMinutes(-5))], _ => false, [], zone, now));
        // Delta itself just started, after being down an hour: it hasn't had the chance to hear from it yet.
        Assert.Empty(TodaySummary.WorkspaceAlerts([Link("work", now.AddHours(-1))], _ => false, [], zone, now, listening: now.AddMinutes(-2)));
        Assert.Single(TodaySummary.WorkspaceAlerts([Link("work", now.AddHours(-1))], _ => false, [], zone, now, listening: now.AddMinutes(-16)));
        // A workspace from before bridges said their states in camel case.
        Assert.Equal(["Messenger in Personal needs you to log in"], TodaySummary.WorkspaceAlerts([Link("personal", now)], _ => true,
            [("personal", new JsonObject { ["bridges"] = new JsonObject { ["messenger"] = "needs_login" } })], zone, now).Select(a => (string?)a["title"]));
    }

    /// <summary>What reads an engine's data runs in the workspaces only: in Delta's process, which has none, it failed every few minutes.</summary>
    [Fact]
    public void DeltasProcessRunsNothingThatNeedsAnEngine()
    {
        var services = new ServiceCollection();
        DeltaServices.AddBackground(services);
        var own = services.Where(s => s.ServiceType == typeof(IHostedService)).Select(s => s.ImplementationFactory!.GetType().GenericTypeArguments[1]).ToList();
        Assert.Contains(typeof(Watchtower), own);
        foreach (var engines in new[] { typeof(MailTriage), typeof(CalendarPlans), typeof(LoopQuotes), typeof(LoopReview) })
        {
            Assert.DoesNotContain(engines, own);
            Assert.Contains(engines, WorkspaceEngine.Background);
        }
    }

    [Fact]
    public async Task ItChecksItsOwnDataAndItsUrgentFindingsGoToDeltaNamingThem()
    {
        var (instance, secrets) = Workspace();
        instance.Update(c => c with { Desks = ["finance", "review"] });
        var services = new ServiceCollection();
        services.AddLogging(b => b.ClearProviders());
        Assert.True(WorkspaceEngine.Add(services, instance, secrets));
        await using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<MailTriage>().EnsureReady();
        Assert.Contains(typeof(Watchtower), WorkspaceEngine.Background);
        // Its desks are its own: never the daily review, which reads every workspace (Delta's).
        Assert.Equal(["finance"], provider.GetRequiredService<Specialists>().All().Select(d => d.Name));

        // An urgent finding (a leak) isn't shown here: it goes to Delta as a candidate naming it, and its patterns as records.
        var insights = provider.GetRequiredService<Insights>();
        var leak = Assert.Single(insights.Report([InsightKind.HomeSafety],
            [new Insight("leak:kitchen", InsightKind.HomeSafety, InsightSeverity.Urgent, "Water leak in the kitchen", "The sensor under the sink is wet.")]));
        var watchtower = provider.GetRequiredService<Watchtower>();
        Assert.Equal(1, await watchtower.DeliverAsync(CancellationToken.None));
        Assert.Equal(0, await watchtower.DeliverAsync(CancellationToken.None));
        var item = Assert.Single(provider.GetRequiredService<Outbox>().Since(DateTimeOffset.Now.AddMinutes(-5)));
        Assert.Equal((NotificationKind.Interrupt, $"board:insight:{leak.Id}"), (item.Kind, item.Subject));
        var candidate = Assert.Single((await provider.GetServices<Delta.Agent.Picture.IProjector>().OfType<Delta.Agent.Picture.OutboxProjector>().Single()
            .ProjectAsync(CancellationToken.None))!);
        Assert.Equal($"board:insight:{leak.Id}", (string?)candidate.Structure["about"]);
        Assert.Single(provider.GetServices<Delta.Agent.Picture.IProjector>().OfType<Delta.Agent.Picture.PatternProjector>());
    }

    [Fact]
    public async Task DeltaWithoutAnEngineRunsTheJoiningChecksAndReviewsEveryWorkspace()
    {
        var options = new DeltaOptions { DataDirectory = Path.Combine(_dir, "delta"), Engine = false, HomeAssistantUrl = "http://127.0.0.1:9" };
        Directory.CreateDirectory(options.DataDirectory);
        File.WriteAllText(options.DataPath("anthropic-key.txt"), "sk-test");
        var services = new ServiceCollection();
        services.AddLogging(b => b.ClearProviders());
        DeltaServices.Add(services, options);
        DeltaServices.AddHub(services);
        services.AddSingleton<Delta.Agent.Compartments.ICompartmentDirectory>(new OneWorkspace("hgc"));
        await using var hub = services.BuildServiceProvider();
        hub.GetRequiredService<MailTriage>().EnsureReady();
        // Its desks: only the review, which reads across them.
        Assert.Equal(["review"], hub.GetRequiredService<Specialists>().All().Select(d => d.Name));

        var now = DateTimeOffset.Now;
        var soon = now.AddDays(3);
        hub.GetRequiredService<Delta.Agent.Picture.PictureStore>().Apply("hgc", new HashSet<string> { "hgc" }, 1,
        [
            new(Delta.Agent.Picture.ItemId.Of("hgc", Delta.Agent.Picture.RecordKinds.Pattern, "a1"),
                new JsonObject { ["kind"] = "cadence", ["confidence"] = 0.8, ["next"] = now.AddDays(5).ToString("o") },
                new JsonObject { ["text"] = "Board minutes go out the Monday after a meeting" }, Delta.Agent.Compartments.Label.Of("hgc"), null),
            new(Delta.Agent.Picture.ItemId.Of("hgc", Delta.Agent.Picture.RecordKinds.Insight, 4),
                new JsonObject { ["kind"] = "money", ["severity"] = "soon", ["status"] = "active", ["created"] = now.ToString("o") },
                new JsonObject { ["title"] = "Renew the event permit", ["detail"] = "It lapses in March" }, Delta.Agent.Compartments.Label.Of("hgc"), null),
            new(Delta.Agent.Picture.ItemId.Of("hgc", Delta.Agent.Picture.RecordKinds.Person, "c1"),
                new JsonObject { ["source"] = "contacts" },
                new JsonObject { ["name"] = "Robin Park", ["relation"] = "sister", ["birthday"] = $"{soon.Month:00}-{soon.Day:00}" },
                Delta.Agent.Compartments.Label.Of("hgc"), null),
        ], now);
        var digest = await hub.GetRequiredService<Watchtower>().DigestAsync(now, CancellationToken.None);
        Assert.Contains("Board minutes go out the Monday after a meeting (next expected", digest);
        Assert.Contains("- Renew the event permit", digest);
        Assert.Contains($"- Robin Park (sister): {soon:ddd MMM d}", digest);

        // A workspace's urgent finding Delta was handed would be pushed by Attention; its own (none: it has no engine) by itself.
        Assert.Equal(0, await hub.GetRequiredService<Watchtower>().DeliverAsync(CancellationToken.None));
    }

    private sealed class Unreachable : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            throw new HttpRequestException("No connection could be made.");
    }
}




internal static class TestExtensions
{
    public static T Also<T>(this T value, Action<T> action)
    {
        action(value);
        return value;
    }
}
