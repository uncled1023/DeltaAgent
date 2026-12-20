using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Delta.Agent;
using Delta.Sealing;
using Delta.Workspaces;
using Delta.Workspaces.Spoke;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Delta.Agent.Tests;

/// <summary>
/// Notes sent to a workspace (docs/sealing.md, "Sealed for a workspace"): a device seals each for the workspace's receiving
/// key and signs it; Delta takes it only from an approved device, keeps only ciphertext, and the workspace collects it into
/// its own notes, after which Delta has nothing left.
/// </summary>
public sealed class WorkspaceInboundTests : IDisposable
{
    private const string Secret = "Pat: the Quillfeather grant budget passed, 40k";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "delta-inbound-" + Guid.NewGuid().ToString("N"));
    private readonly DeltaOptions _options;

    public WorkspaceInboundTests()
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

    [Fact]
    public void AWorkspaceThatKeepsPollingStaysSeen()
    {
        var keys = new KeyDirectory(_options, NullLogger<KeyDirectory>.Instance);
        var hub = new WorkspaceHub(_options, new SealedStore(_options, NullLogger<SealedStore>.Instance), keys, NullLogger<WorkspaceHub>.Instance);
        var instance = new WorkspaceInstance("hgc", Path.Combine(_dir, "seen"), machineScope: false);
        using var identity = WorkspaceIdentity.Load(new WorkspaceSecrets(instance));
        var at = SealFormat.Now();
        Assert.Null(hub.Register(7, "hgc", identity.SignPub, at, identity.Sign(SealFormat.SpokeStatement("hgc", "register", "hgc", at, identity.SignPub)),
            identity.AgreePub, identity.AgreeSig("hgc")));

        // Polling every 30 seconds for five minutes: what's kept follows it (within a minute), not the first poll.
        var start = DateTimeOffset.UtcNow;
        for (var i = 0; i <= 10; i++)
        {
            hub.Seen("hgc", start.AddSeconds(30 * i));
        }
        var seen = hub.Link("hgc")!.LastSeen!.Value;
        Assert.True(seen >= start.AddMinutes(4), $"last seen {seen:o}, polled until {start.AddMinutes(5):o}");
    }

    [Fact]
    public void AWorkspaceSettlesInForAFewMinutesEachTimeItComesBack()
    {
        var hub = new WorkspaceHub(_options, new SealedStore(_options, NullLogger<SealedStore>.Instance),
            new KeyDirectory(_options, NullLogger<KeyDirectory>.Instance), NullLogger<WorkspaceHub>.Instance);
        var start = DateTimeOffset.UtcNow;
        Assert.False(hub.Settling("hgc", start));  // never heard from: offline, not settling

        // Polling every 30 seconds: settling for its first three minutes, then not.
        for (var i = 0; i <= 10; i++)
        {
            hub.Seen("hgc", start.AddSeconds(30 * i));
        }
        Assert.True(hub.Settling("hgc", start.AddMinutes(2)));
        Assert.False(hub.Settling("hgc", start.AddSeconds(300)));

        // Gone for ten minutes (restarted), then back: settling again.
        hub.Seen("hgc", start.AddMinutes(15));
        Assert.True(hub.Settling("hgc", start.AddMinutes(15.5)));
        Assert.False(hub.Settling("hgc", start.AddMinutes(17)));  // no poll for two minutes: offline
    }

    [Theory]
    [MemberData(nameof(SpokeServer.Transports), MemberType = typeof(SpokeServer))]
    public async Task ANoteSentToAWorkspaceReachesOnlyIt(string transport)
    {
        using var phone = new SealingTests.TestDevice("Pixel");
        var keys = new KeyDirectory(_options, NullLogger<KeyDirectory>.Instance);
        var at = SealFormat.Now();
        Assert.Null(keys.Register(1, phone.Name, phone.AgreePub, phone.SignPub, at, SealFormat.B64u(phone.Sign(SealFormat.RegisterStatement(phone.KeyId, 1, at)))).Error);
        var (ownerPub, _, owner) = SealFormat.NewOwner();
        using (owner)
        {
            Assert.Null(keys.Setup(ownerPub, phone.KeyId, new KeySignature(SealFormat.Owner, at, SealFormat.SignWith(owner,
                SealFormat.EnrollStatement(phone.KeyId, phone.AgreePub, phone.SignPub, phone.Name, at, SealFormat.Owner)))));
        }
        var sealedStore = new SealedStore(_options, NullLogger<SealedStore>.Instance);
        var hub = new WorkspaceHub(_options, sealedStore, keys, NullLogger<WorkspaceHub>.Instance);

        var instance = new WorkspaceInstance("hgc", Path.Combine(_dir, "hgc"), machineScope: false);
        var secrets = new WorkspaceSecrets(instance);
        using var identity = WorkspaceIdentity.Load(secrets);
        string Registration(string when) => identity.Sign(SealFormat.SpokeStatement("hgc", "register", "hgc", when, identity.SignPub));

        // Its receiving key counts only when its identity key signed it.
        using var other = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var forged = SealFormat.B64u(other.ExportSubjectPublicKeyInfo());
        Assert.NotNull(hub.Register(7, "hgc", identity.SignPub, at, Registration(at), forged, identity.AgreeSig("hgc")));
        Assert.Null(hub.Register(7, "hgc", identity.SignPub, at, Registration(at), identity.AgreePub, identity.AgreeSig("hgc")));
        Assert.Null(sealedStore.ApproveWorkspace("hgc", new KeySignature(phone.KeyId, at,
            SealFormat.B64u(phone.Sign(SealFormat.WorkspaceStatement("hgc", identity.SignPub, at, phone.KeyId)))), keys));
        var link = hub.Link("hgc")!;
        Assert.Equal(identity.AgreePub, SealFormat.WorkspaceAgreeKey("hgc", identity.SignPub, link.AgreePub, link.AgreeSig));

        // The phone seals a note with a file; the file goes up encrypted, in pieces.
        var @ref = SealFormat.InboundRef("hgc");
        var vtt = $"WEBVTT\n\n{Secret}\n\n" + string.Concat(Enumerable.Repeat("NOTE a long recording\n", 70_000));  // over a megabyte: it comes in pieces
        var (fileKey, fileNonce, encrypted) = SealFormat.EncryptInboundFile(@ref, Encoding.UTF8.GetBytes(vtt));
        var upload = hub.StartInboundUpload();
        Assert.Equal(10, await hub.AppendInboundAsync(upload, 0, new MemoryStream(encrypted[..10]), CancellationToken.None));
        Assert.Equal(encrypted.Length, await hub.AppendInboundAsync(upload, 10, new MemoryStream(encrypted[10..]), CancellationToken.None));
        var content = new JsonObject
        {
            ["title"] = "Board meeting", ["text"] = Secret, ["fileName"] = "board.vtt", ["source"] = "phone",
            ["fileKey"] = SealFormat.B64u(fileKey), ["fileNonce"] = SealFormat.B64u(fileNonce),
        };
        var envelope = SealFormat.SealInbound(@ref, "hgc", identity.AgreePub, phone.KeyId, DateTimeOffset.UtcNow,
            Encoding.UTF8.GetBytes(content.ToJsonString()), phone.Sign);

        // Not from an approved device, changed, or for another workspace: refused.
        using var stranger = new SealingTests.TestDevice("Stranger");
        Assert.NotNull(hub.AddInbound("hgc", SealFormat.SealInbound(@ref, "hgc", identity.AgreePub, stranger.KeyId, DateTimeOffset.UtcNow,
            Encoding.UTF8.GetBytes("{}"), stranger.Sign), null));
        Assert.NotNull(hub.AddInbound("hgc", envelope with { Ciphertext = envelope.Ciphertext[1..] }, null));
        Assert.NotNull(hub.AddInbound("work", envelope, null));
        Assert.Null(hub.AddInbound("hgc", envelope, upload));
        Assert.Single(hub.Inbound("hgc"));

        // Delta has only ciphertext.
        SqliteConnection.ClearAllPools();
        foreach (var file in Directory.EnumerateFiles(_options.DataDirectory, "*", SearchOption.AllDirectories))
        {
            Assert.Equal(-1, File.ReadAllBytes(file).AsSpan().IndexOf(Encoding.UTF8.GetBytes("Quillfeather")));
        }

        // The workspace collects it into its notes, and Delta deletes its copy.
        instance.Update(c => c with { OwnerPub = ownerPub });
        await using var server = await SpokeServer.StartAsync(_options, s =>
        {
            s.AddSingleton(hub);
            s.AddSingleton(keys);
            s.AddSingleton(sealedStore);
        });
        var notes = new FakeNotes();
        var store = new WorkspaceStore(instance);
        using var connection = server.Connect(instance, secrets, transport);
        using var hubLink = new HubLink(instance, secrets, identity, store, () => null, [], NullLogger<HubLink>.Instance, connection) { Notes = notes };
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await hubLink.StartAsync(cts.Token);
        await notes.Added.Task.WaitAsync(cts.Token);
        while (hub.Inbound("hgc").Count > 0)
        {
            await Task.Delay(50, cts.Token);  // then it tells Delta it has the note
        }
        SpokeServer.AssertWent(connection, transport);
        await hubLink.StopAsync(CancellationToken.None);

        var (input, bytes) = Assert.Single(notes.All);
        Assert.Equal("Board meeting", input.Title);
        Assert.Equal(Secret, input.Text);
        Assert.Equal("board.vtt", input.FileName);
        Assert.Equal(vtt, Encoding.UTF8.GetString(bytes!));
        Assert.Empty(hub.Inbound("hgc"));
        Assert.Empty(Directory.EnumerateFiles(_options.DataPath("workspace-inbound")));
        Assert.True(store.Received(@ref));

        // Sent again (a retry): not added twice.
        Assert.Null(hub.AddInbound("hgc", envelope, null));
        notes.Added = new TaskCompletionSource();
        using var connection2 = server.Connect(instance, secrets, transport);
        using var again = new HubLink(instance, secrets, identity, store, () => null, [], NullLogger<HubLink>.Instance, connection2) { Notes = notes };
        using var cts2 = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await again.StartAsync(cts2.Token);
        while (hub.Inbound("hgc").Count > 0)
        {
            await Task.Delay(50, cts2.Token);
        }
        await again.StopAsync(CancellationToken.None);
        Assert.Single(notes.All);
    }

    private sealed class FakeNotes : INoteSink
    {
        public List<(CaptureInput Input, byte[]? File)> All { get; } = [];

        public TaskCompletionSource Added { get; set; } = new();

        public Task<long> AddAsync(CaptureInput input, byte[]? file, CancellationToken ct)
        {
            All.Add((input, file));
            Added.TrySetResult();
            return Task.FromResult((long)All.Count);
        }
    }
}
