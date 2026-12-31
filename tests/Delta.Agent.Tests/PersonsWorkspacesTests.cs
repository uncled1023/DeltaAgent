using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using Delta.Agent;
using Delta.Agent.Data;
using Delta.Door;
using Delta.Host;
using Delta.Installing;
using Delta.Sealing;
using Delta.Workspaces.Spoke;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Delta.Agent.Tests;

/// <summary>Another person's own workspaces on somebody's server (docs/architecture/household.md, "A workspace of your own on their server").</summary>
public sealed class PersonsWorkspacesTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("delta-theirs-").FullName;
    private readonly Services _services = new();
    private readonly Actions _actions;
    private readonly Someone _jordan = new(), _robin = new();
    private readonly PeopleHost _people;

    public PersonsWorkspacesTests()
    {
        File.WriteAllText(Path.Combine(_dir, "anthropic-key.txt"), "sk-ant-not-a-real-key-000000");
        _actions = new Actions(_services);
        _people = new PeopleHost(_dir, "http://0.0.0.0:5180", Path.Combine(_dir, "anthropic-key.txt"), _services, _ => Task.FromResult(true), NullLogger.Instance);
    }

    public void Dispose()
    {
        _jordan.Dispose();
        _robin.Dispose();
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_dir, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private HostQueue Jordans => new(Path.Combine(_dir, "host"));
    private HostQueue Robins => new(_people.QueueOf("robin"));

    private DeltaHost Host() => new(Jordans, _actions, Path.Combine(_dir, "host-private", "owner.pin"), NullLogger.Instance, "1.0", people: _people);

    private Task AddRobin() => _people.AddAsync("robin", "Robin", Invitation.Hash("robin.made-up"), CancellationToken.None);

    private async Task<HostResult> Ask(HostQueue queue, Someone who, string op, string? name, string hub = "http://127.0.0.1:5180")
    {
        var envelope = who.Signed(op, name, hub);
        queue.Submit(envelope);
        await Host().PassAsync(DateTimeOffset.UtcNow, CancellationToken.None);
        return queue.Result(HostRequest.Parse(envelope.Json)!.Id)!;
    }

    [Fact]
    public async Task TheyMakeOneThemselvesAndOnlyTheySeeIt()
    {
        await AddRobin();
        // Both have a Personal: Jordan's by its name, Robin's says whose it is.
        Assert.True((await Ask(Jordans, _jordan, "create", "personal")).Ok);
        var made = await Ask(Robins, _robin, "create", "personal", hub: "http://127.0.0.1:1");
        Assert.True(made.Ok, made.Error);
        // At the address Host gave Robin's Delta, whatever it says, and with the check from Robin's own encryption ID.
        Assert.Equal($"create robin.personal 123456-{SealFormat.OwnerCheck(_robin.OwnerPub, "personal")} {_people.Here().Single().Url}", _actions.Done[^1]);

        Assert.Equal("personal", Assert.Single(Robins.Status(DateTimeOffset.UtcNow)!.Workspaces).Name);
        Assert.Null(Robins.Status(DateTimeOffset.UtcNow)!.People);
        await Host().PassAsync(DateTimeOffset.UtcNow, CancellationToken.None);
        Assert.Equal("personal", Assert.Single(Jordans.Status(DateTimeOffset.UtcNow)!.Workspaces).Name);

        // Stopping "personal" stops the asker's.
        Assert.True((await Ask(Robins, _robin, "stop", "personal")).Ok);
        Assert.Equal("stop robin.personal", _actions.Done[^1]);
        Assert.True((await Ask(Jordans, _jordan, "stop", "personal")).Ok);
        Assert.Equal("stop personal", _actions.Done[^1]);
    }

    [Theory]
    [InlineData("update", null)]
    [InlineData("update-server", null)]
    [InlineData("check-updates", null)]
    [InlineData("configure-releases", null)]
    [InlineData("remove-person", "robin")]
    [InlineData("limit-person", "robin")]
    public async Task NothingAboutTheServerIsTheirsToAsk(string op, string? name)
    {
        await AddRobin();
        _services.Did.Clear();
        var result = await Ask(Robins, _robin, op, name);
        Assert.Contains("Only whoever runs this server", result.Error);
        Assert.Empty(_actions.Done);
        Assert.Empty(_services.Did);
        Assert.NotEmpty(_people.Here());
    }

    [Fact]
    public async Task EachIsAskedOnlyByTheirOwnDevices()
    {
        await AddRobin();
        Assert.True((await Ask(Jordans, _jordan, "create", "work")).Ok);
        Assert.True((await Ask(Robins, _robin, "create", "personal")).Ok);
        var done = _actions.Done.Count;
        Assert.Contains("different owner key", (await Ask(Robins, _jordan, "remove", "personal")).Error);
        Assert.Contains("different owner key", (await Ask(Jordans, _robin, "remove", "work")).Error);
        // Nor by a name that reads as somebody else's.
        Assert.Null(HostRequest.Parse(new HostRequest("abcdefgh", "remove", "robin.personal").ToJson()));
        Assert.Equal(done, _actions.Done.Count);

        // After an encryption reset of Robin's alone.
        Host().Repin("robin");
        using var again = new Someone();
        Assert.True((await Ask(Robins, again, "stop", "personal")).Ok);
        Assert.True((await Ask(Jordans, _jordan, "stop", "work")).Ok);
    }

    [Theory]
    [InlineData("http://127.0.0.1:5180 set-key --from C:/x")]
    [InlineData("ftp://127.0.0.1")]
    [InlineData("\" & calc")]
    public async Task AnAddressThatIsntOneIsNotPutOnACommandLine(string hub)
    {
        Assert.False((await Ask(Jordans, _jordan, "create", "work", hub)).Ok);
        Assert.Empty(_actions.Done);
    }

    [Fact]
    public async Task WhenTheyreRemovedTheirWorkspacesGoAndTheDataIsKept()
    {
        await AddRobin();
        await Ask(Robins, _robin, "create", "personal");
        await Ask(Jordans, _jordan, "create", "personal");
        var folder = Directory.CreateDirectory(Path.Combine(_dir, "workspaces", "robin.personal")).FullName;
        var jordans = Directory.CreateDirectory(Path.Combine(_dir, "workspaces", "personal")).FullName;
        File.WriteAllText(Path.Combine(folder, "engine.db"), "robins");
        await Ask(Jordans, _jordan, "remove-person", "robin");

        Assert.Null(_services.State("DeltaWorkspace-robin.personal"));
        Assert.NotNull(_services.State("DeltaWorkspace-personal"));
        Assert.False(Directory.Exists(folder));
        Assert.True(Directory.Exists(jordans));
        var kept = Directory.GetDirectories(Path.Combine(_dir, "people", "_removed")).Single();
        Assert.Equal("robins", File.ReadAllText(Path.Combine(kept, "workspaces", "personal", "engine.db")));

        // Somebody else by that id later is trusted by their own key, not by the first one's.
        await AddRobin();
        using var other = new Someone();
        Assert.True((await Ask(Robins, other, "create", "personal")).Ok);
    }

    [Fact]
    public async Task OneLeftBehindIsTakenAwayAsHostStarts()
    {
        _services.All["DeltaWorkspace-gone.personal"] = "running";
        _services.All["DeltaWorkspace-personal"] = "running";
        await _people.RepairAsync();
        Assert.Null(_services.State("DeltaWorkspace-gone.personal"));
        Assert.NotNull(_services.State("DeltaWorkspace-personal"));
    }

    [Fact]
    public async Task ItReadsTheKeyAndThePlanAndNothingOfTheirDeltas()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        await AddRobin();
        await Ask(Robins, _robin, "create", "personal");
        for (var pass = 0; pass < 2; pass++)
        {
            const string service = "DeltaWorkspace-robin.personal";
            Assert.Equal("ReadAndExecute", Access(Path.Combine(_dir, "anthropic-key.txt"), service));
            Assert.Equal("ReadAndExecute", Access(DoorPlan.PathIn(_dir), service));
            Assert.Equal("Modify", Access(DailyLimit.Folder(_dir, "robin"), service));
            Assert.Equal("", Access(DoorPlan.PersonFolder(_dir, "robin"), service));
            Assert.Equal("", Access(_people.QueueOf("robin"), service));
            // Robin's Delta leaves requests in its folder, and can't put another in its place.
            Assert.DoesNotContain("Modify", Access(_people.QueueOf("robin"), "DeltaPerson-robin", folderOnly: true));
            Assert.DoesNotContain("Delete", Access(_people.QueueOf("robin"), "DeltaPerson-robin", folderOnly: true));
            Assert.Equal("", Access(_people.QueueOf("robin"), "Delta"));
            await _people.RepairAsync();  // as Host starts, after an install set the folders anew
        }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static string Access(string path, string service, bool folderOnly = false)
    {
        FileSystemSecurity acl = Directory.Exists(path) ? new DirectoryInfo(path).GetAccessControl() : new FileInfo(path).GetAccessControl();
        return string.Join("; ", acl.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>()
            .Where(r => r.IdentityReference.Value == FolderAccess.ServiceSid(service).Value && !(folderOnly && r.PropagationFlags.HasFlag(PropagationFlags.InheritOnly)))
            .Select(r => (r.FileSystemRights & ~FileSystemRights.Synchronize).ToString()).Distinct());
    }

    [Fact]
    public async Task ItUsesTheServersClaudeWithinTheirDailyLimit()
    {
        await AddRobin();
        await Ask(Robins, _robin, "create", "personal");
        _people.Limit("robin", 100);
        var instance = new WorkspaceInstance("personal", Path.Combine(_dir, "workspaces", "robin.personal"), machineScope: false, of: "robin");
        Assert.Equal(Path.GetFullPath(_dir), instance.Install);
        var secrets = new WorkspaceSecrets(instance);
        Assert.True(secrets.OnServersKey && secrets.HasModel);
        var options = WorkspaceEngine.Options(instance, secrets);
        Assert.Equal("sk-ant-not-a-real-key-000000", options.ReadSecret(options.AnthropicKeyFile));

        var delta = new DeltaOptions { DataDirectory = _dir, AnthropicKeyFile = "anthropic-key.txt", Engine = false };
        delta.UsePerson("robin");
        static ModelCall Call(long tokens) => new("chat", ModelEngine.Claude, "claude-haiku-5-5", CallEffort.Default, tokens, 0, 0, 0, 0, 1);
        new Store(delta).AddUsage(DateTime.Now, Call(60));
        Assert.Equal(60, DailyLimit.UsedToday(options));
        new Store(options).WithinLimit();
        new Store(options).AddUsage(DateTime.Now, Call(50));
        Assert.Equal(110, DailyLimit.UsedToday(delta));  // together, whichever asks
        Assert.True(DailyLimit.Reached(delta) && DailyLimit.Reached(options));
        Assert.Throws<DailyLimitException>(() => new Store(options).WithinLimit());

        // On an account of its own it's nobody's limit.
        secrets.Set(WorkspaceSecrets.Anthropic, "sk-ant-robins-own-made-up-0000");
        Assert.False(secrets.OnServersKey);
        options = WorkspaceEngine.Options(instance, secrets);
        Assert.Equal("sk-ant-robins-own-made-up-0000", options.ReadSecret(options.AnthropicKeyFile));
        Assert.Null(DailyLimit.Of(options));
    }

    [Fact]
    public void WhoeverRunsTheServerHasTheirWorkspacesAsBefore()
    {
        Assert.Equal("workspace --name personal", WorkspaceServices.Arguments("personal"));
        Assert.Equal("workspace --name personal --of robin", WorkspaceServices.Arguments(WorkspaceServices.On("robin", "personal")));
        var instance = new WorkspaceInstance("personal", Path.Combine(_dir, "workspaces", "personal"), machineScope: false);
        var secrets = new WorkspaceSecrets(instance);
        Assert.False(secrets.HasModel);  // its own key, or none
        Assert.Null(secrets.Get(WorkspaceSecrets.Anthropic));
        Assert.Throws<ArgumentException>(() => new WorkspaceInstance("personal", _dir, false, of: "../jordan"));
    }

    /// <summary>A person with an encryption ID and an approved phone.</summary>
    private sealed class Someone : IDisposable
    {
        private readonly ECDsa _owner;
        private readonly SealingTests.TestDevice _phone = new("Phone");

        public string OwnerPub { get; }

        public Someone() => (OwnerPub, _, _owner) = SealFormat.NewOwner();

        public HostEnvelope Signed(string op, string? name, string hub)
        {
            var (json, at, entry) = (new HostRequest(Guid.NewGuid().ToString("N"), op, name).ToJson(), SealFormat.Now(), _phone.Entry());
            var approval = new KeySignature(SealFormat.Owner, at, SealFormat.SignWith(_owner,
                SealFormat.EnrollStatement(entry.KeyId, entry.AgreePub, entry.SignPub, entry.Name, at, SealFormat.Owner)));
            var when = DateTimeOffset.UtcNow.UtcDateTime.ToString("o");
            return new HostEnvelope(json, new KeySignature(_phone.KeyId, when, SealFormat.B64u(_phone.Sign(SealFormat.HostStatement(json, when, _phone.KeyId)))),
                new KeyDirectoryView(OwnerPub, [_phone.Entry(approval)]), op == "create" ? "123456" : null, op == "create" ? hub : null);
        }

        public void Dispose()
        {
            _owner.Dispose();
            _phone.Dispose();
        }
    }

    private sealed class Services : IServices
    {
        public Dictionary<string, string> All { get; } = new() { ["Delta"] = "running" };
        public List<string> Did { get; } = [];
        public IReadOnlyList<string> Named(string prefix) => [.. All.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal))];
        public string? State(string service) => All.GetValueOrDefault(service);
        public void Install(string service, string arguments, string title, string description) => Do(service, "stopped");
        public void Start(string service) => Do(service, "running");
        public void Stop(string service) => Do(service, "stopped");

        public void Delete(string service)
        {
            Did.Add(service);
            All.Remove(service);
        }

        private void Do(string service, string state)
        {
            Did.Add(service);
            All[service] = state;
        }
    }

    private sealed class Actions(Services services) : IHostActions
    {
        public List<string> Done { get; } = [];
        public IReadOnlyList<HostedWorkspace> List() =>
            [.. services.All.Where(s => s.Key.StartsWith(WorkspaceServices.Prefix, StringComparison.Ordinal)).Select(s => new HostedWorkspace(s.Key[WorkspaceServices.Prefix.Length..], s.Value))];
        public Task CreateAsync(string name, string hub, string code, CancellationToken ct) => Do($"create {name} {code} {hub}", () => services.All[WorkspaceServices.Prefix + name] = "running");
        public Task StartAsync(string name, CancellationToken ct) => Do($"start {name}", () => services.All[WorkspaceServices.Prefix + name] = "running");
        public Task StopAsync(string name, CancellationToken ct) => Do($"stop {name}", () => services.All[WorkspaceServices.Prefix + name] = "stopped");
        public Task UpdateAsync(CancellationToken ct) => Do("update", () => { });
        public Task RemoveAsync(string name, CancellationToken ct) => Do($"remove {name}", () => services.All.Remove(WorkspaceServices.Prefix + name));

        private Task Do(string what, Action change)
        {
            change();
            Done.Add(what);
            return Task.CompletedTask;
        }
    }
}
