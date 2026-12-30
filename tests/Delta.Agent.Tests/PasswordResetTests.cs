using Delta.Sealing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using TestDevice = Delta.Agent.Tests.SealingTests.TestDevice;

namespace Delta.Agent.Tests;

/// <summary>A forgotten password: who may set a new one, and what that does to whoever is signed in.</summary>
public sealed class PasswordResetTests : IDisposable
{
    private const string Old = "the old password";
    private const string New = "the new password";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "delta-reset-" + Guid.NewGuid().ToString("N"));
    private readonly DeltaOptions _options;
    private readonly Accounts _accounts;
    private readonly Devices _devices;
    private readonly KeyDirectory _keys;
    private readonly Outbox _outbox;

    public PasswordResetTests()
    {
        Directory.CreateDirectory(_dir);
        _options = new DeltaOptions { DataDirectory = _dir, Engine = false };
        _accounts = new Accounts(_options);
        _devices = NewDevices();
        _keys = new KeyDirectory(_options, NullLogger<KeyDirectory>.Instance);
        _outbox = new Outbox(_options);
        Assert.Null(_accounts.CreateFirst("robin", Old));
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

    private Devices NewDevices() => new(_options, NullLogger<Devices>.Instance);

    private PasswordReset Reset(Devices? devices = null) => new(_accounts, devices ?? _devices, _keys,
        new Passkeys(_options, _accounts, _outbox, NullLogger<Passkeys>.Instance), _outbox, NullLogger<PasswordReset>.Instance);

    private PairedDevice Pair(string kind) => _devices.Pair(_devices.NewCode("robin").Code, "Robin's " + kind, kind).Device!;

    private static KeySignature Sign(TestDevice key, long deviceId, string password, DateTimeOffset? at = null)
    {
        var when = (at ?? DateTimeOffset.UtcNow).UtcDateTime.ToString("o");
        return new(key.KeyId, when, SealFormat.B64u(key.Sign(SealFormat.PasswordStatement(password, deviceId, when, key.KeyId))));
    }

    private void Register(PairedDevice device, TestDevice key)
    {
        var at = SealFormat.Now();
        Assert.Null(_keys.Register(device.Id, device.Name, key.AgreePub, key.SignPub, at,
            SealFormat.B64u(key.Sign(SealFormat.RegisterStatement(key.KeyId, device.Id, at)))).Error);
    }

    private void SetUpEncryption(TestDevice key, string name)
    {
        var (ownerPub, _, owner) = SealFormat.NewOwner();
        using (owner)
        {
            var at = SealFormat.Now();
            var sig = SealFormat.SignWith(owner, SealFormat.EnrollStatement(key.KeyId, key.AgreePub, key.SignPub, name, at, SealFormat.Owner));
            Assert.Null(_keys.Setup(ownerPub, key.KeyId, new KeySignature(SealFormat.Owner, at, sig)));
        }
    }

    [Theory]
    [InlineData("phone", true)]
    [InlineData("tablet", true)]
    [InlineData("pc", false)]
    [InlineData("room", false)]
    [InlineData("speaker", false)]
    public void OnlyAPersonsOwnPhoneMay(string kind, bool may)
    {
        var (username, problem) = Reset().FromPhone(Pair(kind), New, null);
        Assert.Equal(may ? "robin" : null, username);
        Assert.Equal(may, problem is null);
        Assert.Equal(may, _accounts.Verify("robin", New) is not null);
        Assert.Equal(!may, _accounts.Verify("robin", Old) is not null);
    }

    [Fact]
    public async Task EveryBrowserIsSignedOutAndTheDevicesAreTold()
    {
        var phone = Pair("phone");
        var (_, browser) = _devices.CreateSession("Firefox", "robin");
        Assert.NotNull(_devices.Authenticate(browser));

        Assert.Null(Reset().FromPhone(phone, New, null).Problem);

        Assert.Null(_devices.Authenticate(browser));
        Assert.Contains(_devices.List(), d => d.Id == phone.Id);
        var (told, _) = await _outbox.WaitAsync(0, TimeSpan.Zero, CancellationToken.None);
        Assert.Contains("Robin's phone", Assert.Single(told).Message);
        Assert.DoesNotContain(New, told[0].Message);
    }

    [Fact]
    public void APasswordThatIsTooShortChangesNothing()
    {
        var (_, browser) = _devices.CreateSession("Firefox", "robin");
        Assert.NotNull(Reset().FromPhone(Pair("phone"), "short", null).Problem);
        Assert.NotNull(_devices.Authenticate(browser));
        Assert.NotNull(_accounts.Verify("robin", Old));
    }

    [Fact]
    public void OnceEncryptionIsSetUpThePhonesApprovedKeySignsIt()
    {
        var (phone, other) = (Pair("phone"), Pair("phone"));
        using var key = new TestDevice("Pixel");
        using var unapproved = new TestDevice("Another");
        Register(phone, key);
        Register(other, unapproved);
        SetUpEncryption(key, phone.Name);
        void Refused(PairedDevice from, KeySignature? signature)
        {
            Assert.NotNull(Reset().FromPhone(from, New, signature).Problem);
            Assert.NotNull(_accounts.Verify("robin", Old));
        }

        Refused(phone, null);                                                    // the token alone
        Refused(phone, Sign(key, phone.Id, "another password"));                 // signed for something else
        Refused(phone, Sign(key, other.Id, New));
        Refused(phone, Sign(key, phone.Id, New, DateTimeOffset.UtcNow.AddHours(-1)));
        Refused(phone, Sign(unapproved, phone.Id, New));
        Refused(other, Sign(unapproved, other.Id, New));                         // paired, but nobody approved it
        Refused(other, Sign(key, other.Id, New));                                // another phone's key

        Assert.Null(Reset().FromPhone(phone, New, Sign(key, phone.Id, New)).Problem);
        Assert.NotNull(_accounts.Verify("robin", New));
    }

    [Fact]
    public async Task ResetOnTheServerSignsOutBrowsersOfTheDeltaThatIsRunning()
    {
        var (_, browser) = _devices.CreateSession("Firefox", "robin");
        var running = NewDevices();  // the service, which keeps the sign-ins it knows in memory

        Assert.Null(Reset().OnServer("robin", New));  // the console, a process of its own

        Assert.Null(running.Authenticate(browser));
        Assert.NotNull(_accounts.Verify("robin", New));
        var (told, _) = await _outbox.WaitAsync(0, TimeSpan.Zero, CancellationToken.None);
        Assert.Contains("on the server", Assert.Single(told).Message);
        Assert.NotNull(Reset().OnServer("nobody", New));
    }
}
