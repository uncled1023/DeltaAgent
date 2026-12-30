using Xunit;
using System.Net;
using System.Text.Json.Nodes;
using Delta.Agent;
using Delta.Agent.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace Delta.Agent.Tests;

/// <summary>The phone's offline changes merged with the server's, against a scratch delta.db.</summary>
public sealed class SyncTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "delta-sync-" + Guid.NewGuid().ToString("N"));
    private readonly DeltaOptions _options;
    private readonly ThreadStore _thread;
    private readonly Loops _loops;
    private readonly FakeHa _haHandler = new();
    private readonly Sync _sync;
    private readonly Feedback _feedback;
    private readonly Corrections _corrections;
    private readonly Shopping _shopping;

    public SyncTests()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "anthropic-key.txt"), "test");
        File.WriteAllText(Path.Combine(_dir, "ha-token.txt"), "test");
        _options = new DeltaOptions { DataDirectory = _dir };
        var secrets = new Secrets(_options);
        _thread = new ThreadStore(_options);
        _loops = new Loops(_options, NullLogger<Loops>.Instance);
        var http = new NoHttp();
        var store = new Store(_options);
        var models = new ModelSelection(_options, secrets, http, NullLogger<ModelSelection>.Instance);
        var index = new MemoryIndex(http, _thread, _options, store, NullLogger<MemoryIndex>.Instance);
        _feedback = new Feedback(_options, NullLogger<Feedback>.Instance);
        _corrections = new Corrections(_options, _loops, index, _feedback, NullLogger<Corrections>.Instance);
        var topics = new TopicManager(models, http, _thread, new ThreadLock(), store, index, _feedback, _options,
            new Delta.Agent.Compartments.ModelGate(_options, new Delta.Agent.Compartments.Owners(_options), [], NullLogger<Delta.Agent.Compartments.ModelGate>.Instance),
            NullLogger<TopicManager>.Instance);
        _shopping = new Shopping(_options, new Activity(_options), NullLogger<Shopping>.Instance);
        _topics = topics;
        _sync = new Sync(_options, _thread, new ThreadLock(), topics, _loops, new Contacts(_options, NullLogger<Contacts>.Instance),
            new HomeAssistant(new HttpClient(_haHandler), _options, secrets), store, _corrections, _feedback, new Insights(_options, _feedback),
            new Suggestions(_options, _thread, _feedback, new Tuning(_options), new Routines(_options)), _shopping, NullLogger<Sync>.Instance);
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

    [Fact]
    public async Task OfflineFactIsCreatedThenEditedByItsLocalRef()
    {
        var results = await ApplyAsync(
            Op("fact.add", new JsonObject { ["ref"] = "local:a", ["text"] = "Milo loves Lego" }),
            Op("fact.edit", new JsonObject { ["id"] = "local:a", ["text"] = "Milo loves Lego and dinosaurs", ["base"] = new JsonObject { ["text"] = "Milo loves Lego" } }));

        Assert.Equal([SyncStatus.Applied, SyncStatus.Applied], results.Select(r => r.Status));
        var fact = Assert.Single(_thread.ProfileFacts());
        Assert.Equal("Milo loves Lego and dinosaurs", fact.Text);
        Assert.Equal(fact.Id, _sync.RefMap(["local:a"])["local:a"]);
    }

    [Fact]
    public async Task ABatchSentTwiceIsAppliedOnce()
    {
        var op = Op("fact.add", new JsonObject { ["ref"] = "local:b", ["text"] = "Prefers morning appointments" });
        var first = await ApplyAsync(op);
        var second = await ApplyAsync(op);

        Assert.Equal(first.Single().ServerId, second.Single().ServerId);
        Assert.Single(_thread.ProfileFacts());
    }

    [Fact]
    public async Task SameFactRememberedOnBothSidesIsOneFact()
    {
        _thread.AddProfileFact("Drives a Honda CR-V");
        var result = (await ApplyAsync(Op("fact.add", new JsonObject { ["ref"] = "local:c", ["text"] = "drives a honda cr-v " }))).Single();

        Assert.Equal(SyncStatus.Duplicate, result.Status);
        Assert.Single(_thread.ProfileFacts());
    }

    [Fact]
    public async Task UnchangedOnServerTakesThePhonesEdit()
    {
        var fact = _thread.AddProfileFact("Allergic to peanuts");
        var result = (await ApplyAsync(Op("fact.edit",
            new JsonObject { ["id"] = fact.Id, ["text"] = "Allergic to peanuts and tree nuts", ["base"] = new JsonObject { ["text"] = "Allergic to peanuts" } },
            at: DateTimeOffset.UtcNow.AddHours(-3)))).Single();

        Assert.Equal(SyncStatus.Applied, result.Status);
        Assert.Equal("Allergic to peanuts and tree nuts", _thread.ProfileFacts().Single().Text);
    }

    [Fact]
    public async Task BothEditedTheLaterChangeWins()
    {
        var fact = _thread.AddProfileFact("Works at Acme");
        _thread.UpdateProfileFact(fact.Id, "Works at Globex");  // the server's change: now

        // The phone's edit was made an hour ago (offline), before the server's: the server's stays.
        var older = (await ApplyAsync(Op("fact.edit",
            new JsonObject { ["id"] = fact.Id, ["text"] = "Works at Initech", ["base"] = new JsonObject { ["text"] = "Works at Acme" } },
            at: DateTimeOffset.UtcNow.AddHours(-1)))).Single();
        Assert.Equal(SyncStatus.KeptServer, older.Status);
        Assert.Equal("Works at Globex", _thread.ProfileFacts().Single().Text);

        // An edit made after the server's wins.
        await Task.Delay(20);
        var newer = (await ApplyAsync(Op("fact.edit",
            new JsonObject { ["id"] = fact.Id, ["text"] = "Works at Initech", ["base"] = new JsonObject { ["text"] = "Works at Acme" } }))).Single();
        Assert.Equal(SyncStatus.Applied, newer.Status);
        Assert.Equal("Works at Initech", _thread.ProfileFacts().Single().Text);
    }

    [Fact]
    public async Task MemoryListsMergeBothSidesChanges()
    {
        var topicId = _thread.OpenTopicId();
        _thread.AddMessage(topicId, MessageRole.User, "hi", [], "app");
        _thread.CloseOpenTopic();
        _thread.SavePackage(topicId, "Sister's visit", "Robin visits in December.", ["Robin likes window seats", "Visit is Dec 12"], ["Book a restaurant"]);
        // The server adds a fact meanwhile.
        _thread.UpdateTopic(topicId, "Sister's visit", "Robin visits in December.", ["Robin likes window seats", "Visit is Dec 12", "She flies into DEN"], ["Book a restaurant"]);

        // The phone (offline, from the earlier copy) fixes the date and adds an open item.
        var result = (await ApplyAsync(Op("memory.edit", new JsonObject
        {
            ["id"] = topicId,
            ["facts"] = new JsonArray("Robin likes window seats", "Visit is Dec 14"),
            ["openItems"] = new JsonArray("Book a restaurant", "Clean the guest room"),
            ["base"] = new JsonObject
            {
                ["title"] = "Sister's visit", ["summary"] = "Robin visits in December.",
                ["facts"] = new JsonArray("Robin likes window seats", "Visit is Dec 12"), ["openItems"] = new JsonArray("Book a restaurant"),
            },
        }, at: DateTimeOffset.UtcNow.AddMinutes(-30)))).Single();

        Assert.Equal(SyncStatus.Merged, result.Status);
        var topic = _thread.TopicsByIds([topicId]).Single();
        Assert.Equal(["Robin likes window seats", "She flies into DEN", "Visit is Dec 14"], topic.Facts);
        Assert.Equal(["Book a restaurant", "Clean the guest room"], topic.OpenItems);
    }

    [Fact]
    public async Task DeleteLosesToALaterServerEdit()
    {
        var fact = _thread.AddProfileFact("Likes jazz");
        _thread.UpdateProfileFact(fact.Id, "Likes jazz and blues");

        var result = (await ApplyAsync(Op("fact.delete", new JsonObject { ["id"] = fact.Id }, at: DateTimeOffset.UtcNow.AddHours(-1)))).Single();
        Assert.Equal(SyncStatus.KeptServer, result.Status);
        Assert.Single(_thread.ProfileFacts());

        var later = (await ApplyAsync(Op("fact.delete", new JsonObject { ["id"] = fact.Id }))).Single();
        Assert.Equal(SyncStatus.Applied, later.Status);
        Assert.Empty(_thread.ProfileFacts());
    }

    [Fact]
    public async Task EditOfAFactDeletedOnTheServerIsGone()
    {
        var fact = _thread.AddProfileFact("Temp");
        _thread.DeleteProfileFact(fact.Id);
        var result = (await ApplyAsync(Op("fact.edit", new JsonObject { ["id"] = fact.Id, ["text"] = "Temp 2" }))).Single();
        Assert.Equal(SyncStatus.Gone, result.Status);
    }

    [Fact]
    public async Task LoopsAddedOfflineCanBeClosedOffline()
    {
        var results = await ApplyAsync(
            Op("loop.add", new JsonObject { ["ref"] = "local:l1", ["direction"] = "mine", ["person"] = "Sam", ["what"] = "Send the photos" }),
            Op("loop.status", new JsonObject { ["id"] = "local:l1", ["status"] = "done", ["base"] = new JsonObject { ["status"] = "open" } }));

        Assert.Equal([SyncStatus.Applied, SyncStatus.Applied], results.Select(r => r.Status));
        var loop = _loops.Source(results[0].ServerId!.Value)!.Loop;
        Assert.Equal(LoopStatus.Done, loop.Status);
    }

    [Fact]
    public async Task NotForMeFromThePhoneIsALesson()
    {
        var id = _loops.Add(Loops.Mine, LoopSource.Text, "", "Sam", null, "Bring the chairs", null, DateTimeOffset.Now, "text:9", context: "Sam")!.Value;
        var result = (await ApplyAsync(Op("loop.status", new JsonObject
        {
            ["id"] = id, ["status"] = "notMine", ["reason"] = "someoneElse", ["base"] = new JsonObject { ["status"] = "open" },
        }))).Single();

        Assert.Equal(SyncStatus.Applied, result.Status);
        Assert.Equal(LoopStatus.NotMine, _loops.Source(id)!.Loop.Status);
        var label = Assert.Single(_corrections.Labels()).Label;
        Assert.Equal((Corrections.Wrong, LoopReason.SomeoneElse), (label.Verdict, label.Reason));
        Assert.Contains(_feedback.List(1, FeedbackKind.Loop), f => f.Signal == FeedbackSignal.NotMine && f.Via == "sync");
    }

    [Fact]
    public async Task ABadReasonIsRefused()
    {
        var id = _loops.Add(Loops.Mine, LoopSource.Text, "", "Sam", null, "Bring the chairs", null, DateTimeOffset.Now, "text:9", context: "Sam")!.Value;
        var result = (await ApplyAsync(Op("loop.status", new JsonObject { ["id"] = id, ["status"] = "notMine", ["reason"] = "meh" }))).Single();

        Assert.Equal(SyncStatus.Invalid, result.Status);
        Assert.Equal(LoopStatus.Open, _loops.Source(id)!.Loop.Status);
    }

    [Fact]
    public async Task NotificationReactionsAreLogged()
    {
        var result = (await ApplyAsync(Op("feedback", new JsonObject { ["kind"] = "notification", ["subject"] = "12", ["signal"] = "dismissed" }))).Single();

        Assert.Equal(SyncStatus.Applied, result.Status);
        var entry = Assert.Single(_feedback.List(1, FeedbackKind.Notification));
        Assert.Equal(("12", FeedbackSignal.Dismissed, "phone"), (entry.Subject, entry.Signal, entry.Via));
    }

    [Fact]
    public async Task LoopClosedOnServerAfterThePhoneReopenedItStaysClosed()
    {
        var id = _loops.Add(Loops.Theirs, LoopSource.Manual, "", "Ana", null, "Reply about the quote", null, DateTimeOffset.Now, null)!.Value;
        _loops.SetStatus(id, LoopStatus.Done);  // email triage saw Ana's reply: now
        var result = (await ApplyAsync(Op("loop.snooze",
            new JsonObject { ["id"] = id, ["until"] = "2026-12-01", ["base"] = new JsonObject { ["until"] = null } },
            at: DateTimeOffset.UtcNow.AddHours(-2)))).Single();

        // Different field: the snooze applies; the server's "done" is untouched.
        Assert.Equal(SyncStatus.Applied, result.Status);
        var loop = _loops.Source(id)!.Loop;
        Assert.Equal(LoopStatus.Done, loop.Status);
        Assert.Equal(WallTime.Parse("2026-12-01"), loop.SnoozedUntil);
    }

    [Fact]
    public async Task AChangeToAnItemNotCreatedYetIsKeptForLater()
    {
        var result = (await ApplyAsync(Op("fact.pin", new JsonObject { ["id"] = "local:missing", ["pinned"] = true }))).Single();
        Assert.Equal(SyncStatus.Failed, result.Status);
    }

    [Fact]
    public async Task ListItemsRetryUntilHomeAssistantTakesThem()
    {
        var op = Op("todo.add", new JsonObject { ["list"] = "notes", ["item"] = "Milk" });
        _haHandler.Fail = true;
        Assert.Equal(SyncStatus.Failed, (await ApplyAsync(op)).Single().Status);

        _haHandler.Fail = false;
        Assert.Equal(SyncStatus.Applied, (await ApplyAsync(op)).Single().Status);
        Assert.Equal(SyncStatus.Applied, (await ApplyAsync(op)).Single().Status);  // replay: not sent again
        Assert.Equal(1, _haHandler.Calls);
        Assert.Contains("\"item\":\"Milk\"", _haHandler.LastBody);
    }

    [Fact]
    public async Task ShoppingAddedOfflineIsCheckedOffByItsLocalRef()
    {
        var results = await ApplyAsync(
            Op("shopping.add", new JsonObject { ["ref"] = "local:s1", ["name"] = "2 lbs ground beef", ["store"] = "Costco" }),
            Op("shopping.status", new JsonObject { ["id"] = "local:s1", ["status"] = "bought" }));

        Assert.Equal([SyncStatus.Applied, SyncStatus.Applied], results.Select(r => r.Status));
        Assert.Empty(_shopping.OpenItems());
        var bought = _shopping.Get(results[0].ServerId!.Value)!;
        Assert.Equal(("Ground beef", "2 lbs", "Costco", "bought"), (bought.Name, bought.Quantity, bought.Store, bought.Status.Name()));
    }

    [Fact]
    public async Task ShoppingAddSentTwiceMakesOneItem()
    {
        var op = Op("shopping.add", new JsonObject { ["ref"] = "local:s2", ["name"] = "Milk" });
        await ApplyAsync(op);
        await ApplyAsync(Op("shopping.add", new JsonObject { ["ref"] = "local:s2", ["name"] = "Milk" }));
        Assert.Single(_shopping.OpenItems());
    }

    [Fact]
    public async Task ShoppingListItemFromAnOlderPhoneGoesOnDeltasList()
    {
        var result = (await ApplyAsync(Op("todo.add", new JsonObject { ["list"] = "shopping", ["item"] = "Eggs" }))).Single();
        Assert.Equal(SyncStatus.Applied, result.Status);
        Assert.Equal(0, _haHandler.Calls);
        Assert.Equal("Eggs", Assert.Single(_shopping.OpenItems()).Name);
    }

    [Fact]
    public async Task OfflineExchangeJoinsTheConversationAtItsTime()
    {
        var at = DateTimeOffset.UtcNow.AddMinutes(-10);
        var result = (await ApplyAsync(Op("exchange", new JsonObject
        {
            ["question"] = "What's on tomorrow?", ["answer"] = "Dentist at 9.", ["source"] = "offline-app", ["tools"] = new JsonArray("schedule"),
        }, at: at))).Single();

        Assert.Equal(SyncStatus.Applied, result.Status);
        var messages = _thread.TopicMessages(_thread.OpenTopicId());
        Assert.Equal([MessageRole.User, MessageRole.Assistant], messages.Select(m => m.Role));
        Assert.Equal("offline-app", messages[1].Source);
        Assert.True(Math.Abs((messages[0].Time - at).TotalSeconds) < 2);
    }

    [Fact]
    public async Task NewTopicOfflineClosesTheOpenTopicBeforeTheNextExchange()
    {
        var first = _thread.OpenTopicId();
        _thread.AddMessage(first, MessageRole.User, "earlier", [], "app", DateTimeOffset.UtcNow.AddMinutes(-20));
        var results = await ApplyAsync(
            Op("topic.new", [], at: DateTimeOffset.UtcNow.AddMinutes(-5)),
            Op("exchange", new JsonObject { ["question"] = "q", ["answer"] = "a" }, at: DateTimeOffset.UtcNow.AddMinutes(-4)));

        Assert.Equal([SyncStatus.Applied, SyncStatus.Applied], results.Select(r => r.Status));
        Assert.NotEqual(first, _thread.OpenTopicId());
        Assert.Equal(2, _thread.TopicMessages(_thread.OpenTopicId()).Count);
    }

    [Fact]
    public async Task NewTopicTappedBeforeLaterMessagesLeavesThemTogether()
    {
        var open = _thread.OpenTopicId();
        _thread.AddMessage(open, MessageRole.User, "said on the watch after the tap", [], "watch");
        var result = (await ApplyAsync(Op("topic.new", [], at: DateTimeOffset.UtcNow.AddMinutes(-5)))).Single();
        Assert.Equal(SyncStatus.KeptServer, result.Status);
        Assert.Equal(open, _thread.OpenTopicId());
    }

    private TopicManager _topics = null!;

    [Fact]
    public async Task AnOpNamingAnotherWorkspacesItemGoesToThatWorkspace()
    {
        var sent = new SentCommands();
        var sync = new Sync(_options, _thread, new ThreadLock(), _topics, _loops, new Contacts(_options, NullLogger<Contacts>.Instance),
            new HomeAssistant(new HttpClient(_haHandler), _options, new Secrets(_options)), new Store(_options), _corrections, _feedback, new Insights(_options, _feedback),
            new Suggestions(_options, _thread, _feedback, new Tuning(_options), new Routines(_options)), _shopping, NullLogger<Sync>.Instance,
            new Delta.Agent.Compartments.Owners(_options), sent);
        var id = _loops.Add(Loops.Mine, LoopSource.Text, "", "Sam", null, "Bring the chairs", null, DateTimeOffset.Now, "text:9", context: "Sam")!.Value;

        // Delta's own engine's item by its global id: applied here, merged as always.
        var mine = Op("loop.status", new JsonObject { ["id"] = $"personal:loop:{id}", ["status"] = "done" });
        Assert.Equal(SyncStatus.Applied, Assert.Single(await sync.ApplyAsync(new SyncBatch("test", DateTimeOffset.UtcNow, [mine]), CancellationToken.None)).Status);
        Assert.Equal(LoopStatus.Done, _loops.Source(id)!.Loop.Status);
        Assert.Empty(sent.All);

        // The HGC workspace's: a command to it, named by the op (sent again, the same command).
        var theirs = Op("loop.snooze", new JsonObject { ["id"] = "hgc:loop:3", ["until"] = "2026-12-20" });
        Assert.Equal(SyncStatus.Applied, Assert.Single(await sync.ApplyAsync(new SyncBatch("test", DateTimeOffset.UtcNow, [theirs]), CancellationToken.None)).Status);
        var command = Assert.Single(sent.All);
        Assert.Equal((theirs.Id, "hgc:loop:3", "snooze", "2026-12-20"), (command.Id, command.Target, command.Verb, (string?)command.Args["until"]));
    }

    [Fact]
    public void ShoppingChangedOfflineGoesToTheHouseAndTheRestToTheUsersOwn()
    {
        var places = new ListPlaces(_options);
        places.Remember(new Dictionary<string, (string?, string)> { ["shopping"] = ("personal", "shopping"), ["chores"] = ("household", "chores") });
        var sync = new Sync(_options, _thread, new ThreadLock(), _topics, _loops, new Contacts(_options, NullLogger<Contacts>.Instance),
            new HomeAssistant(new HttpClient(_haHandler), _options, new Secrets(_options)), new Store(_options), _corrections, _feedback, new Insights(_options, _feedback),
            new Suggestions(_options, _thread, _feedback, new Tuning(_options), new Routines(_options)), _shopping, NullLogger<Sync>.Instance, places: places);
        (_options.Engine, _options.HouseWorkspace) = (false, "household");
        string? To(string kind, JsonObject data) => sync.Place(Op(kind, data), data)?.Workspace;

        Assert.Equal("household", To("shopping.add", new() { ["name"] = "milk" }));
        // As the snapshot named it before the house moved: the shopping list is still the house's.
        Assert.Equal("household", To("todo.add", new() { ["list"] = "shopping", ["item"] = "milk" }));
        Assert.Equal("household", To("todo.add", new() { ["list"] = "chores", ["item"] = "vacuum" }));
        Assert.Equal("personal", To("todo.add", new() { ["list"] = "notes", ["item"] = "x" }));
        Assert.Equal("personal", To("reminder.add", new() { ["task"] = "x" }));
        Assert.Equal("personal", To("loop.add", new() { ["what"] = "x" }));
        // Item 4 of the list the phone was showing, whichever is the house's by now.
        Assert.Equal("personal", To("shopping.status", new() { ["id"] = 4, ["status"] = "bought", ["in"] = "personal" }));
    }

    private sealed class SentCommands : Delta.Agent.Picture.IItemCommands
    {
        public List<Delta.Agent.Picture.ItemCommand> All { get; } = [];

        public (Delta.Agent.Picture.CommandResult Result, bool Queued) Send(Delta.Agent.Picture.ItemCommand command)
        {
            All.Add(command);
            return (Delta.Agent.Picture.CommandResult.Done, true);
        }
    }

    private Task<List<SyncResult>> ApplyAsync(params SyncOp[] ops) =>
        _sync.ApplyAsync(new SyncBatch("test", DateTimeOffset.UtcNow, [.. ops]), CancellationToken.None);

    private static SyncOp Op(string kind, JsonObject data, DateTimeOffset? at = null) =>
        new(Guid.NewGuid().ToString("N"), at ?? DateTimeOffset.UtcNow, kind, data);

    private sealed class FakeHa : HttpMessageHandler
    {
        public bool Fail { get; set; }
        public int Calls { get; private set; }
        public string LastBody { get; private set; } = "";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (Fail)
            {
                throw new HttpRequestException("Home Assistant is down");
            }
            Calls++;
            LastBody = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]") };
        }
    }

    private sealed class NoHttp : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new FakeHa { Fail = true });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void EveryFieldThePhoneChangesHasItsTriggerInEitherDatabase(bool engine)
    {
        var options = new DeltaOptions { DataDirectory = Path.Combine(_dir, engine ? "engine" : "delta"), Engine = engine };
        Directory.CreateDirectory(options.DataDirectory);
        using var db = LocalDb.Open(options);
        var triggers = db.Database.SqlQueryRaw<string>("SELECT name AS Value FROM sqlite_master WHERE type = 'trigger'").ToHashSet();

        var tables = SyncTriggers.Tables(db.GetType()).ToList();

        Assert.Equal(engine ? ["Loops", "ProfileFacts", "Topics"] : ["ProfileFacts", "Topics"], tables.Select(t => t.Table).Order());
        foreach (var (table, syncs) in tables)
        {
            Assert.All(syncs.Fields, field => Assert.Contains($"Sync_{table}_{field}", triggers));
            Assert.Contains($"Sync_{table}_Deleted", triggers);
        }
    }

    [Fact]
    public void AChangeMadeInBulkIsStampedAndADeletedItemsClockGoes()
    {
        var loop = _loops.Add(Loops.Mine, LoopSource.Text, "", "Sam", null, "Bring the chairs", null, DateTimeOffset.Now, "text:9", context: "Sam")!.Value;
        var fact = _thread.AddProfileFact("Likes tea");

        Assert.True(_loops.Snooze(loop, WallTime.Parse("2026-12-30T09:00")));  // ExecuteUpdate: no SaveChanges sees it
        Assert.True(_thread.SetFactPinned(fact.Id, true));

        using (var db = LocalDb.Open(_options))
        {
            Assert.Contains(db.FieldChanges, c => c.Entity == SyncEntity.Loop && c.ItemId == loop && c.Field == nameof(StoredLoop.SnoozedUntil));
            Assert.Contains(db.FieldChanges, c => c.Entity == SyncEntity.Fact && c.ItemId == fact.Id && c.Field == nameof(StoredProfileFact.Pinned));
        }
        Assert.True(_thread.DeleteProfileFact(fact.Id));
        using (var db = LocalDb.Open(_options))
        {
            Assert.DoesNotContain(db.FieldChanges, c => c.Entity == SyncEntity.Fact && c.ItemId == fact.Id);
        }
    }
}
