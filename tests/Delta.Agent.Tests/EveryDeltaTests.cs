using System.Net;
using System.Net.Sockets;
using Delta.Agent;
using Delta.Door;
using Delta.Installing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

namespace Delta.Agent.Tests;

/// <summary>A new version goes in for everyone on the server, or for nobody.</summary>
public sealed class EveryDeltaTests : IDisposable
{
    private const string Public = "http://127.0.0.1:5180", Primary = "http://127.0.0.1:5201", Robins = "http://127.0.0.1:5202", Sams = "http://127.0.0.1:5203";
    private readonly string _dir = Directory.CreateTempSubdirectory("delta-every-").FullName;
    private readonly FakeControl _services;
    private readonly List<string> _said = [];

    /// <summary>Whether what's at an address answers, given the version in the app folder.</summary>
    private Func<string, string, bool> _answers = (_, _) => true;

    public EveryDeltaTests()
    {
        _services = new(() => Version(App));
        Put(App, "old");
        Put(Staged, "new");
        Directory.CreateDirectory(Data);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_dir, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private string App => Path.Combine(_dir, "apps", "app");
    private string Staged => Path.Combine(_dir, "staging", "app");
    private string Old => Path.Combine(_dir, "apps", "app.old");
    private string Data => Path.Combine(_dir, "data");

    private static void Put(string app, string version)
    {
        Directory.CreateDirectory(app);
        File.WriteAllText(Path.Combine(app, "version"), version);
    }

    private static string Version(string app) => File.ReadAllText(Path.Combine(app, "version"));

    private EveryDelta Every() => new(_services, Data, Public, _said.Add,
        (url, _) => Task.FromResult(_answers(url.Replace("/api/health", ""), Version(App))), patience: TimeSpan.FromSeconds(2));

    private void Household()
    {
        new DoorPlan("http://0.0.0.0:5180", Primary, [new("robin", "Robin", Robins), new("sam", "Sam", Sams)]).Save(Data);
        foreach (var service in new[] { "DeltaDoor", "DeltaPerson-robin", "DeltaPerson-sam" })
        {
            _services.All[service] = "running";
        }
    }

    /// <summary>What a Delta leaves in its folder when it upgrades its database.</summary>
    private static void Upgrade(string folder, string database, string before, string after)
    {
        Directory.CreateDirectory(Path.Combine(folder, "database-backups"));
        File.WriteAllText(Path.Combine(folder, "database-backups", $"{database}.before-20270101000000_Next"), before);
        File.WriteAllText(Path.Combine(folder, database), after);
        File.WriteAllText(Path.Combine(folder, database + "-wal"), "unsaved " + after);
    }

    [Fact]
    public async Task EveryoneIsStoppedBeforeTheSwapAndStartedAfterIt()
    {
        Household();
        var placed = 0;
        await Every().UpdateAsync(App, Staged, Old, () => placed++);
        Assert.Equal(["stop DeltaHost old", "stop DeltaDoor old", "stop DeltaPerson-robin old", "stop DeltaPerson-sam old", "stop Delta old",
            "start Delta new", "start DeltaPerson-robin new", "start DeltaPerson-sam new", "start DeltaDoor new"], _services.Did);
        Assert.Equal(1, placed);
        Assert.Equal("old", Version(Old));
    }

    [Fact]
    public async Task AnInstallWithOnePersonHasOnlyDelta()
    {
        await Every().UpdateAsync(App, Staged, Old);
        Assert.Equal(["stop DeltaHost old", "stop Delta old", "start Delta new"], _services.Did);
    }

    [Theory]
    [InlineData(Primary, "Delta didn't")]
    [InlineData(Robins, "Robin's Delta didn't")]
    [InlineData(Public, "The front door didn't")]
    public async Task OneThatFailsPutsEveryoneBackWithTheirDatabases(string fails, string says)
    {
        Household();
        var robins = DoorPlan.PersonFolder(Data, "robin");
        var sams = DoorPlan.PersonFolder(Data, "sam");
        Directory.CreateDirectory(sams);
        File.WriteAllText(Path.Combine(sams, "delta.db"), "sam's, not upgraded");
        Directory.CreateDirectory(Path.Combine(sams, "database-backups"));
        var earlier = Path.Combine(sams, "database-backups", "delta.db.before-20260101000000_Before");
        File.WriteAllText(earlier, "from an update last year");
        File.SetCreationTimeUtc(earlier, DateTime.UtcNow.AddYears(-1));
        _answers = (url, version) => version == "old" || url != fails;
        _services.Started = (service, version) =>
        {
            if (version == "new" && service == "Delta") Upgrade(Data, "delta.db", "jordan's", "jordan's, upgraded");
            if (version == "new" && service == "DeltaPerson-robin") Upgrade(robins, "delta.db", "robin's", "robin's, upgraded");
        };

        var failed = await Assert.ThrowsAsync<InvalidOperationException>(() => Every().UpdateAsync(App, Staged, Old));

        Assert.StartsWith(says, failed.Message);
        Assert.EndsWith("The version before was put back for everyone.", failed.Message);
        Assert.Equal("old", Version(App));
        Assert.All(_services.All.Where(s => s.Key != "DeltaHost"), s => Assert.Equal("running", s.Value));
        Assert.Equal("jordan's", File.ReadAllText(Path.Combine(Data, "delta.db")));
        Assert.Equal("robin's", File.ReadAllText(Path.Combine(robins, "delta.db")));
        Assert.False(File.Exists(Path.Combine(robins, "delta.db-wal")));  // the upgraded one's: not the restored one's
        Assert.Equal("sam's, not upgraded", File.ReadAllText(Path.Combine(sams, "delta.db")));
        // The upgraded one is kept.
        var kept = Directory.GetFiles(Path.Combine(robins, "database-backups"), "delta.db.undone-*").Order().ToList();
        Assert.Equal(["robin's, upgraded", "unsaved robin's, upgraded"], kept.Select(File.ReadAllText));
    }

    [Fact]
    public async Task OneThatWasBrokenBeforeDoesntHoldUpTheRest()
    {
        Household();
        _answers = (url, _) => url != Robins;
        await Every().UpdateAsync(App, Staged, Old, deltaMust: true);
        Assert.Equal("new", Version(App));
        Assert.Contains(_said, s => s.StartsWith("Robin's Delta doesn't answer", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AFailureWhilePreparingIsUndoneToo()
    {
        Household();
        var failed = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Every().UpdateAsync(App, Staged, Old, () => throw new UnauthorizedAccessException("Couldn't set the folder's access.")));
        Assert.StartsWith("Couldn't set the folder's access.", failed.Message);
        Assert.Equal("old", Version(App));
        Assert.Equal("running", _services.All["DeltaPerson-sam"]);
    }

    [Fact]
    public async Task ASwapThatFailsLeavesEveryoneRunning()
    {
        Household();
        Directory.Delete(Staged, true);
        await Assert.ThrowsAnyAsync<IOException>(() => Every().UpdateAsync(App, Staged, Old));
        Assert.Equal("old", Version(App));
        Assert.All(_services.All.Where(s => s.Key != "DeltaHost"), s => Assert.Equal("running", s.Value));
    }

    [Fact]
    public async Task ARealDatabaseGoesBackToBeforeItsUpgrade()
    {
        var path = Path.Combine(Data, "delta.db");
        string before;
        using (var db = new Delta.Agent.Data.DeltaDb(path))
        {
            before = db.Database.GetMigrations().SkipLast(1).Last();
            db.GetService<IMigrator>().Migrate(before);  // as the version before left it
        }
        var since = DateTime.UtcNow;
        Delta.Agent.Data.DataContext.ForgetMigrated();
        var options = new DeltaOptions { DataDirectory = Data, Engine = false };
        using (var db = Delta.Agent.Data.DeltaDb.Open(options))
        {
            Assert.Empty(db.Database.GetPendingMigrations());
        }
        SqliteConnection.ClearAllPools();

        await Every().RestoreDatabasesAsync(since);

        using (var db = new Delta.Agent.Data.DeltaDb(path))
        {
            Assert.Equal(before, db.Database.GetAppliedMigrations().Last());
        }
        SqliteConnection.ClearAllPools();
    }

    /// <summary>Two real Deltas and the door, run from an app folder that's swapped under them, first for a good one, then a broken one.</summary>
    [Fact]
    public async Task RealDeltasAreUpdatedAndPutBack()
    {
        var built = Path.GetDirectoryName(typeof(DeltaOptions).Assembly.Location)!;
        Directory.Delete(App, true);
        Directory.Delete(Staged, true);
        Copy(built, App);
        Copy(built, Staged);
        Put(App, "one");
        Put(Staged, "two");
        var (door, jordans, robins) = (Free(), Free(), Free());
        new DoorPlan(door, jordans, [new("robin", "Robin", robins)]).Save(Data);
        Directory.CreateDirectory(DoorPlan.PersonFolder(Data, "robin"));
        using var processes = new ProcessServices(Data, door, Path.Combine(App, "Delta.Agent.dll"));
        processes.Install("DeltaPerson-robin", "--Delta:Person=robin", "", "");
        processes.Install("DeltaDoor", "door", "", "");
        var every = new EveryDelta(processes, Data, door, _said.Add, wait: TimeSpan.FromSeconds(60));
        Assert.Null(await every.StartAsync(["Delta", "DeltaPerson-robin", "DeltaDoor"]));

        await every.UpdateAsync(App, Staged, Old);
        Assert.Equal("two", Version(App));
        Assert.Equal(3, (await every.AnsweringAsync()).Count);

        Copy(built, Staged);
        Put(Staged, "three");
        File.WriteAllText(Path.Combine(Staged, "Delta.Agent.dll"), "not a program");
        var failing = new EveryDelta(processes, Data, door, _said.Add, wait: TimeSpan.FromSeconds(20));
        var failed = await Assert.ThrowsAsync<InvalidOperationException>(() => failing.UpdateAsync(App, Staged, Old));
        Assert.EndsWith("put back for everyone.", failed.Message);
        Assert.Equal("two", Version(App));
        Assert.Equal(3, (await every.AnsweringAsync()).Count);
    }

    private static void Copy(string from, string to)
    {
        foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(to, Path.GetRelativePath(from, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, true);
        }
    }

    private static string Free()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";
    }

    private sealed class FakeControl(Func<string> version) : IServiceControl
    {
        public Dictionary<string, string> All { get; } = new() { ["DeltaHost"] = "running", ["Delta"] = "running" };
        public List<string> Did { get; } = [];
        public Action<string, string>? Started { get; set; }

        public IReadOnlyList<string> Named(string prefix) => [.. All.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).Order(StringComparer.Ordinal)];
        public string? State(string service) => All.GetValueOrDefault(service);

        public void Start(string service)
        {
            if (All[service] == "running") return;
            All[service] = "running";
            Did.Add($"start {service} {version()}");
            Started?.Invoke(service, version());
        }

        public void Stop(string service)
        {
            if (All[service] == "stopped") return;
            All[service] = "stopped";
            Did.Add($"stop {service} {version()}");
        }
    }
}
