using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Delta.Agent;
using Delta.Agent.Picture;
using Delta.Sealing;
using Delta.Workspaces;
using Delta.Workspaces.Spoke;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Delta.Agent.Tests;

/// <summary>
/// The match key made on a device (docs/orchestrator.md, "Structure crosses"; stage B4): kept on Delta sealed for every
/// approved device, handed to Delta's own engine with a device's signature, and to each workspace through its setup channel.
/// </summary>
public sealed class MatchKeyTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "delta-matchkey-" + Guid.NewGuid().ToString("N"));
    private readonly DeltaOptions _options;

    public MatchKeyTests()
    {
        Directory.CreateDirectory(_dir);
        _options = new DeltaOptions { DataDirectory = Path.Combine(_dir, "hub"), Engine = false };
        Directory.CreateDirectory(_options.DataDirectory);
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

    private KeyDirectory Keys(SealingTests.TestDevice phone)
    {
        var keys = new KeyDirectory(_options, NullLogger<KeyDirectory>.Instance);
        var at = SealFormat.Now();
        Assert.Null(keys.Register(1, phone.Name, phone.AgreePub, phone.SignPub, at, SealFormat.B64u(phone.Sign(SealFormat.RegisterStatement(phone.KeyId, 1, at)))).Error);
        var (ownerPub, _, owner) = SealFormat.NewOwner();
        using (owner)
        {
            var approval = new KeySignature(SealFormat.Owner, at, SealFormat.SignWith(owner,
                SealFormat.EnrollStatement(phone.KeyId, phone.AgreePub, phone.SignPub, phone.Name, at, SealFormat.Owner)));
            Assert.Null(keys.Setup(ownerPub, phone.KeyId, approval));
        }
        return keys;
    }

    [Fact]
    public void DeltaKeepsTheKeyOnlySealedForApprovedDevices()
    {
        using var phone = new SealingTests.TestDevice("Pixel");
        using var stranger = new SealingTests.TestDevice("Stranger");
        var share = new MatchKeyShare(_options, Keys(phone));
        var key = RandomNumberGenerator.GetBytes(32);
        var id = SealFormat.MatchKeyId(key);
        SealedEnvelope Sealed(SealingTests.TestDevice by, params SealingTests.TestDevice[] to) =>
            SealFormat.Seal(SealFormat.MatchKeyRef, MatchKeyShare.Sealer, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddYears(10), key,
                to.Select(d => (d.KeyId, d.AgreePub)), by.Sign);

        Assert.Null(share.Get());
        Assert.Contains("approved device", share.Put(new SharedMatchKey(stranger.KeyId, id, Sealed(stranger, phone))));
        Assert.Contains("isn't signed", share.Put(new SharedMatchKey(phone.KeyId, id, Sealed(stranger, phone))));
        Assert.Contains("isn't approved", share.Put(new SharedMatchKey(phone.KeyId, id, Sealed(phone, phone, stranger))));
        var other = SealFormat.Seal("work:x", MatchKeyShare.Sealer, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddYears(1), key, [(phone.KeyId, phone.AgreePub)], phone.Sign);
        Assert.Contains("isn't the match key", share.Put(new SharedMatchKey(phone.KeyId, id, other)));

        Assert.Null(share.Put(new SharedMatchKey(phone.KeyId, id, Sealed(phone, phone))));
        var kept = share.Get()!;
        Assert.Equal(id, kept.Id);
        Assert.Equal(key, SealFormat.Open(kept.Envelope, phone.SignPub, phone));  // only the devices open it
        Assert.DoesNotContain(Convert.ToBase64String(key), File.ReadAllText(_options.DataPath("match-key.json")));
        Assert.DoesNotContain(SealFormat.B64u(key), File.ReadAllText(_options.DataPath("match-key.json")));

    }

    [Fact]
    public void EveryProcessWithTheKeyMakesTheSameTokens()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var engine = MatchTokens.From(_options);  // its own key until a device sends one
        var workspace = new MatchTokens(key);
        Assert.NotEqual(engine.Address("pat@example.org"), workspace.Address("pat@example.org"));
        Assert.NotEqual(SealFormat.MatchKeyId(key), engine.Id);

        engine.Replace(key);
        MatchTokens.Save(_options.DataDirectory, key);
        Assert.Equal(workspace.Address("pat@example.org"), engine.Address("pat@example.org"));
        Assert.Equal(SealFormat.MatchKeyId(key), engine.Id);
        Assert.Equal(engine.Id, MatchTokens.IdIn(_options.DataDirectory));
        Assert.Equal(engine.Address("pat@example.org"), MatchTokens.From(_options).Address("pat@example.org"));  // kept
        Assert.Null(MatchTokens.IdIn(Path.Combine(_dir, "nowhere")));
    }

    [Fact]
    public async Task AWorkspaceTakesTheKeyAndSaysWhichItHas()
    {
        var instance = new WorkspaceInstance("hgc", Path.Combine(_dir, "hgc"), machineScope: false);
        var setup = new WorkspaceSetup(instance, new WorkspaceSecrets(instance), () => "running");
        var key = RandomNumberGenerator.GetBytes(32);

        Assert.Contains("isn't a match key", (string?)(await setup.RunAsync(new JsonObject { ["op"] = "match-key", ["key"] = "short" }, CancellationToken.None)).Reply["error"]);
        var taken = await setup.RunAsync(new JsonObject { ["op"] = "match-key", ["key"] = SealFormat.B64u(key) }, CancellationToken.None);
        Assert.True(taken.Restart);  // every token is made again with it
        Assert.Equal(SealFormat.MatchKeyId(key), (string?)taken.Reply["matchKeyId"]);
        Assert.Equal(SealFormat.MatchKeyId(key), MatchTokens.IdIn(instance.DataDirectory));
        Assert.False((await setup.RunAsync(new JsonObject { ["op"] = "match-key", ["key"] = SealFormat.B64u(key) }, CancellationToken.None)).Restart);

        // It says which it has when it connects: Delta lists the id for the devices (never the key).
        using var phone = new SealingTests.TestDevice("Pixel");
        var keys = Keys(phone);
        var hub = new WorkspaceHub(_options, new SealedStore(_options, NullLogger<SealedStore>.Instance), keys, NullLogger<WorkspaceHub>.Instance);
        using var identity = WorkspaceIdentity.Load(new WorkspaceSecrets(instance));
        var at = SealFormat.Now();
        Assert.Null(hub.Register(7, "hgc", identity.SignPub, at, identity.Sign(SealFormat.SpokeStatement("hgc", "register", "hgc", at, identity.SignPub)),
            matchKeyId: MatchTokens.IdIn(instance.DataDirectory)));
        Assert.Equal(SealFormat.MatchKeyId(key), hub.Link("hgc")!.MatchKeyId);
        // "delta" is Delta's own compartment: no workspace takes it.
        Assert.Contains("Delta's own", hub.Register(8, "delta", identity.SignPub, at, identity.Sign(SealFormat.SpokeStatement("delta", "register", "delta", at, identity.SignPub))));
    }
}
