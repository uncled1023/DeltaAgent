using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Delta.Agent;
using Delta.Agent.Compartments;
using Delta.Agent.Data;
using Delta.Agent.Picture;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

namespace Delta.Agent.Tests;

/// <summary>What model calls are counted as, what they cost, how a workspace's reach Delta, and the usage page's report.</summary>
public sealed class UsageTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "delta-usage-" + Guid.NewGuid().ToString("N"));

    public UsageTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_dir, recursive: true);
    }

    private Store NewStore(string name = "one", bool engine = true)
    {
        var dir = Path.Combine(_dir, name);
        Directory.CreateDirectory(dir);
        return new Store(new DeltaOptions { DataDirectory = dir, Engine = engine });
    }

    private static ModelCall Claude(string model, CallEffort effort, long input, long output, string job = "chat", long searches = 0) =>
        new(job, ModelEngine.Claude, model, effort, input, output, 0, 0, searches, 100);

    [Theory]
    [InlineData("claude-opus-5-5", 1_000_000, 1_000_000, 0, 0, 0, 24)]
    [InlineData("claude-sonnet-5-5", 0, 0, 1_000_000, 1_000_000, 0, 2.6)]
    [InlineData("claude-haiku-5-5", 50_000, 10_000, 50_000, 0, 0, 0.0105)]  // exactly 100K of prompt: still the short price
    [InlineData("claude-haiku-5-5", 50_001, 10_000, 50_000, 0, 0, 0.0525005)]  // one more, and all of it costs five times as much
    [InlineData("claude-haiku-4-5-20251001", 1_000_000, 0, 0, 0, 0, 1)]
    [InlineData("claude-sonnet-5-5", 0, 0, 0, 0, 3, 0.03)]
    public void ACallCostsItsListPrice(string model, long input, long output, long cacheRead, long cacheWrite, long searches, double dollars) =>
        Assert.Equal((long)Math.Round(dollars * 1e9), ModelPrices.Of(ModelEngine.Claude, model, input, output, cacheRead, cacheWrite, searches));

    [Fact]
    public void ALocalModelIsFreeAndAnUnknownClaudeModelHasNoPrice()
    {
        Assert.Equal(0, ModelPrices.Of(ModelEngine.Ollama, "ministral-3:3b", 1000, 1000, 0, 0, 0));
        Assert.Null(ModelPrices.Of(ModelEngine.Claude, "claude-next-9", 1000, 1000, 0, 0, 0));
        Assert.Null(ModelPrices.Of(ModelEngine.Claude, "claude-opus-5-5-preview", 1000, 1000, 0, 0, 0));
    }

    /// <summary>A model the code starts to use needs its price in <see cref="ModelPrices"/>, or its cost isn't known.</summary>
    [Fact]
    public void EveryClaudeModelTheCodeNamesHasAPrice()
    {
        var named = Directory.EnumerateFiles(RepoPaths.Combine("src", "Core", "Delta.Agent"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
            .SelectMany(f => Regex.Matches(File.ReadAllText(f), @"""(claude-[a-z]+-\d[\d-]*)""").Select(m => m.Groups[1].Value)).ToHashSet();
        Assert.NotEmpty(named);
        Assert.All(named, m => Assert.NotNull(ModelPrices.Of(ModelEngine.Claude, m, 1, 1, 0, 0, 0)));
    }

    [Fact]
    public void CallsAreCountedByHourEngineModelAndEffort()
    {
        var store = NewStore();
        var at = DateTime.Today.AddHours(9);
        store.AddUsage(at, Claude("claude-opus-5-5", CallEffort.High, 1000, 100), UsageKind.Chat);
        store.AddUsage(at.AddMinutes(30), Claude("claude-opus-5-5", CallEffort.High, 1000, 100), UsageKind.Chat);
        store.AddUsage(at, Claude("claude-opus-5-5", CallEffort.Low, 1000, 100), UsageKind.Chat);
        store.AddUsage(at.AddHours(1), Claude("claude-opus-5-5", CallEffort.High, 1000, 100), UsageKind.Chat);
        store.AddUsage(at, ModelCall.Local("chat", "gemma4", 500, 50, 100), UsageKind.Chat);
        store.AddUsage(at, Claude("claude-opus-5-5", CallEffort.Default, 700, 0, Store.Jobs.WorkspaceAnswer));

        var day = DateOnly.FromDateTime(at);
        var rows = store.Usage(day, day);
        Assert.Equal(5, rows.Count);
        var nine = Assert.Single(rows, r => r is { Hour: 9, Effort: CallEffort.High });
        Assert.Equal((2L, 2000L, 200L, 12_000_000L), (nine.Requests, nine.InputTokens, nine.OutputTokens, nine.CostNanos));
        Assert.Equal((ModelEngine.Ollama, CallEffort.None, 0L), Assert.Single(rows, r => r.Model == "gemma4") is var g ? (g.Engine, g.Effort, g.Cost!.Value) : default);

        // Budgets: a local call and one no budget covers count toward none; the breakdown's callers still get a line a model.
        Assert.Equal(4400, store.TokensUsed(day, UsageKind.Chat));
        Assert.Equal([("chat", 4L), ("workspace-answer", 1L), ("chat", 1L)], store.JobUsageSince(1).Select(u => (u.Job, u.Requests)));
    }

    [Fact]
    public void EachCallIsPricedOnItsOwnSoALongPromptIsntHiddenInTheTotal()
    {
        var store = NewStore();
        var at = DateTime.Today.AddHours(9);
        store.AddUsage(at, Claude("claude-haiku-5-5", CallEffort.Default, 90_000, 0));
        store.AddUsage(at, Claude("claude-haiku-5-5", CallEffort.Default, 90_000, 0));
        store.AddUsage(at, Claude("claude-haiku-5-5", CallEffort.Default, 200_000, 0));
        Assert.Equal(9_000_000 + 9_000_000 + 100_000_000, Assert.Single(store.Usage(DateOnly.FromDateTime(at), DateOnly.FromDateTime(at))).CostNanos);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void WhatWasCountedBeforeKeepsItsDayAndGetsItsEngineAndAPrice(bool engine)
    {
        var path = Path.Combine(_dir, "old.db");
        DataContext Db() => engine ? new EngineDb(path) : new DeltaDb(path);
        using (var db = Db())
        {
            var before = db.Database.GetMigrations().TakeWhile(m => !m.EndsWith("_UsageByHour", StringComparison.Ordinal)).Last();
            db.GetService<IMigrator>().Migrate(before);
            foreach (var (job, model) in new[] { ("chat", "claude-opus-5-5"), ("phone", "unknown"), ("email-triage", "ministral-3:3b") })
            {
                db.Database.ExecuteSql($"""
                    INSERT INTO "UsageByJob" ("Day", "Job", "Model", "ElapsedMs", "Requests", "InputTokens", "OutputTokens", "CacheReadTokens", "CacheWriteTokens")
                    VALUES ('2026-12-18', {job}, {model}, 5, 2, 1000, 100, 0, 0)
                    """);
            }
            db.Database.Migrate();
        }
        using var after = Db();
        var rows = after.Set<UsageByJob>().AsNoTracking().ToDictionary(u => u.Job);
        Assert.All(rows.Values, r => Assert.Equal((UsageByJob.NoHour, 2L, null), (r.Hour, r.Requests, r.CostNanos)));
        Assert.Equal((ModelEngine.Claude, CallEffort.Unknown, 6_000_000L), (rows["chat"].Engine, rows["chat"].Effort, rows["chat"].Cost));
        Assert.Equal((ModelEngine.Claude, CallEffort.Unknown, null), (rows["phone"].Engine, rows["phone"].Effort, rows["phone"].Cost));
        Assert.Equal((ModelEngine.Ollama, CallEffort.None, 0L), (rows["email-triage"].Engine, rows["email-triage"].Effort, rows["email-triage"].Cost));
    }

    private static Owners Of(string workspace) => new(new DeltaOptions { Engine = true, Compartment = workspace });

    private static async Task<IReadOnlyList<PictureRecord>> Sent(Store store, string owner = "hgc") =>
        (await new UsageProjector(Of(owner), store).ProjectAsync(CancellationToken.None))!;

    [Fact]
    public async Task AWorkspacesUsageFitsWhatASealedOneMaySendAndSaysNoDesk()
    {
        var store = NewStore();
        var at = DateTime.Today.AddHours(9);
        store.AddUsage(at, Claude("claude-opus-5-5", CallEffort.Low, 1000, 100, "specialist:finance", searches: 1), UsageKind.Background);
        store.AddUsage(at, ModelCall.Local(Store.Jobs.EmailTriage, "hf.co/Acme/Some-Very-Long-Model-Name:Q4_K_M", 500, 50, 10));
        store.AddUsage(at.AddDays(-3), Claude("claude-next-9", CallEffort.Default, 10, 1));

        var records = await Sent(store);
        Assert.Equal(2, records.Count);
        Assert.All(records, r => Assert.Null(SealedShape.Problem(r)));
        Assert.DoesNotContain("finance", string.Concat(records.Select(r => r.Structure.ToJsonString())));
        Assert.DoesNotContain(records, r => r.Content is not null);
        // As it's sealed for sending, nothing is lost.
        var today = DateOnly.FromDateTime(at);
        var read = UsageProjector.Read(records[^1], today, today).ToList();
        Assert.Equal(4, read.Count);
        var claude = Assert.Single(read, r => r is { Job: null, Engine: ModelEngine.Claude });
        Assert.Equal(("hgc", 9, "claude-opus-5-5", CallEffort.Low, 1L, 1L, 16_000_000L),
            (claude.Place, claude.Hour, claude.Model, claude.Effort, claude.Requests, claude.Searches, claude.CostNanos));
        Assert.Null(Assert.Single(UsageProjector.Read(records[0], today.AddDays(-3), today), r => r.Job is null).CostNanos);
        Assert.Empty(UsageProjector.Read(records[0], today, today));
    }

    [Fact]
    public async Task OnlyDaysThatChangedAreSentAgain()
    {
        var store = NewStore();
        store.AddUsage(DateTime.Now.AddDays(-5), Claude("claude-opus-5-5", CallEffort.Low, 1000, 100));
        store.AddUsage(DateTime.Now, Claude("claude-opus-5-5", CallEffort.Low, 1000, 100));
        var projector = new UsageProjector(Of("hgc"), store);
        var first = (await projector.ProjectAsync(CancellationToken.None))!.Select(r => r.Hash).ToList();
        store.AddUsage(DateTime.Now, Claude("claude-opus-5-5", CallEffort.Low, 1000, 100));
        var second = (await projector.ProjectAsync(CancellationToken.None))!.Select(r => r.Hash).ToList();
        Assert.Equal(2, second.Count);
        Assert.Equal(first[0], second[0]);
        Assert.NotEqual(first[1], second[1]);
    }

    [Theory]
    [InlineData("ministral-3:3b", "ministral-3-3b")]
    [InlineData("claude-opus-5-5", "claude-opus-5-5")]
    [InlineData("Qwen3.5:9b", "qwen3-5-9b")]
    [InlineData("3b", "m-3b")]
    [InlineData("::", "model")]
    [InlineData("hf.co/Acme/Some-Very-Long-Model-Name:Q4_K_M", "hf-co-Acme-Some-Very-Long-Model")]
    public void AModelsNameIsSentAsACodeWord(string name, string word)
    {
        Assert.Equal(word, UsageProjector.Word(name));
        Assert.True(SealedShape.Word(word));
    }

    [Fact]
    public async Task TheReportAddsUpDeltaAndItsWorkspaces()
    {
        var delta = NewStore("delta", engine: false);
        var hgc = NewStore("hgc");
        var day = DateOnly.FromDateTime(DateTime.Today);
        var nine = DateTime.Today.AddHours(9);
        delta.AddUsage(nine, Claude("claude-opus-5-5", CallEffort.High, 1000, 100), UsageKind.Chat);
        delta.AddUsage(nine, ModelCall.Local("embeddings", "ministral-3:3b", 40, 0, 10));
        hgc.AddUsage(nine.AddHours(1), ModelCall.Local("email-triage", "ministral-3:3b", 500, 50, 10));
        hgc.AddUsage(nine.AddDays(-1), Claude("claude-next-9", CallEffort.Default, 10, 1, "workspace-answer"));
        var others = (await Sent(hgc)).SelectMany(r => UsageProjector.Read(r, day.AddDays(-6), day)).ToList();

        UsageReport.Report Make(string by)
        {
            var asked = UsageReport.Ask(day.AddDays(-6).ToString("yyyy-MM-dd"), day.ToString("yyyy-MM-dd"), by, day, out var problem);
            Assert.Null(problem);
            return UsageReport.Make(asked!, day, delta.Usage(asked!.From, asked.To), others, ["hgc", "personal"], ["hgc"]);
        }

        var report = Make("day");
        Assert.Equal([("delta", true), ("hgc", true), ("personal", false)], report.Places.Select(p => (p.Id, p.Reported)));
        Assert.Equal(4, report.Buckets.Count);
        var chat = Assert.Single(report.Buckets, b => b.Effort == CallEffort.High);
        Assert.Equal((day.ToString("yyyy-MM-dd"), 0.006m, 0L), (chat.At, chat.Figures.Cost, chat.Figures.Unpriced));
        // Its local model by the name Delta has for it, and one with no known price: said, not taken for free.
        Assert.Contains(report.Buckets, b => b.Place == "hgc" && b.Model == "ministral-3:3b" && b.Figures.Cost == 0);
        Assert.Equal((null, 11L), Assert.Single(report.Buckets, b => b.Model == "claude-next-9").Figures is var f ? (f.Cost, f.Unpriced) : default);
        // Every call is in both lists.
        Assert.Equal(report.Buckets.Sum(b => b.Figures.Requests), report.Jobs.Sum(j => j.Figures.Requests));
        Assert.Contains(report.Jobs, j => j is { Place: "hgc", Job: "workspace-answer" });

        Assert.Contains(Make("hour").Buckets, b => b.Place == "hgc" && b.At == $"{day:yyyy-MM-dd}T10");
        Assert.All(Make("month").Buckets, b => Assert.Matches(@"^\d{4}-\d\d$", b.At));

        // As the page gets it.
        var json = JsonNode.Parse(JsonSerializer.Serialize(report, JsonSerializerOptions.Web))!;
        Assert.Equal(("day", "claude", "high"), ((string?)json["by"], (string?)json["buckets"]!.AsArray().Single(b => (string?)b!["effort"] == "high")!["engine"], "high"));
    }

    [Fact]
    public void EveryJobHasItsNameOnThePage()
    {
        var page = File.ReadAllText(RepoPaths.Combine("src", "Interfaces", "Web", "js", "usage-numbers.js"));
        var jobs = typeof(Store.Jobs).GetFields().Select(f => (string)f.GetRawConstantValue()!);
        Assert.Empty(jobs.Where(j => !Regex.IsMatch(page, $@"[ {{]'?{Regex.Escape(j)}'?: ['""]")));
    }

    [Fact]
    public void AReportIsRefusedWhenItsRangeMakesNoSense()
    {
        var today = new DateOnly(2026, 12, 22);
        Assert.Equal(new UsageReport.Request(new DateOnly(2026, 11, 23), today, UsageStep.Day), UsageReport.Ask(null, null, null, today, out _));
        foreach (var (from, to, by) in new[] { ("yesterday", "", ""), ("2026-12-22", "2026-12-01", ""), ("2020-01-01", "", ""), ("2026-10-01", "", "hour"), ("", "", "week") })
        {
            Assert.Null(UsageReport.Ask(from, to, by, today, out var problem));
            Assert.NotNull(problem);
        }
    }
}
