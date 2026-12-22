using System.Text.Json.Nodes;
using Delta.Agent;
using Delta.Agent.Compartments;
using Delta.Agent.Picture;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Delta.Agent.Tests;

/// <summary>Records, global ids, match tokens, the publisher and the picture (docs/orchestrator.md, stage B).</summary>
public sealed class PictureTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "delta-picture-" + Guid.NewGuid().ToString("N"));
    private readonly DeltaOptions _options;

    /// <summary>The flights' statuses, as the projector reads them (nothing else of it is used).</summary>
    private FlightStatus Flights() => new(_options, null!, null!, null!, null!, NullLogger<FlightStatus>.Instance);
    private readonly Owners _owners;
    private readonly PictureStore _picture;

    /// <summary>Delta's own process's options, beside this engine's: the picture is Delta's.</summary>
    private readonly DeltaOptions _delta;

    public PictureTests()
    {
        System.IO.Directory.CreateDirectory(_dir);
        _options = new DeltaOptions
        {
            DataDirectory = _dir,
            MailAccounts = [new MailAccountOptions { Name = "personal" }, new MailAccountOptions { Name = "hgc", Workspace = "hgc" }], You = new You { TimeZone = "America/Denver" },
        };
        _owners = new Owners(_options);
        _delta = _options.AsDelta();
        _picture = new PictureStore(_delta, Gate(_options, new LinkedCompartment("work", Open: false)), NullLogger<PictureStore>.Instance);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { System.IO.Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private sealed class Linked(params LinkedCompartment[] linked) : ICompartmentDirectory
    {
        IEnumerable<LinkedCompartment> ICompartmentDirectory.Linked() => linked;
    }

    private static ModelGate Gate(DeltaOptions options, params LinkedCompartment[] linked) =>
        new(options, new Owners(options), [new Linked(linked)], NullLogger<ModelGate>.Instance);

    [Fact]
    public void GlobalIdsNameTheOwnerSoTwoWorkspacesCanBothHaveLoop450()
    {
        var personal = ItemId.Of("Personal", RecordKinds.Loop, 450);
        var hgc = ItemId.Of("hgc", RecordKinds.Loop, 450);
        Assert.Equal("personal:loop:450", personal.ToString());
        Assert.NotEqual(personal, hgc);
        Assert.True(ItemId.TryParse("hgc:loop:450", out var parsed));
        Assert.Equal(hgc, parsed);
        Assert.False(ItemId.TryParse("loop:450", out _));
        Assert.False(ItemId.TryParse("hgc:nonsense:1", out _));
    }

    [Fact]
    public void MatchTokensAreTheSameForTheSameThingAndSayNothingWithoutTheKey()
    {
        var tokens = MatchTokens.From(_options);
        Assert.Equal(tokens.Address("Hazel@Example.org"), tokens.Address(" <hazel@example.org>"));
        Assert.Equal(tokens.Phone("+1 (303) 555-0100"), tokens.Phone("303.555.0100"));
        Assert.Equal(tokens.MessageId("<ABC@mail.gmail.com>"), tokens.MessageId("abc@mail.gmail.com"));
        Assert.NotEqual(tokens.Address("hazel@example.org"), tokens.Address("pat@example.org"));
        Assert.DoesNotContain("hazel", tokens.Address("hazel@example.org"));
        Assert.Null(tokens.Address("not an address"));
        // Another key (another user) gives other tokens.
        Assert.NotEqual(tokens.Address("hazel@example.org"), new MatchTokens(new byte[32]).Address("hazel@example.org"));
        // The key stays the same once made.
        Assert.Equal(tokens.Address("hazel@example.org"), MatchTokens.From(_options).Address("hazel@example.org"));
    }

    [Fact]
    public async Task ThePublisherSendsWhatChangedNumberedAndRemovals()
    {
        var loops = new Loops(_options, NullLogger<Loops>.Instance);
        var personal = loops.Add(Loops.Mine, LoopSource.Text, "", "Pat", null, "Bring the folding chairs", null, DateTimeOffset.Now, "text:1");
        var hgc = loops.Add(Loops.Mine, LoopSource.Email, "hgc", "Hazel", "hazel@example.org", "Send the budget numbers", Days.Parse("2026-12-20"), DateTimeOffset.Now, "m1@example.org");
        var publisher = Publisher();

        Assert.Equal(2, await publisher.PassAsync(CancellationToken.None));
        Assert.Equal(1, _picture.Feed("personal").LastSeq);
        var sent = _picture.Get(ItemId.Of("hgc", RecordKinds.Loop, hgc!.Value))!;
        Assert.Equal("Send the budget numbers", (string?)sent.Content!["what"]);
        Assert.Equal("2026-12-20", (string?)sent.Structure["due"]);
        Assert.Equal(Label.Of("hgc"), sent.ContentLabel);
        Assert.NotNull((string?)sent.Structure["message"]);
        Assert.Equal("personal", _picture.Get(ItemId.Of("personal", RecordKinds.Loop, personal!.Value))!.Owner);

        // Nothing changed: nothing sent, no new number.
        Assert.Equal(0, await publisher.PassAsync(CancellationToken.None));
        Assert.Equal(1, _picture.Feed("personal").LastSeq);

        // A change and a removal: two records, one new batch.
        loops.SetStatus(hgc.Value, LoopStatus.Done);
        loops.Delete(personal.Value);
        Assert.Equal(2, await publisher.PassAsync(CancellationToken.None));
        Assert.Equal(2, _picture.Feed("personal").LastSeq);
        Assert.Equal("done", (string?)_picture.Get(ItemId.Of("hgc", RecordKinds.Loop, hgc.Value))!.Structure["status"]);
        Assert.Null(_picture.Get(ItemId.Of("personal", RecordKinds.Loop, personal.Value)));
    }

    [Fact]
    public async Task ASealedWorkspacesRecordsCarryStructureOnly()
    {
        var options = new DeltaOptions { DataDirectory = _dir, Compartment = "work", PictureOut = "cleaned", You = new You { TimeZone = "America/Denver" } };
        var loops = new Loops(options, NullLogger<Loops>.Instance);
        var id = loops.Add(Loops.Mine, LoopSource.Email, "work", "Dana", "dana@corp.example", "Review the vendor contract", Days.Parse("2026-12-18"), DateTimeOffset.Now, "w1@corp.example");
        var projector = new LoopProjector(options, new Owners(options), MatchTokens.From(options), new RecordShape(options));
        var record = Assert.Single((await projector.ProjectAsync(CancellationToken.None))!);
        Assert.Equal(ItemId.Of("work", RecordKinds.Loop, id!.Value), record.Id);
        Assert.Null(record.Content);
        Assert.Equal("2026-12-18", (string?)record.Structure["due"]);
        Assert.DoesNotContain("vendor", record.Structure.ToJsonString());
        Assert.DoesNotContain("Dana", record.Structure.ToJsonString());
    }

    [Fact]
    public void ThePictureRefusesAnotherWorkspacesItemsAndContentDeltaMayNotSee()
    {
        // Each is skipped (and remembered, saying why but not which); the rest of its batch is taken.
        var foreign = new PictureRecord(ItemId.Of("personal", RecordKinds.Loop, 1), [], null, Label.None, null);
        var leaked = new PictureRecord(ItemId.Of("work", RecordKinds.Loop, 1), [], new JsonObject { ["what"] = "vendor review" }, Label.Of("work"), null);
        var unlabeled = leaked with { Id = ItemId.Of("work", RecordKinds.Loop, 2), ContentLabel = Label.None };
        var mislabeled = leaked with { Id = ItemId.Of("work", RecordKinds.Loop, 3), ContentLabel = Label.Released("hgc", Label.Cleaned) };
        var fine = new PictureRecord(ItemId.Of("work", RecordKinds.Loop, 4), new JsonObject { ["status"] = "open" }, null, Label.None, null);
        var result = _picture.Take("work", new HashSet<string> { "work" }, 1, [foreign, leaked, unlabeled, mislabeled, fine], DateTimeOffset.Now);
        Assert.Equal((true, 4), (result.Taken, result.Skipped));
        Assert.Equal(ItemId.Of("work", RecordKinds.Loop, 4), Assert.Single(_picture.Records(RecordKinds.Loop)).Id);
        Assert.Equal(1, _picture.Feed("work").LastSeq);
        var skipped = Assert.Single(_picture.Skipped());
        Assert.Equal(("work", 4), (skipped.Feed, skipped.Count));
        Assert.Contains("a record that isn't its own", skipped.Why);
        Assert.Contains("a loop with content Delta may not see", skipped.Why);
        Assert.Contains("a loop whose content isn't labeled as its own", skipped.Why);
        Assert.DoesNotContain(skipped.Why, w => w.Contains("vendor") || w.Contains("work:loop"));

        // Content cleaned as the workspace lets it out is taken; taking it clears it from what was skipped.
        var cleaned = leaked with { Content = new JsonObject { ["what"] = "a Work review" }, ContentLabel = Label.Released("work", Label.Cleaned) };
        Assert.True(_picture.Apply("work", new HashSet<string> { "work" }, 2, [cleaned], DateTimeOffset.Now));
        // The same batch again is ignored: sending twice is safe.
        Assert.False(_picture.Apply("work", new HashSet<string> { "work" }, 2, [cleaned], DateTimeOffset.Now));
        Assert.Equal(2, _picture.Records(RecordKinds.Loop, "work").Count);
        Assert.Equal(3, Assert.Single(_picture.Skipped()).Count);
    }

    [Fact]
    public async Task AKindThatCantBeReadIsSkippedNotTakenAsRemoved()
    {
        var loops = new Loops(_options, NullLogger<Loops>.Instance);
        loops.Add(Loops.Mine, LoopSource.Text, "", "Pat", null, "Bring the folding chairs", null, DateTimeOffset.Now, "text:1");
        var flaky = new Flaky(new LoopProjector(_options, _owners, MatchTokens.From(_options), new RecordShape(_options)));
        var publisher = new Publisher(_options, _owners, [flaky], new InProcessSink(_picture, _owners), NullLogger<Publisher>.Instance);
        Assert.Equal(1, await publisher.PassAsync(CancellationToken.None));
        flaky.Down = true;
        Assert.Equal(0, await publisher.PassAsync(CancellationToken.None));
        Assert.Single(_picture.Records(RecordKinds.Loop));
    }

    private Publisher Publisher() =>
        new(_options, _owners, [new LoopProjector(_options, _owners, MatchTokens.From(_options), new RecordShape(_options))],
            new InProcessSink(_picture, _owners), NullLogger<Publisher>.Instance);

    private sealed class Flaky(IProjector inner) : IProjector
    {
        public bool Down { get; set; }

        public string Kind => inner.Kind;

        public Task<IReadOnlyList<PictureRecord>?> ProjectAsync(CancellationToken ct) =>
            Down ? Task.FromResult<IReadOnlyList<PictureRecord>?>(null) : inner.ProjectAsync(ct);
    }

    [Fact]
    public async Task EveryProjectorGivesNothingBeforeItsTablesExist()
    {
        var tokens = MatchTokens.From(_options);
        var shape = new RecordShape(_options);
        IProjector[] projectors =
        [
            new LoopProjector(_options, _owners, tokens, shape), new BookingProjector(_owners, tokens, shape, new Itineraries(_options, null!, NullLogger<Itineraries>.Instance), Flights()),
            new MessageProjector(_options, _owners, tokens, shape), new NoticeProjector(_options, _owners, tokens, shape),
            new PackageProjector(_options, _owners, shape), new NoteProjector(_options, _owners, shape),
            new ActivityProjector(_options, _owners, shape), new InsightProjector(_options, _owners, shape),
        ];
        foreach (var p in projectors)
        {
            Assert.Empty((await p.ProjectAsync(CancellationToken.None))!);
        }
    }

    [Fact]
    public async Task AReplyInOneMailboxCarriesTheTokenOfTheMessageItAnswersInAnother()
    {
        using (var mail = Delta.Agent.Data.EngineDb.Open(_options))
        {
            mail.Emails.AddRange(
                new StoredEmail
                {
                    Account = "hgc", UidValidity = 1, Uid = 10, ThreadId = "t1", Date = DateTimeOffset.Now, FromName = "Hazel", FromAddress = "hazel@example.org",
                    Known = true, Subject = "Budget", NeedsReply = true, Summary = "Asks for the budget", MessageId = "<q1@example.org>", Person = "Hazel Ellis",
                },
                new StoredEmail
                {
                    Account = "personal", UidValidity = 1, Uid = 20, ThreadId = "t2", Date = DateTimeOffset.Now, FromName = "Hazel", FromAddress = "Hazel@Example.org",
                    Known = true, Subject = "Re: Budget", Summary = "Thanks", MessageId = "<r1@example.org>", Refs = "<q1@example.org>", Person = "Hazel Ellis",
                });
            mail.SaveChanges();
        }
        Book(new StoredBooking
        {
            Id = 1, Key = "hotel|ABC", Kind = BookingKind.Hotel, Provider = "Hilton", Title = "Hilton Denver", Confirmation = "ABC",
            Start = WallTime.Parse("2027-01-10"), End = WallTime.Parse("2027-01-12"), StartsAt = DateTimeOffset.FromUnixTimeMilliseconds(1799000000000),
            EndsAt = DateTimeOffset.FromUnixTimeMilliseconds(1799200000000), ToPlace = "Denver", Account = "hgc", MessageId = "<b1@hilton.example>",
            ThreadId = "t3", Updated = DateTimeOffset.Now,
        });
        var tokens = MatchTokens.From(_options);
        var messages = (await new MessageProjector(_options, _owners, tokens, new RecordShape(_options)).ProjectAsync(CancellationToken.None))!;
        var question = Assert.Single(messages, m => m.Owner == "hgc");
        var reply = Assert.Single(messages, m => m.Owner == "personal");
        Assert.Equal((string?)question.Structure["message"], (string?)Assert.Single(reply.Structure["answers"]!.AsArray()));
        Assert.Equal((string?)question.Structure["from"], (string?)reply.Structure["from"]);
        Assert.DoesNotContain("example.org", question.Structure.ToJsonString());

        var booking = Assert.Single((await new BookingProjector(_owners, tokens, new RecordShape(_options),
            new Itineraries(_options, null!, NullLogger<Itineraries>.Instance), Flights()).ProjectAsync(CancellationToken.None))!);
        Assert.Equal("hgc:booking:1", booking.Id.ToString());
        Assert.True((bool)booking.Structure["away"]!);
    }

    private void Book(params StoredBooking[] bookings)
    {
        using var db = Delta.Agent.Data.EngineDb.Open(_options);
        foreach (var b in bookings)
        {
            b.NormTitle = Itineraries.NormTitle(b.Title);
        }
        db.Bookings.AddRange(bookings);
        db.SaveChanges();
    }

    private void Sql(string sql)
    {
        using var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={_options.DataPath("delta.db")}");
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    [Fact]
    public void ARecordCrossesTheWireUnchanged()
    {
        var record = new PictureRecord(ItemId.Of("hgc", RecordKinds.Loop, 7), new JsonObject { ["due"] = "2026-12-20" },
            new JsonObject { ["what"] = "Budget" }, Label.Of("hgc"), "sealed-card");
        var back = PictureWire.FromJson(JsonNode.Parse(PictureWire.ToJson(record).ToJsonString()))!;
        Assert.Equal(record.Hash, back.Hash);
        Assert.True(PictureWire.FromJson(PictureWire.ToJson(PictureRecord.Removed(record.Id)))!.Deleted);
        Assert.Null(PictureWire.FromJson(new JsonObject { ["id"] = "hgc:nonsense:1" }));
    }

    [Fact]
    public void AnIdBelongsToTheFeedThatSentItFirst()
    {
        var mine = new PictureRecord(ItemId.Of("hgc", RecordKinds.Loop, 1), new JsonObject { ["status"] = "open" }, null, Label.None, null);
        Assert.True(_picture.Apply("personal", new HashSet<string> { "personal", "hgc" }, 1, [mine], DateTimeOffset.Now));
        // The HGC workspace reads the same mailbox while it moves: it can't overwrite or remove Delta's record.
        Assert.True(_picture.Apply("hgc", new HashSet<string> { "hgc" }, 1, [mine with { Structure = new JsonObject { ["status"] = "done" } }], DateTimeOffset.Now));
        Assert.True(_picture.Apply("hgc", new HashSet<string> { "hgc" }, 2, [PictureRecord.Removed(mine.Id)], DateTimeOffset.Now));
        Assert.Equal("open", (string?)_picture.Get(mine.Id)!.Structure["status"]);
    }

    [Fact]
    public async Task TwoProjectorsOfOneKindDontRemoveEachOthersRecords()
    {
        var a = new Fixed("a", ItemId.Of("personal", RecordKinds.Insight, "x"));
        var b = new Fixed("b", ItemId.Of("personal", RecordKinds.Insight, "y"));
        var publisher = new Publisher(_options, _owners, [a, b], new InProcessSink(_picture, _owners), NullLogger<Publisher>.Instance);
        Assert.Equal(2, await publisher.PassAsync(CancellationToken.None));
        Assert.Equal(0, await publisher.PassAsync(CancellationToken.None));
        Assert.Equal(2, _picture.Records(RecordKinds.Insight).Count);
    }

    [Theory]
    [MemberData(nameof(SpokeServer.Transports), MemberType = typeof(SpokeServer))]
    public async Task AWorkspacesRecordsReachThePictureOverItsPairingAndOnlyItsOwn(string transport)
    {
        var instance = new Delta.Workspaces.Spoke.WorkspaceInstance("hgc", Path.Combine(_dir, "hgc"), machineScope: false);
        var secrets = new Delta.Workspaces.Spoke.WorkspaceSecrets(instance);
        // Delta's server, in its own folder: its devices and pairings are Delta's own.
        await using var server = await SpokeServer.StartAsync(new DeltaOptions { DataDirectory = Path.Combine(_dir, "hub"), Engine = false, You = new You { TimeZone = _options.You.TimeZone } },
            s => s.AddSingleton(_picture));
        using var connection = new Delta.Workspaces.Spoke.HubConnection(instance, secrets, SpokeServer.Open(transport));
        var sink = new Delta.Workspaces.Spoke.HubSink(connection, NullLogger<Delta.Workspaces.Spoke.HubSink>.Instance);
        var record = new PictureRecord(ItemId.Of("hgc", RecordKinds.Loop, 1), new JsonObject { ["status"] = "open" },
            new JsonObject { ["what"] = "Budget" }, Label.Of("hgc"), null);

        // Not paired yet: nothing goes.
        Assert.Equal(SinkResult.NotNow, await sink.SendAsync("hgc", 1, [record], false, CancellationToken.None));
        server.PairWith(instance, secrets);
        using (var identity = Delta.Workspaces.Spoke.WorkspaceIdentity.Load(secrets))
        {
            try
            {
                await connection.Get()!.RegisterAsync("hgc", identity, CancellationToken.None);
            }
            catch (Exception)
            {
                Assert.Fail(string.Join("\n", server.Errors));
            }
        }
        // HGC is Open: its content is taken.
        Assert.Equal(SinkResult.Taken, await sink.SendAsync("hgc", 1, [record], false, CancellationToken.None));
        Assert.Equal("Budget", (string?)_picture.Get(record.Id)!.Content!["what"]);
        // It can't speak for Personal: that record is skipped (the batch's others would be taken), and shown on the check.
        var personal = record with { Id = ItemId.Of("personal", RecordKinds.Loop, 1) };
        Assert.Equal(SinkResult.Taken, await sink.SendAsync("hgc", 2, [personal], false, CancellationToken.None));
        Assert.Null(_picture.Get(personal.Id));
        Assert.Equal(2, _picture.Feed("hgc").LastSeq);
        Assert.Equal("hgc", Assert.Single(_picture.Skipped()).Feed);
        // A batch after one Delta doesn't have (it lost them): not taken, and everything is asked for again; the first batch
        // of everything replaces what the workspace sent before (and what was skipped) and starts the count again.
        Assert.Equal(SinkResult.Resend, await sink.SendAsync("hgc", 5, [record], false, CancellationToken.None));
        Assert.Equal(2, _picture.Feed("hgc").LastSeq);
        var other = record with { Id = ItemId.Of("hgc", RecordKinds.Loop, 2) };
        Assert.Equal(SinkResult.Taken, await sink.SendAsync("hgc", 3, [other], true, CancellationToken.None));
        Assert.Null(_picture.Get(record.Id));
        Assert.NotNull(_picture.Get(other.Id));
        Assert.Equal(3, _picture.Feed("hgc").LastSeq);
        Assert.Empty(_picture.Skipped());
        SpokeServer.AssertWent(connection, transport);
    }

    [Fact]
    public void AnotherWorkspacesNoteLinkSaysWhichWorkspaceItsIn()
    {
        Assert.Equal("delta://notes/12/hgc", SourceLinks.InWorkspace("delta://notes/12", "hgc"));
        Assert.Equal("delta://notes/12/hgc", SourceLinks.InWorkspace("delta://notes/12/hgc", "hgc"));
        Assert.Equal("https://mail.google.com/mail/u/0/#all/1a", SourceLinks.InWorkspace("https://mail.google.com/mail/u/0/#all/1a", "hgc"));
        Assert.Null(SourceLinks.InWorkspace(null, "hgc"));
        // What it noticed in one of its notes, as Delta reads it: opened in HGC.
        var now = DateTimeOffset.Now;
        _picture.Apply("hgc", new HashSet<string> { "hgc" }, 1,
        [
            new PictureRecord(ItemId.Of("hgc", RecordKinds.Insight, 9),
                new JsonObject { ["kind"] = "promise", ["severity"] = "soon", ["status"] = "active", ["created"] = now.ToString("o") },
                new JsonObject { ["title"] = "Send the minutes", ["detail"] = "You said you would", ["link"] = "delta://notes/4" }, Label.Of("hgc"), null),
        ], now);
        Assert.Equal("delta://notes/4/hgc", new Others(_options, _picture, _owners).Insights().Single().Insight.Insight.Link);
    }

    [Fact]
    public async Task OnlyDeltaNotifiesAndAWorkspacesCandidateIsShownOnceThroughTheCaps()
    {
        var outbox = new Outbox(_options);
        var interrupter = new Interrupter();
        var attention = new Attention(_delta, _picture, outbox, interrupter, _owners, NullLogger<Attention>.Instance);
        var now = DateTimeOffset.Now;
        PictureRecord Candidate(string owner, string local, string channel, DateTimeOffset at, bool content = true) =>
            new(ItemId.Of(owner, RecordKinds.Insight, local),
                new JsonObject { ["kind"] = "notify", ["channel"] = channel, ["created"] = at.ToString("o") },
                content ? new JsonObject { ["title"] = $"Read: {local}", ["detail"] = "Three decisions", ["tag"] = local } : null,
                content ? Label.Of(owner) : Label.None, null);
        _picture.Apply("hgc", new HashSet<string> { "hgc" }, 1,
            [Candidate("hgc", "minutes", "note", now), Candidate("hgc", "late", "nudge", now), Candidate("hgc", "stale", "note", now.AddDays(-1))],
            now);
        _picture.Apply("work", new HashSet<string> { "work" }, 1, [Candidate("work", "21", "note", now, content: false)], now);
        // With its sealed card, its title is the card's ref: the phone opens it and shows what it says.
        var carded = Candidate("work", "22", "note", now, content: false);
        var cardRef = SealedCards.Ref("work", carded.Id);
        _picture.Apply("work", new HashSet<string> { "work" }, 2, [carded with { Card = cardRef }], now);
        // Delta's own insights are Delta's to show, not candidates.
        _picture.Apply("personal", _owners.Held, 1, [Candidate("hgc", "own", "note", now)], now);

        interrupter.Allow = false;  // quiet hours
        Assert.Equal(3, await attention.PassAsync(now, CancellationToken.None));
        interrupter.Allow = true;
        Assert.Equal(1, await attention.PassAsync(now, CancellationToken.None));
        Assert.Equal(0, await attention.PassAsync(now, CancellationToken.None));

        var shown = (await outbox.WaitAsync(0, TimeSpan.Zero, CancellationToken.None)).Items;
        Assert.Contains(shown, i => i.Title == "Read: minutes" && i.Kind == NotificationKind.Note);
        Assert.Contains(shown, i => i.Title == "Work has something for you" && !i.Message.Contains("review"));
        Assert.Contains(shown, i => i.Title == $"[[{cardRef}]]" && i.Message == "In Work.");
        Assert.DoesNotContain(shown, i => i.Title.Contains("stale") || i.Title.Contains("own"));
        Assert.Equal(["Read: late"], interrupter.Sent);

        // One that can't wait (a flight leaving within hours changed) interrupts: no budget, no quiet hours.
        interrupter.Allow = false;
        _picture.Apply("hgc", new HashSet<string> { "hgc" }, 2, [Candidate("hgc", "gate", "interrupt", now)], now);
        Assert.Equal(1, await attention.PassAsync(now, CancellationToken.None));
        Assert.Equal(["Read: gate"], interrupter.Interrupted);

        // One naming a finding of that workspace's (a leak) carries its buttons, which act there; one naming another's doesn't.
        var leak = Candidate("hgc", "leak", "interrupt", now);
        leak.Structure["about"] = "hgc:insight:12";
        var stray = Candidate("hgc", "stray", "interrupt", now);
        stray.Structure["about"] = "work:insight:3";
        _picture.Apply("hgc", new HashSet<string> { "hgc" }, 3, [leak, stray], now);
        Assert.Equal(2, await attention.PassAsync(now, CancellationToken.None));
        var (subject, actions) = interrupter.InterruptedAbout[^2];
        Assert.Equal("hgc:insight:12", subject);
        Assert.Equal(["done", "later", "notAThing"], actions!.Select(a => a.Id));
        Assert.All(actions!, a => Assert.Equal("hgc:insight:12", a.Subject));
        Assert.Null(interrupter.InterruptedAbout[^1].Actions);
        Assert.Equal("hgc:insight:stray", interrupter.InterruptedAbout[^1].Subject);

        // No louder than the user lets it be (Settings → Workspaces → Attention): at most a nudge, through the caps...
        _options.WorkspaceAttention["hgc"] = "nudge";
        interrupter.Allow = false;
        _picture.Apply("hgc", new HashSet<string> { "hgc" }, 4, [Candidate("hgc", "door", "interrupt", now)], now);
        Assert.Equal(0, await attention.PassAsync(now, CancellationToken.None));
        Assert.DoesNotContain("Read: door", interrupter.Interrupted);
        // ...or only quietly.
        _options.WorkspaceAttention["hgc"] = "quiet";
        Assert.Equal(1, await attention.PassAsync(now, CancellationToken.None));
        Assert.DoesNotContain("Read: door", interrupter.Interrupted);
        Assert.Contains((await outbox.WaitAsync(0, TimeSpan.Zero, CancellationToken.None)).Items, i => i.Title == "Read: door" && i.Kind == NotificationKind.Note);
        _options.WorkspaceAttention.Clear();
    }

    private sealed class Interrupter : IInterrupter
    {
        public bool Allow { get; set; } = true;

        public List<string> Sent { get; } = [];

        public Task<bool> TryNudgeAsync(string title, string message, string tag, CancellationToken ct, string? kind = null, string subject = "",
            IReadOnlyList<NoticeAction>? actions = null)
        {
            if (Allow)
            {
                Sent.Add(title);
            }
            return Task.FromResult(Allow);
        }

        public List<string> Interrupted { get; } = [];

        public List<(string Subject, IReadOnlyList<NoticeAction>? Actions)> InterruptedAbout { get; } = [];

        public void InterruptNow(string title, string message, string tag, string subject = "", IReadOnlyList<NoticeAction>? actions = null)
        {
            Interrupted.Add(title);
            InterruptedAbout.Add((subject, actions));
        }
    }

    [Fact]
    public async Task EverythingGoesAgainMarkedSoTheFirstTimeAndWhenDeltaAsks()
    {
        var a = new Fixed("a", ItemId.Of("personal", RecordKinds.Insight, "x"));
        var b = new Changing(ItemId.Of("personal", RecordKinds.Insight, "y"));
        var sink = new Recording();
        var publisher = new Publisher(_options, _owners, [a, b], sink, NullLogger<Publisher>.Instance);

        // The first send is everything: its first batch says so (Delta replaces what it had from here).
        Assert.Equal(2, await publisher.PassAsync(CancellationToken.None));
        Assert.Equal((1L, 2, true), sink.Sent.Single());
        Assert.Equal(0, await publisher.PassAsync(CancellationToken.None));
        Assert.Equal(1, publisher.Sent);

        // A change, but Delta has less than was sent: it asks for everything again, which goes marked so.
        b.N++;
        sink.Next = SinkResult.Resend;
        Assert.Equal(0, await publisher.PassAsync(CancellationToken.None));
        Assert.Equal((2L, 1, false), sink.Sent[^1]);
        Assert.Equal(2, await publisher.PassAsync(CancellationToken.None));
        Assert.Equal((2L, 2, true), sink.Sent[^1]);
        Assert.Equal(2, publisher.Sent);

        // Asked again with nothing changed: everything again.
        publisher.Resend();
        Assert.Equal(2, await publisher.PassAsync(CancellationToken.None));
        Assert.Equal((3L, 2, true), sink.Sent[^1]);
    }

    private sealed class Changing(ItemId id) : IProjector
    {
        public int N { get; set; }

        public string Kind => id.Kind;

        public string Name => "changing";

        public Task<IReadOnlyList<PictureRecord>?> ProjectAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<PictureRecord>?>([new PictureRecord(id, new JsonObject { ["n"] = N }, null, Label.None, null)]);
    }

    private sealed class Recording : IPictureSink
    {
        public List<(long Seq, int Count, bool Reset)> Sent { get; } = [];

        public SinkResult Next { get; set; } = SinkResult.Taken;

        public Task<SinkResult> SendAsync(string feed, long seq, IReadOnlyList<PictureRecord> records, bool reset, CancellationToken ct)
        {
            Sent.Add((seq, records.Count, reset));
            var result = Next;
            Next = SinkResult.Taken;
            return Task.FromResult(result);
        }
    }

    private sealed class Fixed(string name, ItemId id) : IProjector
    {
        public string Kind => id.Kind;

        public string Name => name;

        public Task<IReadOnlyList<PictureRecord>?> ProjectAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<PictureRecord>?>([new PictureRecord(id, new JsonObject { ["n"] = name }, null, Label.None, null)]);
    }

    [Fact]
    public async Task AWorkspacePublishesTheSameOutingToldThreeWaysAsOneBooking()
    {
        // The venue's email, the ticket site's, and the calendar entry: three rows in the workspace, one thing it shows.
        var itineraries = new Itineraries(_options, null!, NullLogger<Itineraries>.Instance);
        var zone = TimeZoneInfo.FindSystemTimeZoneById(_options.You.TimeZone);
        var day = DateTime.SpecifyKind(DateTime.Today.AddDays(3), DateTimeKind.Unspecified);  // Delta's zone, not this machine's
        var at = new DateTimeOffset(day.AddHours(19), zone.GetUtcOffset(day.AddHours(19)));
        var start = WallTime.Of(day.AddHours(19));
        StoredBooking Outing(long id, string key, string provider, string title, string address, string messageId, string thread, BookingSource source) =>
            new()
            {
                Id = id, Key = key, Kind = BookingKind.Event, Provider = provider, Title = title, Start = start, StartsAt = at, Address = address,
                Account = "hgc", MessageId = messageId, ThreadId = thread, Updated = DateTimeOffset.Now, Source = source,
            };
        Book(
            Outing(171, "a", "Dome Theater", "Dome Theater Portland: Journey to the Stars", "1945 SE Water Ave, Portland, OR 97214", "<a@dometheater.example>",
                "t1", BookingSource.Email),
            Outing(4639, "b", "Dome Theater", "Journey to the Stars", "Central Eastside, Portland", "<b@dometheater.example>", "t2", BookingSource.Email),
            Outing(216, "c", "", "Planetarium show", "Dome Theater Portland, 1945 SE Water Ave, Portland, OR 97214, USA", "", "", BookingSource.Calendar));
        var records = (await new BookingProjector(_owners, MatchTokens.From(_options), new RecordShape(_options), itineraries, Flights())
            .ProjectAsync(CancellationToken.None))!;
        var record = Assert.Single(records);
        Assert.Equal("hgc:booking:171", record.Id.ToString());
        Assert.Equal("Dome Theater Portland: Journey to the Stars", (string?)record.Content!["title"]);

        // Delta takes it as given: one booking.
        _picture.Apply("hgc", new HashSet<string> { "hgc" }, 1, records, DateTimeOffset.Now);
        var booking = Assert.Single(new Others(_options, _picture, _owners).Bookings(DateTimeOffset.Now));
        Assert.Equal("hgc:booking:171", booking.Gid);
    }

    [Fact]
    public async Task OtherWorkspacesEventsAndTripsJoinDeltasSealedOnesAsStructureOnly()
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById(_options.You.TimeZone);
        var nine = new DateTimeOffset(2026, 12, 15, 9, 0, 0, zone.GetUtcOffset(new DateTime(2026, 12, 15, 9, 0, 0)));
        long Ms(DateTimeOffset t) => t.ToUnixTimeMilliseconds();
        string Iso(DateTimeOffset t) => t.ToString("O", System.Globalization.CultureInfo.InvariantCulture);
        // Work (Sealed): a meeting 9-10, and a flight and hotel in January; structure only.
        _picture.Apply("work", new HashSet<string> { "work" }, 1,
        [
            new PictureRecord(ItemId.Of("work", RecordKinds.Event, 11), new JsonObject { ["startUtc"] = Ms(nine), ["endUtc"] = Ms(nine.AddHours(1)), ["allDay"] = false }, null, Label.None,
                SealedCards.Ref("work", ItemId.Of("work", RecordKinds.Event, 11))),
            new PictureRecord(ItemId.Of("work", RecordKinds.Booking, 1), new JsonObject { ["kind"] = "flight", ["status"] = "confirmed", ["start"] = "2027-01-10T08:00",
                ["startsAt"] = Iso(nine.AddDays(26)), ["endsAt"] = Iso(nine.AddDays(26).AddHours(3)), ["source"] = "email" }, null, Label.None, null),
            new PictureRecord(ItemId.Of("work", RecordKinds.Booking, 2), new JsonObject { ["kind"] = "hotel", ["status"] = "confirmed", ["start"] = "2027-01-10",
                ["startsAt"] = Iso(nine.AddDays(26).AddHours(6)), ["endsAt"] = Iso(nine.AddDays(28)), ["source"] = "email" }, null, Label.None, null),
        ], DateTimeOffset.Now);
        // HGC (Open): its titles come along.
        _picture.Apply("hgc", new HashSet<string> { "hgc" }, 1,
        [
            new PictureRecord(ItemId.Of("hgc", RecordKinds.Event, "b"), new JsonObject { ["startUtc"] = Ms(nine.AddMinutes(30)), ["endUtc"] = Ms(nine.AddHours(2)), ["allDay"] = false },
                new JsonObject { ["title"] = "Board meeting", ["location"] = "Garden office" }, Label.Of("hgc"), null),
        ], DateTimeOffset.Now);
        // Delta's own engine's records are its own, not "others".
        _picture.Apply("personal", _owners.Held, 1,
            [new PictureRecord(ItemId.Of("personal", RecordKinds.Event, "x"), new JsonObject { ["startUtc"] = Ms(nine), ["endUtc"] = Ms(nine.AddHours(1)) }, null, Label.None, null)],
            DateTimeOffset.Now);

        var others = new Others(_options, _picture, _owners);
        var events = others.Events(new DateTime(2026, 12, 15), new DateTime(2026, 12, 16));
        Assert.Equal(2, events.Count);
        var work = Assert.Single(events, e => e.Calendar == "workspace:work");
        Assert.Equal("Busy (Work)", work.Title);  // what Delta and its model know; the user's devices open its card
        Assert.Equal(SealedCards.Ref("work", ItemId.Of("work", RecordKinds.Event, 11)), work.Card);
        Assert.Equal(new DateTime(2026, 12, 15, 9, 0, 0), work.Start);
        Assert.Equal("", work.Location);
        Assert.Contains(events, e => e.Title == "Board meeting" && e.Location == "Garden office");

        var itineraries = new Itineraries(_options, null!, NullLogger<Itineraries>.Instance);
        var trip = Assert.Single(itineraries.Trips(nine, others.Bookings(nine)));
        Assert.Equal(["Work flight", "Work hotel"], trip.Bookings.Select(b => b.Title));
        Assert.All(trip.Bookings, b => Assert.Equal(BookingSource.Workspace, b.Source));
        // Each by its global id (it has no number here), so pages and trip notes can name it.
        Assert.All(trip.Bookings, b => Assert.Equal(b.Gid, b.Key));
        Assert.All(trip.Bookings, b => Assert.StartsWith("work:booking:", b.Key));
        Assert.All(trip.Bookings, b => Assert.Null(b.Card));  // none sent

        // Work writes its side of the trip's notes (a job), sent only the trip's window; shown once it has answered.
        var jobs = new WorkspaceJobs(_delta, NullLogger<WorkspaceJobs>.Instance);
        var sent = new List<(string Workspace, string Kind, JsonObject Given)>();
        jobs.Give = (ws, kind, question, given, ct) =>
        {
            sent.Add((ws, kind, given));
            return Task.FromResult(new Delta.Workspaces.WorkspaceAnswer("a two-day Work visit, a talk on day two", "work:trip1", null));
        };
        Assert.Empty(TripPlanner.WorkspaceNotes(trip, jobs));
        await jobs.Settled();
        var job = Assert.Single(sent);
        Assert.Equal(("work", "trip"), (job.Workspace, job.Kind));
        Assert.Equal(["busy"], job.Given.Select(p => p.Key));
        var notes = Assert.Single(TripPlanner.WorkspaceNotes(trip, jobs))!;
        Assert.Equal("a two-day Work visit, a talk on day two", (string?)notes["line"]);
        Assert.Equal("work:trip1", (string?)notes["card"]);
    }

    [Fact]
    public void WhatDeltaGathersClaimsWhatThePictureHoldsAndContentItMayNoLongerSeeIsDropped()
    {
        var options = new DeltaOptions { DataDirectory = _dir, You = new You { TimeZone = "America/Denver" } };
        var directory = new Directory2(new LinkedCompartment("hgc", Open: true), new LinkedCompartment("work", Open: false));
        var picture = new PictureStore(options.AsDelta(), new ModelGate(options, new Owners(options), [directory], NullLogger<ModelGate>.Instance), NullLogger<PictureStore>.Instance);
        picture.Apply("hgc", new HashSet<string> { "hgc" }, 1,
            [new PictureRecord(ItemId.Of("hgc", RecordKinds.Loop, 1), [], new JsonObject { ["what"] = "Budget" }, Label.Of("hgc"), null)], DateTimeOffset.Now);
        picture.Apply("work", new HashSet<string> { "work" }, 1, [new PictureRecord(ItemId.Of("work", RecordKinds.Loop, 1), [], null, Label.None, null)], DateTimeOffset.Now);
        options.PictureLabel = () => picture.LabelOfOthers("personal");

        var all = new Owners(options).All;
        Assert.Equal(Label.Of("personal", "hgc", "hgc:structure", "work:structure"), all);

        // HGC is switched to Sealed: its content leaves the picture, and what's gathered no longer claims it.
        directory.Set(new LinkedCompartment("hgc", Open: false), new LinkedCompartment("work", Open: false));
        Assert.Equal(Label.Of("personal", "hgc:structure", "work:structure"), new Owners(options).All);
        Assert.Null(picture.Get(ItemId.Of("hgc", RecordKinds.Loop, 1))!.Content);
    }

    [Fact]
    public void AnOpenWorkspacesBillsJoinDeltasAndASealedOnesDont()
    {
        var now = DateTimeOffset.Now;
        _picture.Apply("hgc", new HashSet<string> { "hgc" }, 1,
        [
            new PictureRecord(ItemId.Of("hgc", RecordKinds.Notice, "<bill:1@cpl.example>"),
                new JsonObject { ["kind"] = "billDue", ["received"] = now.AddDays(-2).ToString("o"), ["date"] = "2026-12-30", ["actionNeeded"] = true },
                new JsonObject { ["service"] = "CPL", ["amount"] = "$84.10", ["payee"] = "CPL", ["account"] = "hgc", ["thread"] = "t9" }, Label.Of("hgc"), null),
        ], now);
        _picture.Apply("work", new HashSet<string> { "work" }, 1,
            [new PictureRecord(ItemId.Of("work", RecordKinds.Notice, 41), new JsonObject { ["kind"] = "billDue", ["received"] = now.ToString("o") }, null, Label.None, null)],
            now);
        var notice = Assert.Single(new Others(_options, _picture, _owners).Notices(now.AddDays(-60)));
        Assert.Equal("<bill:1@cpl.example>", notice.MessageId);
        Assert.Equal(("CPL", "$84.10", (DateOnly?)new DateOnly(2026, 12, 30), true), (notice.Service, notice.Amount, notice.Date, notice.ActionNeeded));
        Assert.Equal("CPL", notice.PayeeKey == "" ? "" : notice.Payee);
    }

    [Fact]
    public void TheLoopsPageHasEveryWorkspacesLoopsByGlobalId()
    {
        var loops = new Loops(_options, NullLogger<Loops>.Instance);
        var mine = loops.Add(Loops.Mine, LoopSource.Text, "", "Pat", null, "Bring the chairs", null, DateTimeOffset.Now, "text:1")!.Value;
        var now = DateTimeOffset.Now;
        JsonObject Loop(string status, string direction = "mine", string? mergedInto = null) =>
            new() { ["status"] = status, ["direction"] = direction, ["since"] = now.ToString("o"), ["due"] = "2026-12-18", ["mergedInto"] = mergedInto };
        _picture.Apply("hgc", new HashSet<string> { "hgc" }, 1,
        [
            new PictureRecord(ItemId.Of("hgc", RecordKinds.Loop, 3), Loop("open"),
                new JsonObject { ["what"] = "Send the budget", ["person"] = "Hazel", ["sourceRef"] = Captures.SourceRef(21) }, Label.Of("hgc"), null),
            new PictureRecord(ItemId.Of("hgc", RecordKinds.Loop, 4), Loop("done"), new JsonObject { ["what"] = "Old one" }, Label.Of("hgc"), null),
            new PictureRecord(ItemId.Of("hgc", RecordKinds.Loop, 5), Loop("open", mergedInto: "hgc:loop:3"), new JsonObject { ["what"] = "Budget again" }, Label.Of("hgc"), null),
            new PictureRecord(ItemId.Of("hgc", RecordKinds.Loop, 6), Loop("open", "theirs"), new JsonObject { ["what"] = "Hazel sends minutes" }, Label.Of("hgc"), null),
        ], now);
        _picture.Apply("work", new HashSet<string> { "work" }, 1, [new PictureRecord(ItemId.Of("work", RecordKinds.Loop, 9), Loop("open"), null, Label.None, null)], now);

        var view = new LoopsView(loops, new SourceLinks(_options, null!), _owners, _picture, new PendingOn("work:loop:9"));
        var rows = view.List(Loops.Mine, includeClosed: false);
        Assert.Equal(["personal:loop:" + mine, "hgc:loop:3", "work:loop:9"], rows.Select(r => (string?)r["gid"]));
        Assert.Equal(mine, (long?)rows[0]["id"]);
        Assert.Null((long?)rows[1]["id"]);
        Assert.Equal(("Send the budget", "Hazel", false), ((string?)rows[1]["what"], (string?)rows[1]["person"], (bool?)rows[1]["sealed"] == true));
        // Where it came from (one of HGC's notes) opens there; a Sealed one's stays there.
        Assert.Equal("delta://notes/21/hgc", (string?)rows[1]["link"]);
        Assert.Null((string?)rows[2]["link"]);
        Assert.Equal(("Something in Work", true, true), ((string?)rows[2]["what"], (bool?)rows[2]["sealed"] == true, (bool?)rows[2]["pending"] == true));
        Assert.Equal(5, view.List(null, includeClosed: true).Count);
    }

    [Fact]
    public void WithoutAnEngineDeltasOwnIsDeltaAndPersonalIsAWorkspaceLikeTheOthers()
    {
        var options = new DeltaOptions { DataDirectory = _dir, Engine = false, You = new You { TimeZone = "America/Denver" } };
        var owners = new Owners(options);
        Assert.Equal(Owners.Delta, owners.Self);
        Assert.Equal(["delta"], owners.Held);
        var now = DateTimeOffset.Now;
        var picture = new PictureStore(options.AsDelta(), Gate(options, new LinkedCompartment("personal", Open: true)), NullLogger<PictureStore>.Instance);
        JsonObject Loop(LoopSource source) => new() { ["status"] = "open", ["direction"] = "mine", ["since"] = now.ToString("o"), ["source"] = source.Name() };
        string At(DateTimeOffset t) => t.ToString("O", System.Globalization.CultureInfo.InvariantCulture);
        picture.Apply("personal", new HashSet<string> { "personal" }, 1,
        [
            new PictureRecord(ItemId.Of("personal", RecordKinds.Loop, 1), Loop(LoopSource.Email), new JsonObject { ["what"] = "Send Pat the photos", ["person"] = "Pat" }, Label.Of("personal"), null),
            new PictureRecord(ItemId.Of("personal", RecordKinds.Loop, 2), Loop(PersonReminders.Source), new JsonObject { ["what"] = "Ask about the move", ["person"] = "Sam" }, Label.Of("personal"), null),
            new PictureRecord(ItemId.Of("personal", RecordKinds.Booking, 3), new JsonObject { ["kind"] = "appointment", ["status"] = "confirmed",
                ["start"] = now.AddHours(3).ToString("yyyy-MM-ddTHH:mm"), ["startsAt"] = At(now.AddHours(3)), ["endsAt"] = At(now.AddHours(4)), ["source"] = "text" },
                new JsonObject { ["title"] = "Dentist", ["address"] = "12 Main St" }, Label.Of("personal"), null),
        ], now);
        var loops = new Loops(options, NullLogger<Loops>.Instance);
        IOtherLoops view = new LoopsView(loops, new SourceLinks(options, null!), owners, picture, new PendingOn());
        // What's read across your day (the brief, reflection, errands) has Personal's loops, by their global ids.
        var everywhere = loops.Everywhere(view, Loops.Mine);
        Assert.Equal(["Send Pat the photos", "Ask about the move"], everywhere.Select(l => l.What));
        Assert.All(everywhere, l => Assert.Equal(0, l.Id));
        // And its schedule: Delta has no bookings of its own.
        var itineraries = new Itineraries(options, null!, NullLogger<Itineraries>.Instance, new Others(options, picture, owners));
        var dentist = Assert.Single(itineraries.Schedule(now, now.AddDays(1)));
        Assert.Equal(("Dentist", "personal:booking:3"), (dentist.Title, dentist.Key));
        Assert.Single(itineraries.Everywhere(now));

        // What Personal noted about someone and waits on: on Delta's people page, kept by a command on their record.
        picture.Apply("personal", new HashSet<string> { "personal" }, 2,
        [
            new PictureRecord(ItemId.Of("personal", RecordKinds.Person, "c2"), new JsonObject { ["tokens"] = new JsonArray(), ["source"] = "contacts", ["me"] = false, ["pending"] = 1 },
                new JsonObject
                {
                    ["name"] = "Sam Doe", ["relation"] = "brother",
                    ["pending"] = new JsonArray(new JsonObject { ["id"] = 7, ["kind"] = "fact", ["text"] = "Sam runs marathons", ["created"] = now.ToString("o") }),
                }, Label.Of("personal"), null),
        ], now);
        var note = Assert.Single(new PeopleIndex(picture, options.AsDelta()).PendingNotes());
        Assert.Equal(("Sam Doe", 7L, "personal:person:c2", "personal"), ((string?)note["person"], (long?)note["id"], (string?)note["gid"], (string?)note["workspace"]));
    }

    [Fact]
    public void EmailsWaitingOnYourReplyComeFromEveryOpenWorkspaceAndOpenInItsGmail()
    {
        var options = new DeltaOptions { DataDirectory = _dir, Engine = false, You = new You { TimeZone = "America/Denver" } };
        var owners = new Owners(options);
        var picture = new PictureStore(options.AsDelta(), Gate(options, new LinkedCompartment("personal", Open: true), new LinkedCompartment("work", Open: false)),
            NullLogger<PictureStore>.Instance);
        var now = DateTimeOffset.Now;
        JsonObject Message(string token, bool needsReply = true, bool replied = false) => new()
        {
            ["channel"] = "email", ["way"] = "received", ["at"] = now.AddHours(-5).ToString("o"), ["message"] = token,
            ["needsReply"] = needsReply, ["replied"] = replied, ["bulk"] = false,
        };
        JsonObject Mail(string subject) => new()
        {
            ["account"] = "home", ["fromName"] = "Pat", ["from"] = "pat@example.org", ["person"] = "Pat", ["subject"] = subject,
            ["thread"] = "1234567", ["messageId"] = $"<{subject}@example.org>", ["gmail"] = "me@gmail.com",
        };
        JsonObject Loop(string token, string status) => new() { ["status"] = status, ["direction"] = "mine", ["since"] = now.ToString("o"), ["message"] = token };
        picture.Apply("personal", new HashSet<string> { "personal" }, 1,
        [
            new PictureRecord(ItemId.Of("personal", RecordKinds.Message, "a"), Message("t-a"), Mail("Dinner Friday?"), Label.Of("personal"), null),
            new PictureRecord(ItemId.Of("personal", RecordKinds.Message, "b"), Message("t-b"), Mail("Settled"), Label.Of("personal"), null),
            new PictureRecord(ItemId.Of("personal", RecordKinds.Message, "c"), Message("t-c", replied: true), Mail("Answered"), Label.Of("personal"), null),
            new PictureRecord(ItemId.Of("personal", RecordKinds.Message, "d"), Message("t-d", needsReply: false), Mail("FYI"), Label.Of("personal"), null),
            new PictureRecord(ItemId.Of("personal", RecordKinds.Loop, 1), Loop("t-a", "open"), new JsonObject { ["what"] = "Answer Pat" }, Label.Of("personal"), null),
            new PictureRecord(ItemId.Of("personal", RecordKinds.Loop, 2), Loop("t-b", "done"), new JsonObject { ["what"] = "Settled" }, Label.Of("personal"), null),
        ], now);
        // A Sealed workspace's stay there: its own engine raises what needs you.
        picture.Apply("work", new HashSet<string> { "work" }, 1,
            [new PictureRecord(ItemId.Of("work", RecordKinds.Message, 42), Message("t-w"), null, Label.None, null)], now);

        var others = new Others(options, picture, owners);
        var (email, gid, loop) = Assert.Single(others.NeedingReply(7));
        Assert.Equal(("Dinner Friday?", "Pat", "personal:message:a", "personal:loop:1"), (email.Subject, email.Person, gid.ToString(), loop?.ToString()));
        // Delta has no mail account of its own: the workspace's mailbox opens it.
        Assert.Equal($"https://mail.google.com/mail/u/me%40gmail.com/#all/{1234567:x}", new SourceLinks(options, null!, others).For(email));
        Assert.Empty(others.NeedingReply(0));
    }

    [Fact]
    public void ThePackagesPageHasEveryWorkspacesPackagesAndASealedOneIsOnlyItsStatus()
    {
        var packages = new Packages(_options, null!, null!, NullLogger<Packages>.Instance);
        var now = DateTimeOffset.Now;
        var mine = packages.Upsert(new PackageUpdate("9400100000000000000001", PackageCarrier.Usps, "Chewy", "dog food", "", PackageStatus.InTransit,
            DateOnly.FromDateTime(now.Date).AddDays(2), "", false, null, false, ""), now, PackageSource.Email, null);
        JsonObject Package(string status, string state = "active", string? pickupBy = null) => new()
        {
            ["status"] = status, ["state"] = state, ["updated"] = now.ToString("o"), ["pickupBy"] = pickupBy, ["expected"] = now.ToString("yyyy-MM-dd"),
        };
        _picture.Apply("hgc", new HashSet<string> { "hgc" }, 1,
        [
            new PictureRecord(ItemId.Of("hgc", RecordKinds.Package, 3), Package("held", pickupBy: now.AddDays(5).ToString("yyyy-MM-dd")),
                new JsonObject { ["store"] = "Uline", ["items"] = "boxes", ["carrier"] = "usps", ["tracking"] = "1Z" }, Label.Of("hgc"), null),
            new PictureRecord(ItemId.Of("hgc", RecordKinds.Package, 4), Package("inTransit", "hidden"), new JsonObject { ["store"] = "Hidden" }, Label.Of("hgc"), null),
        ], now);
        _picture.Apply("work", new HashSet<string> { "work" }, 1, [new PictureRecord(ItemId.Of("work", RecordKinds.Package, 9), Package("out_for_delivery"), null, Label.None, null)], now);  // an engine from before camelCase

        var view = new PackagesView(_options, packages, _owners, new Others(_options, _picture, _owners), new PendingOn("hgc:package:3"));
        var shown = view.Current(now);
        // Waiting at the post office first, then arriving today, then on the way; the hidden one isn't there.
        Assert.Equal(["hgc:package:3", "work:package:9", "personal:package:" + mine], shown.Select(x => x.Gid.ToString()));
        var today = DateOnly.FromDateTime(now.Date);
        var hgc = view.Card(shown[0], today);
        Assert.Equal(("Uline", "hgc:package:3", "hgc", true), ((string?)hgc["title"], (string?)hgc["key"], (string?)hgc["workspace"], (bool?)hgc["pending"] == true));
        Assert.Null((long?)hgc["id"]);
        var work = view.Card(shown[1], today);
        Assert.Equal(("Work", "", true), ((string?)work["title"], (string?)work["subtitle"], (bool?)work["sealed"] == true));
        var own = view.Card(shown[2], today);
        Assert.Equal((mine, mine.ToString(System.Globalization.CultureInfo.InvariantCulture)), ((long?)own["id"], (string?)own["key"]));
        Assert.Equal("Uline", view.Other(ItemId.Of("hgc", RecordKinds.Package, 3))?.Package.Store);
    }

    [Fact]
    public void TheEveningReviewHasEveryWorkspacesItemsAndItsButtonsReachTheOwner()
    {
        var now = DateTimeOffset.Now;
        var today = DateTime.Today;
        JsonObject Loop(DateTime due) => new() { ["status"] = "open", ["direction"] = "mine", ["since"] = now.AddDays(-3).ToString("o"), ["due"] = due.ToString("yyyy-MM-dd") };
        _picture.Apply("hgc", new HashSet<string> { "hgc" }, 1,
        [
            new PictureRecord(ItemId.Of("hgc", RecordKinds.Loop, 3), Loop(today.AddDays(-1)), new JsonObject { ["what"] = "Send the budget", ["person"] = "Hazel" }, Label.Of("hgc"), null),
            new PictureRecord(ItemId.Of("hgc", RecordKinds.Insight, 7), new JsonObject { ["kind"] = "money", ["severity"] = "urgent", ["status"] = "active" },
                new JsonObject { ["title"] = "Renew the permit", ["detail"] = "It lapses Friday" }, Label.Of("hgc"), null),
            new PictureRecord(ItemId.Of("hgc", RecordKinds.Insight, 8), new JsonObject { ["kind"] = "notify", ["status"] = "active" },
                new JsonObject { ["title"] = "A notification candidate" }, Label.Of("hgc"), null),
        ], now);
        _picture.Apply("work", new HashSet<string> { "work" }, 1, [new PictureRecord(ItemId.Of("work", RecordKinds.Loop, 9), Loop(today), null, Label.None, null)], now);

        // Delta after the move: it holds only Personal; HGC and Work are workspaces.
        var owners = new Owners(new DeltaOptions { DataDirectory = _dir, You = new You { TimeZone = _options.You.TimeZone } });
        var loops = new Loops(_options, NullLogger<Loops>.Instance);
        var feedback = new Feedback(_options, NullLogger<Feedback>.Instance);
        var later = new Later(_options);
        var sent = new Sent();
        var others = new Others(_options, _picture, owners);
        var triage = new Triage(loops, new Insights(_options, feedback), new Corrections(_options, loops, null!, feedback, NullLogger<Corrections>.Instance),
            feedback, new SourceLinks(_options, null!), later, owners, new LoopsView(loops, new SourceLinks(_options, null!), owners, _picture, new PendingOn()), others, sent);

        var review = triage.Review(today);
        Assert.Equal(["hgc:loop:3", "work:loop:9", "hgc:insight:7"], review.Select(r => r.Subject));
        Assert.Equal(("Send the budget", "For Hazel", null), (review[0].Title, review[0].Detail, review[0].Link));
        Assert.Equal("Something in Work", review[1].Title);
        Assert.All(review, r => Assert.All(r.Actions, a => Assert.Equal(r.Subject, a.Subject)));

        Assert.True(triage.Act("hgc:loop:3", Triage.Done, null, null, "web"));
        Assert.Equal(("hgc:loop:3", "status", "done"), (sent.All[0].Target, sent.All[0].Verb, (string?)sent.All[0].Args["status"]));
        Assert.True(triage.Act("hgc:insight:7", Triage.NotAThing, null, null, "web"));
        Assert.Equal(["notUseful", "dismiss"], sent.All.Skip(1).Select(c => (string?)c.Args["action"]));

        // Later…: the workspace snoozes it; Delta brings it back then, with its buttons.
        Assert.True(triage.Act("work:loop:9", Triage.LaterAction, "2026-12-20 18:00", null, "web"));
        Assert.Equal(("later", "2026-12-20T18:00"), (sent.All[^1].Verb, (string?)sent.All[^1].Args["until"]));
        Assert.Contains(later.Due(new DateTime(2026, 12, 20, 18, 1, 0)), d => d.Subject == "work:loop:9");
        Assert.NotNull(triage.ActionsFor("work:loop:9"));
        Assert.Null(triage.ActionsFor("hgc:insight:8"));
    }

    private sealed class Sent : IItemCommands
    {
        public List<ItemCommand> All { get; } = [];

        public (CommandResult Result, bool Queued) Send(ItemCommand command)
        {
            All.Add(command);
            return (CommandResult.Done, true);
        }

        /// <summary>As Delta's queue: a command id it has had before.</summary>
        public bool Has(string commandId) => All.Any(c => c.Id == commandId);
    }

    [Fact]
    public void DeltaNoticedAndDeltasClosuresComeFromEveryWorkspace()
    {
        var now = DateTimeOffset.Now;
        var feedback = new Feedback(_options, NullLogger<Feedback>.Instance);
        var insights = new Insights(_options, feedback);
        insights.Report([InsightKind.PackagePickup], [new Insight("mine:1", InsightKind.PackagePickup, InsightSeverity.Fyi, "A package is waiting", "At the post office")]);
        JsonObject Noticed(string severity, string status = "active", string? snoozed = null) =>
            new() { ["kind"] = "money", ["severity"] = severity, ["status"] = status, ["created"] = now.ToString("o"), ["snoozed"] = snoozed };
        JsonObject Closed(bool reviewed) => new()
        {
            ["status"] = "notMine", ["closedBy"] = "delta", ["reviewed"] = reviewed, ["closeReason"] = "someoneElse", ["direction"] = "mine",
            ["since"] = now.AddDays(-2).ToString("o"), ["resolved"] = now.AddHours(-1).ToString("o"),
        };
        _picture.Apply("hgc", new HashSet<string> { "hgc" }, 1,
        [
            new PictureRecord(ItemId.Of("hgc", RecordKinds.Insight, 7), Noticed("urgent"), new JsonObject { ["title"] = "Renew the permit" }, Label.Of("hgc"), null),
            new PictureRecord(ItemId.Of("hgc", RecordKinds.Insight, 8), Noticed("urgent", snoozed: "2099-01-01"), new JsonObject { ["title"] = "Snoozed" }, Label.Of("hgc"), null),
            new PictureRecord(ItemId.Of("hgc", RecordKinds.Insight, 9), Noticed("soon", "dismissed"), new JsonObject { ["title"] = "Dismissed" }, Label.Of("hgc"), null),
            new PictureRecord(ItemId.Of("hgc", RecordKinds.Loop, 3), Closed(false), new JsonObject { ["what"] = "Order the chairs", ["closeNote"] = "Hazel said she'd do it" }, Label.Of("hgc"), null),
            new PictureRecord(ItemId.Of("hgc", RecordKinds.Loop, 4), Closed(true), new JsonObject { ["what"] = "Looked at already" }, Label.Of("hgc"), null),
        ], now);
        _picture.Apply("work", new HashSet<string> { "work" }, 1,
            [new PictureRecord(ItemId.Of("work", RecordKinds.Insight, 1), Noticed("urgent"), null, Label.None, null)], now);

        // Ranked together: HGC's urgent one before Delta's FYI; a Sealed workspace's, a snoozed and a dismissed one aren't there.
        var owners = new Owners(new DeltaOptions { DataDirectory = _dir, You = new You { TimeZone = _options.You.TimeZone } });
        var others = new Others(_options, _picture, owners);
        var view = new InsightsView(_options, insights, others, owners, new PendingOn("hgc:insight:7"));
        var noticed = view.Active();
        Assert.Equal(["hgc:insight:7", "personal:insight:" + insights.Active().Single().Id], noticed.Select(x => x.Gid.ToString()));
        var row = view.Row(noticed[0], _ => true);
        Assert.Equal(("Renew the permit", "hgc", true, false), ((string?)row["title"], (string?)row["workspace"], (bool?)row["pending"] == true, (bool?)row["correctable"] == true));
        Assert.Null((long?)row["id"]);

        var loops = new Loops(_options, NullLogger<Loops>.Instance);
        var closures = new LoopsView(loops, new SourceLinks(_options, null!), owners, _picture, new PendingOn()).DeltaClosures();
        var closure = Assert.Single(closures);
        Assert.Equal(("hgc:loop:3", "Order the chairs", "someoneElse", "Hazel said she'd do it"),
            ((string?)closure["gid"], (string?)closure["what"], (string?)closure["reason"], (string?)closure["note"]));
    }

    [Fact]
    public void WhatDeltaNoticedIsRankedWithEveryWorkspacesReactionsAndTalkedAboutByGlobalId()
    {
        var now = DateTimeOffset.Now;
        var insights = new Insights(_options, new Feedback(_options, NullLogger<Feedback>.Instance));
        insights.Report([InsightKind.PackagePickup], [new Insight("mine:1", InsightKind.PackagePickup, InsightSeverity.Urgent, "A package is waiting", "At the post office")]);
        _picture.Apply("hgc", new HashSet<string> { "hgc" }, 1,
        [
            new PictureRecord(ItemId.Of("hgc", RecordKinds.Insight, 7),
                new JsonObject { ["kind"] = "money", ["severity"] = "soon", ["status"] = "active", ["created"] = now.ToString("o") },
                new JsonObject { ["title"] = "Renew the permit", ["detail"] = "It lapses in March" }, Label.Of("hgc"), null),
            // HGC's say on pickups: four rated, none useful.
            new PictureRecord(ItemId.Of("hgc", RecordKinds.Insight, InsightProjector.ScoresLocal),
                new JsonObject { ["kind"] = "scores", ["counts"] = new JsonObject { ["packagePickup"] = new JsonArray(0, 4) } }, null, Label.None, null),
        ], now);
        var owners = new Owners(new DeltaOptions { DataDirectory = _dir, You = new You { TimeZone = _options.You.TimeZone } });
        var others = new Others(_options, _picture, owners);
        var view = new InsightsView(_options, insights, others, owners, new PendingOn());
        Assert.Equal(["personal:insight:" + insights.Active().Single().Id, "hgc:insight:7"], view.Active().Select(x => x.Gid.ToString()));  // the scores aren't a notice
        Assert.True(Insights.Demoted(view.Scores()[InsightKind.PackagePickup]));
        Assert.Equal(0, insights.KindScores()[InsightKind.PackagePickup].Rated);  // Delta's own engine alone hasn't heard

        // The brief leaves out what the user keeps saying isn't useful, anywhere, and keeps the rest by global id.
        var used = new List<string>();
        var brief = Watchtower.ForBrief([.. view.Active().Select(x => (x.Insight, x.Gid.ToString()))], view.Scores(), DateOnly.FromDateTime(now.Date), used: used);
        Assert.Equal(["hgc:insight:7"], used);
        Assert.Contains("Renew the permit", brief);
        Assert.DoesNotContain("A package is waiting", brief);

        // Its chat is Delta's, by its global id; Delta's own keep the chat they had by number.
        var gid = ItemId.Of("hgc", RecordKinds.Insight, 7);
        var thread = NoticeTalk.Thread(gid, view, insights, null!, owners.Self)!;
        Assert.Equal("notice:hgc:insight:7", thread.Key);
        Assert.Contains("Renew the permit", thread.About);
        Assert.Contains("hgc:insight:7", thread.About);
        Assert.NotNull(NoticeTalk.Card(gid, view, insights, null!, DateOnly.FromDateTime(now.Date), owners.Self));
        Assert.Null(NoticeTalk.Thread(ItemId.Of("hgc", RecordKinds.Insight, 99), view, insights, null!, owners.Self));
        var mine = insights.Active().Single().Id;
        Assert.Equal(NoticeTalk.Key(mine), NoticeTalk.Key(ItemId.Of(owners.Self, RecordKinds.Insight, mine), owners.Self));
        Assert.Null(view.Get(ItemId.Of("hgc", RecordKinds.Insight, InsightProjector.ScoresLocal)));
    }

    [Fact]
    public void PeopleKnownOnlyByStyleAreListedAndTheWorkspaceWithSomethingWaitingComesFirst()
    {
        void Person(string workspace, string id, string name, string source, JsonObject structure, JsonObject? content = null)
        {
            var (s, c) = ((JsonObject)structure.DeepClone(), content ?? []);
            (s["tokens"], s["source"], s["me"], c["name"]) = (new JsonArray("t-" + name), source, false, name);
            _records.Add((workspace, new PictureRecord(ItemId.Of(workspace, RecordKinds.Person, id), s, c, Label.Of(workspace), null)));
        }
        Person("hgc", "1", "Paige Ellis", "contacts", new JsonObject { ["facts"] = 2 });
        Person("personal", "1", "Paige Ellis", "contacts", new JsonObject { ["facts"] = 1 }, new JsonObject { ["relationsWaiting"] = 1 });
        Person("personal", "2", "Milo Ellis", "contacts", new JsonObject { ["style"] = 1 });
        Person("personal", "3", "Ray Mercer", "contacts", new JsonObject { ["facts"] = 0, ["style"] = 0 });
        Person("personal", "4", "Robin", "notes", new JsonObject { ["relations"] = 1 });
        foreach (var w in _records.GroupBy(r => r.Workspace))
        {
            _picture.Apply(w.Key, new HashSet<string> { w.Key }, 1, [.. w.Select(r => r.Record)], DateTimeOffset.Now);
        }
        var index = new PeopleIndex(_picture, _delta);
        var learned = index.Learned();
        Assert.Equal(["Milo Ellis", "Paige Ellis", "Robin"], learned.Select(p => p.Person).Order());
        var paige = learned.Single(p => p.Person == "Paige Ellis");
        Assert.Equal((3, 1), (paige.Facts, paige.Pending));
        Assert.Equal(["personal", "hgc"], paige.Workspaces);
        // "Robin", only named in a relation, is nobody's card in the other workspaces' directory.
        Assert.DoesNotContain(PeopleCards.For(index.Everyone(), "delta", "Jordan"), c => c.Name == "Robin");
    }

    private readonly List<(string Workspace, PictureRecord Record)> _records = [];

    [Fact]
    public void AWorkspaceGetsTheDirectoryAsFarAsItMayReceiveItAndNeverPublishesItBack()
    {
        var now = DateTimeOffset.Now;
        JsonObject Person(bool me = false) => new() { ["tokens"] = new JsonArray(), ["source"] = "contacts", ["me"] = me };
        _picture.Apply("personal", new HashSet<string> { "personal" }, 1,
        [
            new PictureRecord(ItemId.Of("personal", RecordKinds.Person, "c1"), Person(),
                new JsonObject { ["name"] = "Hazel Ellis", ["emails"] = new JsonArray("hazel@example.com"), ["phones"] = new JsonArray("+1 555 010 0101"), ["birthday"] = "03-14" },
                Label.Of("personal"), null),
            new PictureRecord(ItemId.Of("personal", RecordKinds.Person, "me"), Person(me: true), new JsonObject { ["name"] = "Jordan", ["emails"] = new JsonArray("jordan@example.com") }, Label.Of("personal"), null),
        ], now);
        _picture.Apply("hgc", new HashSet<string> { "hgc" }, 1,
            [new PictureRecord(ItemId.Of("hgc", RecordKinds.Person, "c9"), Person(), new JsonObject { ["name"] = "Coach Ray" }, Label.Of("hgc"), null)], now);

        var context = new WorkspaceContext(new PeopleIndex(_picture, _delta));
        var open = context.For("hgc", new Delta.Workspaces.WorkspaceSettings { Out = "full" });
        var directory = Assert.IsType<JsonArray>(open["directory"]);
        Assert.Equal(["Hazel Ellis", "Jordan"], directory.Select(d => (string?)d!["name"]).Order());  // not HGC's own
        // Work (structure out, the default "in"): nothing of who's who, unless the user lets it in.
        Assert.Null(context.For("work", new Delta.Workspaces.WorkspaceSettings { Out = "structure" })["directory"]);
        Assert.NotNull(context.For("work", new Delta.Workspaces.WorkspaceSettings { Out = "structure", In = ["directory"] })["directory"]);
        Assert.Equal((string?)open["version"], (string?)context.For("hgc", new Delta.Workspaces.WorkspaceSettings { Out = "full" })["version"]);

        // In the workspace: looked up like its own contacts; its own card wins; never published as its people.
        var options = new DeltaOptions { DataDirectory = System.IO.Path.Combine(_dir, "hgc"), You = new You { TimeZone = _options.You.TimeZone } };
        System.IO.Directory.CreateDirectory(options.DataDirectory);
        var contacts = new Contacts(options, NullLogger<Contacts>.Instance);
        contacts.Upload([new UploadedContact("own1", "Hazel E.", null, null, null, ["hazel@example.com"], null, null, null, null, false)]);
        new Delta.Workspaces.Spoke.ContextSink(new Delta.Workspaces.Spoke.ReceivedContext(options.DataDirectory, _options.You.TimeZone), contacts).Apply(open, new Delta.Workspaces.WorkspaceSettings { Out = "full" });
        Assert.Equal(["Hazel E.", "Jordan"], contacts.AllCards().Select(c => c.Name));
        Assert.True(contacts.AllCards().Single(c => c.Name == "Jordan").IsMe);
        Assert.Equal(["Hazel E."], contacts.OwnCards().Select(c => c.Name));
        // Settings that don't let the directory in: it's dropped, whatever Delta sent.
        new Delta.Workspaces.Spoke.ContextSink(new Delta.Workspaces.Spoke.ReceivedContext(options.DataDirectory, _options.You.TimeZone), contacts).Apply(open, new Delta.Workspaces.WorkspaceSettings { Out = "structure" });
        Assert.Equal(["Hazel E."], contacts.AllCards().Select(c => c.Name));
    }

    [Fact]
    public void OnePersonAcrossEveryWorkspaceJoinedByAddressesNeverByANameAlone()
    {
        var now = DateTimeOffset.Now;
        JsonObject Person(int facts = 0, params string[] tokens) =>
            new() { ["tokens"] = new JsonArray([.. tokens.Select(t => (JsonNode)t)]), ["source"] = "contacts", ["me"] = false, ["facts"] = facts, ["now"] = 0 };
        JsonObject Named(string name, string? email = null) => new()
        {
            ["name"] = name, ["nicknames"] = new JsonArray(), ["emails"] = email is null ? new JsonArray() : new JsonArray(email), ["phones"] = new JsonArray(),
        };
        _picture.Apply("personal", new HashSet<string> { "personal" }, 1,
        [
            new PictureRecord(ItemId.Of("personal", RecordKinds.Person, "c1"), Person(0, "tokAAAAAAAAAAAAAAAAAAA"), Named("Hazel Ellis", "Hazel@Example.com"), Label.Of("personal"), null),
            new PictureRecord(ItemId.Of("personal", RecordKinds.Person, "c2"), Person(), Named("Sam Lee", "sam@example.com"), Label.Of("personal"), null),
            new PictureRecord(ItemId.Of("personal", RecordKinds.Person, "c3"), Person(), Named("Pat Kim"), Label.Of("personal"), null),
        ], now);
        var choir = Named("Hazel Ellis", "hazel@example.com");
        choir["facts"] = new JsonArray(new JsonObject { ["topic"] = "other", ["text"] = "Leads the choir" });
        _picture.Apply("hgc", new HashSet<string> { "hgc" }, 1,
        [
            new PictureRecord(ItemId.Of("hgc", RecordKinds.Person, "f1"), Person(1), choir, Label.Of("hgc"), null),  // the same address, in plain
            new PictureRecord(ItemId.Of("hgc", RecordKinds.Person, "f2"), Person(), Named("Sam L."), Label.Of("hgc"), null),  // only a name like it
            new PictureRecord(ItemId.Of("hgc", RecordKinds.Person, "f3"), Person(), Named("Pat Kim"), Label.Of("hgc"), null),
        ], now);
        // Work is Sealed: no names, only tokens (the same key as Delta's engine here, as once B4 shares it) and counts.
        _picture.Apply("work", new HashSet<string> { "work" }, 1,
        [
            new PictureRecord(ItemId.Of("work", RecordKinds.Person, 31), Person(2, "tokAAAAAAAAAAAAAAAAAAA"), null, Label.None, SealedCards.Ref("work", ItemId.Of("work", RecordKinds.Person, 31))),
            new PictureRecord(ItemId.Of("work", RecordKinds.Message, 32), new JsonObject { ["channel"] = "email", ["from"] = "tokAAAAAAAAAAAAAAAAAAA", ["at"] = now.AddDays(-1).ToString("o") }, null, Label.None, SealedCards.Ref("work", ItemId.Of("work", RecordKinds.Message, 32))),
            new PictureRecord(ItemId.Of("work", RecordKinds.Message, 33), new JsonObject { ["channel"] = "email", ["from"] = "tokAAAAAAAAAAAAAAAAAAA", ["at"] = now.AddDays(-200).ToString("o") }, null, Label.None, SealedCards.Ref("work", ItemId.Of("work", RecordKinds.Message, 33))),
        ], now);

        var index = new PeopleIndex(_picture, _delta);
        var hazel = Assert.Single(index.Everyone(), p => p.Name == "Hazel Ellis");
        Assert.Equal(["hgc", "personal", "work"], hazel.Workspaces);
        Assert.Equal(hazel.Id, index.Of("work:person:31")!.Id);
        Assert.Equal(hazel.Id, new PeopleIndex(_picture, _delta).Named("Hazel Ellis")!.Id);  // ids are kept

        // The same names with nothing in common are only offered: Pat Kim and Pat Kim, Sam Lee and Sam L.
        var offered = index.Suggestions();
        Assert.Equal(["Pat Kim/Pat Kim", "Sam L./Sam Lee"], offered.Select(m => string.Join('/', new[] { m.NameA, m.NameB }.Order())).Order());
        var sam = offered.Single(m => m.NameA.StartsWith("Sam"));
        string[] samIds = [index.Of("personal:person:c2")!.Id, index.Of("hgc:person:f2")!.Id];
        Assert.True(index.Decide(sam.A, sam.B, same: true));
        var pat = offered.Single(m => m.NameA.StartsWith("Pat"));
        Assert.True(index.Decide(pat.A, pat.B, same: false));
        Assert.Empty(index.Suggestions());
        Assert.Contains(index.Of("hgc:person:f2")!.Id, samIds);  // joined under the id one of them had
        Assert.Equal(index.Of("hgc:person:f2")!.Id, index.Of("personal:person:c2")!.Id);
        Assert.NotEqual(index.Of("personal:person:c3")!.Id, index.Of("hgc:person:f3")!.Id);

        // The profile put together: HGC's facts in plain, Work's only as counts (its notes go to the devices) and how often they write there.
        var elsewhere = index.Elsewhere("Hazel Ellis");
        var hgc = Assert.Single(elsewhere, w => w.Workspace == "hgc");
        Assert.Equal(["Leads the choir"], hgc.Known);
        var work = Assert.Single(elsewhere, w => w.Workspace == "work");
        Assert.True(work.Sealed);
        Assert.Equal((2, 1), (work.Facts, work.Emails));  // the email from 200 days ago doesn't count
        Assert.Equal(SealedCards.Ref("work", ItemId.Of("work", RecordKinds.Person, 31)), work.Card);  // what it keeps, for the devices
        Assert.Null(hgc.Card);
        // Personal is a workspace like the others: only Delta's own records ("delta") are left out, as Delta has those itself.
        Assert.Contains(elsewhere, w => w.Workspace == "personal");
        Assert.DoesNotContain(elsewhere, w => w.Workspace == "delta");

        // The directory: one card per person, put together from the other workspaces.
        var directory = new WorkspaceContext(index).Directory("work");
        var card = Assert.Single(directory, d => (string?)d!["name"] == "Hazel Ellis")!;
        Assert.Equal(hazel.Id, (string?)card["id"]);
        Assert.Single(card["emails"]!.AsArray());  // the same address, however it was written
        Assert.Single(directory, d => (string?)d!["name"] is "Sam Lee" or "Sam L.");
    }

    [Fact]
    public void DeltaKnowsTheOtherWorkspacesPeopleTheirBirthdaysAndTheirNeeds()
    {
        var now = DateTimeOffset.Now;
        var birthday = now.Date.AddDays(3);
        var content = new JsonObject
        {
            ["name"] = "Coach Ray", ["nicknames"] = new JsonArray(), ["emails"] = new JsonArray("ray@hgc.example"), ["phones"] = new JsonArray(),
            ["birthday"] = $"{birthday.Month:00}-{birthday.Day:00}",
            ["needs"] = new JsonArray(new JsonObject
            {
                ["id"] = 7, ["need"] = "the bulletin", ["times"] = 5, ["last"] = now.AddDays(-20).ToString("o"), ["before"] = "Council Meeting", ["leadDays"] = 2,
            }),
        };
        _picture.Apply("hgc", new HashSet<string> { "hgc" }, 1,
            [new PictureRecord(ItemId.Of("hgc", RecordKinds.Person, "f1"), new JsonObject { ["tokens"] = new JsonArray(), ["source"] = "contacts", ["me"] = false }, content, Label.Of("hgc"), null)],
            now);

        var (workspace, need) = Assert.Single(new Others(_options, _picture, _owners).Needs());
        Assert.Equal(("hgc", "Coach Ray", "the bulletin", "Council Meeting", 2), (workspace, need.Person, need.Need, need.Before, need.LeadDays));

        // Delta's own contacts take the directory: lookups and lists know Coach Ray; checks that raise a birthday don't (HGC does).
        var contacts = new Contacts(_options, NullLogger<Contacts>.Instance);
        var own = new OwnDirectory(new PeopleIndex(_picture, _delta), contacts, _owners, NullLogger<OwnDirectory>.Instance);
        Assert.True(own.Refresh());
        Assert.False(own.Refresh());  // unchanged: not taken again
        Assert.Equal("Coach Ray", contacts.Resolve("Coach Ray")?.Name);
        Assert.Contains(contacts.UpcomingBirthdays(now.Date, 10), b => b.Person.Name == "Coach Ray");
        Assert.DoesNotContain(contacts.UpcomingBirthdays(now.Date, 10, ownOnly: true), b => b.Person.Name == "Coach Ray");
        Assert.Equal(0, contacts.Count);
    }

    [Fact]
    public void DeltasPatternsAreFoundInEveryWorkspacesActivity()
    {
        var now = DateTimeOffset.Now;
        JsonObject At(DateTimeOffset at) => new() { ["stream"] = "action", ["kind"] = "addTodo", ["at"] = at.ToString("o") };
        // HGC (Open): "milk" goes on its list every 9 days. Work (Sealed): only that something happened, and when.
        _picture.Apply("hgc", new HashSet<string> { "hgc" }, 1, [.. Enumerable.Range(0, 6).Select(i => new PictureRecord(
            ItemId.Of("hgc", RecordKinds.Activity, i), At(now.AddDays(-50 + i * 9)), new JsonObject { ["entity"] = "milk", ["ref"] = $"m{i}", ["label"] = "" },
            Label.Of("hgc"), null))], now);
        _picture.Apply("work", new HashSet<string> { "work" }, 1,
            [new PictureRecord(ItemId.Of("work", RecordKinds.Activity, 1), At(now.AddDays(-2)), null, Label.None, SealedCards.Ref("work", ItemId.Of("work", RecordKinds.Activity, 1)))], now);

        var others = new Others(_options, _picture, _owners);
        var activity = others.Activity(now.AddDays(-180));
        Assert.Equal(6, activity.Count(a => a.Entity == "milk"));
        var sealedOne = Assert.Single(activity, a => a.Entity == "Work");  // what it was about stays in Work
        Assert.Equal("work:activity:1", sealedOne.Ref);

        var patterns = new Patterns(_options, new Activity(_options), others).Recompute();
        Assert.Contains(patterns, p => p.Entity == "milk" && p.Text.Contains("every 9 days"));
    }

    [Fact]
    public async Task AWorkspaceTakesOnlyWhatItsSettingsLetInAndClaimsItsLabels()
    {
        var thread = new ThreadStore(_options);
        thread.AddProfileFact("Jordan is a night owl.");
        var suggestions = new Suggestions(_options, thread, new Feedback(_options, NullLogger<Feedback>.Instance), new Tuning(_options), new Routines(_options));
        suggestions.AddLesson("Keep replies short.");
        var context = new WorkspaceContext(new PeopleIndex(_picture, _delta), suggestions, thread);

        // Work by default: How I work, and busy times (no calendar here); never About you or the directory.
        var work = new Delta.Workspaces.WorkspaceSettings { Out = "structure" };
        var sent = await context.ForAsync("work", work, CancellationToken.None);
        Assert.Equal(["Keep replies short."], sent["howIWork"]!.AsArray().Select(n => (string?)n));
        Assert.Null(sent["aboutYou"]);
        Assert.Null(sent["directory"]);

        // In the workspace: what Delta sent beyond its settings is dropped there too.
        var folder = System.IO.Path.Combine(_dir, "work");
        System.IO.Directory.CreateDirectory(folder);
        var received = new Delta.Workspaces.Spoke.ReceivedContext(folder, _options.You.TimeZone);
        var start = DateTimeOffset.Now.AddDays(1);
        var everything = new JsonObject
        {
            ["howIWork"] = new JsonArray("Keep replies short."),
            ["aboutYou"] = new JsonArray("Jordan is a night owl."),
            ["busy"] = new JsonArray(new JsonObject { ["start"] = start.ToString("o"), ["end"] = start.AddHours(1).ToString("o"), ["allDay"] = false, ["title"] = "Dentist" }),
        };
        received.Take(everything, work);
        Assert.Equal(["Keep replies short."], received.Lessons);
        Assert.Empty(received.About);
        var busy = Assert.Single(received.Events(DateTime.Now, DateTime.Now.AddDays(2)));
        Assert.Equal("Busy", busy.Title);  // no titles unless it may receive them
        Assert.Equal(Label.Of("delta:busy", "delta:lessons"), received.Label);
        Assert.Equal(["delta:name", "delta:asked", "delta:busy", "delta:lessons", "delta:rules"], work.Clearance);
        Assert.DoesNotContain("night owl", received.Describe());

        // Let titles and About you in: both arrive, and the model may see them.
        var looser = work with { In = ["busy", "howIWork", "titles", "aboutYou"] };
        received.Take(everything, looser);
        Assert.Equal("Dentist", Assert.Single(received.Events(DateTime.Now, DateTime.Now.AddDays(2))).Title);
        Assert.Contains("Jordan is a night owl.", received.Describe());
        Assert.Contains("delta:about", looser.Clearance);
        Assert.True(new Clearance("work's model", looser.Clearance.Append("work")).Allows(received.Label | Label.Of("work")));
        // Kept across a restart.
        Assert.Equal(received.Parts, new Delta.Workspaces.Spoke.ReceivedContext(folder, _options.You.TimeZone).Parts);
    }

    [Fact]
    public void AReplyFromOneWorkspacesAccountTellsTheOtherItsAnswered()
    {
        var now = DateTimeOffset.Now;
        JsonObject Received(string token, bool needsReply = true, bool replied = false) => new()
        {
            ["channel"] = "email", ["way"] = "received", ["at"] = now.AddHours(-3).ToString("o"), ["message"] = token,
            ["needsReply"] = needsReply, ["replied"] = replied,
        };
        _picture.Apply("personal", new HashSet<string> { "personal" }, 1,
        [
            new PictureRecord(ItemId.Of("personal", RecordKinds.Message, "gmail-1-10"), Received("tokAAAAAAAAAAAAAAAAAAA"), new JsonObject { ["messageId"] = "<a@x.org>" }, Label.Of("personal"), null),
            new PictureRecord(ItemId.Of("personal", RecordKinds.Message, "gmail-1-11"), Received("tokB"), new JsonObject { ["messageId"] = "b@x.org" }, Label.Of("personal"), null),
            new PictureRecord(ItemId.Of("personal", RecordKinds.Message, "gmail-1-12"), Received("tokC", replied: true), new JsonObject { ["messageId"] = "c@x.org" }, Label.Of("personal"), null),
            new PictureRecord(ItemId.Of("personal", RecordKinds.Message, "gmail-1-13"), Received("tokD"), new JsonObject { ["messageId"] = "d@x.org" }, Label.Of("personal"), null),
        ], now);
        JsonObject Reply(DateTimeOffset at, params string[] answers) => new()
        {
            ["channel"] = "email", ["way"] = "sent", ["at"] = at.ToString("o"), ["answers"] = new JsonArray([.. answers.Select(a => (JsonNode)a)]),
        };
        _picture.Apply("hgc", new HashSet<string> { "hgc" }, 1,
        [
            new PictureRecord(ItemId.Of("hgc", RecordKinds.Message, "sent-1"), Reply(now.AddHours(-1), "tokAAAAAAAAAAAAAAAAAAA"), new JsonObject { ["refs"] = "" }, Label.Of("hgc"), null),  // the same token
            new PictureRecord(ItemId.Of("hgc", RecordKinds.Message, "sent-2"), Reply(now.AddHours(-1), "other"), new JsonObject { ["refs"] = "b@x.org" }, Label.Of("hgc"), null),  // the same id, in plain
            new PictureRecord(ItemId.Of("hgc", RecordKinds.Message, "sent-3"), Reply(now.AddHours(-1), "tokC"), new JsonObject { ["refs"] = "" }, Label.Of("hgc"), null),  // already replied
            new PictureRecord(ItemId.Of("hgc", RecordKinds.Message, "sent-4"), Reply(now.AddDays(-2), "tokD"), new JsonObject { ["refs"] = "" }, Label.Of("hgc"), null),  // before it came
        ], now);

        var sent = new Sent();
        // While Delta reads HGC's mailbox itself (before the move), its own reply matching covers it: nothing to send.
        Assert.Empty(new CrossRules(_picture, _owners, sent, NullLogger<CrossRules>.Instance).Run());
        // HGC in its own process:
        var rules = new CrossRules(_picture, new Owners(new DeltaOptions { DataDirectory = _dir }), sent, NullLogger<CrossRules>.Instance);
        Assert.Equal(2, rules.Run().Count);
        Assert.Equal(["personal:message:gmail-1-10", "personal:message:gmail-1-11"], sent.All.Select(c => c.Target).Order());
        Assert.All(sent.All, c => Assert.Equal(("answered", "answered:" + c.Target), (c.Verb, c.Id)));  // found again, the same command
        // Found again five minutes later, while the workspace hasn't taken it yet: not sent (or counted) again.
        Assert.Empty(rules.Run());
        Assert.Equal(2, sent.All.Count);
    }

    [Fact]
    public void TheirAnswerComingInToAnotherWorkspaceClosesWhatYouWereWaitingOn()
    {
        var now = DateTimeOffset.Now;
        JsonObject Waiting(string token) => new()
        {
            ["direction"] = "theirs", ["status"] = "open", ["since"] = now.AddDays(-2).ToString("o"), ["source"] = "email-sent", ["message"] = token,
        };
        _picture.Apply("hgc", new HashSet<string> { "hgc" }, 1,
        [
            new PictureRecord(ItemId.Of("hgc", RecordKinds.Loop, 4), Waiting("tokS"), new JsonObject { ["what"] = "Pat sends the minutes", ["sourceRef"] = "s1@hgc.org" }, Label.Of("hgc"), null),
            new PictureRecord(ItemId.Of("hgc", RecordKinds.Loop, 5), Waiting("tokT"), new JsonObject { ["what"] = "Sam confirms the room", ["sourceRef"] = "<t1@hgc.org>" }, Label.Of("hgc"), null),
            new PictureRecord(ItemId.Of("hgc", RecordKinds.Loop, 6), Waiting("tokU"), new JsonObject { ["what"] = "Lee sends the photos", ["sourceRef"] = "u1@hgc.org" }, Label.Of("hgc"), null),
        ], now);
        JsonObject Received(DateTimeOffset at, params string[] answers) => new()
        {
            ["channel"] = "email", ["way"] = "received", ["at"] = at.ToString("o"), ["answers"] = new JsonArray([.. answers.Select(a => (JsonNode)a)]),
        };
        _picture.Apply("personal", new HashSet<string> { "personal" }, 1,
        [
            new PictureRecord(ItemId.Of("personal", RecordKinds.Message, "gmail-1-20"), Received(now.AddHours(-1), "tokS"), new JsonObject { ["refs"] = "" }, Label.Of("personal"), null),
            new PictureRecord(ItemId.Of("personal", RecordKinds.Message, "gmail-1-21"), Received(now.AddHours(-1), "x"), new JsonObject { ["refs"] = "<T1@hgc.org>" }, Label.Of("personal"), null),
            new PictureRecord(ItemId.Of("personal", RecordKinds.Message, "gmail-1-22"), Received(now.AddDays(-3), "tokU"), new JsonObject { ["refs"] = "" }, Label.Of("personal"), null),  // before
        ], now);

        var sent = new Sent();
        var rules = new CrossRules(_picture, new Owners(new DeltaOptions { DataDirectory = _dir }), sent, NullLogger<CrossRules>.Instance);
        rules.Run();
        Assert.Equal(["hgc:loop:4", "hgc:loop:5"], sent.All.Select(c => c.Target).Order());
        Assert.All(sent.All, c => Assert.Equal("touch", c.Verb));
    }

    [Fact]
    public void TheSameThingInTwoWorkspacesIsOneThing()
    {
        // An invite on Delta's calendar and HGC's: once, on both. A Sealed workspace's copy (only its title's token): dropped.
        var tokens = new MatchTokens(new byte[32]);
        var at = new DateTime(2026, 12, 18, 19, 0, 0);
        CalendarEvent[] own = [new("Board meeting", at, at.AddHours(1), false, "Hall", "", "calendar.personal")];
        CalendarEvent[] theirs =
        [
            new("Board Meeting", at, at.AddHours(1), false, "", "", "workspace:hgc"),
            new("Busy (Work)", at, at.AddHours(1), false, "", "", "workspace:work", Match: tokens.Title("Board meeting")),
            new("Busy (Work)", at, at.AddHours(1), false, "", "", "workspace:work", Match: tokens.Title("Standup")),
        ];
        var joined = CalendarEvent.Join(own, theirs, tokens.Title);
        Assert.Equal(2, joined.Count);
        var board = Assert.Single(joined, e => e.Title == "Board meeting");
        Assert.True(board.OnWorkspace("hgc"));
        Assert.StartsWith("calendar.personal", board.Calendar);  // Delta's own copy, with its link
        Assert.Single(joined, e => e.Title == "Busy (Work)");  // a real clash stays

        // One email to two of the user's addresses: a loop in each workspace, shown once; done in one, done in the other.
        var now = DateTimeOffset.Now;
        JsonObject Loop(string status, string token, string? closedBy = null) => new()
        {
            ["status"] = status, ["direction"] = "mine", ["since"] = now.AddDays(-1).ToString("o"), ["source"] = "email", ["message"] = token,
            ["closedBy"] = closedBy, ["resolved"] = status == "open" ? null : now.ToString("o"),
        };
        _picture.Apply("hgc", new HashSet<string> { "hgc" }, 1,
        [
            new PictureRecord(ItemId.Of("hgc", RecordKinds.Loop, 1), Loop("open", "tokM"), new JsonObject { ["what"] = "Reply to Hazel", ["sourceRef"] = "m1@x.org" }, Label.Of("hgc"), null),
            new PictureRecord(ItemId.Of("hgc", RecordKinds.Loop, 2), Loop("open", "tokN"), new JsonObject { ["what"] = "Reply to Sam", ["sourceRef"] = "n1@x.org" }, Label.Of("hgc"), null),
        ], now);
        // Board: another Open workspace.
        var picture = new PictureStore(_delta, Gate(_options, new LinkedCompartment("board", Open: true)), NullLogger<PictureStore>.Instance);
        picture.Apply("board", new HashSet<string> { "board" }, 1,
        [
            new PictureRecord(ItemId.Of("board", RecordKinds.Loop, 7), Loop("open", "other"), new JsonObject { ["what"] = "Reply to Hazel", ["sourceRef"] = "<M1@x.org>" }, Label.Of("board"), null),
            new PictureRecord(ItemId.Of("board", RecordKinds.Loop, 8), Loop("done", "tokN"), new JsonObject { ["what"] = "Reply to Sam", ["sourceRef"] = "n1@x.org" }, Label.Of("board"), null),
        ], now);
        var view = new LoopsView(new Loops(_options, NullLogger<Loops>.Instance), new SourceLinks(_options, null!), _owners, picture, new PendingOn());
        Assert.Equal(["Reply to Hazel", "Reply to Sam"], view.Others(Loops.Mine).Select(x => x.Loop.What).Order());

        var sent = new Sent();
        new CrossRules(picture, new Owners(new DeltaOptions { DataDirectory = _dir }), sent, NullLogger<CrossRules>.Instance).Run();
        var twin = Assert.Single(sent.All);
        Assert.Equal(("hgc:loop:2", "status", "done"), (twin.Target, twin.Verb, (string?)twin.Args["status"]));
    }

    [Fact]
    public async Task OneTaskInTwoWorkspacesIsOneGroupShownOnceAndClosedTogether()
    {
        var now = DateTimeOffset.Now;
        JsonObject Loop(string status, string direction = "mine") => new()
        {
            ["status"] = status, ["direction"] = direction, ["since"] = now.AddDays(-1).ToString("o"), ["source"] = "note",
            ["resolved"] = status == "open" ? null : now.ToString("o"),
        };
        var picture = new PictureStore(_delta, Gate(_options, new LinkedCompartment("board", Open: true)), NullLogger<PictureStore>.Instance);
        picture.Apply("hgc", new HashSet<string> { "hgc" }, 1,
        [
            new PictureRecord(ItemId.Of("hgc", RecordKinds.Loop, 1), Loop("open"), new JsonObject { ["what"] = "Send the budget to Hazel", ["person"] = "Hazel" }, Label.Of("hgc"), null),
            new PictureRecord(ItemId.Of("hgc", RecordKinds.Loop, 2), Loop("open"), new JsonObject { ["what"] = "Book the hall", ["person"] = "" }, Label.Of("hgc"), null),
        ], now);
        picture.Apply("board", new HashSet<string> { "board" }, 1,
        [
            new PictureRecord(ItemId.Of("board", RecordKinds.Loop, 7), Loop("open"), new JsonObject { ["what"] = "Budget to Hazel E.", ["person"] = "Hazel" }, Label.Of("board"), null),
            new PictureRecord(ItemId.Of("board", RecordKinds.Loop, 8), Loop("open", "theirs"), new JsonObject { ["what"] = "Hazel sends the budget", ["person"] = "Hazel" }, Label.Of("board"), null),
        ], now);

        // Close in meaning: anything about the budget. The model: only the two "send the budget" ones are one task.
        var owners = new Owners(new DeltaOptions { DataDirectory = _dir });
        var groups = new LoopGroups(picture, owners, _delta, NullLogger<LoopGroups>.Instance)
        {
            Embed = (texts, _) => Task.FromResult(texts.Select(t => t.Contains("udget") ? new[] { 1f, 0f } : new[] { 0f, 1f }).ToList()),
        };
        var asked = new List<(string, string)>();
        Label? claimed = null;
        groups.Judge = (pairs, label, _) =>
        {
            asked.AddRange(pairs.Select(p => (p.A.What, p.B.What)));
            claimed = label;
            return Task.FromResult(pairs.Select((p, i) => (p, i)).Where(x => x.p.A.Direction == Loops.Mine).Select(x => x.i).ToHashSet());
        };
        Assert.Equal(1, await groups.PassAsync(CancellationToken.None));
        var pair = Assert.Single(asked);  // same way, different workspaces, close
        Assert.Equal(["Budget to Hazel E.", "Send the budget to Hazel"], new[] { pair.Item1, pair.Item2 }.Order());
        Assert.Equal(["board", "hgc"], claimed!.Parts.Order());
        Assert.Equal(0, await groups.PassAsync(CancellationToken.None));
        Assert.Single(asked);  // judged once

        // Shown once, the other workspace's among its places; the review's list doesn't repeat it.
        var view = new LoopsView(new Loops(_options, NullLogger<Loops>.Instance), new SourceLinks(_options, null!), _owners, picture, new PendingOn(), groups: groups);
        var row = Assert.Single(view.List(Loops.Mine, false), r => ((string?)r["what"])!.Contains("udget"));
        Assert.Equal(["board:loop:7", "hgc:loop:1"], row["origins"]!.AsArray().Select(o => (string?)o!["gid"]).Order());
        Assert.Single(view.Others(Loops.Mine), x => x.Loop.What.Contains("udget"));

        // Done in one, done in the other.
        picture.Apply("hgc", new HashSet<string> { "hgc" }, 2,
            [new PictureRecord(ItemId.Of("hgc", RecordKinds.Loop, 1), Loop("done"), new JsonObject { ["what"] = "Send the budget to Hazel" }, Label.Of("hgc"), null)], now);
        var sent = new Sent();
        new CrossRules(picture, owners, sent, NullLogger<CrossRules>.Instance, groups).Run();
        var close = Assert.Single(sent.All);
        Assert.Equal(("board:loop:7", "done"), (close.Target, (string?)close.Args["status"]));

        // Separated: two tasks after all, for good.
        Assert.True(groups.Separate("board:loop:7"));
        Assert.Empty(groups.Groups());
        groups.Remember("hgc:loop:1", "board:loop:7", true, JudgedBy.Model);
        Assert.Empty(groups.Groups());
        Assert.False(groups.Separate("board:loop:7"));
    }

    [Fact]
    public async Task NotForMeInOneWorkspaceRechecksTheMostSimilarLoopsInTheOthers()
    {
        var now = DateTimeOffset.Now;
        JsonObject Loop(string status, string? closedBy = null, bool reviewed = false, int daysAgo = 0) => new()
        {
            ["status"] = status, ["direction"] = "mine", ["since"] = now.AddDays(-5).ToString("o"), ["source"] = "email",
            ["resolved"] = status == "open" ? null : now.AddDays(-daysAgo).ToString("o"), ["closedBy"] = closedBy, ["reviewed"] = reviewed,
            ["closeReason"] = status == "notMine" ? "noAsk" : null,
        };
        JsonObject What(string what) => new() { ["what"] = what, ["person"] = "Shop", ["context"] = "Sale" };
        var picture = new PictureStore(_delta, Gate(_options, new LinkedCompartment("board", Open: true)), NullLogger<PictureStore>.Instance);
        picture.Apply("board", new HashSet<string> { "board" }, 1,
        [
            new PictureRecord(ItemId.Of("board", RecordKinds.Loop, 1), Loop("notMine", "user"), What("Use the coupon"), Label.Of("board"), null),
            new PictureRecord(ItemId.Of("board", RecordKinds.Loop, 2), Loop("notMine", "user", daysAgo: 9), What("Use the old coupon"), Label.Of("board"), null),  // long ago
            new PictureRecord(ItemId.Of("board", RecordKinds.Loop, 3), Loop("open"), What("Use the voucher"), Label.Of("board"), null),  // its own: its review's
        ], now);
        picture.Apply("hgc", new HashSet<string> { "hgc" }, 1,
        [
            new PictureRecord(ItemId.Of("hgc", RecordKinds.Loop, 5), Loop("open"), What("Use the discount code"), Label.Of("hgc"), null),
            new PictureRecord(ItemId.Of("hgc", RecordKinds.Loop, 6), Loop("open"), What("Send the minutes"), Label.Of("hgc"), null),
        ], now);

        var sent = new Sent();
        var rechecks = new CrossRechecks(picture, new Owners(new DeltaOptions { DataDirectory = _dir }), sent, _delta, NullLogger<CrossRechecks>.Instance)
        {
            Embed = (texts, _) => Task.FromResult(texts.Select(t => t.Contains("minutes") ? new[] { 0f, 1f } : new[] { 1f, 0f }).ToList()),
        };
        var asked = Assert.Single(await rechecks.PassAsync(CancellationToken.None));
        Assert.Equal(("hgc:loop:5", "recheck", "noAsk"), (asked.Target, asked.Verb, (string?)asked.Args["reason"]));
        Assert.Contains("Use the coupon", (string?)asked.Args["item"]);
        Assert.Empty(await rechecks.PassAsync(CancellationToken.None));  // once
    }

    [Fact]
    public async Task ARecheckGoesOnlyToAWorkspaceWhoseSettingsLetOthersLoopsIn()
    {
        var now = DateTimeOffset.Now;
        JsonObject Loop(string status) => new()
        {
            ["status"] = status, ["direction"] = "mine", ["source"] = "email", ["closedBy"] = "user", ["closeReason"] = "noAsk",
            ["resolved"] = status == "open" ? null : now.ToString("o"), ["since"] = now.AddDays(-1).ToString("o"),
        };
        async Task<List<ItemCommand>> RechecksWhen(bool takesLoops)
        {
            var folder = System.IO.Path.Combine(_dir, takesLoops ? "takes" : "doesnt");
            System.IO.Directory.CreateDirectory(folder);
            var options = new DeltaOptions { DataDirectory = folder, You = new You { TimeZone = _options.You.TimeZone } };
            var picture = new PictureStore(options.AsDelta(), Gate(options, new LinkedCompartment("board", Open: true), new LinkedCompartment("hgc", Open: true)),
                NullLogger<PictureStore>.Instance);
            picture.Apply("board", new HashSet<string> { "board" }, 1,
                [new PictureRecord(ItemId.Of("board", RecordKinds.Loop, 1), Loop("notMine"), new JsonObject { ["what"] = "Use the coupon", ["person"] = "Shop" }, Label.Of("board"), null)], now);
            picture.Apply("hgc", new HashSet<string> { "hgc" }, 1,
                [new PictureRecord(ItemId.Of("hgc", RecordKinds.Loop, 5), Loop("open"), new JsonObject { ["what"] = "Use the discount code", ["person"] = "Shop" }, Label.Of("hgc"), null)], now);
            var sent = new Sent();
            var rechecks = new CrossRechecks(picture, new Owners(new DeltaOptions { DataDirectory = folder }), sent, options.AsDelta(), NullLogger<CrossRechecks>.Instance)
            {
                Embed = (texts, _) => Task.FromResult(texts.Select(_ => new[] { 1f, 0f }).ToList()),
                TakesLoops = workspace => takesLoops || workspace != "hgc",
            };
            await rechecks.PassAsync(CancellationToken.None);
            return sent.All;
        }

        Assert.Equal("hgc:loop:5", Assert.Single(await RechecksWhen(takesLoops: true)).Target);
        // HGC is Open, but its signed settings don't let others' loops in: the board's words don't go to it.
        Assert.Empty(await RechecksWhen(takesLoops: false));
    }

    [Fact]
    public async Task ASealedWorkspaceLinksItsOwnLoopsToYoursAndDeltaGroupsThem()
    {
        var now = DateTimeOffset.Now;
        _picture.Apply("personal", new HashSet<string> { "personal" }, 1,
        [
            new PictureRecord(ItemId.Of("personal", RecordKinds.Loop, 3), new JsonObject { ["status"] = "open", ["direction"] = "mine", ["since"] = now.ToString("o") },
                new JsonObject { ["what"] = "Send the budget to Hazel", ["person"] = "Hazel" }, Label.Of("personal"), null),
        ], now);

        // Your open loops go only to a Sealed workspace that may receive them (an Open one's are grouped by Delta).
        var context = new WorkspaceContext(new PeopleIndex(_picture, _delta), picture: _picture);
        var work = new Delta.Workspaces.WorkspaceSettings { Out = "structure", In = ["busy", "loops"] };
        Assert.Null((await context.ForAsync("work", work with { In = ["busy"] }, CancellationToken.None))["loops"]);
        Assert.Null((await context.ForAsync("board", new Delta.Workspaces.WorkspaceSettings { Out = "full" }, CancellationToken.None))["loops"]);
        var sent = await context.ForAsync("work", work, CancellationToken.None);
        Assert.Equal("personal:loop:3", (string?)Assert.Single(sent["loops"]!.AsArray())!["gid"]);
        Assert.Contains("delta:loops", work.Clearance);

        // In Work: taken, and its own loop is linked to yours, by its own model, claiming what came in.
        var folder = System.IO.Path.Combine(_dir, "work");
        System.IO.Directory.CreateDirectory(folder);
        var received = new Delta.Workspaces.Spoke.ReceivedContext(folder, _options.You.TimeZone);
        received.Take(sent, work);
        Assert.Equal("Send the budget to Hazel", Assert.Single(received.Loops).What);
        var crossing = true;
        var workOptions = new DeltaOptions { DataDirectory = folder, Compartment = "work", PictureOut = "structure", LinksOut = () => crossing };
        var loops = new Loops(workOptions, NullLogger<Loops>.Instance);
        var budget = loops.Add(Loops.Mine, LoopSource.Meeting, "", "Hazel E.", null, "Budget to Hazel", null, now, "m:1")!.Value;
        loops.Add(Loops.Mine, LoopSource.Meeting, "", "Sam", null, "Fix the build", null, now, "m:2");
        Label? claimed = null;
        var links = new LoopLinks(loops, workOptions, NullLogger<LoopLinks>.Instance, received: received)
        {
            Embed = (texts, _) => Task.FromResult(texts.Select(t => t.Contains("udget") ? new[] { 1f, 0f } : new[] { 0f, 1f }).ToList()),
            Judge = (pairs, label, _) => { claimed = label; return Task.FromResult(new HashSet<int> { 0 }); },
        };
        Assert.Equal(1, await links.PassAsync(CancellationToken.None));
        Assert.True(claimed!.Parts.SetEquals(["work", "delta:loops"]));

        // Published as "related to your loop 3" only while links may cross; never with content.
        var projector = new LoopProjector(workOptions, new Owners(workOptions), MatchTokens.From(workOptions), new RecordShape(workOptions));
        var record = (await projector.ProjectAsync(CancellationToken.None))!.Single(r => r.Id.Local == budget.ToString());
        Assert.Equal(["personal:loop:3"], record.Structure["related"]!.AsArray().Select(n => (string?)n));
        Assert.Null(record.Content);
        crossing = false;
        Assert.Null((await projector.ProjectAsync(CancellationToken.None))!.Single(r => r.Id.Local == budget.ToString()).Structure["related"]);

        // On Delta: the link groups them; taken back, they aren't.
        var groups = new LoopGroups(_picture, _owners, _delta, NullLogger<LoopGroups>.Instance);
        Assert.StartsWith(SealedCards.PlainPrefix, record.Card);  // its card, sealed by the workspace as it's sent
        _picture.Apply("work", new HashSet<string> { "work" }, 1, [record with { Card = SealedCards.Ref("work", record.Id) }], now);
        groups.TakeLinks();
        Assert.Equal(["personal:loop:3", $"work:loop:{budget}"], groups.Groups().Keys.Order());
        record.Structure.Remove("related");
        _picture.Apply("work", new HashSet<string> { "work" }, 2, [record with { Structure = (JsonObject)record.Structure.DeepClone(), Card = null }], now);
        groups.TakeLinks();
        Assert.Empty(groups.Groups());
    }

    [Fact]
    public void NamesAreAlikeOnlyWhenTheyCouldBeOnePerson()
    {
        Assert.True(PeopleIndex.Alike("Hazel Ellis", "hazel  ellis"));
        Assert.True(PeopleIndex.Alike("Hazel E.", "Hazel Ellis"));
        Assert.False(PeopleIndex.Alike("Hazel Ellis", "Hazel Smith"));
        Assert.False(PeopleIndex.Alike("Hazel", "Hazel Ellis"));
    }

    private sealed class PendingOn(params string[] ids) : IPendingCommands
    {
        public HashSet<string> Pending() => [.. ids];
    }

    private sealed class Directory2(params LinkedCompartment[] linked) : ICompartmentDirectory
    {
        private LinkedCompartment[] _linked = linked;

        public void Set(params LinkedCompartment[] linked) => _linked = linked;

        IEnumerable<LinkedCompartment> ICompartmentDirectory.Linked() => _linked;
    }
}
