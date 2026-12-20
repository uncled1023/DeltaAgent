using System.Security.Cryptography;
using Delta.Host;
using Delta.Sealing;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Delta.Agent.Tests;

/// <summary>Delta Host does what an approved device signed, once, while it's fresh, and nothing else.</summary>
public sealed class DeltaHostTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("delta-host-").FullName;
    private readonly ECDsa _owner;
    private readonly string _ownerPub;
    private readonly SealingTests.TestDevice _phone = new("Pixel");
    private readonly FakeActions _actions = new();

    public DeltaHostTests()
    {
        (_ownerPub, _, _owner) = SealFormat.NewOwner();
    }

    public void Dispose()
    {
        _owner.Dispose();
        _phone.Dispose();
        Directory.Delete(_dir, recursive: true);
    }

    private HostQueue Queue => new(Path.Combine(_dir, "delta", "host"));

    private DeltaHost Host() => new(Queue, _actions, Path.Combine(_dir, "hostdata", "owner.pin"), NullLogger.Instance, "1.0");

    /// <summary>The key directory with the phone approved by the owner.</summary>
    private KeyDirectoryView Directory_(string? ownerPub = null)
    {
        var at = SealFormat.Now();
        var entry = _phone.Entry();
        var approval = new KeySignature(SealFormat.Owner, at, SealFormat.SignWith(_owner,
            SealFormat.EnrollStatement(entry.KeyId, entry.AgreePub, entry.SignPub, entry.Name, at, SealFormat.Owner)));
        return new KeyDirectoryView(ownerPub ?? _ownerPub, [_phone.Entry(approval)]);
    }

    private HostEnvelope Signed(string op, string? name, string? id = null, DateTimeOffset? at = null, SealingTests.TestDevice? by = null,
        KeyDirectoryView? directory = null)
    {
        var json = new HostRequest(id ?? Guid.NewGuid().ToString("N"), op, name).ToJson();
        var signer = by ?? _phone;
        var when = (at ?? DateTimeOffset.UtcNow).UtcDateTime.ToString("o");
        return new HostEnvelope(json, new KeySignature(signer.KeyId, when, SealFormat.B64u(signer.Sign(SealFormat.HostStatement(json, when, signer.KeyId)))),
            directory ?? Directory_(), op == "create" ? "123456" : null, op == "create" ? "http://127.0.0.1:5180" : null);
    }

    private static string IdOf(HostEnvelope e) => HostRequest.Parse(e.Json)!.Id;

    [Fact]
    public async Task ItDoesWhatAnApprovedDeviceSignedOnce()
    {
        var create = Signed("create", "work");
        var stop = Signed("stop", "work");
        Queue.Submit(create);
        Queue.Submit(stop);
        Assert.Equal(2, await Host().PassAsync(DateTimeOffset.UtcNow, CancellationToken.None));
        // The code goes on with the owner check from the owner key Host trusts, for the workspace to pin it by.
        Assert.Equal([$"create work 123456-{SealFormat.OwnerCheck(_ownerPub, "work")} http://127.0.0.1:5180", "stop work"], _actions.Done);
        Assert.True(Queue.Result(IdOf(create))!.Ok);
        Assert.Equal("1.0", Queue.Status(DateTimeOffset.UtcNow)!.Version);
        Assert.Equal("work", Assert.Single(Queue.Status(DateTimeOffset.UtcNow)!.Workspaces).Name);

        // The same request again (replayed) does nothing.
        Queue.Submit(stop);
        Assert.Equal(0, await Host().PassAsync(DateTimeOffset.UtcNow, CancellationToken.None));
        Assert.Equal(2, _actions.Done.Count);
        Assert.Contains("done already", Queue.Result(IdOf(stop))!.Error);
    }

    [Fact]
    public async Task ItRefusesWhatNoApprovedDeviceSigned()
    {
        using var stranger = new SealingTests.TestDevice("Stranger");
        var unsigned = Signed("remove", "work", by: stranger);
        var stale = Signed("remove", "work", at: DateTimeOffset.UtcNow - TimeSpan.FromHours(1));
        var tampered = Signed("stop", "work") with { };
        tampered = tampered with { Json = new HostRequest(IdOf(tampered), "remove", "work").ToJson() };
        foreach (var e in new[] { unsigned, stale, tampered })
        {
            Queue.Submit(e);
        }
        Assert.Equal(0, await Host().PassAsync(DateTimeOffset.UtcNow, CancellationToken.None));
        Assert.Empty(_actions.Done);
        Assert.Contains("approved devices", Queue.Result(IdOf(unsigned))!.Error);
        Assert.Contains("too long ago", Queue.Result(IdOf(stale))!.Error);
        Assert.Contains("approved devices", Queue.Result(IdOf(tampered))!.Error);
    }

    [Fact]
    public async Task ItKeepsTrustingTheOwnerItFirstSaw()
    {
        await Host().PassAsync(DateTimeOffset.UtcNow, CancellationToken.None);  // nothing yet: nothing pinned
        Queue.Submit(Signed("start", "work"));
        await Host().PassAsync(DateTimeOffset.UtcNow, CancellationToken.None);
        Assert.Equal(["start work"], _actions.Done);

        // Delta shows another owner (and a phone it approved): Host doesn't take it, until it's told to repin on the server.
        var (otherPub, _, other) = SealFormat.NewOwner();
        using (other)
        {
            var at = SealFormat.Now();
            var entry = _phone.Entry();
            var forged = new KeyDirectoryView(otherPub, [_phone.Entry(new KeySignature(SealFormat.Owner, at, SealFormat.SignWith(other,
                SealFormat.EnrollStatement(entry.KeyId, entry.AgreePub, entry.SignPub, entry.Name, at, SealFormat.Owner))))]);
            var request = Signed("remove", "work", directory: forged);
            Queue.Submit(request);
            await Host().PassAsync(DateTimeOffset.UtcNow, CancellationToken.None);
            Assert.Contains("different owner key", Queue.Result(IdOf(request))!.Error);
            Assert.Equal(["start work"], _actions.Done);

            Host().Repin();
            var again = Signed("remove", "work", directory: forged);
            Queue.Submit(again);
            await Host().PassAsync(DateTimeOffset.UtcNow, CancellationToken.None);
            Assert.True(Queue.Result(IdOf(again))!.Ok);
        }
    }

    [Fact]
    public async Task AFailedActionIsReported()
    {
        _actions.Fail = "work isn't on this server.";
        var request = Signed("start", "work");
        Queue.Submit(request);
        await Host().PassAsync(DateTimeOffset.UtcNow, CancellationToken.None);
        var result = Queue.Result(IdOf(request))!;
        Assert.False(result.Ok);
        Assert.Equal("work isn't on this server.", result.Error);
    }

    [Theory]
    [InlineData("""{"id":"abcdefgh","op":"start","name":"work"}""", true)]
    [InlineData("""{"id":"abcdefgh","op":"update"}""", true)]
    [InlineData("""{"id":"abcdefgh","op":"start","name":"delta"}""", false)]
    [InlineData("""{"id":"abcdefgh","op":"start","name":"../x"}""", false)]
    [InlineData("""{"id":"abcdefgh","op":"format","name":"work"}""", false)]
    [InlineData("""{"id":"short","op":"start","name":"work"}""", false)]
    public void OnlyRealRequestsParse(string json, bool ok) => Assert.Equal(ok, HostRequest.Parse(json) is not null);

    [Theory]
    [InlineData("http://0.0.0.0:5180", "http://127.0.0.1:5180")]
    [InlineData("http://*:5180;https://*:5181", "http://127.0.0.1:5180")]
    [InlineData("http://192.168.1.5:5180", "http://192.168.1.5:5180")]
    public void TheNewWorkspaceReachesDeltaOnThisMachine(string urls, string hub) => Assert.Equal(hub, HostEndpoints.LocalHub(urls));

    [Fact]
    public void HostCountsAsRunningOnlyWhileItsStatusIsFresh()
    {
        var now = DateTimeOffset.UtcNow;
        Queue.WriteStatus(new HostStatus((now - TimeSpan.FromMinutes(5)).ToString("o"), "1.0", []));
        Assert.Null(Queue.Status(now));
        Queue.WriteStatus(new HostStatus(now.ToString("o"), "1.0", []));
        Assert.NotNull(Queue.Status(now));
    }

    [Fact]
    public void WhatHostTrustsIsInAFolderOnlyItAndAdministratorsMayUse()
    {
        var queue = Path.Combine(_dir, "delta", "host");
        var own = Path.Combine(_dir, "delta", "host-private");
        Directory.CreateDirectory(queue);
        File.WriteAllText(Path.Combine(queue, "owner.pin"), _ownerPub);  // where Host kept it before, written by Host

        Assert.Empty(HostFolders.EnsurePrivate(own));
        HostProgram.MoveOwnState(queue, own);

        Assert.Equal(_ownerPub, File.ReadAllText(Path.Combine(own, "owner.pin")));
        Assert.False(File.Exists(Path.Combine(queue, "owner.pin")));
        if (OperatingSystem.IsWindows())
        {
            OnlyHostAndAdministrators(own);
        }
    }

    /// <summary>Nothing inherited from Delta's folder: LocalSystem, Administrators (and whoever runs this) only.</summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void OnlyHostAndAdministrators(string folder)
    {
        var acl = new DirectoryInfo(folder).GetAccessControl();
        Assert.True(acl.AreAccessRulesProtected);
        var who = acl.GetAccessRules(true, true, typeof(System.Security.Principal.SecurityIdentifier))
            .Cast<System.Security.AccessControl.FileSystemAccessRule>().Select(r => r.IdentityReference.Value).ToHashSet();
        var me = System.Security.Principal.WindowsIdentity.GetCurrent().User!.Value;
        Assert.Subset(new HashSet<string> { "S-1-5-18", "S-1-5-32-544", me }, who);
    }

    [Fact]
    public async Task HostWritesNothingThroughALinkInItsQueue()
    {
        var elsewhere = Directory.CreateDirectory(Path.Combine(_dir, "elsewhere")).FullName;
        var queue = Queue;
        var create = Signed("create", "work");
        queue.Submit(create);
        try
        {
            // What Delta's account could do to the queue's folder: its results somewhere else, for LocalSystem to write.
            Directory.CreateSymbolicLink(Path.Combine(queue.Directory, "results"), elsewhere);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return;  // links need a privilege this run doesn't have
        }

        await Assert.ThrowsAsync<InvalidOperationException>(() => Host().PassAsync(DateTimeOffset.UtcNow, CancellationToken.None));

        Assert.Empty(Directory.EnumerateFileSystemEntries(elsewhere));
        Assert.Single(Directory.GetFiles(Path.Combine(queue.Directory, "requests")));  // left as it was
    }

    private sealed class FakeActions : IHostActions
    {
        private readonly Dictionary<string, string> _workspaces = [];
        public List<string> Done { get; } = [];
        public string? Fail { get; set; }

        public IReadOnlyList<HostedWorkspace> List() => [.. _workspaces.Select(w => new HostedWorkspace(w.Key, w.Value))];

        public Task CreateAsync(string name, string hub, string code, CancellationToken ct) => Do($"create {name} {code} {hub}", () => _workspaces[name] = "running");
        public Task StartAsync(string name, CancellationToken ct) => Do($"start {name}", () => _workspaces[name] = "running");
        public Task StopAsync(string name, CancellationToken ct) => Do($"stop {name}", () => _workspaces[name] = "stopped");
        public Task UpdateAsync(CancellationToken ct) => Do("update", () => { });
        public Task RemoveAsync(string name, CancellationToken ct) => Do($"remove {name}", () => _workspaces.Remove(name));

        private Task Do(string what, Action change)
        {
            if (Fail is { } fail)
            {
                throw new InvalidOperationException(fail);
            }
            change();
            Done.Add(what);
            return Task.CompletedTask;
        }
    }
}
