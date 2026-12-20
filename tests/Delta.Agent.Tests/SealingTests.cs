using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Delta.Agent;
using Delta.Sealing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Delta.Agent.Tests;

/// <summary>
/// End-to-end encryption (docs/sealing.md): the sealing format, the chain of approvals, Delta's key directory and sealed
/// store (which never hold plaintext), and the tripwire that keeps decrypted text out of a model request.
/// </summary>
public sealed class SealingTests : IDisposable
{
    private const string Canary = "CANARY quarterly churn review for the northwind account renewal";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "delta-seal-" + Guid.NewGuid().ToString("N"));
    private readonly DeltaOptions _options;

    public SealingTests()
    {
        Directory.CreateDirectory(_dir);
        _options = new DeltaOptions { DataDirectory = _dir, Engine = false };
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

    /// <summary>A device's keys in software (the phone keeps them in the Keystore, the browser in IndexedDB).</summary>
    internal sealed class TestDevice : IDeviceKey, IDisposable
    {
        public ECDiffieHellman AgreeKey { get; } = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        public ECDsa SignKey { get; } = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        public string Name { get; }

        public TestDevice(string name) => Name = name;

        public string AgreePub => SealFormat.B64u(AgreeKey.ExportSubjectPublicKeyInfo());
        public string SignPub => SealFormat.B64u(SignKey.ExportSubjectPublicKeyInfo());
        public string KeyId => SealFormat.KeyId(AgreePub, SignPub);

        public byte[] Agree(byte[] peerSpki)
        {
            using var peer = ECDiffieHellman.Create();
            peer.ImportSubjectPublicKeyInfo(peerSpki, out _);
            return AgreeKey.DeriveRawSecretAgreement(peer.PublicKey);
        }

        public byte[] Sign(byte[] data) => SignKey.SignData(data, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);

        public DirectoryKey Entry(KeySignature? approval = null, KeySignature? revocation = null) =>
            new(KeyId, Name, AgreePub, SignPub, approval, revocation);

        /// <summary>This device approving another key.</summary>
        public KeySignature Approve(DirectoryKey k, string at = "2026-12-14T00:00:00.0000000Z") =>
            new(KeyId, at, SealFormat.B64u(Sign(SealFormat.EnrollStatement(k.KeyId, k.AgreePub, k.SignPub, k.Name, at, KeyId))));

        public KeySignature Revoke(string keyId, string at = "2026-12-14T01:00:00.0000000Z") =>
            new(KeyId, at, SealFormat.B64u(Sign(SealFormat.RevokeStatement(keyId, at, KeyId))));

        public void Dispose()
        {
            AgreeKey.Dispose();
            SignKey.Dispose();
        }
    }

    private static KeySignature OwnerApproves(ECDsa owner, DirectoryKey k, string at = "2026-12-14T00:00:00.0000000Z") =>
        new(SealFormat.Owner, at, SealFormat.SignWith(owner, SealFormat.EnrollStatement(k.KeyId, k.AgreePub, k.SignPub, k.Name, at, SealFormat.Owner)));

    private static SealedEnvelope SealFor(ECDsa workspace, string @ref, string text, params TestDevice[] devices) =>
        SealFor(workspace, @ref, text, DateTimeOffset.UtcNow.AddDays(30), devices);

    private static SealedEnvelope SealFor(ECDsa workspace, string @ref, string text, DateTimeOffset? expires, params TestDevice[] devices) =>
        SealFormat.Seal(@ref, @ref.Split(':')[0], DateTimeOffset.UtcNow, expires, Encoding.UTF8.GetBytes(text),
            devices.Select(d => (d.KeyId, d.AgreePub)), data => workspace.SignData(data, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));

    // ---- the format ----------------------------------------------------------------------------------------------

    [Fact]
    public void EachRecipientOpensItAndNoOneElseCan()
    {
        using var workspace = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var wsPub = SealFormat.B64u(workspace.ExportSubjectPublicKeyInfo());
        using var phone = new TestDevice("Pixel");
        using var browser = new TestDevice("Firefox");
        using var stranger = new TestDevice("Stranger");

        var envelope = SealFor(workspace, "work:T12", Canary, phone, browser);

        Assert.Equal(Canary, Encoding.UTF8.GetString(SealFormat.Open(envelope, wsPub, phone)!));
        Assert.Equal(Canary, Encoding.UTF8.GetString(SealFormat.Open(envelope, wsPub, browser)!));
        Assert.Null(SealFormat.Open(envelope, wsPub, stranger));
        Assert.DoesNotContain("northwind", JsonSerializer.Serialize(envelope), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void AnythingChangedOrMovedIsRefused()
    {
        using var workspace = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var impostor = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var wsPub = SealFormat.B64u(workspace.ExportSubjectPublicKeyInfo());
        using var phone = new TestDevice("Pixel");
        var envelope = SealFor(workspace, "work:T12", Canary, phone);

        var ciphertext = SealFormat.FromB64u(envelope.Ciphertext);
        ciphertext[3] ^= 1;
        Assert.Null(SealFormat.Open(envelope with { Ciphertext = SealFormat.B64u(ciphertext) }, wsPub, phone));
        Assert.Null(SealFormat.Open(envelope with { Ref = "work:T13" }, wsPub, phone));
        Assert.Null(SealFormat.Open(envelope, SealFormat.B64u(impostor.ExportSubjectPublicKeyInfo()), phone));

        // Delta can't swap in content of its own: re-sealing needs the workspace's signature.
        var forged = SealFor(impostor, "work:T12", "something else", phone);
        Assert.Null(SealFormat.Open(forged, wsPub, phone));
        // Nor give a device another item's content key (the commitment and the signature disagree).
        var other = SealFor(workspace, "work:T12", "other text", phone);
        Assert.Null(SealFormat.Open(envelope with { Wraps = other.Wraps }, wsPub, phone));
    }

    [Fact]
    public void TheRecoveryKeyComesBackFromItsTextAndATypoIsCaught()
    {
        var (ownerPub, recovery, key) = SealFormat.NewOwner();
        using (key)
        {
            Assert.Equal(11, recovery.Split(' ').Length);
            using var back = SealFormat.FromRecovery(recovery.ToLowerInvariant().Replace(" ", "-"), ownerPub);
            Assert.NotNull(back);
            var data = Encoding.UTF8.GetBytes("probe");
            Assert.True(SealFormat.Verify(ownerPub, data, SealFormat.SignWith(back!, data)));

            var typo = (recovery[0] == 'A' ? 'B' : 'A') + recovery[1..];
            Assert.Null(SealFormat.FromRecovery(typo, ownerPub));
            var (otherPub, _, other) = SealFormat.NewOwner();
            other.Dispose();
            Assert.Null(SealFormat.FromRecovery(recovery, otherPub));
        }
    }

    // ---- the chain of approvals --------------------------------------------------------------------------------------

    [Fact]
    public void OnlyKeysApprovedThroughTheOwnerAreValid()
    {
        var (ownerPub, _, owner) = SealFormat.NewOwner();
        using (owner)
        using (var phone = new TestDevice("Pixel"))
        using (var browser = new TestDevice("Firefox"))
        using (var added = new TestDevice("Added by Delta"))
        using (var forged = new TestDevice("Forged"))
        using (var outsider = new TestDevice("Outsider"))
        {
            var phoneEntry = phone.Entry(OwnerApproves(owner, phone.Entry()));
            var browserEntry = browser.Entry(phone.Approve(browser.Entry()));
            var addedEntry = added.Entry();  // no approval: what Delta could add on its own
            var forgedEntry = forged.Entry(outsider.Approve(forged.Entry()));  // signed by a key that isn't in the chain
            var renamed = browserEntry with { Name = "Renamed by Delta" };  // the approval no longer matches

            var valid = SealFormat.ValidKeys([phoneEntry, browserEntry, addedEntry, forgedEntry], ownerPub).Select(k => k.KeyId).ToHashSet();
            Assert.Equal(new[] { phone.KeyId, browser.KeyId }.Order(), valid.Order());

            Assert.DoesNotContain(browser.KeyId, SealFormat.ValidKeys([phoneEntry, renamed], ownerPub).Select(k => k.KeyId));
        }
    }

    [Fact]
    public void RevokingEndsOneKeyAndNotTheOnesItApprovedBefore()
    {
        var (ownerPub, _, owner) = SealFormat.NewOwner();
        using (owner)
        using (var oldPhone = new TestDevice("Old phone"))
        using (var newPhone = new TestDevice("New phone"))
        {
            var oldEntry = oldPhone.Entry(OwnerApproves(owner, oldPhone.Entry()));
            var newEntry = newPhone.Entry(oldPhone.Approve(newPhone.Entry()));
            var oldRevoked = oldEntry with { Revocation = newPhone.Revoke(oldPhone.KeyId) };

            var valid = SealFormat.ValidKeys([oldRevoked, newEntry], ownerPub).Select(k => k.KeyId).ToList();
            Assert.Equal([newPhone.KeyId], valid);

            // A revocation signed by a key outside the chain doesn't count.
            using var outsider = new TestDevice("Outsider");
            var bogus = newEntry with { Revocation = outsider.Revoke(newPhone.KeyId) };
            Assert.Contains(newPhone.KeyId, SealFormat.ValidKeys([oldEntry, bogus], ownerPub).Select(k => k.KeyId));

            // Two keys that approved only each other approve nothing.
            using var a = new TestDevice("A");
            using var b = new TestDevice("B");
            var aEntry = a.Entry(b.Approve(a.Entry()));
            var bEntry = b.Entry(a.Approve(b.Entry()));
            Assert.Empty(SealFormat.ValidKeys([aEntry, bEntry], ownerPub));
        }
    }

    // ---- Delta's directory and store ---------------------------------------------------------------------------------

    private static (string At, string Proof) Proof(TestDevice d, long deviceId)
    {
        var at = SealFormat.Now();
        return (at, SealFormat.B64u(d.Sign(SealFormat.RegisterStatement(d.KeyId, deviceId, at))));
    }

    private KeyDirectory NewDirectory() => new(_options, NullLogger<KeyDirectory>.Instance);

    private (KeyDirectory Keys, ECDsa Owner, string OwnerPub) SetUp(TestDevice first, long deviceId = 1)
    {
        var keys = NewDirectory();
        var (at, proof) = Proof(first, deviceId);
        Assert.Null(keys.Register(deviceId, first.Name, first.AgreePub, first.SignPub, at, proof).Error);
        var (ownerPub, _, owner) = SealFormat.NewOwner();
        Assert.Null(keys.Setup(ownerPub, first.KeyId, OwnerApproves(owner, first.Entry())));
        return (keys, owner, ownerPub);
    }

    [Fact]
    public void DeltaTakesOnlyKeysProvenAndApprovalsSigned()
    {
        using var phone = new TestDevice("Pixel");
        using var browser = new TestDevice("Firefox");
        var (keys, owner, ownerPub) = SetUp(phone);
        using (owner)
        {
            // A registration not signed by the key it registers.
            var (at, wrongProof) = Proof(phone, 2);
            Assert.NotNull(keys.Register(2, browser.Name, browser.AgreePub, browser.SignPub, at, wrongProof).Error);

            var (at2, proof) = Proof(browser, 2);
            Assert.Equal(browser.KeyId, keys.Register(2, browser.Name, browser.AgreePub, browser.SignPub, at2, proof).KeyId);
            Assert.DoesNotContain(keys.ValidKeys(), k => k.KeyId == browser.KeyId);

            // An approval by a key that isn't approved itself is refused; one by the phone is taken.
            using var outsider = new TestDevice("Outsider");
            Assert.NotNull(keys.Approve(browser.KeyId, outsider.Approve(browser.Entry())));
            Assert.Null(keys.Approve(browser.KeyId, phone.Approve(browser.Entry())));
            Assert.Contains(keys.ValidKeys(), k => k.KeyId == browser.KeyId);

            // A second setup can't replace the owner.
            var (otherPub, _, other) = SealFormat.NewOwner();
            using (other)
            {
                Assert.NotNull(keys.Setup(otherPub, browser.KeyId, OwnerApproves(other, browser.Entry())));
            }
            Assert.Equal(ownerPub, keys.OwnerPub);

            // The same browser signing in again (a new session) keeps its key and its approval.
            var (at3, proof3) = Proof(browser, 7);
            Assert.Null(keys.Register(7, browser.Name, browser.AgreePub, browser.SignPub, at3, proof3).Error);
            Assert.Equal(browser.KeyId, keys.KeyOf(7)!.KeyId);
            Assert.Null(keys.KeyOf(2));

            Assert.Null(keys.Revoke(browser.KeyId, phone.Revoke(browser.KeyId)));
            Assert.DoesNotContain(keys.ValidKeys(), k => k.KeyId == browser.KeyId);
        }
    }

    [Fact]
    public void DeltaKeepsCiphertextOnlyAndHandsEachDeviceItsOwnWrap()
    {
        using var phone = new TestDevice("Pixel");
        using var browser = new TestDevice("Firefox");
        var (keys, owner, ownerPub) = SetUp(phone);
        using var workspace = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var wsPub = SealFormat.B64u(workspace.ExportSubjectPublicKeyInfo());
        var store = new SealedStore(_options, NullLogger<SealedStore>.Instance);
        using (owner)
        {
            var (at, proof) = Proof(browser, 2);
            keys.Register(2, browser.Name, browser.AgreePub, browser.SignPub, at, proof);
            keys.Approve(browser.KeyId, phone.Approve(browser.Entry()));

            var envelope = SealFor(workspace, "work:T12", Canary, phone, browser);
            store.AddWorkspace("work", wsPub);
            Assert.NotNull(store.Put(envelope, keys));  // not approved yet

            var wsAt = SealFormat.Now();
            using var outsider = new TestDevice("Outsider");
            var badApproval = new KeySignature(outsider.KeyId, wsAt, SealFormat.B64u(outsider.Sign(SealFormat.WorkspaceStatement("work", wsPub, wsAt, outsider.KeyId))));
            Assert.NotNull(store.ApproveWorkspace("work", badApproval, keys));
            var approval = new KeySignature(phone.KeyId, wsAt, SealFormat.B64u(phone.Sign(SealFormat.WorkspaceStatement("work", wsPub, wsAt, phone.KeyId))));
            Assert.Null(store.ApproveWorkspace("work", approval, keys));

            Assert.NotNull(store.Put(envelope with { Ref = "hgc:T12" }, keys));  // another workspace's ref
            Assert.Null(store.Put(envelope, keys));

            var forPhone = store.Get("work:T12", phone.KeyId)!;
            Assert.Equal([phone.KeyId], forPhone.Wraps.Select(w => w.Key));
            Assert.Equal(Canary, Encoding.UTF8.GetString(SealFormat.Open(forPhone, wsPub, phone)!));
            Assert.Null(store.Get("work:T12", "someone-else"));

            // The plaintext is nowhere in Delta's database.
            SqliteConnection.ClearAllPools();
            var bytes = File.ReadAllBytes(_options.DataPath("delta.db"));
            Assert.Equal(-1, bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes("northwind")));

            // Kept with no limit (the workspace's setting): it never expires, and a purge leaves it; one already past is refused.
            var kept = SealFor(workspace, "work:T13", Canary, expires: null, phone);
            Assert.Equal(SealFormat.Never, kept.Expires);
            Assert.Null(store.Put(kept, keys));
            Assert.NotNull(store.Put(SealFor(workspace, "work:T14", Canary, DateTimeOffset.UtcNow.AddMinutes(-1), phone), keys));
            store.PurgeExpired();
            Assert.Equal(Canary, Encoding.UTF8.GetString(SealFormat.Open(store.Get("work:T13", phone.KeyId)!, wsPub, phone)!));

            Assert.Equal(2, store.RemoveWorkspace("work"));
            Assert.Null(store.Get("work:T12", phone.KeyId));
        }
    }

    // ---- the tripwire --------------------------------------------------------------------------------------------

    [Fact]
    public void TheTripwireFindsSealedTextInARequestHoweverItsQuoted()
    {
        var wire = new SealedTripwire();
        Assert.False(wire.Trips("""{"messages":[{"role":"user","content":"anything at all"}]}"""));

        wire.RememberJson(JsonDocument.Parse($$"""{"title":"Northwind renewal deck","body":"{{Canary}}. Owner: Mark."}""").RootElement);

        // Quoted inside a model request, with JSON escaping, different case and a line break.
        var request = JsonSerializer.Serialize(new
        {
            model = "claude-haiku-5-5",
            messages = new[] { new { role = "user", content = "Summarise: \"Quarterly CHURN review\nfor the Northwind account\" please" } },
        });
        Assert.True(wire.Trips(request));
        Assert.True(wire.Trips("plain text: the northwind renewal deck is due"));  // a short title of 12+ letters, whole

        Assert.False(wire.Trips(JsonSerializer.Serialize(new { content = "a quarterly review for the account" })));
        Assert.False(wire.Trips(JsonSerializer.Serialize(new { content = "northwind" })));
    }

    [Fact]
    public void DerSignaturesLikeAndroidsBecomeRawOnes()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var pub = SealFormat.B64u(key.ExportSubjectPublicKeyInfo());
        for (var i = 0; i < 50; i++)  // some r and s have a leading zero byte, or are shorter than 32 bytes
        {
            var data = Encoding.UTF8.GetBytes($"statement {i}");
            var der = key.SignData(data, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
            Assert.True(SealFormat.Verify(pub, data, SealFormat.B64u(SealFormat.DerToP1363(der))));
        }
    }

    [Fact]
    public void RefsAreFoundAndReplaced()
    {
        var text = "Move [[work:T12]] to the afternoon; [[hgc:board-3]] stays. [[Not:a ref]] [[work:T12]]";
        Assert.Equal(["work:T12", "hgc:board-3"], SealedRefs.In(text));
        Assert.Equal("Move a work item to the afternoon; a hgc item stays. [[Not:a ref]] a work item",
            SealedRefs.Replace(text, (_, ws) => SealedRefs.Placeholder(ws)));
    }
}
