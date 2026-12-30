using System.Buffers.Binary;
using System.Formats.Cbor;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Delta.Door;
using Delta.Sealing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Delta.Agent.Tests;

/// <summary>Signing in with a passkey (docs/architecture/passkeys.md, "Tests that must always pass"), made in software here.</summary>
public sealed class PasskeyTests : IDisposable
{
    private const string Home = "https://delta.example.com";
    private const string Password = "jordans password";
    private const long Browser = 7;

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "delta-passkeys-" + Guid.NewGuid().ToString("N"));
    private readonly DeltaOptions _options;
    private readonly Accounts _accounts;
    private readonly Outbox _outbox;
    private readonly Clock _clock = new();
    private readonly Passkeys _passkeys;

    public PasskeyTests()
    {
        Directory.CreateDirectory(_dir);
        _options = new DeltaOptions { DataDirectory = _dir, Engine = false };
        _accounts = new Accounts(_options);
        _outbox = new Outbox(_options);
        _passkeys = Started();
        Assert.Null(_accounts.CreateFirst("jordan", Password));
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

    private Passkeys Started() => new(_options, _accounts, _outbox, NullLogger<Passkeys>.Instance, _clock);

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    /// <summary>A browser and its authenticator, which does as it's told: honest or not.</summary>
    internal sealed class Authenticator : IDisposable
    {
        private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        private readonly byte[] _id = RandomNumberGenerator.GetBytes(32);

        public string Origin { get; set; } = Home;
        public string Domain { get; set; } = "delta.example.com";
        public bool Verified { get; set; } = true;
        public uint Count { get; set; }
        public string UserHandle { get; set; } = "";

        private byte[] Data(bool attested)
        {
            var flags = 0x01 | (Verified ? 0x04 : 0) | (attested ? 0x40 : 0);
            var data = new List<byte>(SHA256.HashData(Encoding.UTF8.GetBytes(Domain))) { (byte)flags };
            var count = new byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(count, Count);
            data.AddRange(count);
            if (attested)
            {
                data.AddRange(new byte[16]);
                data.AddRange([(byte)(_id.Length >> 8), (byte)_id.Length]);
                data.AddRange(_id);
                var point = _key.ExportParameters(false).Q;
                var cose = new CborWriter(CborConformanceMode.Ctap2Canonical);
                cose.WriteStartMap(5);
                cose.WriteInt32(1); cose.WriteInt32(2);
                cose.WriteInt32(3); cose.WriteInt32(-7);
                cose.WriteInt32(-1); cose.WriteInt32(1);
                cose.WriteInt32(-2); cose.WriteByteString(point.X!);
                cose.WriteInt32(-3); cose.WriteByteString(point.Y!);
                cose.WriteEndMap();
                data.AddRange(cose.Encode());
            }
            return [.. data];
        }

        private byte[] Client(string type, string challenge) => JsonSerializer.SerializeToUtf8Bytes(new { type, challenge, origin = Origin, crossOrigin = false });

        public PasskeyMade Make(PasskeyToMake make, string name = "Laptop")
        {
            UserHandle = make.UserHandle;
            var attestation = new CborWriter(CborConformanceMode.Ctap2Canonical);
            attestation.WriteStartMap(3);
            attestation.WriteTextString("fmt"); attestation.WriteTextString("none");
            attestation.WriteTextString("attStmt"); attestation.WriteStartMap(0); attestation.WriteEndMap();
            attestation.WriteTextString("authData"); attestation.WriteByteString(Data(attested: true));
            attestation.WriteEndMap();
            return new(SealFormat.B64u(_id), SealFormat.B64u(Client("webauthn.create", make.Challenge)), SealFormat.B64u(attestation.Encode()), name);
        }

        public PasskeyAnswer Answer(string challenge)
        {
            Count += Count > 0 ? 1u : 0;
            var (data, client) = (Data(attested: false), Client("webauthn.get", challenge));
            var signature = _key.SignData([.. data, .. SHA256.HashData(client)], HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
            return new(SealFormat.B64u(_id), SealFormat.B64u(client), SealFormat.B64u(data), SealFormat.B64u(signature), UserHandle, "Firefox");
        }

        public void Dispose() => _key.Dispose();
    }

    private async Task<Authenticator> AddedAsync(uint count = 0)
    {
        var key = new Authenticator { Count = count };
        Assert.Null(await _passkeys.FinishAsync(Browser, key.Make(_passkeys.Start(Browser, "jordan", Password).Make!)));
        return key;
    }

    [Theory]
    [InlineData(0u)]
    [InlineData(5u)]
    public async Task APasskeySignsInAndTheDevicesAreToldItWasAdded(uint count)
    {
        using var key = await AddedAsync(count);
        for (var i = 0; i < 2; i++)
        {
            Assert.Equal("jordan", await _passkeys.SignInAsync(key.Answer(_passkeys.Challenge())));
        }
        var kept = Assert.Single(_passkeys.Of("Jordan"));
        Assert.Equal(("Laptop", Home, "delta.example.com"), (kept.Name, kept.Origin, kept.Domain));
        Assert.NotNull(kept.LastUsed);
        var (told, _) = await _outbox.WaitAsync(0, TimeSpan.Zero, CancellationToken.None);
        Assert.Contains("Laptop", Assert.Single(told).Message);
        Assert.NotNull(_accounts.Verify("jordan", Password));
    }

    [Fact]
    public async Task AChallengeWorksOnceForFiveMinutesAndOnlyWhereItWasMade()
    {
        using var key = await AddedAsync();
        var used = key.Answer(_passkeys.Challenge());
        Assert.NotNull(await _passkeys.SignInAsync(used));
        Assert.Null(await _passkeys.SignInAsync(used));

        var late = _passkeys.Challenge();
        var restarted = _passkeys.Challenge();
        Assert.Null(await Started().SignInAsync(key.Answer(restarted)));
        _clock.Now += Passkeys.ChallengeLifetime + TimeSpan.FromSeconds(1);
        Assert.Null(await _passkeys.SignInAsync(key.Answer(late)));
        Assert.Null(await _passkeys.SignInAsync(key.Answer(SealFormat.B64u(RandomNumberGenerator.GetBytes(56)))));
    }

    [Fact]
    public async Task BehindTheDoorAChallengeFromOneDeltaIsAnsweredAtAnotherButNeverAfterARestart()
    {
        new DoorPlan("http://127.0.0.1:5180", "http://127.0.0.1:5181", [new("robin", "Robin", "http://127.0.0.1:5182")]).Save(_dir);
        var (jordans, robins) = (Started(), Started());
        using var key = await AddedAsync();
        var answered = key.Answer(jordans.Challenge());
        Assert.NotNull(await robins.SignInAsync(answered));
        Assert.Null(await robins.SignInAsync(answered));

        var before = key.Answer(jordans.Challenge());
        _clock.Now += TimeSpan.FromSeconds(1);
        var restarted = Started();
        Assert.Null(await restarted.SignInAsync(answered));
        Assert.Null(await restarted.SignInAsync(before));
        Assert.NotNull(await restarted.SignInAsync(key.Answer(jordans.Challenge())));
        Assert.Null(await robins.SignInAsync(key.Answer(_passkeys.Challenge())));  // from a Delta that isn't behind the door
    }

    [Fact]
    public async Task AnAnswerFromAnotherAddressIsRefused()
    {
        using var key = await AddedAsync();
        key.Origin = "https://delta.example.com.evil.example";
        Assert.Null(await _passkeys.SignInAsync(key.Answer(_passkeys.Challenge())));
        (key.Origin, key.Domain) = (Home, "evil.example");
        Assert.Null(await _passkeys.SignInAsync(key.Answer(_passkeys.Challenge())));
        key.Domain = "delta.example.com";
        Assert.NotNull(await _passkeys.SignInAsync(key.Answer(_passkeys.Challenge())));
    }

    [Fact]
    public async Task WithoutTheFingerprintFaceOrPinItsRefused()
    {
        using var key = await AddedAsync();
        key.Verified = false;
        Assert.Null(await _passkeys.SignInAsync(key.Answer(_passkeys.Challenge())));

        using var another = new Authenticator { Verified = false };
        Assert.NotNull(await _passkeys.FinishAsync(Browser, another.Make(_passkeys.Start(Browser, "jordan", Password).Make!)));
        Assert.Single(_passkeys.Of("jordan"));
    }

    [Fact]
    public async Task AnotherKeyOrAnotherPersonsIsRefused()
    {
        using var key = await AddedAsync();
        using var stranger = new Authenticator { UserHandle = key.UserHandle };
        Assert.Null(await _passkeys.SignInAsync(stranger.Answer(_passkeys.Challenge())));
        var forged = stranger.Answer(_passkeys.Challenge()) with { Id = key.Answer(_passkeys.Challenge()).Id };
        Assert.Null(await _passkeys.SignInAsync(forged));
        Assert.Null(await _passkeys.SignInAsync(key.Answer(_passkeys.Challenge()) with { UserHandle = SealFormat.B64u(new byte[32]) }));
        Assert.Null(await _passkeys.SignInAsync(new PasskeyAnswer(null, null, null, null, null, null)));
        Assert.Null(await _passkeys.SignInAsync(key.Answer(_passkeys.Challenge()) with { AuthenticatorData = "AAAA" }));
    }

    [Fact]
    public async Task AddingOneNeedsTheCurrentPasswordAndTheBrowserThatGaveIt()
    {
        Assert.Null(_passkeys.Start(Browser, "jordan", "a guess").Make);
        using var key = new Authenticator();
        var make = _passkeys.Start(Browser, "jordan", Password).Make!;
        Assert.NotNull(await _passkeys.FinishAsync(Browser + 1, key.Make(make)));
        _clock.Now += Passkeys.ChallengeLifetime + TimeSpan.FromSeconds(1);
        Assert.NotNull(await _passkeys.FinishAsync(Browser, key.Make(make)));
        Assert.NotNull(await _passkeys.FinishAsync(Browser, key.Make(make)));  // and it's used up
        Assert.Empty(_passkeys.Of("jordan"));
    }

    [Theory]
    [InlineData("http://server:5180", "server")]
    [InlineData("https://192.168.1.5", "192.168.1.5")]
    [InlineData("nonsense", "nonsense")]
    public async Task OnlyAnHttpsAddressWithADomainTakesOne(string origin, string domain)
    {
        using var key = new Authenticator { Origin = origin, Domain = domain };
        Assert.NotNull(await _passkeys.FinishAsync(Browser, key.Make(_passkeys.Start(Browser, "jordan", Password).Make!)));
        Assert.Empty(_passkeys.Of("jordan"));
    }

    [Fact]
    public async Task ARemovedOneStopsAndASecondSharesTheUserId()
    {
        using var first = await AddedAsync();
        using var second = await AddedAsync();
        Assert.Equal(first.UserHandle, second.UserHandle);
        Assert.DoesNotContain("jordan", Encoding.UTF8.GetString(SealFormat.FromB64u(first.UserHandle)));
        var ids = _passkeys.Of("jordan").Select(p => p.Id).ToList();

        Assert.False(_passkeys.Remove("robin", ids[0]));
        Assert.True(_passkeys.Remove("jordan", ids[0]));
        Assert.Null(await _passkeys.SignInAsync(first.Answer(_passkeys.Challenge())));
        Assert.NotNull(await _passkeys.SignInAsync(second.Answer(_passkeys.Challenge())));

        Assert.True(_passkeys.Rename("jordan", ids[1], " Phone ", out var problem));
        Assert.Null(problem);
        Assert.Equal("Phone", Assert.Single(_passkeys.Of("jordan")).Name);
        Assert.True(_passkeys.Rename("jordan", ids[1], "", out problem));
        Assert.NotNull(problem);
    }
}
