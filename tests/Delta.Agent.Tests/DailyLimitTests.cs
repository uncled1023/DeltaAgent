using Delta.Agent.Data;
using Delta.Door;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Delta.Agent.Tests;

/// <summary>Another person's daily limit on the install's Claude key: what counts, and that nothing gets past it.</summary>
public sealed class DailyLimitTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("delta-limit-").FullName;
    private readonly DeltaOptions _robins;

    public DailyLimitTests()
    {
        File.WriteAllText(Path.Combine(_dir, "anthropic-key.txt"), "sk-ant-not-a-real-key-000000");
        _robins = new DeltaOptions { DataDirectory = _dir, AnthropicKeyFile = "anthropic-key.txt", Engine = false };
        _robins.UsePerson("robin");
        Directory.CreateDirectory(_robins.DataDirectory);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_dir, true);
    }

    private void Limit(long? tokens) =>
        new DoorPlan("http://0.0.0.0:5180", "http://127.0.0.1:5201", [new("robin", "Robin", "http://127.0.0.1:5202", tokens)]).Save(_dir);

    private static ModelCall Call(long tokens, ModelEngine engine = ModelEngine.Claude, string job = "chat") =>
        new(job, engine, engine == ModelEngine.Claude ? "claude-haiku-5-5" : "qwen", CallEffort.Default, tokens, 0, 0, 0, 0, 1);

    private ModelSelection Models(DeltaOptions options) => new(options, new Secrets(options), new NoHttp(), NullLogger<ModelSelection>.Instance);

    [Fact]
    public void EverythingOnClaudeCountsTogetherAndTheLocalModelIsFree()
    {
        Limit(100);
        var store = new Store(_robins);
        store.AddUsage(DateTime.Now, Call(30), UsageKind.Chat);
        store.AddUsage(DateTime.Now, Call(30), UsageKind.Background);
        store.AddUsage(DateTime.Now, Call(30));  // a brief: no budget of its own
        store.AddUsage(DateTime.Now, Call(5000, ModelEngine.Ollama));
        Assert.Equal(90, DailyLimit.UsedToday(_robins));
        Assert.False(DailyLimit.Reached(_robins));
        Assert.NotNull(Models(_robins).ClaudeClient);

        store.AddUsage(DateTime.Now, Call(10), UsageKind.Guest);
        Assert.True(DailyLimit.Reached(_robins));
        Assert.Throws<DailyLimitException>(() => Models(_robins).ClaudeClient);
        Assert.Throws<DailyLimitException>(() => Models(_robins).Client);

        Limit(1000);  // raised: no restart
        Assert.NotNull(Models(_robins).ClaudeClient);
        Limit(null);
        Assert.Null(DailyLimit.Of(_robins));
        Assert.False(DailyLimit.Reached(_robins));
    }

    [Theory]
    [InlineData(-24)]
    [InlineData(24)]
    public void ATimeZoneElsewhereDoesntGetAroundIt(int hours)
    {
        Limit(100);
        new Store(_robins).AddUsage(DateTime.Now.AddHours(hours), Call(100), UsageKind.Chat);
        Assert.True(DailyLimit.Reached(_robins));
    }

    [Fact]
    public void ThePersonCantChangeItAndSomeoneRemovedGetsNothing()
    {
        Limit(0);
        Assert.True(DailyLimit.Reached(_robins));
        var settings = new DeltaSettings(_robins);
        settings.Change(new() { ["dailyLimit"] = 1_000_000 });
        settings.Change(new() { ["dailyTokenBudget"] = 1_000_000 });
        Assert.True(DailyLimit.Reached(_robins));
        Assert.Equal(0, (long)settings.Current()["dailyLimit"]!);

        new DoorPlan("http://0.0.0.0:5180", "http://127.0.0.1:5201", []).Save(_dir);
        Assert.Equal(0, DailyLimit.Of(_robins));
    }

    [Fact]
    public void WhoeverRunsTheInstallHasNone()
    {
        Limit(0);
        var jordans = new DeltaOptions { DataDirectory = _dir, AnthropicKeyFile = "anthropic-key.txt", Engine = false };
        Assert.Null(DailyLimit.Of(jordans));
        Assert.NotNull(Models(jordans).ClaudeClient);
    }

    [Fact]
    public void TheCheckDoesntAskAPersonToRunTheServer()
    {
        var facts = new SettingsCheck.Facts(true, true, true, false, "personal", [], [], RunsInstall: false, LimitReached: true);
        var found = SettingsCheck.Find(facts);
        Assert.DoesNotContain(found, f => f.Page == "workspaces");
        Assert.Contains(found, f => f.Page == "delta" && f.Title.Contains("paused until midnight"));
        Assert.Contains(SettingsCheck.Find(facts with { RunsInstall = true }), f => f.Page == "workspaces");
    }

    private sealed class NoHttp : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => throw new InvalidOperationException("No calls here.");
    }
}
