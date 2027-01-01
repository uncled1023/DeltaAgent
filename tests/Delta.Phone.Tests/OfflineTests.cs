using System.Text.Json.Nodes;
using Delta.Phone.Assistant;
using Delta.Phone.Assistant.Local;
using Delta.Phone.Assistant.Offline;
using Xunit;

namespace Delta.Phone.Tests;

/// <summary>Working without Delta: the journal and overlay, the rule layer, the local tools and the on-device agent.</summary>
public sealed class OfflineTests : IDisposable
{
    // Monday 23 Nov 2026, 3:00 PM.
    private static readonly DateTime Now = new(2026, 11, 23, 15, 0, 0);

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "delta-offline-" + Guid.NewGuid().ToString("N"));
    private readonly OfflineStore _store;
    private readonly FakeChanges _changes;
    private readonly FakePhone _phone = new();
    private readonly LocalTools _tools;

    public OfflineTests()
    {
        _store = new OfflineStore(_dir);
        _store.SaveSnapshot(Snapshot());
        _changes = new FakeChanges(_store);
        _tools = new LocalTools(() => Overlay.Snapshot(_store.LoadSnapshot()!, _store.Pending(), _store.LocalIdOf), _changes, _phone, () => Now);
    }

    public void Dispose() => Directory.Delete(_dir, true);

    // ---- journal and overlay ---------------------------------------------------------------

    [Fact]
    public void PendingChangesShowOnTheNotebookAndSurviveARestart()
    {
        var notebook = new JsonObject
        {
            ["profile"] = new JsonArray(new JsonObject { ["id"] = 1, ["text"] = "Allergic to peanuts", ["pinned"] = true }),
            ["topics"] = new JsonArray(new JsonObject { ["id"] = 7, ["title"] = "Visit", ["summary"] = "Robin visits", ["facts"] = new JsonArray(), ["openItems"] = new JsonArray() }),
        };
        _store.SaveResponse("/api/notebook", notebook);
        var (localId, reference) = _store.NewLocalId();
        _store.Enqueue("fact.add", new JsonObject { ["ref"] = reference, ["text"] = "Milo loves Lego" });
        _store.Enqueue("fact.edit", new JsonObject { ["id"] = 1, ["text"] = "Allergic to peanuts and tree nuts" });
        _store.Enqueue("memory.delete", new JsonObject { ["id"] = 7 });

        var reopened = new OfflineStore(_dir);  // the app was killed and restarted
        var view = Overlay.Apply("/api/notebook", reopened.LoadResponse("/api/notebook")!.Value.Body, reopened.Pending(), reopened.LocalIdOf);

        var facts = view["profile"]!.AsArray();
        Assert.Equal("Allergic to peanuts and tree nuts", (string?)facts[0]!["text"]);
        Assert.Equal(localId, Overlay.Id(facts[1]!["id"]));
        Assert.Empty(view["topics"]!.AsArray());
    }

    [Fact]
    public void AnItemMadeOfflineIsSentByRefThenByServerIdOnceSynced()
    {
        var (id, reference) = _store.NewLocalId();
        Assert.True(id < 0);
        Assert.Equal(reference, (string?)_store.IdForSync(id));

        _store.MapRefs(new Dictionary<string, long> { [reference] = 42 });
        Assert.Equal(42L, (long?)_store.IdForSync(id));
        Assert.Equal(42L, _store.ServerIdOf(id));
    }

    [Fact]
    public void SyncedOpsLeaveTheJournal()
    {
        var a = _store.Enqueue("todo.add", new JsonObject { ["list"] = "shopping", ["item"] = "Milk" });
        var b = _store.Enqueue("todo.add", new JsonObject { ["list"] = "shopping", ["item"] = "Eggs" });
        _store.Remove([a.Id]);
        Assert.Equal([b.Id], _store.Pending().Select(o => o.Id));
    }

    [Fact]
    public void ClosedAndSnoozedLoopsLeaveTheList()
    {
        var loops = new JsonArray(
            new JsonObject { ["id"] = 1, ["direction"] = "mine", ["person"] = "Sam", ["what"] = "Send the photos" },
            new JsonObject { ["id"] = 2, ["direction"] = "theirs", ["person"] = "Ana", ["what"] = "The quote" });
        var pending = new List<PendingOp>
        {
            new("a", DateTimeOffset.UtcNow, "loop.status", new JsonObject { ["id"] = 1, ["status"] = "done" }),
            new("b", DateTimeOffset.UtcNow, "loop.snooze", new JsonObject { ["id"] = 2, ["until"] = DateTime.Today.AddDays(3).ToString("yyyy-MM-dd") }),
        };
        Assert.Empty(Overlay.Apply("/api/loops", loops, pending, _ => null).AsArray());
    }

    [Fact]
    public void AChangeToAnotherWorkspacesLoopShowsOnTheListByItsGlobalId()
    {
        var loops = new JsonArray(
            new JsonObject { ["id"] = 1, ["gid"] = "personal:loop:1", ["direction"] = "mine", ["person"] = "Sam", ["what"] = "Send the photos" },
            new JsonObject { ["id"] = null, ["gid"] = "hgc:loop:1", ["workspace"] = "hgc", ["direction"] = "mine", ["person"] = "Hazel", ["what"] = "The budget" });
        var pending = new List<PendingOp> { new("a", DateTimeOffset.UtcNow, "loop.status", new JsonObject { ["id"] = "hgc:loop:1", ["status"] = "done" }) };
        var left = Assert.Single(Overlay.Apply("/api/loops", loops, pending, _ => null).AsArray());
        Assert.Equal("personal:loop:1", (string?)left!["gid"]);
        Assert.True(new LoopRef(0, "hgc:loop:1").Is(loops[1]));
        Assert.False(new LoopRef(0, "hgc:loop:1").Is(loops[0]));
        Assert.True(new LoopRef(1).Is(loops[0]));
    }

    [Fact]
    public void OfflineExchangesShowAtTheEndOfTheConversation()
    {
        var thread = new JsonObject { ["messages"] = new JsonArray(new JsonObject { ["id"] = 5, ["topicId"] = 3, ["role"] = "user", ["text"] = "hi" }) };
        var pending = new List<PendingOp>
        {
            new("x", DateTimeOffset.UtcNow, "exchange", new JsonObject { ["question"] = "What's on tomorrow?", ["answer"] = "Dentist at 9.", ["source"] = "app.offline" }),
        };
        var messages = Overlay.Apply("/api/thread?limit=100", thread, pending, _ => null)["messages"]!.AsArray();
        Assert.Equal(3, messages.Count);
        Assert.Equal("Dentist at 9.", (string?)messages[2]!["text"]);
        Assert.Equal("app.offline", (string?)messages[2]!["source"]);
        Assert.Equal(3L, Overlay.Id(messages[2]!["topicId"]));
    }

    // ---- the rule layer --------------------------------------------------------------------

    [Fact]
    public async Task RemindersSetAnAlarmAndJoinTheJournal()
    {
        var answer = await Rules("remind me to call mom at 5 pm");
        Assert.Contains("call mom", answer!.Text, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(("Call mom", new DateTime(2026, 11, 23, 17, 0, 0)), _phone.Reminders.Single());
        var op = _store.Pending().Single();
        Assert.Equal("reminder.add", op.Kind);
        Assert.Equal("2026-11-23 17:00", (string?)op.Data["when"]);
    }

    [Theory]
    [InlineData("add milk to my shopping list", "shopping", "milk")]
    [InlineData("put batteries on the grocery list", "shopping", "batteries")]
    [InlineData("take a note the garage code is 4826", "notes", "The garage code is 4826")]
    public async Task ListItemsAreQueued(string said, string list, string item)
    {
        await Rules(said);
        var op = _store.Pending().Single();
        if (list == "shopping")
        {
            Assert.Equal("shopping.add", op.Kind);  // Delta's own list, not Home Assistant's
            Assert.Equal(item, (string?)op.Data["name"]);
        }
        else
        {
            Assert.Equal("todo.add", op.Kind);
            Assert.Equal(list, (string?)op.Data["list"]);
            Assert.Equal(item, (string?)op.Data["item"]);
        }
    }

    [Fact]
    public void ShoppingChangedOfflineShowsOnTheList()
    {
        var view = new JsonObject
        {
            ["count"] = 2,
            ["groups"] = new JsonArray(new JsonObject
            {
                ["key"] = "grocery", ["title"] = "Grocery", ["kind"] = "grocery",
                ["items"] = new JsonArray(
                    new JsonObject { ["id"] = 1, ["name"] = "Cheese and crackers", ["quantity"] = "", ["note"] = "", ["store"] = "" },
                    new JsonObject { ["id"] = 2, ["name"] = "Beans", ["quantity"] = "", ["note"] = "", ["store"] = "" }),
            }),
            ["buyAgain"] = new JsonArray(new JsonObject { ["key"] = "milk", ["name"] = "Milk" }),
            ["recent"] = new JsonArray(),
        };
        var (id, reference) = _store.NewLocalId();
        var pending = new List<PendingOp>
        {
            new("a", DateTimeOffset.UtcNow, "shopping.status", new JsonObject { ["id"] = 1, ["status"] = "bought" }),
            new("b", DateTimeOffset.UtcNow, "shopping.add", new JsonObject { ["ref"] = reference, ["name"] = "Milk", ["quantity"] = "a gallon" }),
            new("c", DateTimeOffset.UtcNow, "shopping.add", new JsonObject { ["name"] = "beans", ["quantity"] = "3 cans" }),  // on it already
        };
        var shown = Overlay.Apply("/api/shopping", view, pending, _store.LocalIdOf);

        var groups = shown["groups"]!.AsArray();
        Assert.Equal(["Just added", "Grocery"], groups.Select(g => (string?)g!["title"]));
        Assert.Equal(id, Overlay.Id(groups[0]!["items"]![0]!["id"]));
        Assert.Equal("3 cans", (string?)groups[1]!["items"]![0]!["quantity"]);
        Assert.Equal("Cheese and crackers", (string?)shown["recent"]![0]!["name"]);
        Assert.Empty(shown["buyAgain"]!.AsArray());  // it's on the list now
        Assert.Equal(2, (int?)shown["count"]);
    }

    [Fact]
    public void WhatsChangedOnOneShoppingListDoesntShowOnTheOther()
    {
        JsonObject List(string of, string what) => new()
        {
            ["in"] = of,
            ["groups"] = new JsonArray(new JsonObject { ["key"] = "other", ["items"] = new JsonArray(new JsonObject { ["id"] = 1, ["name"] = what }) }),
        };
        var pending = new List<PendingOp>
        {
            new("a", DateTimeOffset.UtcNow, "shopping.status", new JsonObject { ["id"] = 1, ["status"] = "bought", ["in"] = "household" }),
            new("b", DateTimeOffset.UtcNow, "shopping.add", new JsonObject { ["name"] = "Beans" }),
        };
        var house = Overlay.Apply("/api/shopping", List("household", "Milk"), pending, _store.LocalIdOf);
        Assert.Equal("Beans", (string?)Assert.Single(house["groups"]!.AsArray())!["items"]![0]!["name"]);
        var own = Overlay.Apply("/api/shopping?in=personal", List("personal", "Candles"), pending, _store.LocalIdOf);
        Assert.Equal("Candles", (string?)Assert.Single(own["groups"]!.AsArray())!["items"]![0]!["name"]);
    }

    [Fact]
    public async Task GotThemOfflineChecksOffByName()
    {
        await _tools.RunAsync("addToList", new JsonObject { ["list"] = "shopping", ["item"] = "Cheese and crackers" });
        var answer = await _tools.RunAsync("gotShopping", new JsonObject { ["items"] = "the cheese, eggs, bread" });
        Assert.Contains("Checked off: Cheese and crackers, Eggs.", answer);
        Assert.Contains("Not on the shopping list: bread.", answer);
        Assert.Equal(["shopping.add", "shopping.got", "shopping.got"], _store.Pending().Select(o => o.Kind));
        Assert.DoesNotContain("Eggs", _tools.List("shopping"));
    }

    [Fact]
    public async Task AnotherWorkspacesListTakesItemsByItsNameInTheSnapshot()
    {
        var snapshot = Snapshot();
        snapshot["lists"]!["errands (hgc)"] = new JsonArray(new JsonObject { ["summary"] = "Print the agendas" });
        _store.SaveSnapshot(snapshot);
        var answer = await _tools.RunAsync("addToList", new JsonObject { ["list"] = "Errands (HGC)", ["item"] = "Buy name tags" });
        Assert.Equal("Added \"Buy name tags\" to the errands (hgc) list.", answer);
        var op = Assert.Single(_store.Pending());
        Assert.Equal("todo.add", op.Kind);
        Assert.Equal("errands (hgc)", (string?)op.Data!["list"]);  // Delta sends it to HGC, as its errands
        Assert.Contains("Buy name tags", _tools.List("errands (hgc)"));
        Assert.Contains("errands (hgc)", await _tools.RunAsync("addToList", new JsonObject { ["list"] = "nowhere", ["item"] = "x" }));
    }

    [Fact]
    public async Task RememberWritesAThirdPersonFact()
    {
        await Rules("remember that my nephew Milo loves Lego");
        Assert.Equal("Jordan's nephew Milo loves Lego.", _changes.Facts.Single());
    }

    [Theory]
    [InlineData("set a timer for 10 minutes", 600)]
    [InlineData("set a 5 minute timer", 300)]
    [InlineData("timer for 90 seconds", 90)]
    [InlineData("start a timer for an hour and a half", 5400)]
    public async Task Timers(string said, int seconds)
    {
        await Rules(said);
        Assert.Equal(TimeSpan.FromSeconds(seconds), _phone.Timers.Single());
    }

    [Theory]
    [InlineData("set an alarm for 6:45 am", 6, 45)]
    [InlineData("wake me up at 7", 19, 0)]      // 3 PM now: the next 7 is this evening
    [InlineData("set an alarm for 2", 2, 0)]    // 2 PM has passed and 2 AM is next
    [InlineData("alarm at noon", 12, 0)]
    public async Task Alarms(string said, int hour, int minute)
    {
        await Rules(said);
        Assert.Equal(new TimeOnly(hour, minute), _phone.Alarms.Single());
    }

    [Fact]
    public async Task ScheduleQuestionsAnswerFromTheSnapshot()
    {
        var answer = await Rules("what's on my calendar tomorrow");
        Assert.Contains("Tomorrow (Tuesday Nov 24)", answer!.Text);
        Assert.Contains("9:00 AM-10:00 AM Dentist at Main St", answer.Text);
    }

    [Theory]
    [InlineData("What's my day look like?", "Today (Monday Nov 23)")]
    [InlineData("what does my day look like tomorrow", "Tomorrow (Tuesday Nov 24)")]
    [InlineData("how does tomorrow look", "Tomorrow (Tuesday Nov 24)")]
    [InlineData("what does my week look like", "Sunday Nov 29")]
    public async Task DayQuestionsUseTheSchedule(string said, string expected)
    {
        Assert.Contains(expected, (await Rules(said))!.Text);
    }

    [Fact]
    public async Task ListQuestionsIncludeItemsAddedOffline()
    {
        await Rules("add milk to my shopping list");
        var answer = await Rules("what's on my shopping list");
        Assert.Contains("Eggs", answer!.Text);
        Assert.Contains("milk", answer.Text);
    }

    [Fact]
    public async Task OpenQuestionsAreLeftToTheModels()
    {
        Assert.Null(await Rules("who won the game last night"));
        Assert.Null(await Rules("what should I get Milo for his birthday"));
        // Patterns must understand the whole sentence, not just its start.
        Assert.Null(await Rules("what do I have going on tomorrow with Sam"));
        Assert.Null(await Rules("what's on my shopping list for the party"));
        Assert.Null(await Rules("what do I owe Sam and when is it due"));
    }

    [Theory]
    [InlineData("what do I owe Sam?", "You owe Sam one thing: Send the photos.")]
    [InlineData("what do I owe to sam", "You owe Sam one thing: Send the photos.")]
    [InlineData("what am I waiting on from Ana", "You're waiting on Ana one thing: The quote for the deck.")]
    [InlineData("what does Ana owe me?", "You're waiting on Ana one thing: The quote for the deck.")]
    [InlineData("what do I owe Greta", "You don't owe Greta anything.")]
    [InlineData("what do I owe", "You owe 1 thing. Newest: Sam: Send the photos.")]
    [InlineData("what do I owe people", "You owe 1 thing. Newest: Sam: Send the photos.")]
    public async Task LoopQuestionsAnswerForTheUserAndFilterByPerson(string said, string expected)
    {
        Assert.Equal(expected, (await Rules(said))!.Text);
    }

    [Fact]
    public async Task LongLoopListsNameTheNewestAndPointToTheTab()
    {
        var snapshot = _store.LoadSnapshot()!;
        var loops = (JsonArray)snapshot["loops"]!;
        for (var i = 0; i < 6; i++)
        {
            loops.Add(new JsonObject { ["id"] = 100 + i, ["direction"] = "mine", ["person"] = "Greta Lindqvist", ["what"] = $"Task {i}.", ["since"] = $"2026-11-2{i}T10:00:00Z" });
        }
        _store.SaveSnapshot(snapshot);
        var answer = (await Rules("what do I owe Greta"))!.Text;
        Assert.Equal("You owe Greta Lindqvist 6 things: Task 5, Task 4 and Task 3, and 3 more on the To-dos tab.", answer);
    }

    // ---- local tools -----------------------------------------------------------------------

    [Fact]
    public void NotebookSearchFindsRelatedFacts()
    {
        var found = _tools.Relevant("what should I get my nephew for his birthday", 3);
        Assert.Contains(found, f => f.Contains("Milo", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ClosingALoopByPerson()
    {
        var result = await _tools.RunAsync("closeLoop", new JsonObject { ["match"] = "Sam photos" });
        Assert.StartsWith("Marked done", result);
        Assert.Equal((11L, "done"), _changes.LoopStatuses.Single());
    }

    [Fact]
    public async Task BadToolArgumentsComeBackAsText()
    {
        Assert.Contains("HH:MM", await _tools.RunAsync("setAlarm", new JsonObject { ["time"] = "seven" }));
        Assert.Contains("already passed", await _tools.RunAsync("setReminder", new JsonObject { ["task"] = "x", ["when"] = "2026-11-23 09:00" }));
        Assert.Empty(_phone.Alarms);
    }

    // ---- the on-device agent ---------------------------------------------------------------

    [Fact]
    public async Task AgentLooksUpThenAnswers()
    {
        var model = new ScriptedModel(
            """{"tool": "getLoops", "args": {"direction": "mine"}}""",
            """{"answer": "You owe Sam the photos."}""");
        var agent = new OnDeviceAgent(model, _tools, () => _store.LoadSnapshot());
        var answer = await agent.AnswerAsync("what do I owe Sam", Now, [], null, default);
        Assert.Equal("You owe Sam the photos.", answer!.Text);
        Assert.Equal(["getLoops"], answer.Tools);
        Assert.Contains("Tool result (getLoops): The user owes (1): Sam: Send the photos.", model.Prompts[1]);
        Assert.Contains("Jordan", model.Systems[0]);
    }

    [Fact]
    public async Task AgentActionsReturnTheirConfirmation()
    {
        var model = new ScriptedModel("```json\n{\"tool\": \"setReminder\", \"args\": {\"task\": \"Buy a gift for Milo\", \"when\": \"2026-11-24 18:00\"}}\n```");
        var agent = new OnDeviceAgent(model, _tools, () => _store.LoadSnapshot());
        var answer = await agent.AnswerAsync("remind me tomorrow evening to buy Milo's gift", Now, [], null, default);
        Assert.StartsWith("Reminder set", answer!.Text);
        Assert.Single(_phone.Reminders);
    }

    [Fact]
    public async Task AgentNeverActsOnAQuestion()
    {
        // What happened on the phone: a question, and the model saved a note from the previous exchange.
        var model = new ScriptedModel("""{"tool": "addToList", "args": {"list": "notes", "item": "Tell Greta whether anyone signed up for the bake sale"}}""");
        var agent = new OnDeviceAgent(model, _tools, () => _store.LoadSnapshot());
        Assert.Null(await agent.AnswerAsync("what time does target open?", Now, [("user", "what do I owe Greta"), ("assistant", "You owe Greta…")], null, default));
        Assert.Empty(_store.Pending());
    }

    [Theory]
    [InlineData("add batteries to the shopping list", "addToList", """{"list": "shopping", "item": "batteries"}""", true)]
    [InlineData("add batteries to the shopping list", "addToList", """{"list": "shopping", "item": "milk"}""", false)]
    [InlineData("what time does target open?", "addToList", """{"list": "notes", "item": "target hours"}""", false)]
    [InlineData("wake me at 6", "setAlarm", """{"time": "06:00"}""", true)]
    [InlineData("what's on tomorrow", "setAlarm", """{"time": "06:00"}""", false)]
    [InlineData("I sent Sam the photos, mark it done", "closeLoop", """{"match": "Sam photos"}""", true)]
    [InlineData("did Sam send the photos?", "closeLoop", """{"match": "Ana quote"}""", false)]
    public void ActionsNeedARequestAndItsWords(string said, string tool, string args, bool allowed)
    {
        Assert.Equal(allowed, OnDeviceAgent.ActionAsked(said, tool, (JsonObject)JsonNode.Parse(args)!));
    }

    [Fact]
    public async Task AgentThatCantAnswerReturnsNull()
    {
        var agent = new OnDeviceAgent(new ScriptedModel("""{"answer": "UNKNOWN"}"""), _tools, () => _store.LoadSnapshot());
        Assert.Null(await agent.AnswerAsync("who won the game", Now, [], null, default));
    }

    [Theory]
    [InlineData("Sorry, I can't check opening hours, since I don't have real-time information about stores.")]
    [InlineData("I don't have real-time information, so I can't say who holds that office today. A news site would know.")]
    [InlineData("As an AI, I can't browse the internet.")]
    public async Task ModelRefusalsInItsOwnWordsCountAsCantAnswer(string reply)
    {
        var agent = new OnDeviceAgent(new ScriptedModel(reply), _tools, () => _store.LoadSnapshot());
        Assert.Null(await agent.AnswerAsync("who is president", Now, [], null, default));
    }

    [Fact]
    public async Task OrdinaryAnswersAreKept()
    {
        var agent = new OnDeviceAgent(new ScriptedModel("""{"answer": "You have the dentist at 9 tomorrow."}"""), _tools, () => _store.LoadSnapshot());
        Assert.Equal("You have the dentist at 9 tomorrow.", (await agent.AnswerAsync("what's tomorrow", Now, [], null, default))!.Text);
    }

    [Fact]
    public async Task AgentContextHasPinnedFactsAndToday()
    {
        var model = new ScriptedModel("""{"answer": "ok"}""");
        await new OnDeviceAgent(model, _tools, () => _store.LoadSnapshot()).AnswerAsync("hello", Now, [("user", "earlier q"), ("assistant", "earlier a")], null, default);
        Assert.Contains("About the user: Jordan is allergic to peanuts.", model.Prompts[0]);
        Assert.Contains("Today (Monday Nov 23)", model.Prompts[0]);
        Assert.Contains("Delta: earlier a", model.Prompts[0]);
    }

    // ---- Claude direct's history ----------------------------------------------------------

    [Fact]
    public void HistoryForClaudeStartsWithTheUserAndAlternates()
    {
        var turns = ConversationHistory.Alternating(
        [
            ("assistant", "a brief"), ("user", "q1"), ("user", "q1 again"), ("assistant", "a1"), ("user", "unanswered"),
        ]);
        Assert.Equal([("user", "q1\n\nq1 again"), ("assistant", "a1")], turns);
    }

    // ---- helpers ---------------------------------------------------------------------------

    private Task<LocalAnswer?> Rules(string said) => RuleAssistant.TryAnswerAsync(said, _tools, "Jordan", Now, default);

    private static JsonObject Snapshot() => new()
    {
        ["generated"] = Now.AddHours(-1).ToString("o"),
        ["userName"] = "Jordan",
        ["facts"] = new JsonArray(
            new JsonObject { ["id"] = 1, ["text"] = "Jordan is allergic to peanuts.", ["pinned"] = true },
            new JsonObject { ["id"] = 2, ["text"] = "Jordan's nephew Milo's birthday is March 21 and he loves Lego.", ["pinned"] = false }),
        ["memories"] = new JsonArray(),
        ["loops"] = new JsonArray(
            new JsonObject { ["id"] = 11, ["direction"] = "mine", ["person"] = "Sam", ["what"] = "Send the photos" },
            new JsonObject { ["id"] = 12, ["direction"] = "theirs", ["person"] = "Ana", ["what"] = "The quote for the deck" }),
        ["schedule"] = new JsonObject
        {
            ["days"] = new JsonArray(new JsonObject
            {
                ["date"] = "2026-11-24",
                ["items"] = new JsonArray(new JsonObject { ["title"] = "Dentist", ["time"] = "9:00 AM", ["end"] = "10:00 AM", ["location"] = "Main St" }),
            }),
        },
        ["lists"] = new JsonObject { ["shopping"] = new JsonArray(new JsonObject { ["summary"] = "Eggs" }) },
        ["people"] = new JsonArray(),
    };

    private sealed class FakeChanges(OfflineStore store) : IDeltaChanges
    {
        public List<string> Facts { get; } = [];
        public List<(long, string)> LoopStatuses { get; } = [];

        public Task<long?> AddFactAsync(string text, long? topicId = null, CancellationToken ct = default)
        {
            Facts.Add(text);
            return Task.FromResult<long?>(-1);
        }

        public Task<long> AddLoopAsync(string direction, string person, string what, string? due = null, CancellationToken ct = default, string? deadline = null) =>
            Task.FromResult(-1L);

        public Task SetLoopStatusAsync(LoopRef id, string status, CancellationToken ct = default)
        {
            LoopStatuses.Add((id.Id, status));
            return Task.CompletedTask;
        }

        public Task RecordAsync(string kind, JsonObject data, CancellationToken ct = default)
        {
            store.Enqueue(kind, data);
            return Task.CompletedTask;
        }
    }

    private sealed class FakePhone : IPhoneActions
    {
        public List<TimeOnly> Alarms { get; } = [];
        public List<TimeSpan> Timers { get; } = [];
        public List<(string, DateTime)> Reminders { get; } = [];

        public Task SetAlarmAsync(TimeOnly time, string label)
        {
            Alarms.Add(time);
            return Task.CompletedTask;
        }

        public Task SetTimerAsync(TimeSpan length, string label)
        {
            Timers.Add(length);
            return Task.CompletedTask;
        }

        public Task<string> ScheduleReminderAsync(string task, DateTime when)
        {
            Reminders.Add((task, when));
            return Task.FromResult("alarm");
        }
    }

    private sealed class ScriptedModel(params string[] replies) : IOnDeviceModel
    {
        private int _next;
        public List<string> Prompts { get; } = [];
        public List<string> Systems { get; } = [];

        public string Name => "scripted";

        public Task<bool> CanAnswerAsync(CancellationToken ct) => Task.FromResult(true);

        public Task<string> GenerateAsync(string system, string prompt, CancellationToken ct)
        {
            Systems.Add(system);
            Prompts.Add(prompt);
            return Task.FromResult(replies[Math.Min(_next++, replies.Length - 1)]);
        }
    }
}
