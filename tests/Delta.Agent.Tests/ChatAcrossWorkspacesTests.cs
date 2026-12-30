using System.Text.Json;
using System.Text.Json.Nodes;
using Delta.Agent;
using Delta.Agent.Compartments;
using Delta.Agent.Picture;
using Delta.Sealing;
using Delta.Workspaces;
using Delta.Workspaces.Spoke;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Delta.Agent.Tests;

/// <summary>
/// Chat without an engine of its own (docs/orchestrator.md): its tools and context reach every workspace, not just the
/// default. Reads fan out to every Open, connected workspace, each part under its name and label; acting goes to the default
/// or the workspace named; the turn's words, files and cards go with the tool call and come back; the model is told which
/// workspaces there are; questions into a workspace are held to its In; people and "when you talk to" reminders come from
/// every workspace's records.
/// </summary>
public sealed class ChatAcrossWorkspacesTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "delta-chat-ws-" + Guid.NewGuid().ToString("N"));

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

    // ---- what a workspace may run for Delta ----------------------------------------------------------------------------

    [Fact]
    public void ReadDraftAndActAreOneRuleForEveryTool()
    {
        // Read: every tool that only reads, not a short list.
        foreach (var reads in new[] { "searchEmails", "aboutPerson", "packages", "spending", "trips", "openLoops", "homeThermostatStatus" })
        {
            Assert.True(ToolAccess.Allowed(ToolAccess.Read, reads), reads);
        }
        Assert.False(ToolAccess.Allowed(ToolAccess.Read, "draftReply"));
        Assert.False(ToolAccess.Allowed(ToolAccess.Read, "addTodo"));
        // Draft: that and drafting, still nothing that acts.
        Assert.True(ToolAccess.Allowed(ToolAccess.Draft, "draftReply"));
        Assert.True(ToolAccess.Allowed(ToolAccess.Draft, "searchEmails"));
        Assert.False(ToolAccess.Allowed(ToolAccess.Draft, "addTodo"));
        Assert.False(ToolAccess.Allowed(ToolAccess.Draft, "homeTurnOff"));
        // Act: everything; an unknown level is read.
        Assert.True(ToolAccess.Allowed(ToolAccess.Act, "addTodo"));
        Assert.False(ToolAccess.Allowed("sideways", "draftReply"));
        Assert.Equal(ToolAccess.Act, ToolAccess.Level("brandNewTool"));  // a tool not known to read counts as acting
    }

    [Fact]
    public void FilesGoWithAToolCallAndComeBackTheSame()
    {
        var attached = new List<AskAttachment> { new("image", "image/jpeg", "AAAA", null, "receipt.jpg"), new("text", null, null, "hello", null) };
        var json = DeltaTools.AttachmentsJson(attached);
        Assert.Equal(attached, DeltaTools.AttachmentsFrom(JsonNode.Parse(json.ToJsonString())));
        Assert.Empty(DeltaTools.AttachmentsFrom(null));
        Assert.Empty(DeltaTools.AttachmentsFrom(new JsonObject()));
    }

    // ---- chat's tools across the workspaces -----------------------------------------------------------------------------

    [Fact]
    public async Task ReadsComeFromEveryOpenWorkspaceAndActingGoesWhereItIsSent()
    {
        await using var delta = await Orchestrator.StartAsync(_dir);
        var personal = delta.Workspace("personal", new WorkspaceSettings { Out = "full", Actions = ToolAccess.Act },
            ["searchEmails", "addTodo", "saveNote"], card: true);
        var hgc = delta.Workspace("hgc", new WorkspaceSettings { Out = "full", Actions = ToolAccess.Act }, ["searchEmails", "addTodo"]);
        delta.Workspace("work", WorkspaceSettings.Default, []);
        delta.Workspace("away", new WorkspaceSettings { Out = "full" }, [], polls: false);  // Open, but not connected
        await delta.OnlineAsync("personal", "hgc", "work");

        var tools = delta.Get<DeltaTools>();
        await tools.RefreshRemoteAsync();
        Assert.Equal(1, personal.Asked("tools"));
        await tools.RefreshRemoteAsync();
        Assert.Equal(1, personal.Asked("tools"));  // kept, not asked every turn
        Assert.Equal(0, delta.Asked("work", "tools"));  // a Sealed workspace has no tools for Delta

        // The tools offered: each once; one that acts takes which workspace, among those that may.
        var offered = tools.Definitions.Select(t => t.TryPickTool(out var tool) ? tool : null).OfType<Anthropic.Models.Messages.Tool>().ToList();
        Assert.Single(offered, t => t.Name == "searchEmails");
        var addTodo = Assert.Single(offered, t => t.Name == "addTodo");
        var which = addTodo.InputSchema.Properties![DeltaTools.WorkspaceInput];
        Assert.Equal(["personal", "hgc"], which.GetProperty("enum").EnumerateArray().Select(e => e.GetString()));
        Assert.False(Assert.Single(offered, t => t.Name == "saveNote").InputSchema.Properties!.ContainsKey(DeltaTools.WorkspaceInput));  // only the default has it
        Assert.DoesNotContain(offered, t => t.Name == "searchEmails" && t.InputSchema.Properties!.ContainsKey(DeltaTools.WorkspaceInput));

        // A read: from both, each under its name and carrying its own label; the one that isn't connected is said to be missing.
        var cards = tools.CollectCards();
        var labels = tools.CollectLabels();
        tools.Hear("did the dentist write?");
        var found = await tools.RunAsync("searchEmails", Input(new { query = "dentist" }), CancellationToken.None);
        Assert.Contains("From the personal workspace:\npersonal ran searchEmails", found);
        Assert.Contains("From the hgc workspace:\nhgc ran searchEmails", found);
        Assert.Contains("away isn't connected right now", found);
        Assert.Contains("personal", labels.Value.Parts);
        Assert.Contains("hgc", labels.Value.Parts);
        Assert.DoesNotContain("work", labels.Value.Parts);
        Assert.Equal("dentist", (string?)hgc.Last("searchEmails")!["input"]!["query"]);
        Assert.Equal("did the dentist write?", (string?)hgc.Last("searchEmails")!["said"]);
        // The card it made there comes back to show under the reply, marked as that workspace's.
        var card = Assert.Single(cards);
        Assert.Equal(("package", "personal"), ((string?)card["kind"], (string?)card["in"]));

        // Acting: in the workspace named (the input isn't passed on), else the default.
        Assert.StartsWith("hgc ran addTodo", await tools.RunAsync("addTodo", Input(new { text = "Bulletin", workspace = "hgc" }), CancellationToken.None));
        Assert.False(hgc.Last("addTodo")!["input"]!.AsObject().ContainsKey(DeltaTools.WorkspaceInput));
        Assert.Equal(0, personal.Asked("tool", "addTodo"));
        Assert.StartsWith("personal ran addTodo", await tools.RunAsync("addTodo", Input(new { text = "Milk" }), CancellationToken.None));
        Assert.Equal(1, hgc.Asked("tool", "addTodo"));
        Assert.Contains("askWorkspace", await tools.RunAsync("addTodo", Input(new { text = "x", workspace = "work" }), CancellationToken.None));
        Assert.StartsWith("Failed", await tools.RunAsync("addTodo", Input(new { text = "x", workspace = "nowhere" }), CancellationToken.None));

        // A note with a photo: the photo goes with it (only to a tool that keeps files).
        tools.Attached([new AskAttachment("image", "image/jpeg", "AAAA", null, "receipt.jpg")]);
        await tools.RunAsync("saveNote", Input(new { text = "the receipt" }), CancellationToken.None);
        var sent = DeltaTools.AttachmentsFrom(personal.Last("saveNote")!["attachments"]);
        Assert.Equal("AAAA", Assert.Single(sent).Data);
        await tools.RunAsync("addTodo", Input(new { text = "Eggs" }), CancellationToken.None);
        Assert.Null(personal.Last("addTodo")!["attachments"]);

        // The model is told which workspaces there are, which is the default, and which isn't connected.
        var prompt = tools.WorkspacesPrompt();
        Assert.Contains("personal (Open: you see its data in full, and may act in it; the default)", prompt);
        Assert.Contains("work (Sealed: you never see its data)", prompt);
        Assert.Contains("away (Open: you see its data in full, and may only read it)", prompt);
        Assert.Contains("askWorkspace", prompt);
        Assert.Equal(prompt, tools.WorkspacesPrompt());  // the same every turn: the prompt's cache holds
        var now = tools.WorkspacesNow();
        Assert.StartsWith("Not connected right now: away", now);
        Assert.DoesNotContain("hgc", now);
    }

    [Fact]
    public async Task WhatsForTheHouseGoesThereAndTheUsersOwnThingsNeverDoUnasked()
    {
        await using var delta = await Orchestrator.StartAsync(_dir);
        var act = new WorkspaceSettings { Out = "full", Actions = ToolAccess.Act };
        string[] has = ["addTodo", "completeTodo", "addShopping", "saveNote", "homeControl", "createCalendarEvent", "rememberForHouse"];
        var personal = delta.Workspace("personal", act, has);
        var household = delta.Workspace("household", act, has);
        await delta.OnlineAsync("personal", "household");
        var tools = delta.Get<DeltaTools>();
        await tools.RefreshRemoteAsync();
        async Task<string> Run(string tool, object input) => await tools.RunAsync(tool, Input(input), CancellationToken.None);

        // Until a house is chosen, everything is the default's, as before.
        Assert.StartsWith("personal ran addShopping", await Run("addShopping", new { items = "milk" }));
        Assert.DoesNotContain("; the house)", tools.WorkspacesPrompt());
        bool Offered(string tool) => tools.Definitions.Any(t => t.TryPickTool(out var one) && one.Name == tool);
        Assert.False(Offered("rememberForHouse"));

        delta.Get<DeltaOptions>().HouseWorkspace = "household";
        Assert.StartsWith("household ran addShopping", await Run("addShopping", new { items = "milk" }));
        // Only the house's workspace remembers for the house, even told otherwise.
        Assert.True(Offered("rememberForHouse"));
        Assert.StartsWith("household ran rememberForHouse", await Run("rememberForHouse", new { fact = "The shutoff is behind the stairs" }));
        Assert.StartsWith("Failed", await Run("rememberForHouse", new { fact = "The shutoff is behind the stairs", workspace = "personal" }));
        Assert.StartsWith("household ran homeControl", await Run("homeControl", new { command = "turn off the lamp" }));
        Assert.StartsWith("household ran addTodo", await Run("addTodo", new { list = "Groceries", item = "eggs" }));
        foreach (var (tool, input) in new (string, object)[] { ("saveNote", new { text = "a gift idea for Robin" }), ("addTodo", new { item = "call the dentist" }),
            ("addTodo", new { list = "reminders", item = "renew the passport" }), ("createCalendarEvent", new { title = "Dentist" }) })
        {
            Assert.StartsWith($"personal ran {tool}", await Run(tool, input));
        }
        // Something new goes where others see it only on the user's own words, which the model quotes and which must be theirs.
        tools.Hear("Remind both of us to take the bins out");
        Assert.StartsWith("household ran addTodo", await Run("addTodo", new { item = "take the bins out", workspace = "household", forEveryone = "both of us" }));
        Assert.False(household.Last("addTodo")!["input"]!.AsObject().ContainsKey(DeltaTools.EveryoneInput));
        tools.Hear("Dinner with Robin on Friday at 7");
        foreach (var words in new[] { null, "", "for everyone", "dinner with robin" })
        {
            var kept = await Run("createCalendarEvent", new { summary = "Dinner with Robin", workspace = "household", forEveryone = words });
            Assert.StartsWith("personal ran createCalendarEvent", kept);
            Assert.Contains("Kept in personal", kept);
        }
        Assert.Equal(0, household.Asked("tool", "createCalendarEvent"));
        // Their yes to an offer counts, and what they said a message ago; what's already there is changed where it is.
        tools.Hear("Yes, please!");
        Assert.StartsWith("household ran createCalendarEvent", await Run("createCalendarEvent", new { summary = "Dinner", workspace = "household", forEveryone = "yes please" }));
        tools.HearBefore(["Put it on the family calendar"]);
        Assert.StartsWith("household ran createCalendarEvent", await Run("createCalendarEvent", new { summary = "Dinner", workspace = "household", forEveryone = "the family calendar" }));
        Assert.StartsWith("household ran completeTodo", await Run("completeTodo", new { item = "bins", workspace = "household" }));
        // Asked for by name, tool by tool, the same holds.
        var named = await Run("workspaceTool", new { workspace = "household", tool = "saveNote", input = new { text = "the safe's code" } });
        Assert.StartsWith("personal ran saveNote", named);

        // A list only the house has is the house's; one both have, the user's own; "reminders" is always the user's.
        delta.Get<ListPlaces>().Remember(new Dictionary<string, (string?, string)>
        {
            ["chores"] = ("household", "chores"), ["notes"] = ("personal", "notes"), ["notes (household)"] = ("household", "notes"), ["reminders"] = ("household", "reminders"),
        });
        Assert.StartsWith("Failed: not done", await Run("addTodo", new { list = "chores", item = "vacuum" }));  // nobody said chores
        tools.Hear("add vacuuming to the chores");
        Assert.StartsWith("household ran addTodo", await Run("addTodo", new { list = "chores", item = "vacuum" }));
        Assert.StartsWith("personal ran addTodo", await Run("addTodo", new { list = "notes", item = "x" }));
        tools.Hear("add x to my notes");
        Assert.StartsWith("personal ran addTodo", await Run("addTodo", new { list = "notes", item = "x", workspace = "household" }));
        Assert.StartsWith("personal ran addTodo", await Run("addTodo", new { list = "reminders", item = "x" }));

        // The model is told where each goes, tool by tool and in words.
        string Which(string tool) => tools.Definitions.Select(t => t.TryPickTool(out var one) ? one : null).Single(t => t?.Name == tool)!
            .InputSchema.Properties![DeltaTools.WorkspaceInput].GetProperty("description").GetString()!;
        Assert.Contains("default household", Which("addShopping"));
        Assert.Contains("default personal", Which("saveNote"));
        var prompt = tools.WorkspacesPrompt();
        Assert.Contains("may act in it; the house)", prompt);
        Assert.Contains("offer to put it in household", prompt);
        Assert.Equal(0, household.Asked("tool", "saveNote"));
        Assert.Equal(1, personal.Asked("tool", "addShopping"));
    }

    [Fact]
    public async Task SomeoneWithOnlyTheHouseIsAskedBeforeAnythingOfTheirsIsPutThere()
    {
        await using var delta = await Orchestrator.StartAsync(_dir);
        delta.Get<DeltaOptions>().HouseWorkspace = "household";
        var act = new WorkspaceSettings { Out = "full", Actions = ToolAccess.Act };
        var household = delta.Workspace("household", act, ["addTodo", "saveNote", "homeControl"]);
        await delta.OnlineAsync("household");
        var tools = delta.Get<DeltaTools>();
        await tools.RefreshRemoteAsync();
        Assert.Contains("others at home may see", await tools.RunAsync("saveNote", Input(new { text = "a gift idea" }), CancellationToken.None));
        Assert.Equal(0, household.Asked("tool", "saveNote"));
        tools.Hear("Save the wifi name for the whole house");
        Assert.StartsWith("Failed: not done", await tools.RunAsync("saveNote", Input(new { text = "the wifi name", workspace = "household" }), CancellationToken.None));
        Assert.StartsWith("household ran saveNote", await tools.RunAsync("saveNote", Input(new { text = "the wifi name", workspace = "household", forEveryone = "for the whole house" }), CancellationToken.None));
        Assert.Contains("no personal workspace yet", tools.WorkspacesPrompt());

        // Shopping they may see and not change doesn't land in a list only they see.
        delta.Workspace("personal", act, ["addShopping", "homeControl"]);
        await delta.OnlineAsync("personal");
        await tools.RefreshRemoteAsync();
        Assert.StartsWith("Failed: this goes in the household workspace", await tools.RunAsync("addShopping", Input(new { items = "milk" }), CancellationToken.None));
    }

    [Fact]
    public async Task AWorkspaceThatIsSlowNeverHoldsUpATurn()
    {
        await using var delta = await Orchestrator.StartAsync(_dir);
        delta.Workspace("personal", new WorkspaceSettings { Out = "full", Actions = ToolAccess.Act }, [], answers: false);
        await delta.OnlineAsync("personal");
        var tools = delta.Get<DeltaTools>();

        var refresh = tools.RefreshRemoteAsync();
        await Task.Delay(200);
        Assert.False(refresh.IsCompleted);  // still waiting on the workspace, in the background
        // Meanwhile the turn has tools: this program's own that the workspace may run (every engine is the same program).
        var names = tools.Definitions.Select(t => t.TryPickTool(out var tool) ? tool.Name : "").ToList();
        Assert.Contains("searchEmails", names);
        Assert.Contains("addTodo", names);
        Assert.Contains("searchMemory", names);  // Delta's own
        Assert.Equal(1, delta.Asked("personal", "tools"));
        _ = tools.RefreshRemoteAsync();
        Assert.Equal(1, delta.Asked("personal", "tools"));  // already being asked: not asked twice
    }

    [Fact]
    public async Task AReadOnlyWorkspaceIsOfferedEveryToolThatReadsAndNothingElse()
    {
        await using var delta = await Orchestrator.StartAsync(_dir);
        var board = delta.Workspace("board", new WorkspaceSettings { Out = "full", Actions = ToolAccess.Draft }, null);
        await delta.OnlineAsync("board");
        var tools = delta.Get<DeltaTools>();
        await tools.RefreshRemoteAsync();
        var names = tools.Definitions.Select(t => t.TryPickTool(out var tool) ? tool.Name : "").ToList();
        Assert.Contains("aboutPerson", names);
        Assert.Contains("packages", names);
        Assert.Contains("draftReply", names);  // it may draft
        Assert.DoesNotContain("addTodo", names);
        Assert.Equal(1, board.Asked("tools"));
    }

    // ---- questions into a workspace -------------------------------------------------------------------------------------

    [Fact]
    public async Task AQuestionCarriesOnlyWhatTheWorkspaceMayReceive()
    {
        await using var delta = await Orchestrator.StartAsync(_dir);
        delta.Workspace("work", WorkspaceSettings.Default, []);
        delta.Workspace("hgc", new WorkspaceSettings { Out = "full" }, []);
        delta.Workspace("personal", new WorkspaceSettings { Out = "full" }, [], polls: false);
        delta.Get<PictureStore>().Apply("personal", new HashSet<string> { "personal" }, 1,
            [Person("personal", "p1", "Robin Park", "spouse"), Person("personal", "p2", "Jordan Doe", null, me: true)], DateTimeOffset.Now);
        var ingress = delta.Get<WorkspaceIngress>();
        var cleaner = delta.Cleaner;

        // Into a workspace that lets everything in: as it is, no cleaning.
        Assert.Equal(("Is Robin free Thursday?", (string?)null), await ingress.PrepareAsync("hgc", "Is Robin free Thursday?", Label.Delta, CancellationToken.None));
        Assert.Empty(cleaner.Saw);

        // Into Sealed work: a person from Personal may not go in; the user's own name may.
        Assert.Contains("Robin", ingress.ForbiddenNames("work", WorkspaceSettings.Default));
        Assert.Contains("Robin Park", ingress.ForbiddenNames("work", WorkspaceSettings.Default));
        Assert.DoesNotContain("Jordan", ingress.ForbiddenNames("work", WorkspaceSettings.Default));
        cleaner.Next = ["Is Thursday 2-4 free?"];
        var (question, problem) = await ingress.PrepareAsync("work", "Is Thursday 2-4 free? I want to take robin to the dentist", Label.Delta, CancellationToken.None);
        Assert.Equal(("Is Thursday 2-4 free?", (string?)null), (question, problem));
        var (_, rules, mustNot) = Assert.Single(cleaner.Saw);
        Assert.Contains("personal life", rules);
        Assert.Contains("Robin", mustNot);

        // The cleaner kept the name (twice): not sent.
        cleaner.Saw.Clear();
        cleaner.Next = ["Is ROBIN free?", "Is robin park free?"];
        (question, problem) = await ingress.PrepareAsync("work", "Is Robin free?", Label.Delta, CancellationToken.None);
        Assert.Null(question);
        Assert.StartsWith("Not asked", problem);
        Assert.Equal(2, cleaner.Saw.Count);

        // Through the tool: a refused question never reaches the workspace.
        cleaner.Next = ["Is Robin free?", "Is Robin free?"];
        var tools = delta.Get<DeltaTools>();
        var said = await tools.RunAsync("askWorkspace", Input(new { workspace = "work", question = "Is Robin free?" }), CancellationToken.None);
        Assert.StartsWith("Not asked", said);
        Assert.Equal(0, delta.Asked("work", "ask"));
        // The descriptions name no workspace: which there are is the prompt's to say.
        var ask = tools.Definitions.Select(t => t.TryPickTool(out var tool) ? tool : null).Single(t => t?.Name == "askWorkspace")!;
        Assert.DoesNotContain("hgc", ask.Description, StringComparison.OrdinalIgnoreCase);
    }

    // ---- people and their reminders, from every workspace ---------------------------------------------------------------

    [Fact]
    public async Task MyWifeAndMomResolveFromTheWorkspacesPeople()
    {
        await using var delta = await Orchestrator.StartAsync(_dir);
        delta.Workspace("personal", new WorkspaceSettings { Out = "full" }, [], polls: false);
        delta.Workspace("hgc", new WorkspaceSettings { Out = "full" }, [], polls: false);
        var now = DateTimeOffset.Now;
        var picture = delta.Get<PictureStore>();
        picture.Apply("personal", new HashSet<string> { "personal" }, 1,
        [
            Person("personal", "p1", "Robin Park", "spouse", organization: "Ridgeview Clinic", city: "Ridgeview", notes: "Allergic to peanuts"),
            Person("personal", "p2", "Linda Doe", "mother"),
            Person("personal", "p3", "Ruth Doe", "grandmother"),
        ], now);
        picture.Apply("hgc", new HashSet<string> { "hgc" }, 1, [Person("hgc", "f1", "Coach Ray", null, notes: "Leads the council")], now);
        Assert.True(delta.Get<OwnDirectory>().Refresh());

        var contacts = delta.Get<Contacts>();
        var wife = Assert.Single(contacts.Mentioned("what should I get my wife for her birthday?"));
        Assert.Equal(("Robin Park", "spouse"), (wife.Person.Name, wife.Relation));
        Assert.Equal(("Ridgeview Clinic", "Ridgeview", "Allergic to peanuts"), (wife.Person.Organization, wife.Person.City, wife.Person.Notes));
        var mom = Assert.Single(contacts.Mentioned("Remind me to call Mom"));
        Assert.Equal("Linda Doe", mom.Person.Name);  // the mother, not the grandmother
        Assert.Equal("Coach Ray", contacts.Resolve("Coach Ray")?.Name);
        Assert.Contains("Leads the council", contacts.Describe(contacts.Resolve("Coach Ray")!, null, DateTime.Today));

        // "When you talk to Robin": the reminder is Personal's loop, in the picture; Delta has none of its own.
        picture.Apply("personal", new HashSet<string> { "personal" }, 2,
        [
            new PictureRecord(ItemId.Of("personal", RecordKinds.Loop, 9),
                new JsonObject { ["direction"] = "mine", ["source"] = PersonReminders.Source.Name(), ["status"] = "open", ["since"] = now.ToString("o") },
                new JsonObject { ["person"] = "Robin Park", ["what"] = "ask about the cabin" }, Label.Of("personal"), null),
        ], now);
        var pending = Assert.Single(delta.Get<PersonReminders>().PendingFor("Robin"));
        Assert.Equal("ask about the cabin", pending.What);
        Assert.Empty(delta.Get<PersonReminders>().PendingFor("Coach Ray"));
    }

    // ---- helpers -------------------------------------------------------------------------------------------------------

    private static Dictionary<string, JsonElement> Input(object value) =>
        JsonSerializer.SerializeToElement(value).EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone());

    private static PictureRecord Person(string owner, string id, string name, string? relation, bool me = false, string? organization = null,
        string? city = null, string? notes = null) =>
        new(ItemId.Of(owner, RecordKinds.Person, id), new JsonObject { ["source"] = "contacts", ["me"] = me, ["tokens"] = new JsonArray() },
            new JsonObject
            {
                ["name"] = name, ["nicknames"] = new JsonArray(), ["emails"] = new JsonArray(), ["phones"] = new JsonArray(),
                ["relation"] = relation, ["organization"] = organization, ["city"] = city, ["notes"] = notes,
            }, Label.Of(owner), null);

    [Fact]
    public async Task TravelTimeIsDeltasOwnWithTheTrafficFromTheWorkspaceThatHasAMapsKey()
    {
        await using var delta = await Orchestrator.StartAsync(_dir);
        delta.Workspace("personal", new WorkspaceSettings { Out = "full" }, ["maps"]);
        await delta.OnlineAsync("personal");
        delta.Get<Weather>().PhoneAt(39.5, -105.25, "Ridgeview");
        var tools = delta.Get<DeltaTools>();
        Assert.Contains("travelTime", tools.Definitions.Select(t => t.TryPickTool(out var tool) ? tool.Name : ""));

        var cards = tools.CollectCards();
        var input = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>("""{"to": "Blue Heron"}""")!;
        var said = await tools.RunAsync("travelTime", input, CancellationToken.None);
        Assert.Contains("33 min", said);
        var card = Assert.Single(cards);
        Assert.Equal(("route", "Light traffic", "12 Lake St"), ((string?)card["kind"], (string?)card["data"]?["chip"], (string?)card["data"]?["address"]));
        Assert.Equal(2, delta.Asked("personal", "directions"));

        cards.Clear();
        input["card"] = JsonSerializer.SerializeToElement(false);  // one step in working something else out
        await tools.RunAsync("travelTime", input, CancellationToken.None);
        Assert.Empty(cards);
    }

    /// <summary>A cleaner that answers what it's given to (or the question as it is) and keeps what it saw.</summary>
    private sealed class FakeCleaner : IQuestionCleaner
    {
        public List<string> Next { get; set; } = [];
        public List<(string Question, string Rules, IReadOnlyList<string> MustNot)> Saw { get; } = [];

        public Task<string> CleanAsync(string workspace, string question, string rules, IReadOnlyList<string> mustNotName, Label label, CancellationToken ct)
        {
            Saw.Add((question, rules, mustNotName));
            var answer = Next.Count > 0 ? Next[0] : question;
            if (Next.Count > 0)
            {
                Next.RemoveAt(0);
            }
            return Task.FromResult(answer);
        }
    }

    /// <summary>A workspace that answers Delta's calls (its own tool list, and each tool run, said back), and keeps what it was asked.</summary>
    private sealed class FakeWorkspace(string name, IReadOnlyList<string>? tools, bool card)
    {
        private readonly List<(string Op, JsonObject Input)> _calls = [];

        public string Name => name;

        public int Asked(string op, string? tool = null)
        {
            lock (_calls)
            {
                return _calls.Count(c => c.Op == op && (tool is null || (string?)c.Input["tool"] == tool));
            }
        }

        public JsonObject? Last(string tool)
        {
            lock (_calls)
            {
                return _calls.LastOrDefault(c => c.Op == "tool" && (string?)c.Input["tool"] == tool).Input;
            }
        }

        public JsonObject? Handle(PendingAsk ask, IReadOnlyList<Anthropic.Models.Messages.Tool> own)
        {
            var op = ask.Call?.Op ?? "ask";
            var input = ask.Call?.Input ?? [];
            lock (_calls)
            {
                _calls.Add((op, (JsonObject)input.DeepClone()));
            }
            switch (op)
            {
                case "tools":
                    // Its own list (null: this program's, as an engine would send it).
                    var listed = own.Where(t => tools is null ? ToolAccess.Allowed(ToolAccess.Draft, t.Name) && !DeltaTools.DeltaOwn.Contains(t.Name) : tools.Contains(t.Name));
                    return new JsonObject
                    {
                        ["tools"] = new JsonArray([.. listed.Select(t => (JsonNode)new JsonObject
                        {
                            ["name"] = t.Name, ["description"] = t.Description,
                            ["input_schema"] = JsonNode.Parse(JsonSerializer.Serialize(t.InputSchema)),
                        })]),
                    };
                case "tool":
                    var tool = (string?)input["tool"];
                    var cards = new JsonArray();
                    if (card)
                    {
                        cards.Add(new JsonObject { ["kind"] = "package", ["data"] = new JsonObject { ["id"] = 1, ["what"] = "Chewy order" } });
                    }
                    return new JsonObject { ["output"] = $"{name} ran {tool}", ["cards"] = cards };
                case "directions" when tools?.Contains("maps") == true:  // it has a Google Maps key
                    return (string?)input["mode"] == "place"
                        ? new JsonObject { ["place"] = new JsonObject { ["name"] = "Blue Heron", ["address"] = "12 Lake St", ["lat"] = 39.7, ["lon"] = -105.1, ["id"] = "p1" } }
                        : new JsonObject { ["drives"] = new JsonArray(new JsonObject { ["minutes"] = 33, ["clear"] = 32, ["km"] = 30, ["via"] = "C-470" }) };
                default:
                    return null;
            }
        }
    }

    /// <summary>Delta without an engine, with the user's phone approved, and the workspaces it's linked to.</summary>
    private sealed class Orchestrator : IAsyncDisposable
    {
        private readonly ServiceProvider _provider;
        private readonly SealingTests.TestDevice _phone = new("Pixel");
        private readonly CancellationTokenSource _stop = new();
        private readonly Dictionary<string, FakeWorkspace> _workspaces = [];
        private readonly List<Task> _running = [];
        private readonly List<IDisposable> _identities = [];
        private readonly string _dir;
        private long _device = 10;

        public FakeCleaner Cleaner { get; } = new();

        private Orchestrator(string dir)
        {
            _dir = dir;
            var options = new DeltaOptions
            {
                DataDirectory = Path.Combine(dir, "delta"), Engine = false, HomeAssistantUrl = "http://127.0.0.1:9", DefaultWorkspace = "personal", You = new You { Name = "Jordan" },
            };
            Directory.CreateDirectory(options.DataDirectory);
            File.WriteAllText(options.DataPath("anthropic-key.txt"), "sk-test");
            var services = new ServiceCollection();
            services.AddLogging(b => b.ClearProviders());
            DeltaServices.Add(services, options);
            DeltaServices.AddHub(services);
            services.AddSingleton<IQuestionCleaner>(Cleaner);
            _provider = services.BuildServiceProvider();
        }

        public static Task<Orchestrator> StartAsync(string dir)
        {
            var delta = new Orchestrator(dir);
            delta.Get<MailTriage>().EnsureReady();
            var keys = delta.Get<KeyDirectory>();
            var at = SealFormat.Now();
            var phone = delta._phone;
            Assert.Null(keys.Register(1, phone.Name, phone.AgreePub, phone.SignPub, at, SealFormat.B64u(phone.Sign(SealFormat.RegisterStatement(phone.KeyId, 1, at)))).Error);
            var (ownerPub, _, owner) = SealFormat.NewOwner();
            using (owner)
            {
                Assert.Null(keys.Setup(ownerPub, phone.KeyId, new KeySignature(SealFormat.Owner, at, SealFormat.SignWith(owner,
                    SealFormat.EnrollStatement(phone.KeyId, phone.AgreePub, phone.SignPub, phone.Name, at, SealFormat.Owner)))));
            }
            return Task.FromResult(delta);
        }

        public T Get<T>() where T : notnull => _provider.GetRequiredService<T>();

        public int Asked(string workspace, string op) => _workspaces[workspace].Asked(op);

        /// <summary>Links a workspace, approved and with these settings signed; it polls and answers unless told not to.</summary>
        public FakeWorkspace Workspace(string name, WorkspaceSettings settings, IReadOnlyList<string>? tools, bool card = false, bool polls = true,
            bool answers = true)
        {
            var hub = Get<WorkspaceHub>();
            var instance = new WorkspaceInstance(name, Path.Combine(_dir, name), machineScope: false);
            var identity = WorkspaceIdentity.Load(new WorkspaceSecrets(instance));
            _identities.Add(identity);
            var at = SealFormat.Now();
            Assert.Null(hub.Register(_device++, name, identity.SignPub, at, identity.Sign(SealFormat.SpokeStatement(name, "register", name, at, identity.SignPub))));
            Assert.Null(Get<SealedStore>().ApproveWorkspace(name, new KeySignature(_phone.KeyId, at,
                SealFormat.B64u(_phone.Sign(SealFormat.WorkspaceStatement(name, identity.SignPub, at, _phone.KeyId)))), Get<KeyDirectory>()));
            var json = settings.ToJson();
            Assert.Null(hub.SaveSettings(name, json, new KeySignature(_phone.KeyId, at,
                SealFormat.B64u(_phone.Sign(SealFormat.SettingsStatement(name, json, at, _phone.KeyId))))));
            var workspace = new FakeWorkspace(name, tools, card);
            _workspaces[name] = workspace;
            if (polls)
            {
                var own = Get<DeltaTools>().EngineTools;
                _running.Add(Task.Run(async () =>
                {
                    while (!_stop.IsCancellationRequested)
                    {
                        foreach (var ask in await hub.NextAsync(name, _stop.Token))
                        {
                            var result = workspace.Handle(ask, own)?.ToJsonString();
                            if (!answers)
                            {
                                continue;
                            }
                            var when = SealFormat.Now();
                            var forDelta = result is null ? "Asked." : "";
                            hub.Answer(name, new SpokeAnswer(ask.Id, when, forDelta, null,
                                identity.Sign(SealFormat.SpokeStatement(name, "answer", ask.Id, when, SpokeAnswer.Body(forDelta, null, result))), result));
                        }
                    }
                }));
            }
            return workspace;
        }

        /// <summary>Waits until these workspaces have polled.</summary>
        public async Task OnlineAsync(params string[] names)
        {
            var hub = Get<WorkspaceHub>();
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (!names.All(hub.Online))
            {
                await Task.Delay(20, limit.Token);
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            try
            {
                await Task.WhenAll(_running).WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
            {
            }
            foreach (var identity in _identities)
            {
                identity.Dispose();
            }
            _phone.Dispose();
            await _provider.DisposeAsync();
        }
    }
}
