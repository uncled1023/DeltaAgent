using System.Text.Json;
using Anthropic.Models.Messages;
using Delta.Agent;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Delta.Agent.Tests;

/// <summary>Phase 2 self-adjusting protocols: adaptive compute routing, learned tool vocabulary, specialist brief tuning, and iterative self-tuning.</summary>
public sealed class Phase2ProtocolsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "delta-p2-" + Guid.NewGuid().ToString("N"));
    private readonly DeltaOptions _options;
    private readonly Feedback _feedback;
    private readonly Tuning _tuning;
    private readonly ThreadStore _thread;
    private readonly SpecialistNotes _specialistNotes;
    private readonly Suggestions _suggestions;

    public Phase2ProtocolsTests()
    {
        Directory.CreateDirectory(_dir);
        _options = new DeltaOptions
        {
            DataDirectory = _dir,
            Engine = true,
            You = new You { Name = "Jordan" },
            Model = "claude-haiku-5-5",
            ReflectionModel = "claude-sonnet-5-5",
            Effort = "low",
            WorkingEffort = "high",
            MaxTokensPerReply = 1024,
            WorkingMaxTokens = 16000,
        };
        _feedback = new Feedback(_options, NullLogger<Feedback>.Instance);
        _tuning = new Tuning(_options);
        _thread = new ThreadStore(_options);
        _specialistNotes = new SpecialistNotes(_options);
        _suggestions = new Suggestions(_options, _thread, _feedback, _tuning, new Routines(_options), specialistNotes: _specialistNotes);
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

    // ---- 2.1 ComputeRouter ----------------------------------------------------------------------------------

    [Fact]
    public void ComputeRouterDefaultsToWorkingOutBaselineAndEscalatesOnHighFrictionThenDeescalatesWhenClean()
    {
        var router = new ComputeRouter(_options, _feedback);
        var haiku = new ModelChoice("anthropic", "claude-haiku-5-5", "Haiku");
        var opus = new ModelChoice("anthropic", "claude-opus-5-5", "Opus");
        var local = new ModelChoice("ollama", "ministral-3:3b", "Local");

        // Baseline: money tools start at WorkingEffort; packages starts at low effort.
        var money = router.Choose("how much free cash is in checking?", [], haiku);
        Assert.Equal(("money", "claude-haiku-5-5", "high", 16000, true, false),
            (money.Domain, money.Model, money.Effort, money.MaxTokens, money.Working, money.Escalated));

        var pkg = router.Choose("where is my chewy package?", [], haiku);
        Assert.Equal(("packages", "claude-haiku-5-5", "low", 1024, false, false),
            (pkg.Domain, pkg.Model, pkg.Effort, pkg.MaxTokens, pkg.Working, pkg.Escalated));

        // Record 6 turns in "packages" with 2 friction turns (1 stretched + 1 thumbs-down = 33% >= 20%).
        var t0 = DateTimeOffset.Now.AddDays(-5);
        for (var i = 0; i < 4; i++)
        {
            router.RecordOutcome("packages", haiku.Model, "low", false, false, 0, 800, 1200, messageId: 100 + i, at: t0.AddHours(i));
        }
        router.RecordOutcome("packages", haiku.Model, "low", stretched: true, false, 0, 2100, 3000, messageId: 104, at: t0.AddHours(4));
        router.RecordOutcome("packages", haiku.Model, "low", false, false, 0, 900, 1100, messageId: 105, at: t0.AddHours(5));
        _feedback.Record(FeedbackKind.Chat, "105", FeedbackSignal.ThumbsDown, "wrong package", "web");

        var step1 = router.RecomputePolicies(t0.AddHours(6));
        Assert.Contains(step1, l => l.Contains("packages") && l.Contains("escalated effort to high"));

        var pkgAfter1 = router.Choose("where is my chewy package?", [], haiku);
        Assert.Equal(("claude-haiku-5-5", "high", 16000, true), (pkgAfter1.Model, pkgAfter1.Effort, pkgAfter1.MaxTokens, pkgAfter1.Escalated));

        // Step 2: 6 more turns after escalation still have >= 20% friction -> escalate model tier to Strong (Sonnet).
        var t1 = t0.AddDays(1);
        for (var i = 0; i < 4; i++)
        {
            router.RecordOutcome("packages", haiku.Model, "high", false, false, 0, 1200, 2000, at: t1.AddHours(i));
        }
        router.RecordOutcome("packages", haiku.Model, "high", false, cutOff: true, 0, 4000, 6000, at: t1.AddHours(4));
        router.RecordOutcome("packages", haiku.Model, "high", false, false, toolErrors: 1, 1500, 1800, at: t1.AddHours(5));

        var step2 = router.RecomputePolicies(t1.AddHours(6));
        Assert.Contains(step2, l => l.Contains("packages") && l.Contains("escalated model tier to strong"));

        // Haiku escalates to ReflectionModel (Sonnet); Opus and Ollama are NEVER overridden.
        Assert.Equal("claude-sonnet-5-5", router.Choose("where is my chewy package?", [], haiku).Model);
        Assert.Equal("claude-opus-5-5", router.Choose("where is my chewy package?", [], opus).Model);
        Assert.Equal("ministral-3:3b", router.Choose("where is my chewy package?", [], local).Model);

        // Mid-turn tool escalation bumps a general turn when an escalated-domain tool is called.
        var general = router.Choose("hey quick question", [], haiku);
        Assert.False(general.Escalated);
        var escalatedMidTurn = router.EscalateForTool(general, "packages", haiku);
        Assert.Equal("claude-sonnet-5-5", escalatedMidTurn.Model);
        Assert.Equal("high", escalatedMidTurn.Effort);

        // Step 3: 10 clean turns -> de-escalate Strong back to Default (high), then 10 more -> back to default effort.
        var t2 = t1.AddDays(1);
        for (var i = 0; i < 10; i++)
        {
            router.RecordOutcome("packages", "claude-sonnet-5-5", "high", false, false, 0, 1000, 2000, at: t2.AddHours(i));
        }
        var deesc1 = router.RecomputePolicies(t2.AddHours(11));
        Assert.Contains(deesc1, l => l.Contains("de-escalated model tier"));
        Assert.Equal(("claude-haiku-5-5", "high"), (router.Choose("where is my chewy package?", [], haiku).Model, router.Choose("where is my chewy package?", [], haiku).Effort));

        var t3 = t2.AddDays(1);
        for (var i = 0; i < 10; i++)
        {
            router.RecordOutcome("packages", haiku.Model, "high", false, false, 0, 900, 1500, at: t3.AddHours(i));
        }
        var deesc2 = router.RecomputePolicies(t3.AddHours(11));
        Assert.Contains(deesc2, l => l.Contains("de-escalated effort"));
        Assert.Equal(("claude-haiku-5-5", "low", false),
            (router.Choose("where is my chewy package?", [], haiku).Model,
             router.Choose("where is my chewy package?", [], haiku).Effort,
             router.Choose("where is my chewy package?", [], haiku).Escalated));
    }

    // ---- 2.2 ToolVocabulary ---------------------------------------------------------------------------------

    [Fact]
    public void ToolVocabularyLearnsFromToolSearchDiscoveriesAndPreloadsAfterTwoHits()
    {
        var vocab = new ToolVocabulary(_options);

        var phrases = ToolVocabulary.ExtractPhrases("Can you check my Costco warranty receipt?");
        Assert.Contains("costco warranty", phrases);
        Assert.Contains("warranty receipt", phrases);
        Assert.Contains("costco", phrases);
        Assert.DoesNotContain("can", phrases);

        // Up-front core tools are ignored.
        Assert.Equal(0, vocab.RecordDiscovery("wake me at 7", "setAlarm"));

        // First discovery: recorded with 1 hit, not preloaded yet.
        Assert.True(vocab.RecordDiscovery("Check my Costco warranty status", "searchNotes") > 0);
        Assert.Empty(vocab.Match("where is that Costco warranty?"));

        // Second discovery: hits >= 2 -> preloaded automatically in ToolCatalog!
        vocab.RecordDiscovery("Find the Costco warranty PDF", "searchNotes");
        var matched = vocab.Match("pull up the Costco warranty");
        Assert.Contains("searchNotes", matched);

        var all = new List<ToolUnion>
        {
            new(new Tool { Name = "setAlarm", Description = "alarm", InputSchema = new() { Properties = new Dictionary<string, JsonElement>(), Required = [] } }),
            new(new Tool { Name = "searchNotes", Description = "notes", InputSchema = new() { Properties = new Dictionary<string, JsonElement>(), Required = [] } }),
            new(new Tool { Name = "packages", Description = "pkg", InputSchema = new() { Properties = new Dictionary<string, JsonElement>(), Required = [] } }),
        };

        // Without learned vocabulary, "warranty" doesn't trigger the notes group, so searchNotes is deferred.
        var withoutVocab = ToolCatalog.Searchable(all, "pull up the warranty")
            .Where(t => t.TryPickTool(out var tool) && tool.DeferLoading == true)
            .Select(t => t.TryPickTool(out var tool) ? tool.Name : "").ToList();
        Assert.Contains("searchNotes", withoutVocab);

        // With learned vocabulary, searchNotes loads up front (not deferred)!
        var withVocab = ToolCatalog.Searchable(all, "pull up the warranty", extraTools: matched)
            .Where(t => t.TryPickTool(out var tool) && tool.DeferLoading == true)
            .Select(t => t.TryPickTool(out var tool) ? tool.Name : "").ToList();
        Assert.DoesNotContain("searchNotes", withVocab);
        Assert.Contains("packages", withVocab);

        // Forget removes the learned mapping cleanly.
        Assert.True(vocab.Forget("costco warranty", "searchNotes"));
        Assert.True(vocab.Forget("warranty", "searchNotes"));
        Assert.DoesNotContain("searchNotes", vocab.Match("pull up the warranty"));
    }

    // ---- 2.3 SpecialistTuner --------------------------------------------------------------------------------

    [Fact]
    public void SpecialistTunerThresholdParsingApprovalAndUndoLifecycle()
    {
        var now = DateTimeOffset.Now;
        Assert.True(SpecialistTuner.ShouldTune(5, 0, now.AddDays(-2), now));
        Assert.True(SpecialistTuner.ShouldTune(0, 5, now.AddDays(-2), now));
        Assert.False(SpecialistTuner.ShouldTune(2, 2, now.AddDays(-5), now));
        Assert.True(SpecialistTuner.ShouldTune(2, 0, now.AddDays(-15), now));
        Assert.False(SpecialistTuner.ShouldTune(1, 1, now.AddDays(-20), now));
        Assert.Equal(BackgroundPriority.Learning, Quarantine.PriorityOf(Store.Jobs.SpecialistTune));

        // Seed a baseline specialist desk in the temp data directory.
        var deskDir = _options.DataPath("specialists");
        Directory.CreateDirectory(deskDir);
        var deskFile = Path.Combine(deskDir, "finance.md");
        var originalMarkdown = """
            ---
            name: finance
            title: Finance desk
            kind: finance
            time: 07:20
            maxFindings: 4
            sources: accounts, cashPlan
            ---
            Original finance brief with concrete rules for checking balances and credit card promos.
            """;
        File.WriteAllText(deskFile, originalMarkdown);

        var note1 = _specialistNotes.Add("finance", "Never recommend paying off the 0% promo card early.");
        var note2 = _specialistNotes.Add("finance", "Check bonus arriving next Tuesday.", aboutTitle: "Tuesday bonus");

        var parsed = SpecialistTuner.Parse(JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            changed = true,
            summary = "Folded 0% promo card preference into the finance brief.",
            revisedBrief = "Updated finance brief: never recommend paying off 0% promo cards early; focus on promo expirations, savings yield, and real monthly savings.",
            absorbedNoteIds = new[] { note1.Id, 999999L },
        })).RootElement, new HashSet<long> { note1.Id, note2.Id });

        Assert.NotNull(parsed);
        Assert.Equal([note1.Id], parsed!.AbsorbedNoteIds);

        // Propose as SuggestionKind.SpecialistBrief: nothing changes on disk until user approves!
        var suggestionId = _suggestions.AddSpecialistBrief("finance", parsed.RevisedBrief, parsed.Summary, "Based on 2 notes.", parsed.AbsorbedNoteIds);
        Assert.NotNull(suggestionId);
        Assert.Contains("Original finance brief", SpecialistDefinition.Load(_options).First(d => d.Name == "finance").Brief);
        Assert.Equal(2, _specialistNotes.For("finance").Count);

        // User approves -> writes override preserving frontmatter, archives old version, retires absorbed note1 (leaves note2).
        var (found, kept, error) = _suggestions.Decide(suggestionId!.Value, keep: true, text: null, detail: null, via: "web");
        Assert.True(found);
        Assert.Null(error);
        Assert.Equal(parsed.Summary, kept);

        var loadedAfter = SpecialistDefinition.Load(_options).First(d => d.Name == "finance");
        Assert.Equal("Finance desk", loadedAfter.Title);
        Assert.Equal(["accounts", "cashPlan"], loadedAfter.Sources);
        Assert.Contains("never recommend paying off 0% promo cards early", loadedAfter.Brief);

        var remainingNotes = _specialistNotes.For("finance");
        Assert.Single(remainingNotes);
        Assert.Equal(note2.Id, remainingNotes[0].Id);

        // 1-tap Undo restores the previous version cleanly.
        Assert.True(SpecialistTuner.UndoBrief(_options, "finance"));
        var loadedReverted = SpecialistDefinition.Load(_options).First(d => d.Name == "finance");
        Assert.Contains("Original finance brief", loadedReverted.Brief);
        Assert.False(SpecialistTuner.UndoBrief(_options, "finance"));
    }

    // ---- 2.4 Iterative SelfTuning & Measured Auto-Apply -----------------------------------------------------

    [Fact]
    public void IterativeSelfTuningAutoApplyMarginsAndTrainWinnerSelection()
    {
        // AutoApplyGuidance requires >= 12 items, >= +3 and >= +8% accuracy, and zero regression on real items.
        Assert.True(SelfTuning.AutoApplyGuidance(new(18, 20, 10, 10), new(14, 20, 10, 10)));  // +4 (+20%), 0 real regression
        Assert.False(SelfTuning.AutoApplyGuidance(new(16, 20, 10, 10), new(14, 20, 10, 10))); // only +2 (propose via Better, don't auto-apply)
        Assert.True(SelfTuning.Better(new(16, 20, 10, 10), new(14, 20, 10, 10)));             // still proposed!
        Assert.False(SelfTuning.AutoApplyGuidance(new(19, 20, 9, 10), new(14, 20, 10, 10)));  // loses 1 real item -> rejected
        Assert.False(SelfTuning.AutoApplyGuidance(new(10, 10, 5, 5), new(6, 10, 5, 5)));      // < 12 held-out items -> propose instead

        // AutoApplyReviewScore requires >= +0.08 F1 and no increase in needless real re-checks.
        var strongThreshold = new SelfTuning.ThresholdResult(0.75, 0.88, 0.78, 9, 7, 1, 2, 10, 24);
        var modestThreshold = new SelfTuning.ThresholdResult(0.75, 0.84, 0.78, 8, 7, 1, 1, 10, 24);
        var regressiveReal = new SelfTuning.ThresholdResult(0.75, 0.89, 0.78, 9, 7, 3, 1, 10, 24);
        Assert.True(SelfTuning.AutoApplyReviewScore(strongThreshold, 0.70));
        Assert.False(SelfTuning.AutoApplyReviewScore(modestThreshold, 0.70));
        Assert.False(SelfTuning.AutoApplyReviewScore(regressiveReal, 0.70));

        // PickTrainWinner selects Candidate 2 only if it improves without losing real items.
        Assert.Equal(2, SelfTuning.PickTrainWinner(new(14, 20, 9, 10), new(16, 20, 9, 10)));
        Assert.Equal(2, SelfTuning.PickTrainWinner(new(15, 20, 8, 10), new(15, 20, 9, 10)));
        Assert.Equal(1, SelfTuning.PickTrainWinner(new(15, 20, 9, 10), new(16, 20, 8, 10)));  // Candidate 2 lost a real item
        Assert.Equal(1, SelfTuning.PickTrainWinner(new(15, 20, 9, 10), new(14, 20, 9, 10)));
    }
}
