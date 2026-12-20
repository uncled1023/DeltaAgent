using System.Text.Json.Nodes;
using Delta.Agent;
using Delta.Agent.Compartments;
using Delta.Agent.Data;
using Delta.Agent.Picture;
using Delta.Workspaces;
using Delta.Workspaces.Spoke;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Delta.Agent.Tests;

/// <summary>
/// What goes wrong between Delta and a workspace, and how each side copes (docs/orchestrator.md, "When something goes
/// wrong"; the audit of 2026-12-15): the publisher never stuck behind its own link, nothing lost when an answer is, one bad
/// record not stopping the rest, commands tried again or the user told, a workspace on another version shown, a link that
/// closes noticed at once, and a Sealed workspace's ids and structure saying nothing of what's in them.
/// </summary>
public sealed class LinkFaultTests : IDisposable
{
    private static readonly TimeSpan Enough = TimeSpan.FromSeconds(20);

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "delta-faults-" + Guid.NewGuid().ToString("N"));
    private readonly DeltaOptions _delta;
    private readonly WorkspaceInstance _instance;
    private readonly WorkspaceSecrets _secrets;

    public LinkFaultTests()
    {
        Directory.CreateDirectory(_dir);
        _delta = new DeltaOptions { DataDirectory = Path.Combine(_dir, "delta"), Engine = false, You = new You { TimeZone = "America/Denver" } };
        _instance = new WorkspaceInstance("work", Path.Combine(_dir, "work"), machineScope: false);
        _secrets = new WorkspaceSecrets(_instance);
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

    // ---- the publisher and its link -------------------------------------------------------------------------------------

    [Fact]
    public async Task DeltaAskingForEverythingAsTheLinkReopensMidSendDoesntHangThePublisher()
    {
        await using var server = await SpokeServer.StartAsync(_delta);
        using var connection = server.Connect(_instance, _secrets, "socket");
        await RegisterAsync(connection);
        var engine = Engine("engine", "structure");
        var projector = new Counting("work");
        // The real publisher, wired to the link as the workspace's engine wires it.
        var publisher = new Publisher(engine, new Owners(engine), [projector], new HubSink(connection, NullLogger<HubSink>.Instance), NullLogger<Publisher>.Instance);
        WorkspaceEngine.Wire(connection, publisher);
        Assert.Equal(1, await publisher.PassAsync(CancellationToken.None).WaitAsync(Enough));

        // Delta lost what it had from the workspace (restored from an older copy), and the link drops.
        using (var picture = PictureDb.Open(_delta))
        {
            picture.Feeds.ExecuteDelete();
            picture.Records.ExecuteDelete();
        }
        connection.Drop();
        projector.N++;

        // The next send opens the link again, and Delta's welcome asks for everything while the publisher is sending: it
        // finishes (it used to wait on itself for good), and the next round sends everything.
        await publisher.PassAsync(CancellationToken.None).WaitAsync(Enough);
        await publisher.PassAsync(CancellationToken.None).WaitAsync(Enough);
        var record = Assert.Single(server.Get<PictureStore>().Records(RecordKinds.Loop, "work"));
        Assert.Equal(1, (int?)record.Structure["n"]);
        Assert.Equal(publisher.Sent, server.Get<PictureStore>().Feed("work").LastSeq);
    }

    [Fact]
    public async Task ABatchWhoseAnswerWasLostGoesAgainAsItWasAndNothingIsMarkedSentThatDeltaDoesntHave()
    {
        var picture = Picture(("work", false));
        var sink = new Lossy(picture);
        var engine = Engine("engine", "structure");
        var projector = new Counting("work");
        var publisher = new Publisher(engine, new Owners(engine), [projector], sink, NullLogger<Publisher>.Instance);
        await publisher.PassAsync(CancellationToken.None);

        // Delta takes #2, but its answer never reaches the workspace; then the item changes again.
        projector.N = 1;
        sink.LoseNext = true;
        await publisher.PassAsync(CancellationToken.None);
        projector.N = 2;
        await publisher.PassAsync(CancellationToken.None);

        // #2 went again as it was (Delta knew it), then the change as #3: Delta has the item as it is.
        Assert.Equal([1L, 2, 2, 3], sink.Seqs);
        Assert.Equal(2, (int?)Assert.Single(picture.Records(RecordKinds.Loop)).Structure["n"]);
        Assert.Equal(3, publisher.Sent);
    }

    [Fact]
    public void DeltaTellsTheSameNumberWithSomethingElseInItFromTheSameBatchAgain()
    {
        // An older workspace sends what it has now under a number Delta already took: everything is asked for again.
        var picture = Picture(("work", false));
        PictureRecord Loop(int n) => new(ItemId.Of("work", RecordKinds.Loop, 1), new JsonObject { ["n"] = n }, null, Label.None, null);
        var work = new HashSet<string> { "work" };
        Assert.True(picture.Take("work", work, 1, [Loop(1)], DateTimeOffset.Now).Taken);
        Assert.Equal((false, false), Result(picture.Take("work", work, 1, [Loop(1)], DateTimeOffset.Now)));  // the same again: fine
        Assert.Equal((false, true), Result(picture.Take("work", work, 1, [Loop(2)], DateTimeOffset.Now)));

        var body = new JsonObject { ["seq"] = 1L, ["records"] = new JsonArray(PictureWire.ToJson(Loop(3))) };
        Assert.True(picture.Receive("work", body, DateTimeOffset.Now).Resend);

        static (bool, bool) Result(ApplyResult r) => (r.Taken, r.Differs);
    }

    [Fact]
    public async Task WhatAProjectorThatsGoneSentIsTakenAway()
    {
        var picture = Picture(("work", false));
        var sink = new Lossy(picture);
        var engine = Engine("engine", "structure");
        var loops = new Counting("work");
        var notes = new Counting("work", RecordKinds.Note);
        await new Publisher(engine, new Owners(engine), [loops, notes], sink, NullLogger<Publisher>.Instance).PassAsync(CancellationToken.None);
        Assert.Single(picture.Records(RecordKinds.Note));

        // A newer version of the workspace has no notes projector: what it sent goes, what the others sent stays.
        await new Publisher(engine, new Owners(engine), [loops], sink, NullLogger<Publisher>.Instance).PassAsync(CancellationToken.None);
        Assert.Empty(picture.Records(RecordKinds.Note));
        Assert.Single(picture.Records(RecordKinds.Loop));
    }

    // ---- what Delta can't take -----------------------------------------------------------------------------------------

    [Fact]
    public void ARecordOfAKindDeltaDoesntKnowIsSkippedAndTheRestTaken()
    {
        var picture = Picture(("hgc", true));
        var fine = new PictureRecord(ItemId.Of("hgc", RecordKinds.Loop, 1), new JsonObject { ["status"] = "open" },
            new JsonObject { ["what"] = "Budget" }, Label.Of("hgc"), null);
        var body = new JsonObject
        {
            ["seq"] = 1L,
            ["records"] = new JsonArray(new JsonObject { ["id"] = "hgc:widget:1", ["structure"] = new JsonObject() }, PictureWire.ToJson(fine)),
        };
        var result = picture.Receive("hgc", body, DateTimeOffset.Now);
        Assert.Equal((null, 1L, false, 1), (result.Error, result.Have, result.Resend, result.Skipped));
        Assert.NotNull(picture.Get(fine.Id));
        var skipped = Assert.Single(picture.Skipped());
        Assert.Equal(["a widget, a kind this Delta doesn't know"], skipped.Why);

        // The settings check shows it, for that workspace.
        var alert = Assert.Single(WorkspaceHub.SkippedAlerts(picture.Skipped()));
        Assert.Equal(("hgc", "Delta couldn't take 1 of Hgc's records"), ((string?)alert["workspace"], (string?)alert["title"]));
    }

    [Fact]
    public void RecordsSkippedBeforeTheWorkspaceWasSwitchedAreAskedForAgain()
    {
        var linked = new List<LinkedCompartment> { new("work", Open: false) };
        var picture = Picture(linked);
        var titled = new PictureRecord(ItemId.Of("work", RecordKinds.Event, "20261215T2000-board-meeting"), new JsonObject { ["startUtc"] = 1 },
            null, Label.None, null);
        Assert.True(picture.Apply("work", new HashSet<string> { "work" }, 1, [titled], DateTimeOffset.Now));
        Assert.Null(picture.Get(titled.Id));
        Assert.False(picture.WantsAgain("work"));

        // Made Open: what was skipped as Sealed may be taken now, so everything is asked for again.
        linked[0] = new("work", Open: true);
        Assert.True(picture.WantsAgain("work"));
        Assert.True(picture.Apply("work", new HashSet<string> { "work" }, 2, [titled], DateTimeOffset.Now, reset: true));
        Assert.NotNull(picture.Get(titled.Id));
        Assert.False(picture.WantsAgain("work"));
    }

    // ---- a Sealed workspace's ids and structure ----------------------------------------------------------------------

    [Fact]
    public async Task ASealedWorkspacesIdsAndStructureSayNothingOfWhatsInThem()
    {
        var engine = Engine("engine", "structure");
        var meeting = ItemId.Of("work", RecordKinds.Event, "20261215T2000-hgcoutreachmeeting");
        var hazel = ItemId.Of("work", RecordKinds.Person, "named-hazel-ellis");
        var bill = ItemId.Of("work", RecordKinds.Notice, "<bill:1@cpl.example>");
        var finding = ItemId.Of("work", RecordKinds.Insight, 7);
        var token = new string('T', 22);
        var projector = new Fixed(
            new PictureRecord(meeting, new JsonObject { ["startUtc"] = 1765843200000, ["allDay"] = false, ["title"] = token }, null, Label.None, null),
            new PictureRecord(hazel, new JsonObject { ["tokens"] = new JsonArray(token), ["source"] = "contacts", ["facts"] = 2 }, null, Label.None, null),
            new PictureRecord(bill, new JsonObject { ["kind"] = "billDue", ["date"] = "2026-12-30", ["received"] = "2026-12-14T09:00:00-07:00" }, null, Label.None, null),
            new PictureRecord(finding, new JsonObject
            {
                ["kind"] = "birthday", ["key"] = "watchtower:hazel-birthday", ["about"] = meeting.ToString(), ["note"] = "Hazel's party at the office",
                ["counts"] = new JsonObject { ["billDue"] = 1, ["Hazel Ellis"] = 2 },
            }, null, Label.None, null));
        var sink = new Recording();
        var publisher = new Publisher(engine, new Owners(engine), [projector], sink, NullLogger<Publisher>.Instance);
        await publisher.PassAsync(CancellationToken.None);

        var sent = sink.Records;
        Assert.Equal(4, sent.Count);
        Assert.All(sent, r => Assert.True(SealedShape.SafeId(r.Id), r.Id.ToString()));
        var json = string.Join("\n", sent.Select(r => PictureWire.ToJson(r).ToJsonString()));
        foreach (var text in new[] { "hazel", "Hazel", "meeting", "cpl", "watchtower", "party", "hgcoutreach" })
        {
            Assert.DoesNotContain(text, json);
        }
        var sentFinding = Assert.Single(sent, r => r.Id == finding);  // a number is safe as it is
        Assert.True(SealedShape.Token((string)sentFinding.Structure["key"]!));
        var sentMeeting = Assert.Single(sent, r => r.Kind == RecordKinds.Event);
        Assert.Equal(sentMeeting.Id.ToString(), (string?)sentFinding.Structure["about"]);  // its own item, by the id Delta knows
        Assert.Equal(1, (int?)sentFinding.Structure["counts"]!["billDue"]);
        Assert.Equal(token, (string?)sentMeeting.Structure["title"]);

        // A command Delta sends for the opaque id is applied to the item it stands for; the key isn't Delta's to hold.
        Assert.Equal(meeting, publisher.Ids.Resolve(sentMeeting.Id));
        Assert.Equal(hazel, publisher.Ids.Resolve(Assert.Single(sent, r => r.Kind == RecordKinds.Person).Id));
        Assert.True(File.Exists(Path.Combine(engine.DataDirectory, "id-key")));

        // Delta takes them all; it skips what still says something (a workspace on an older version), saying why, never what.
        var picture = Picture(("work", false));
        Assert.Equal(0, picture.Take("work", new HashSet<string> { "work" }, 1, sent, DateTimeOffset.Now).Skipped);
        var readable = picture.Take("work", new HashSet<string> { "work" }, 2, [.. projector.Records], DateTimeOffset.Now);
        Assert.Equal(4, readable.Skipped);
        var why = Assert.Single(picture.Skipped()).Why;
        Assert.Contains("an event whose id isn't opaque", why);
        Assert.Contains("an insight whose key isn't opaque", why);
        var noted = new PictureRecord(finding, new JsonObject { ["kind"] = "birthday", ["note"] = "Hazel's party at the office" }, null, Label.None, null);
        Assert.Equal("an insight with text in its note", SealedShape.Problem(noted));
        Assert.DoesNotContain(why, w => w.Contains("hazel", StringComparison.OrdinalIgnoreCase) || w.Contains("meeting"));
    }

    [Fact]
    public async Task SwitchingBetweenOpenAndSealedSendsEverythingAgainUnderTheNewIds()
    {
        var item = ItemId.Of("work", RecordKinds.Event, "20261215T2000-standup");
        var projector = new Fixed(new PictureRecord(item, new JsonObject { ["startUtc"] = 1 }, null, Label.None, null));
        var sink = new Recording();
        await new Publisher(Engine("engine", "full"), new Owners(Engine("engine", "full")), [projector], sink, NullLogger<Publisher>.Instance)
            .PassAsync(CancellationToken.None);
        Assert.Equal(item, Assert.Single(sink.Records).Id);

        // Made Sealed: everything again, replacing what Delta had, with ids that say nothing.
        var engine = Engine("engine", "structure");
        await new Publisher(engine, new Owners(engine), [projector], sink, NullLogger<Publisher>.Instance).PassAsync(CancellationToken.None);
        Assert.True(sink.Batches[^1].Reset);
        Assert.StartsWith(SealedShape.OpaquePrefix, sink.Records[^1].Id.Local);

        // And back: everything again, readable.
        await new Publisher(Engine("engine", "full"), new Owners(engine), [projector], sink, NullLogger<Publisher>.Instance).PassAsync(CancellationToken.None);
        Assert.True(sink.Batches[^1].Reset);
        Assert.Equal(item, sink.Records[^1].Id);
    }

    [Fact]
    public void ASealedWorkspaceSaysWhyACommandFailedOnlyInFixedWords()
    {
        Assert.Equal("It couldn't be done.", CommandResult.Refused("Hazel's file is locked").Plain().Error);
        Assert.Equal("There's no such item.", CommandResult.NotFound.Plain().Error);
        Assert.True(CommandResult.NotNow("The database said: Hazel").Plain() is { Retry: true, Error: "It couldn't be done just now." });
        Assert.Same(CommandResult.Done, CommandResult.Done.Plain());
    }

    // ---- commands ------------------------------------------------------------------------------------------------------

    [Theory]
    [MemberData(nameof(SpokeServer.Transports), MemberType = typeof(SpokeServer))]
    public async Task ACommandThatCouldntBeDoneNowIsSentAgainLaterAndOneThatCantIsShownOnToday(string transport)
    {
        await using var server = await SpokeServer.StartAsync(_delta);
        using var connection = server.Connect(_instance, _secrets, transport);
        await RegisterAsync(connection);
        var commands = server.Get<WorkspaceCommands>();
        var hub = server.Get<WorkspaceHub>();
        var link = connection.Get()!;
        var target = ItemId.Of("work", RecordKinds.Loop, 5);
        var command = ItemCommand.New(target, "status", new() { ["status"] = "done" });
        Assert.True(commands.Send(command).Queued);
        Assert.True(commands.Has(command.Id));
        Assert.Equal(command.Id, Assert.Single(commands.Waiting("work")).Id);

        // Its engine wasn't running: it stays, shown as pending, and isn't handed out again until a little later.
        await link.CommandDoneAsync(command.Id, CommandResult.NotNow("The work workspace's engine isn't running."), CancellationToken.None);
        Assert.Contains(target.ToString(), commands.Pending());
        Assert.False(commands.AnyWaiting("work"));
        using (var picture = PictureDb.Open(_delta))
        {
            picture.Commands.ExecuteUpdate(s => s.SetProperty(c => c.RetryAt, new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero)));
        }
        Handed(commands, command.Id);
        Assert.Equal(command.Id, Assert.Single(commands.Waiting("work")).Id);

        // Now the item is gone there: closed, and the user hears it in Delta's words (not the workspace's).
        await link.CommandDoneAsync(command.Id, new CommandResult(false, "Hazel's loop is gone", Missing: true), CancellationToken.None);
        Assert.Empty(commands.Pending());
        var alert = Assert.Single(hub.CommandAlerts(DateTimeOffset.UtcNow));
        Assert.Equal("work", (string?)alert["workspace"]);
        Assert.Contains("loop", (string?)alert["title"]);
        Assert.DoesNotContain("Hazel", alert.ToJsonString());

        // Delta's own rules' commands aren't the user's to hear about.
        var rule = new ItemCommand($"touch:{target}", target.ToString(), "touch", new JsonObject { ["at"] = DateTimeOffset.UtcNow.ToString("o") }, "");
        commands.Send(rule);
        await link.CommandDoneAsync(rule.Id, CommandResult.NotFound, CancellationToken.None);
        Assert.Single(hub.CommandAlerts(DateTimeOffset.UtcNow));

        // Not taken in a week: given up, and the user told.
        var old = ItemCommand.New(ItemId.Of("work", RecordKinds.Package, 9), "hide");
        commands.Send(old);
        using (var picture = PictureDb.Open(_delta))
        {
            picture.Commands.Where(c => c.Id == old.Id).ExecuteUpdate(s => s.SetProperty(c => c.Created, DateTimeOffset.UtcNow.AddDays(-8)));
        }
        commands.Waiting("work");
        Assert.Equal(2, hub.CommandAlerts(DateTimeOffset.UtcNow).Count);
        Assert.Contains("7 days", (string?)hub.CommandAlerts(DateTimeOffset.UtcNow)[^1]["note"]);
    }

    [Fact]
    public async Task ADoneCommandStaysPendingUntilTheRecordsThatCarryItHaveCome()
    {
        await using var server = await SpokeServer.StartAsync(_delta);
        using var connection = server.Connect(_instance, _secrets, "socket");
        await RegisterAsync(connection);
        var commands = server.Get<WorkspaceCommands>();
        var picture = server.Get<PictureStore>();
        var work = new HashSet<string> { "work" };
        var target = ItemId.Of("work", RecordKinds.Loop, 5);

        // The workspace published the change as #3 before saying it's done: pending until Delta has #3.
        var command = ItemCommand.New(target, "status", new() { ["status"] = "done" });
        commands.Send(command);
        await connection.Get()!.CommandDoneAsync(command.Id, CommandResult.Done, CancellationToken.None, seq: 3);
        Assert.Contains(target.ToString(), commands.Pending());
        picture.Apply("work", work, 1, [], DateTimeOffset.Now);
        picture.Apply("work", work, 2, [], DateTimeOffset.Now);
        Assert.Contains(target.ToString(), commands.Pending());
        picture.Apply("work", work, 3, [], DateTimeOffset.Now);
        Assert.DoesNotContain(target.ToString(), commands.Pending());

        // An older workspace doesn't say which batch: pending until its next one.
        var older = ItemCommand.New(target, "snooze", new() { ["until"] = "2026-12-20" });
        commands.Send(older);
        commands.Done("work", older.Id, CommandResult.Done);
        Assert.Contains(target.ToString(), commands.Pending());
        picture.Apply("work", work, 4, [], DateTimeOffset.Now);
        Assert.Empty(commands.Pending());
    }

    // ---- the link ------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task AWorkspaceOnAnotherVersionKeepsWorkingOverHttpAndTheCheckSaysWhichToUpdate()
    {
        await using var server = await SpokeServer.StartAsync(_delta);
        using (var registered = server.Connect(_instance, _secrets, "socket"))
        {
            await RegisterAsync(registered);
        }
        var hub = server.Get<WorkspaceHub>();

        // A newer workspace: its WebSocket is turned away, it goes over HTTP, and the settings check says to update Delta.
        using (var newer = new HubConnection(_instance, _secrets, (url, token, feed) => new HubSocket(url, token, feed) { Version = SpokeApi.Version + 1 }))
        {
            var socket = Assert.IsType<HubSocket>(newer.Get());
            var (json, _) = await socket.SettingsAsync(CancellationToken.None);
            Assert.Equal(WorkspaceSettings.Default.ToJson(), json);
            Assert.True(socket.OverHttp);
            Assert.Contains("Update Delta", socket.VersionRefused);
        }
        var alert = Assert.Single(hub.LinkAlerts());
        Assert.Equal("work", (string?)alert["workspace"]);
        Assert.Contains("Update Delta", (string?)alert["note"]);
        Assert.Contains(SettingsCheck.Find(Facts([alert])), f => f.Workspace == "work" && f.Title == (string?)alert["title"]);
        Assert.Contains("Settings → Overview → Delta Host → Update them", WorkspaceHub.VersionProblem("work", 1).Note);

        // Updated: the WebSocket is taken again, and the finding goes.
        using var same = server.Connect(_instance, _secrets, "socket");
        await same.Get()!.SettingsAsync(CancellationToken.None);
        SpokeServer.AssertWent(same, "socket");
        Assert.Empty(hub.LinkAlerts());
    }

    [Theory]
    [InlineData("socket")]
    [InlineData("http")]
    public async Task ASignInThatStoppedWorkingAlertsOnceAndShowsUntilItWorksAgain(string how)
    {
        await using var server = await SpokeServer.StartAsync(_delta);
        using var connection = server.Connect(_instance, _secrets, how);
        await RegisterAsync(connection);
        var hub = server.Get<WorkspaceHub>();
        var outbox = server.Get<Outbox>();
        var since = DateTimeOffset.Now.AddMinutes(-1);  // the outbox keeps local times
        var needs = new SignInNeeds { Send = (m, ct) => connection.Get()!.NeedsAsync(m, ct) };

        await needs.NeedsAsync("google", GoogleWork.SignInAgainTitle("work"), GoogleWork.SignInAgainNote("work", "invalid_grant: Token has been expired or revoked."));
        await needs.NeedsAsync("google", GoogleWork.SignInAgainTitle("work"), "again");  // the same: not said twice
        var alert = Assert.Single(hub.LinkAlerts());
        Assert.Equal(("work", "WORK: sign in to Google again"), ((string?)alert["workspace"], (string?)alert["title"]));
        Assert.Contains("Settings → Workspaces → WORK → Connectors → Google → Sign in again", (string?)alert["note"]);
        var pushed = Assert.Single(outbox.Since(since), o => o.Kind == NotificationKind.Alert);
        Assert.Equal("WORK: sign in to Google again", pushed.Title);

        // Said again after a restart (a new reporter): shown still, not pushed again.
        await new SignInNeeds { Send = (m, ct) => connection.Get()!.NeedsAsync(m, ct) }.NeedsAsync("google", GoogleWork.SignInAgainTitle("work"), "still");
        Assert.Single(outbox.Since(since), o => o.Kind == NotificationKind.Alert);

        await needs.FineAsync("google");
        Assert.Empty(hub.LinkAlerts());
        Assert.Null(needs.Of("google"));
    }

    [Fact]
    public async Task AQuestionToAWorkspaceWhoseLinkClosedFailsSoonNotAfterTheWholeWait()
    {
        await using var server = await SpokeServer.StartAsync(_delta);
        var hub = server.Get<WorkspaceHub>();
        hub.ReconnectGrace = TimeSpan.FromSeconds(1);
        server.PairWith(_instance, _secrets);
        HubConnection Run(string boot) => new(_instance, _secrets, (url, token, feed) => new HubSocket(url, token, feed) { Boot = boot });

        // It restarted while working on a question: what it was asked is lost, and Delta says so as it comes back.
        using (var first = Run("run-1"))
        {
            await RegisterAsync(first);
            await OnlineAsync(hub);  // registered over this socket: Delta follows it from then
            var asking = hub.AskAsync("work", "Is Thursday free?", CancellationToken.None);
            Assert.Single((await first.Get()!.NextAsync(CancellationToken.None)).Asks);
            using var second = Run("run-2");
            await second.Get()!.SettingsAsync(CancellationToken.None);
            var answer = await asking.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Contains("restarted", answer.Problem);
        }

        // Its link closed and it didn't come back: offline at once, and the question fails after the grace, not 2 minutes.
        using var link = Run("run-3");
        await link.Get()!.SettingsAsync(CancellationToken.None);
        Assert.True(hub.Online("work"));
        var waiting = hub.AskAsync("work", "Is Friday free?", CancellationToken.None);
        Assert.Single((await link.Get()!.NextAsync(CancellationToken.None)).Asks);
        link.Drop();
        using var cts = new CancellationTokenSource(Enough);
        while (hub.Online("work"))
        {
            await Task.Delay(50, cts.Token);
        }
        var gone = await waiting.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Contains("went away", gone.Problem);
    }

    // ---- helpers -------------------------------------------------------------------------------------------------------

    private static async Task OnlineAsync(WorkspaceHub hub)
    {
        using var cts = new CancellationTokenSource(Enough);
        while (!hub.Online("work"))
        {
            await Task.Delay(20, cts.Token);
        }
    }

    private static SettingsCheck.Facts Facts(IReadOnlyList<JsonObject> alerts) =>
        new(true, true, true, false, "personal", [], alerts);

    private async Task RegisterAsync(HubConnection connection)
    {
        using var identity = WorkspaceIdentity.Load(_secrets);
        await connection.Get()!.RegisterAsync("work", identity, CancellationToken.None);
    }

    /// <summary>A workspace engine's options in a folder of its own.</summary>
    private DeltaOptions Engine(string folder, string pictureOut)
    {
        var options = new DeltaOptions { DataDirectory = Path.Combine(_dir, folder), Compartment = "work", PictureOut = pictureOut, You = new You { TimeZone = "America/Denver" } };
        Directory.CreateDirectory(options.DataDirectory);
        return options;
    }

    private PictureStore Picture(params (string Name, bool Open)[] linked) => Picture([.. linked.Select(l => new LinkedCompartment(l.Name, l.Open))]);

    private PictureStore Picture(List<LinkedCompartment> linked)
    {
        Directory.CreateDirectory(_delta.DataDirectory);
        return new PictureStore(_delta, new ModelGate(_delta, new Owners(_delta), [new Linked(linked)], NullLogger<ModelGate>.Instance),
            NullLogger<PictureStore>.Instance);
    }

    /// <summary>The minute a command handed out isn't handed out again has passed.</summary>
    private static void Handed(WorkspaceCommands commands, string id)
    {
        var field = typeof(WorkspaceCommands).GetField("_handedOut", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        ((System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset>)field.GetValue(commands)!).TryRemove(id, out _);
    }

    private sealed class Linked(List<LinkedCompartment> linked) : ICompartmentDirectory
    {
        IEnumerable<LinkedCompartment> ICompartmentDirectory.Linked() => linked;
    }

    /// <summary>One item of a kind, whose structure changes with N.</summary>
    private sealed class Counting(string owner, string kind = RecordKinds.Loop) : IProjector
    {
        public int N { get; set; }

        public string Kind => kind;

        public Task<IReadOnlyList<PictureRecord>?> ProjectAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<PictureRecord>?>([new PictureRecord(ItemId.Of(owner, kind, 1), new JsonObject { ["n"] = N }, null, Label.None, null)]);
    }

    private sealed class Fixed(params PictureRecord[] records) : IProjector
    {
        public IReadOnlyList<PictureRecord> Records => records;

        public string Kind => "fixed";

        public Task<IReadOnlyList<PictureRecord>?> ProjectAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<PictureRecord>?>(records);
    }

    /// <summary>Delta's picture, whose answer to a batch can be lost on the way back.</summary>
    private sealed class Lossy(PictureStore picture) : IPictureSink
    {
        public bool LoseNext { get; set; }

        public List<long> Seqs { get; } = [];

        public Task<SinkResult> SendAsync(string feed, long seq, IReadOnlyList<PictureRecord> records, bool reset, CancellationToken ct)
        {
            Seqs.Add(seq);
            var result = picture.Take(feed, new HashSet<string> { feed }, seq, records, DateTimeOffset.Now, reset);
            if (LoseNext)
            {
                LoseNext = false;
                return Task.FromResult(SinkResult.NotNow);  // taken, but the workspace never hears so
            }
            return Task.FromResult(result.Differs ? SinkResult.Resend : SinkResult.Taken);
        }
    }

    private sealed class Recording : IPictureSink
    {
        public List<PictureRecord> Records { get; } = [];

        public List<(long Seq, bool Reset)> Batches { get; } = [];

        public Task<SinkResult> SendAsync(string feed, long seq, IReadOnlyList<PictureRecord> records, bool reset, CancellationToken ct)
        {
            Records.AddRange(records);
            Batches.Add((seq, reset));
            return Task.FromResult(SinkResult.Taken);
        }
    }
}
