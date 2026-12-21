using System.Text.Json.Nodes;
using Delta.Agent;
using Delta.Agent.Picture;
using Delta.Workspaces;
using Delta.Workspaces.Spoke;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Delta.Agent.Tests;

/// <summary>
/// Learning across workspaces (docs/orchestrator.md, "Learning"; stages J1 and J2): Delta tunes the rules and the re-check
/// threshold on its corrections and every Open workspace's and sends what's kept down; a Sealed workspace starts from them
/// and tunes its own on its own corrections, which never leave it.
/// </summary>
public sealed class LearningTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "delta-learning-" + Guid.NewGuid().ToString("N"));

    public LearningTests() => Directory.CreateDirectory(_dir);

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

    private static float[] V(float a, float b, float c) => [a, b, c];

    /// <summary>Wrong items close together; real ones about 0.4 alike to them.</summary>
    private static IEnumerable<(bool Wrong, float[] Vector)> Corrections()
    {
        for (var i = 0; i < 8; i++)
        {
            yield return (true, V(1, 0.5f + i * 0.02f, 0));
        }
        for (var i = 8; i < 20; i++)
        {
            yield return (false, V(0.6f, 0, 1 + (i % 3) * 0.1f));
        }
    }

    private ServiceProvider Engine(string name, Func<string> scope, Action<IServiceCollection>? add = null)
    {
        var options = new DeltaOptions
        {
            DataDirectory = Path.Combine(_dir, name),
            ReviewMinScore = 0.40, GuidanceMinLabels = 1000,  // too loose (real items re-checked); the threshold only: drafting rules needs a model
            Engine = name != "delta",  // Delta's own process, or a workspace's engine
            You = new You { TimeZone = "America/Denver", Name = "Sam" },
        };
        Directory.CreateDirectory(options.DataDirectory);
        File.WriteAllText(options.DataPath("anthropic-key.txt"), "sk-test");
        options.SelfTuneScope = scope;
        var services = new ServiceCollection();
        services.AddLogging(b => b.ClearProviders());
        DeltaServices.Add(services, options);
        add?.Invoke(services);
        var provider = services.BuildServiceProvider();
        provider.GetRequiredService<MailTriage>().EnsureReady();
        return provider;
    }

    /// <summary>Its own corrections: a loop each, closed by the user as theirs or not, with its description embedded.</summary>
    private static void Correct(IServiceProvider engine)
    {
        var loops = engine.GetRequiredService<Loops>();
        var corrections = engine.GetRequiredService<Delta.Agent.Corrections>();
        var options = engine.GetRequiredService<DeltaOptions>();
        var n = 0;
        foreach (var (wrong, vector) in Corrections())
        {
            var id = loops.Add(Loops.Mine, LoopSource.Email, "board", "Pat", "pat@board.org", $"Item {n}", null, DateTimeOffset.Now, $"m{n++}@board.org")!.Value;
            Assert.True(corrections.ApplyUserStatus(id, wrong ? LoopStatus.NotMine : LoopStatus.Done, wrong ? LoopReason.SomeoneElse : null, "test"));
            corrections.EnsureEvidence(id);
            using var db = Delta.Agent.Data.EngineDb.Open(options);
            db.LoopEvidence.Find(id)!.Embedding = vector;
            Assert.Equal(1, db.SaveChanges());
        }
    }

    [Fact]
    public async Task ASealedWorkspaceTunesItsOwnAndKeepsItOverTheOpenRules()
    {
        await using var work = Engine("work", () => "rules");
        Correct(work);
        var tuning = work.GetRequiredService<Tuning>();

        var report = await work.GetRequiredService<SelfTuning>().RunAsync(false, CancellationToken.None);
        Assert.Contains(report, l => l.StartsWith("Re-check threshold: now", StringComparison.Ordinal));
        var own = tuning.Value(Tuning.ReviewScore);
        Assert.Equal("0.90", own);
        Assert.Equal(TuningBy.Self, tuning.Last(Tuning.ReviewScore)!.By);  // kept without asking: it can't ask
        Assert.Empty(work.GetRequiredService<Suggestions>().Pending());

        // Delta's rules come down: it starts from the rules it hasn't tuned itself, and keeps its own threshold.
        var rules = new JsonObject { ["guidance"] = "• An ask in a group thread is the user's only when it names them.", ["reviewMinScore"] = 0.6 };
        ContextSink.TakeRules(tuning, rules, open: false);
        Assert.Equal(own, tuning.Value(Tuning.ReviewScore));
        Assert.Equal((string?)rules["guidance"], work.GetRequiredService<DeltaOptions>().ExtractionGuidance);
        Assert.Equal(TuningBy.Delta, tuning.Last(Tuning.Guidance)!.By);

        // Open, it uses Delta's as they are, and doesn't tune them itself.
        ContextSink.TakeRules(tuning, rules, open: true);
        Assert.Equal("0.60", tuning.Value(Tuning.ReviewScore));
        await using var board = Engine("board", () => "none");
        Correct(board);
        var quiet = await board.GetRequiredService<SelfTuning>().RunAsync(false, CancellationToken.None);
        Assert.Contains("tuned by Delta", Assert.Single(quiet.Where(l => !l.StartsWith("Self", StringComparison.Ordinal))));
        Assert.Null(board.GetRequiredService<Tuning>().Last(Tuning.ReviewScore));
    }

    private sealed class OpenWorkspaces(IReadOnlyList<SharedLabel> labels) : ISharedLearning
    {
        public Task<IReadOnlyList<SharedLabel>> LabelsAsync(CancellationToken ct) => Task.FromResult(labels);

        public Task<IReadOnlyDictionary<long, bool?[]>> JudgeAsync(string owner, IReadOnlyList<long> loopIds, IReadOnlyList<string> guidance, CancellationToken ct) =>
            Task.FromResult<IReadOnlyDictionary<long, bool?[]>>(new Dictionary<long, bool?[]>());
    }

    [Fact]
    public async Task DeltaTunesOnTheOpenWorkspacesCorrectionsWithItsOwn()
    {
        // Delta has none of its own; the board has them all (its ids the board's own, which could be Delta's too).
        var shared = Corrections().Select((c, i) => new SharedLabel("board",
            new LoopLabel(i + 1, c.Wrong ? Delta.Agent.Corrections.Wrong : Delta.Agent.Corrections.Real, c.Wrong ? LoopReason.SomeoneElse : LoopReason.Done, LoopSource.Email, Loops.Mine,
                "Pat", $"an email from Pat ({i})", $"Item {i}", DateTimeOffset.Now.AddDays(-i), $"m{i}@board.org"), c.Vector)).ToList();
        await using var delta = Engine("delta", () => "all", s =>
        {
            s.AddSingleton<ISharedLearning>(new OpenWorkspaces(shared));
            s.AddSingleton<PictureStore>();
            s.AddSingleton<PeopleIndex>();
            s.AddSingleton<WorkspaceContext>();
        });
        var report = await delta.GetRequiredService<SelfTuning>().RunAsync(false, CancellationToken.None);

        // A decisive F1 jump (+0.08+ with no increase in needless real re-checks) auto-applies via TuningBy.Delta (with Undo).
        Assert.Contains(report, l => l.StartsWith("Re-check threshold: auto-applied 0.90", StringComparison.Ordinal));
        var tuning = delta.GetRequiredService<Tuning>();
        Assert.Equal("0.90", tuning.Value(Tuning.ReviewScore));
        Assert.Equal(TuningBy.Delta, tuning.Last(Tuning.ReviewScore)!.By);

        // What's kept goes down to the workspaces whose settings let the rules in: a Sealed one by default too.
        var context = delta.GetRequiredService<WorkspaceContext>();
        Assert.Contains("rules", new WorkspaceSettings { Out = "structure" }.Incoming);
        var sealedOne = await context.ForAsync("work", new WorkspaceSettings { Out = "structure", In = ["howIWork", "rules"] }, CancellationToken.None);
        Assert.Equal(0.9, (double?)sealedOne["rules"]?["reviewMinScore"]);
        var noRules = await context.ForAsync("work", new WorkspaceSettings { Out = "structure", In = ["howIWork"] }, CancellationToken.None);
        Assert.Null(noRules["rules"]);
        // The embedding model goes to every workspace, whatever it receives: search scores compare across them.
        Assert.Equal(delta.GetRequiredService<DeltaOptions>().EmbeddingModel, (string?)noRules["machine"]?["embeddingModel"]);
    }

    private sealed class OneWorkspace(string name) : Delta.Agent.Compartments.ICompartmentDirectory, ICommandQueue
    {
        public IEnumerable<Delta.Agent.Compartments.LinkedCompartment> Linked() => [new(name, Open: true)];

        public bool Has(string workspace) => workspace == name;

        public void Wake(string workspace)
        {
        }
    }

    [Fact]
    public async Task AWorkspacesOwnReflectionReachesTheNotebookAndCanBeKeptEverywhere()
    {
        // The board's engine, Open, with what its reflection proposed.
        var instance = new WorkspaceInstance("board", Path.Combine(_dir, "board"), machineScope: false);
        instance.Update(c => c with
        {
            Connectors = new WorkspaceConnectors { Calendars = ["calendar.board"] },
        });
        TestSettings.Put(instance, new WorkspaceSettings { Out = "full" });
        var secrets = new WorkspaceSecrets(instance);
        secrets.Set(WorkspaceSecrets.Anthropic, "sk-test");
        var services = new ServiceCollection();
        services.AddLogging(b => b.ClearProviders());
        Assert.True(WorkspaceEngine.Add(services, instance, secrets));
        await using var board = services.BuildServiceProvider();
        board.GetRequiredService<MailTriage>().EnsureReady();
        var own = board.GetRequiredService<Suggestions>();
        var lesson = own.Add(SuggestionKind.Lesson, "Ask Pat before booking the hall.", "Twice the hall was booked and Pat had to move it.", SuggestionSource.Corrections, SuggestionConfidence.High, null);
        var guess = own.Add(SuggestionKind.Fact, "Hazel keeps the minutes.", "She sent the last three.", SuggestionSource.People, SuggestionConfidence.Medium, null);
        var projector = board.GetServices<IProjector>().OfType<SuggestionProjector>().Single();
        var records = (await projector.ProjectAsync(CancellationToken.None))!;
        Assert.Equal(2, records.Count);
        Assert.All(records, r => Assert.Equal("board", r.Owner));
        // A Sealed one's goes as a card for the devices: what it would keep is its title, why its detail.
        var card = System.Text.Json.Nodes.JsonNode.Parse(SealedCards.Plaintext(SealedCards.Plain(records[0].Id, records[0].Content!, 15))!)!;
        Assert.Equal((string?)records[0].Content!["title"], (string?)card["title"]);

        // Delta: the records in its picture, shown in the Notebook with the board's name.
        var deltaOptions = new DeltaOptions { DataDirectory = Path.Combine(_dir, "delta"), You = new You { TimeZone = "America/Denver", Name = "Sam" } };
        Directory.CreateDirectory(deltaOptions.DataDirectory);
        File.WriteAllText(deltaOptions.DataPath("anthropic-key.txt"), "sk-test");
        var delta = new ServiceCollection();
        delta.AddLogging(b => b.ClearProviders());
        DeltaServices.Add(delta, deltaOptions);
        delta.AddSingleton<Delta.Agent.Compartments.ICompartmentDirectory>(new OneWorkspace("board"));
        delta.AddSingleton<ICommandQueue>(new OneWorkspace("board"));
        // The picture and the commands waiting in it are Delta's process's own, in its own folder.
        delta.AddSingleton(sp => ActivatorUtilities.CreateInstance<PictureStore>(sp, deltaOptions.AsDelta()));
        delta.AddSingleton<IPictureSink, InProcessSink>();
        delta.AddSingleton(sp => ActivatorUtilities.CreateInstance<WorkspaceCommands>(sp, deltaOptions.AsDelta()));
        await using var hub = delta.BuildServiceProvider();
        hub.GetRequiredService<MailTriage>().EnsureReady();
        var picture = hub.GetRequiredService<PictureStore>();
        Assert.True(picture.Apply("board", new HashSet<string> { "board" }, 1, records, DateTimeOffset.Now));
        var waiting = WorkspaceSuggestions.Pending(picture, ["board"]);
        Assert.Equal(2, waiting.Count);
        var shown = Assert.Single(waiting, w => w.Kind == SuggestionKind.Lesson);
        Assert.Equal(("Ask Pat before booking the hall.", false), (shown.Text, shown.Guess));
        Assert.True(Assert.Single(waiting, w => w.Kind == SuggestionKind.Fact).Guess);
        Assert.Empty(WorkspaceSuggestions.Pending(picture, ["work"]));  // a workspace no longer linked shows nothing

        // Kept everywhere, in the user's words: in Delta's How I work (which goes down to every workspace), and kept there.
        var commands = hub.GetRequiredService<WorkspaceCommands>();
        var deltaSuggestions = hub.GetRequiredService<Suggestions>();
        var words = "Ask Pat before booking any hall.";
        var shared = WorkspaceSuggestions.Share(shown.Gid, words, picture, commands, deltaSuggestions, hub.GetRequiredService<ThreadStore>());
        Assert.Equal((null, true, "howIWork"), (shared.Error, shared.Queued, shared.Kept));
        Assert.Contains(deltaSuggestions.Lessons(), l => l.Text == words && l.SharedFrom == shown.Gid);
        Assert.True(WorkspaceSuggestions.Share("board:suggestion:999", words, picture, commands, deltaSuggestions, hub.GetRequiredService<ThreadStore>()).Missing);

        // The board takes the command when it next asks: kept there in those words, and its agent follows it.
        var keep = Assert.Single(commands.Waiting("board"));
        var applier = board.GetRequiredService<CommandApplier>();
        Assert.True(applier.Apply(keep).Ok);
        Assert.Contains(own.Lessons(), l => l.Text == words);
        Assert.True(applier.Apply(ItemCommand.New(ItemId.Of("board", RecordKinds.Suggestion, guess), "turn-down")).Ok);
        Assert.Empty(own.Pending());
        Assert.Empty((await projector.ProjectAsync(CancellationToken.None))!);
        Assert.Contains(words, WorkspaceAgent.LearnedText(own.Lessons().Select(l => l.Text), []));
        Assert.DoesNotContain("Hazel", WorkspaceAgent.LearnedText(own.Lessons().Select(l => l.Text), board.GetRequiredService<ThreadStore>().ProfileFacts().Select(f => f.Text)));
    }
    /// <summary>A recording of the commands Delta sends its workspaces.</summary>
    private sealed class SentCommands : IItemCommands
    {
        public List<ItemCommand> Sent { get; } = [];

        public (CommandResult Result, bool Queued) Send(ItemCommand command)
        {
            Sent.Add(command);
            return (CommandResult.Done, true);
        }

        public bool Has(string commandId) => Sent.Any(c => c.Id == commandId);
    }

    [Fact]
    public async Task AWorkspacesQuestionAboutYourDetailsIsAskedByDeltaAndAnsweredBack()
    {
        // The board's engine, Open, learned where the user's mail goes (from an order, say). It has no You of its own to keep.
        var instance = new WorkspaceInstance("board", Path.Combine(_dir, "board"), machineScope: false);
        TestSettings.Put(instance, new WorkspaceSettings { Out = "full" });
        var secrets = new WorkspaceSecrets(instance);
        secrets.Set(WorkspaceSecrets.Anthropic, "sk-test");
        var services = new ServiceCollection();
        services.AddLogging(b => b.ClearProviders());
        Assert.True(WorkspaceEngine.Add(services, instance, secrets));
        await using var board = services.BuildServiceProvider();
        board.GetRequiredService<MailTriage>().EnsureReady();
        var own = board.GetRequiredService<Suggestions>();
        var box = DetailProposal.FromLine(DetailKind.Mailing, "PO Box 118, Ridgeview, CO 80000")!;
        var (id, error) = own.AddDetail(box, "Two orders shipped there.", SuggestionSource.Packages, SuggestionConfidence.High);
        Assert.Null(error);
        Assert.Null(own.AddDetail(box, "again", SuggestionSource.Packages, SuggestionConfidence.High).Id);  // once
        var projector = board.GetServices<IProjector>().OfType<SuggestionProjector>().Single();
        var record = Assert.Single((await projector.ProjectAsync(CancellationToken.None))!);
        Assert.Equal(("detail", "mailing", "PO Box 118, Ridgeview, CO 80000"),
            ((string?)record.Structure["kind"], (string?)record.Structure["detailKind"], (string?)record.Content!["value"]));
        // From a Sealed one, a device opens it: the answer it proposes is on the card.
        var card = JsonNode.Parse(SealedCards.Plaintext(SealedCards.Plain(record.Id, record.Content!, 15))!)!;
        Assert.Contains(card["fields"]!.AsArray(), f => (string?)f!["label"] == "Value" && (string?)f["value"] == "PO Box 118, Ridgeview, CO 80000");

        // Delta takes it in and asks it as its own; the Notebook doesn't list it again as the board's.
        var deltaOptions = new DeltaOptions { DataDirectory = Path.Combine(_dir, "delta"), You = new You { TimeZone = "America/Denver", Name = "Sam" } };
        Directory.CreateDirectory(deltaOptions.DataDirectory);
        File.WriteAllText(deltaOptions.DataPath("anthropic-key.txt"), "sk-test");
        var delta = new ServiceCollection();
        delta.AddLogging(b => b.ClearProviders());
        DeltaServices.Add(delta, deltaOptions);
        delta.AddSingleton<Delta.Agent.Compartments.ICompartmentDirectory>(new OneWorkspace("board"));
        delta.AddSingleton<ICommandQueue>(new OneWorkspace("board"));
        delta.AddSingleton(sp => ActivatorUtilities.CreateInstance<PictureStore>(sp, deltaOptions.AsDelta()));
        delta.AddSingleton<IPictureSink, InProcessSink>();
        delta.AddSingleton(sp => ActivatorUtilities.CreateInstance<WorkspaceCommands>(sp, deltaOptions.AsDelta()));
        await using var hub = delta.BuildServiceProvider();
        hub.GetRequiredService<MailTriage>().EnsureReady();
        var picture = hub.GetRequiredService<PictureStore>();
        Assert.True(picture.Apply("board", new HashSet<string> { "board" }, 1, [record], DateTimeOffset.Now));
        // Who the user is, and Delta's own questions, are Delta's process's (Engine off).
        var deltaOwn = deltaOptions.AsDelta();
        var you = new YouStore(deltaOwn);
        var asking = new Suggestions(deltaOwn, new ThreadStore(deltaOwn), new Feedback(deltaOwn, Microsoft.Extensions.Logging.Abstractions.NullLogger<Feedback>.Instance),
            new Tuning(deltaOwn), new Routines(deltaOwn), you);
        var sent = new SentCommands();
        var questions = new DetailQuestions(picture, new Delta.Agent.Compartments.Owners(deltaOwn), asking, you, sent,
            hub.GetRequiredService<ILogger<DetailIntake>>());

        Assert.Equal(1, questions.Pass(["board"]));
        var asked = Assert.Single(asking.Pending());
        Assert.Equal(("Is PO Box 118, Ridgeview, CO 80000 your mailing address?", "Two orders shipped there. (board)"), (asked.Text, asked.Why));
        Assert.Empty(WorkspaceSuggestions.Pending(picture, ["board"]));
        Assert.Equal(0, questions.Pass(["work"]) + questions.Pass(["board"]));  // waiting for the user, and asked once
        Assert.Empty(sent.Sent);
        Assert.Null(you.Load().Mailing);

        // The user says yes in Delta: it's kept there, and the board is told, once.
        asking.Decide(asked.Id, true, null, null, "web");
        Assert.Equal("PO Box 118, Ridgeview, CO 80000", you.Load().Mailing?.ToString());
        questions.Pass(["board"]);
        questions.Pass(["board"]);
        var keep = Assert.Single(sent.Sent);
        Assert.Equal((record.Id.ToString(), "keep"), (keep.Target, keep.Verb));

        // The board records it: no longer published, never proposed again.
        Assert.True(board.GetRequiredService<CommandApplier>().Apply(keep).Ok);
        Assert.Empty((await projector.ProjectAsync(CancellationToken.None))!);
        Assert.Null(own.AddDetail(box, "", SuggestionSource.Packages, SuggestionConfidence.High).Id);

        // What the user set by hand otherwise, a workspace is told no to without asking.
        you.SetAddress("shipping", PostalAddress.Parse("22 Pine Rd, Ridgeview, CO 80000"), DateTimeOffset.UtcNow);
        var (other, _) = own.AddDetail(DetailProposal.FromLine(DetailKind.Shipping, "1200 Main St, Ridgeview, CO 80000")!, "An order shipped there.",
            SuggestionSource.Packages, SuggestionConfidence.Medium);
        Assert.True(picture.Apply("board", new HashSet<string> { "board" }, 2, (await projector.ProjectAsync(CancellationToken.None))!, DateTimeOffset.Now));
        Assert.Equal(0, questions.Pass(["board"]));
        Assert.Equal((ItemId.Of("board", RecordKinds.Suggestion, other!.Value).ToString(), "turn-down"), (sent.Sent[^1].Target, sent.Sent[^1].Verb));
        Assert.Empty(asking.Pending());

        // A Sealed workspace's: Delta can't read it, so the Notebook shows its card, and a device's yes keeps it in who you are.
        var sealedId = ItemId.Of("board", RecordKinds.Suggestion, 77);
        Assert.True(picture.Apply("board", new HashSet<string> { "board" }, 3,
            [new PictureRecord(sealedId, new JsonObject { ["kind"] = "detail", ["detailKind"] = "nickname", ["guess"] = true }, null,
                Delta.Agent.Compartments.Label.None, SealedCards.Ref("board", sealedId))], DateTimeOffset.Now));
        Assert.Equal(DetailKind.Nickname, Assert.Single(WorkspaceSuggestions.Pending(picture, ["board"])).DetailKind);
        var commands = hub.GetRequiredService<WorkspaceCommands>();
        var threads = hub.GetRequiredService<ThreadStore>();
        Assert.NotNull(WorkspaceSuggestions.Share(sealedId.ToString(), "not, a name, at all, " + new string('x', 120), picture, commands, asking, threads, you).Error);
        var shared = WorkspaceSuggestions.Share(sealedId.ToString(), "Sammy", picture, commands, asking, threads, you);
        Assert.Equal((null, "you"), (shared.Error, shared.Kept));
        Assert.Equal(["Sammy"], you.Load().Nicknames);
        Assert.Equal(sealedId.ToString(), you.Sources()["you"].Source);
    }
}
