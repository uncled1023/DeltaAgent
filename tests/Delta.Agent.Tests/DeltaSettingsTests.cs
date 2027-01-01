using System.Text.Json.Nodes;
using Delta.Agent;
using Delta.Agent.Picture;
using Delta.Workspaces;
using Xunit;

namespace Delta.Agent.Tests;

/// <summary>Settings → Delta: what the user sets is saved over appsettings' values and takes effect at once.</summary>
public sealed class DeltaSettingsTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("delta-settings-").FullName;

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();  // what's set is in the change log too, in a database
        Directory.Delete(_dir, recursive: true);
    }

    [Fact]
    public void WhatsSetReplacesAppsettingsAtOnceAndAfterARestart()
    {
        var options = new DeltaOptions { DataDirectory = _dir, DailyNudgeBudget = 3, QuietStart = "21:30" };
        var settings = new DeltaSettings(options);
        Assert.Equal(3, (int?)settings.Current()["dailyNudgeBudget"]);
        Assert.All(settings.Current()["checks"]!.AsArray(), c => Assert.True((bool?)c!["on"]));

        Assert.Null(settings.Change(new JsonObject
        {
            ["dailyNudgeBudget"] = 5, ["quietStart"] = "22:00", ["backgroundDailyTokenBudget"] = 1_000_000, ["embeddingModel"] = "nomic-embed-text",
            ["checksOff"] = new JsonArray("tripLodging", "astrology"),
            ["attention"] = new JsonObject { ["hgc"] = "nudge", ["work"] = "quiet" },
        }));
        Assert.Equal(5, options.DailyNudgeBudget);
        Assert.Equal("22:00", options.QuietStart);
        Assert.Equal("21:30", new DeltaOptions().QuietStart);  // the rest as they were
        Assert.Equal(1_000_000, options.BackgroundDailyTokenBudget);
        Assert.Equal("nomic-embed-text", options.EmbeddingModel);
        Assert.Equal([InsightKind.TripLodging], options.JoiningChecksOff);  // one it doesn't know is left out
        Assert.Equal("nudge", options.WorkspaceAttention["HGC"]);

        // A change names only what it changes; "interrupt" is the default, so it's no longer kept.
        Assert.Null(settings.Change(new JsonObject { ["attention"] = new JsonObject { ["work"] = "interrupt" } }));
        Assert.Equal(5, options.DailyNudgeBudget);
        Assert.False(options.WorkspaceAttention.ContainsKey("work"));
        Assert.Equal("nudge", options.WorkspaceAttention["hgc"]);

        // After a restart, appsettings' values first, then these over them.
        var restarted = new DeltaOptions { DataDirectory = _dir };
        DeltaSettings.Apply(restarted);
        Assert.Equal(5, restarted.DailyNudgeBudget);
        Assert.Equal("22:00", restarted.QuietStart);
        Assert.Equal([InsightKind.TripLodging], restarted.JoiningChecksOff);
        Assert.False((bool?)new DeltaSettings(restarted).Current()["checks"]!.AsArray().Single(c => (string?)c!["kind"] == InsightKind.TripLodging.Name())!["on"]);
    }

    [Fact]
    public void WhatIsntASettingIsRefusedAndNothingChanges()
    {
        var options = new DeltaOptions { DataDirectory = _dir };
        var settings = new DeltaSettings(options);
        Assert.NotNull(settings.Change(new JsonObject { ["quietStart"] = "late", ["dailyNudgeBudget"] = 4 }));
        Assert.NotNull(settings.Change(new JsonObject { ["dailyNudgeBudget"] = 50 }));
        Assert.NotNull(settings.Change(new JsonObject { ["dailyTokenBudget"] = -1 }));
        Assert.NotNull(settings.Change(new JsonObject { ["embeddingModel"] = "a b; rm" }));
        Assert.NotNull(settings.Change(new JsonObject { ["attention"] = new JsonObject { ["hgc"] = "shout" } }));
        Assert.Equal(new DeltaOptions().DailyNudgeBudget, options.DailyNudgeBudget);
        Assert.False(File.Exists(Path.Combine(_dir, DeltaSettings.FileName)));
    }

    [Fact]
    public void TheHouseIsWithTheUsersOwnThingsUntilItsGivenAWorkspace()
    {
        var options = new DeltaOptions { DataDirectory = _dir };
        var settings = new DeltaSettings(options);
        Assert.Equal(("personal", false), (options.House, options.HasHouse));
        Assert.NotNull(settings.Change(new JsonObject { ["houseWorkspace"] = "../household" }));
        Assert.Null(settings.Change(new JsonObject { ["houseWorkspace"] = "household" }));
        Assert.Equal(("household", "personal"), (options.House, options.DefaultWorkspace));
        Assert.Null(settings.Change(new JsonObject { ["quietStart"] = "22:00" }));  // another setting leaves it
        var again = new DeltaOptions { DataDirectory = _dir };
        DeltaSettings.Apply(again);
        Assert.Equal("household", again.House);

        // A page, a device's change and a list's name each go by it.
        Assert.Equal("household", WhereThingsGo.ForPage(options, "/api/Shopping/4/status"));
        Assert.Equal("personal", WhereThingsGo.ForPage(options, "/api/shoppinglists"));
        Assert.Equal("personal", WhereThingsGo.ForPage(options, "/api/captures"));
        Assert.Equal("household", WhereThingsGo.ForChange(options, "shopping.add", null));
        Assert.Equal("household", WhereThingsGo.ForChange(options, "todo.add", "groceries"));
        Assert.Equal("personal", WhereThingsGo.ForChange(options, "todo.add", "notes"));
        Assert.Equal("personal", WhereThingsGo.ForChange(options, "reminder.add", null));
        Assert.Equal("shopping (personal)", WhereThingsGo.ListName(options, "personal", "shopping", _ => false));
        Assert.Equal("shopping", WhereThingsGo.ListName(options, "household", "shopping", _ => false));
        Assert.Equal("notes (household)", WhereThingsGo.ListName(options, "household", "notes", l => l == "notes"));

        // Back with the user's own things.
        Assert.Null(settings.Change(new JsonObject { ["houseWorkspace"] = "personal" }));
        Assert.False(options.HasHouse);
        Assert.Equal("shopping", WhereThingsGo.ListName(options, "personal", "shopping", _ => false));
    }

    [Fact]
    public void AHouseThatIsntThereIsSaid()
    {
        var act = new WorkspaceSettings { Out = "full", Actions = "act" };
        Assert.Contains(SettingsCheck.Find(Facts(Workspace("personal", act)) with { House = "household" }), f => f is { Severity: "fix", Title: "There's no Household workspace" });
        Assert.Contains(SettingsCheck.Find(Facts(Workspace("personal", act), Workspace("household", act with { Out = "cleaned" })) with { House = "household" }),
            f => f.Title == "Household isn't Open");
        Assert.Contains(SettingsCheck.Find(Facts(Workspace("personal", act), Workspace("household", act with { Actions = "read" })) with { House = "household" }),
            f => f is { Workspace: "household", Severity: "suggest" });
        Assert.Empty(SettingsCheck.Find(Facts(Workspace("personal", act), Workspace("household", act)) with { House = "household" }));
    }

    [Fact]
    public void EveryCheckAcrossWorkspacesHasANameOnThePage() =>
        Assert.All(Watchtower.JoiningKinds, k => Assert.NotEqual(k.Words(), Watchtower.JoiningTitle(k), StringComparer.OrdinalIgnoreCase));

    [Theory]
    [InlineData("interrupt", null, "interrupt")]
    [InlineData("interrupt", "nudge", "nudge")]
    [InlineData("nudge", "nudge", "nudge")]
    [InlineData("interrupt", "quiet", "note")]
    [InlineData("nudge", "quiet", "note")]
    [InlineData("review", "quiet", "review")]
    public void AWorkspaceIsNoLouderThanTheUserLetsIt(string asked, string? level, string shown) =>
        Assert.Equal(shown, Attention.Cap(asked, level));

    [Fact]
    public void DeltaStartsWithoutAKeyAndTakesOneTypedLater()
    {
        var options = new DeltaOptions { DataDirectory = _dir };
        var secrets = new Secrets(options);  // no key: Delta still starts
        Assert.False(secrets.HasAnthropicKey);
        Assert.NotNull(SetupGuide.Problem("not-a-key"));
        Assert.NotNull(SetupGuide.Problem("sk-ant- has spaces in it here"));
        Assert.Null(SetupGuide.Problem("sk-ant-placeholder-000000000000"));
        secrets.SetAnthropicKey(" sk-ant-placeholder-000000000000 \n");
        Assert.Equal("sk-ant-placeholder-000000000000", secrets.AnthropicApiKey);  // read when used: no restart
    }

    private sealed class Answers(System.Net.HttpStatusCode? code) : HttpMessageHandler
    {
        public string? Key { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Key = request.Headers.GetValues("x-api-key").Single();
            return code is { } c ? Task.FromResult(new HttpResponseMessage(c)) : throw new HttpRequestException("no network");
        }
    }

    [Theory]
    [InlineData(200, null)]
    [InlineData(401, "didn't accept")]
    [InlineData(529, "answered 529")]
    [InlineData(null, "couldn't reach")]
    public async Task AKeyIsTriedBeforeItsKept(int? answer, string? said)
    {
        var anthropic = new Answers((System.Net.HttpStatusCode?)answer);
        using var http = new HttpClient(anthropic);
        var refused = await SetupGuide.RefusedAsync(http, "sk-ant-placeholder-000000000000", CancellationToken.None);
        Assert.Equal("sk-ant-placeholder-000000000000", anthropic.Key);
        if (said is null) Assert.Null(refused);
        else Assert.Contains(said, refused);
    }

    [Theory]
    [InlineData("http://0.0.0.0:5180", "http://192.0.2.7:5180")]
    [InlineData("http://*:5180", "http://192.0.2.7:5180")]
    [InlineData("http://127.0.0.1:5180", null)]
    [InlineData("http://localhost:5181;http://+:5180", "http://192.0.2.7:5180")]
    [InlineData("http://delta.example:5180", "http://delta.example:5180")]
    public void OtherDevicesAreToldAnAddressThatReachesDelta(string urls, string? address) =>
        Assert.Equal(address, SetupGuide.HomeAddress(urls, ["192.0.2.7", "198.51.100.4"]));

    [Fact]
    public void WithoutANetworkThereIsNoAddressToTell() => Assert.Null(SetupGuide.HomeAddress("http://0.0.0.0:5180", []));

    [Fact]
    public void WhoDeltaIsForIsAskedOnceAndCanChange()
    {
        var options = new DeltaOptions { DataDirectory = _dir };
        var settings = new DeltaSettings(options);
        Assert.Null(settings.UsedBy);  // not said yet: the guide asks
        settings.Change(new JsonObject { ["usedBy"] = "solo" });
        Assert.Equal("solo", new DeltaSettings(options).UsedBy);
        settings.Change(new JsonObject { ["usedBy"] = "household" });
        settings.Change(new JsonObject { ["dailyNudgeBudget"] = 2 });  // another setting leaves it alone
        Assert.Equal("household", settings.UsedBy);
        Assert.NotNull(settings.Change(new JsonObject { ["usedBy"] = "everyone" }));
        Assert.Equal("household", settings.UsedBy);
        // One that had a house before this was ever asked is a household's.
        Assert.Equal("household", new DeltaSettings(new DeltaOptions { DataDirectory = Path.Combine(_dir, "before"), HouseWorkspace = "household" }).UsedBy);
    }

    // ---- the check: is everything set up right? ------------------------------------------------------------------

    private static SettingsCheck.WorkspaceFacts Workspace(string name, WorkspaceSettings settings, bool approved = true, bool online = true,
        bool reading = true, string? host = "running") => new(name, approved, online, reading, host, settings);

    private static SettingsCheck.Facts Facts(params SettingsCheck.WorkspaceFacts[] workspaces) =>
        new(Encryption: true, PhoneApproved: true, DeltaKey: true, DeltaOverBudget: false, DefaultWorkspace: "personal", workspaces, []);

    [Fact]
    public void SetUpRightFindsNothing()
    {
        var personal = new WorkspaceSettings { Out = "full", Actions = "act" };
        Assert.Empty(SettingsCheck.Find(Facts(Workspace("personal", personal), Workspace("hgc", new WorkspaceSettings()))));
    }

    [Fact]
    public void TheCheckSaysWhatToFixFirstAndWhere()
    {
        var found = SettingsCheck.Find(Facts(
            Workspace("personal", new WorkspaceSettings { Out = "full", Actions = "read", KeepDays = 30 }),
            Workspace("hgc", new WorkspaceSettings(), reading: false),
            Workspace("work", new WorkspaceSettings(), approved: false),
            Workspace("side", new WorkspaceSettings(), host: "stopped")) with { DeltaKey = false });

        // What isn't working comes first, each on the page it's changed on.
        Assert.Equal(["fix", "fix", "fix", "fix", "suggest", "suggest"], found.Select(f => f.Severity));
        Assert.Contains(found, f => f is { Page: "delta", Title: "Delta has no model key" });
        Assert.Contains(found, f => f is { Page: "workspace", Workspace: "hgc", Title: "HGC isn't reading anything", Section: "model" });
        Assert.Contains(found, f => f is { Workspace: "work", Title: "WORK isn't approved" });
        Assert.Contains(found, f => f is { Workspace: "side", Title: "SIDE is stopped" });
        // Delta can't act through Personal on Answer only, and a keeping limit drops items: both suggested.
        // Both are changed on its Privacy tab, which Go there opens.
        Assert.Contains(found, f => f is { Workspace: "personal", Severity: "suggest", Section: "privacy" } && f.Title.StartsWith("Delta may only read through"));
        Assert.Contains(found, f => f is { Workspace: "personal", Severity: "suggest", Section: "privacy" } && f.Title.Contains("dropped after 30 days"));
        // Unapproved, nothing else is said about it (it can't be changed until then).
        Assert.Single(found, f => f.Workspace == "work");
    }

    [Fact]
    public void AWorkspaceThatHasJustConnectedIsNotCalledIdle()
    {
        // Restarted a minute ago, it hasn't published what it reads yet: nothing to fix until it's had the time.
        var settling = SettingsCheck.Find(Facts(Workspace("personal", new WorkspaceSettings { Actions = "act" }, reading: false) with { Settling = true }));
        Assert.Empty(settling);
        var idle = SettingsCheck.Find(Facts(Workspace("personal", new WorkspaceSettings { Actions = "act" }, reading: false)));
        Assert.Equal(["Personal isn't reading anything"], idle.Select(f => f.Title));
    }

    [Fact]
    public void WithoutEncryptionOrAPersonalWorkspaceTheCheckSaysSo()
    {
        var found = SettingsCheck.Find(Facts() with { Encryption = false, PhoneApproved = false });
        Assert.Equal(["Encryption isn't set up", "There are no workspaces yet"], found.Select(f => f.Title));
        found = SettingsCheck.Find(Facts(Workspace("hgc", new WorkspaceSettings())) with { PhoneApproved = false });
        Assert.Equal(["No phone is approved for encryption", "There's no Personal workspace"], found.Select(f => f.Title));
        // No phone at all is a choice, not a fault: suggested, and after what does need fixing.
        found = SettingsCheck.Find(Facts(Workspace("hgc", new WorkspaceSettings())) with { PhoneApproved = false, HasPhone = false });
        Assert.Equal([("fix", "There's no Personal workspace"), ("suggest", "Your phone isn't connected")], found.Select(f => (f.Severity, f.Title)));
    }
}
