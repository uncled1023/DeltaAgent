using System.Net;
using Delta.Agent;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Delta.Agent.Tests;

/// <summary>Pairing devices with Delta and checking their calls, against a scratch delta.db.</summary>
public sealed class PairingTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "delta-pair-" + Guid.NewGuid().ToString("N"));
    private readonly DeltaOptions _options;
    private readonly Devices _devices;
    private readonly DeviceAuth _auth;

    public PairingTests()
    {
        Directory.CreateDirectory(_dir);
        _options = new DeltaOptions { DataDirectory = _dir, Engine = false };
        _devices = new Devices(_options, NullLogger<Devices>.Instance);
        _auth = new DeviceAuth(_devices, _options, NullLogger<DeviceAuth>.Instance);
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
    public void CodeIsTradedOnceForATokenThatAuthenticates()
    {
        var (code, expires) = _devices.NewCode("server");
        Assert.Matches("^[0-9]{6}$", code);
        Assert.True(expires > DateTimeOffset.UtcNow.AddMinutes(9));

        var paired = _devices.Pair($"{code[..3]} {code[3..]}", "Pixel 9", "phone");  // typed with a space
        Assert.Null(paired.Error);
        Assert.StartsWith(Devices.TokenPrefix, paired.Token);
        Assert.Equal("Pixel 9", _devices.Authenticate(paired.Token!)?.Name);

        Assert.NotNull(_devices.Pair(code, "Someone else", "phone").Error);  // used up
    }

    [Fact]
    public void CodesFromTheServerConsoleWorkInTheService()
    {
        // `Delta.Agent.exe pair` is another process with its own Devices over the same delta.db.
        var (code, _) = new Devices(_options, NullLogger<Devices>.Instance).NewCode("server");
        var paired = _devices.Pair(code, "Pixel 9", "phone");
        Assert.Equal("server", paired.Device?.PairedBy);
    }

    [Fact]
    public void AComputerIsDeltaOnItAndAnyDeviceCanBeRenamed()
    {
        var pc = _devices.Pair(_devices.NewCode("server").Code, "WORK-LAPTOP", "pc");
        Assert.Equal("Delta on WORK-LAPTOP", pc.Device!.Name);
        Assert.Equal("Delta on WORK-LAPTOP", _devices.Pair(_devices.NewCode("server").Code, "Delta on WORK-LAPTOP", "pc").Device!.Name);
        Assert.Equal("Pixel 9", _devices.Pair(_devices.NewCode("server").Code, "Pixel 9", "phone").Device!.Name);

        // One the user named keeps its name, also from Delta's next start.
        Assert.Null(_devices.Rename(pc.Device.Id, "  Work laptop  ", out var found));
        Assert.True(found);
        Assert.Equal("Work laptop", _devices.Authenticate(pc.Token!)?.Name);
        Assert.Equal("Work laptop", Name(new Devices(_options, NullLogger<Devices>.Instance), pc.Device.Id));

        Assert.NotNull(_devices.Rename(pc.Device.Id, "", out found));
        Assert.True(found);
        _devices.Rename(9999, "Nobody", out found);
        Assert.False(found);
        Assert.True(Devices.Own("phone") && Devices.Own("pc") && !Devices.Own("room") && !Devices.Own("workspace"));
    }

    private static string? Name(Devices devices, long id) => devices.List().FirstOrDefault(d => d.Id == id)?.Name;

    [Fact]
    public void RemovedDeviceIsLockedOutAtOnceAndSurvivesARestart()
    {
        var keep = _devices.Pair(_devices.NewCode("server").Code, "Phone", "phone");
        var drop = _devices.Pair(_devices.NewCode("Phone").Code, "Tablet", "tablet");
        Assert.True(_devices.Revoke(drop.Device!.Id));
        Assert.Null(_devices.Authenticate(drop.Token!));
        Assert.False(_devices.Revoke(drop.Device.Id));

        var restarted = new Devices(_options, NullLogger<Devices>.Instance);
        Assert.NotNull(restarted.Authenticate(keep.Token!));
        Assert.Null(restarted.Authenticate(drop.Token!));
        Assert.Equal(["Phone"], restarted.List().Select(d => d.Name));
    }

    [Fact]
    public void TooManyWrongCodesCancelTheRealOne()
    {
        var (code, _) = _devices.NewCode("server");
        var wrong = code == "000000" ? "111111" : "000000";
        for (var i = 0; i < 10; i++)
        {
            Assert.NotNull(_devices.Pair(wrong, "Guesser", "phone").Error);
        }
        Assert.NotNull(_devices.Pair(code, "Phone", "phone").Error);
    }

    [Fact]
    public void BrowsersCannotPairWithACode()
    {
        Assert.NotNull(_devices.Pair(_devices.NewCode("admin").Code, "Chrome", "browser").Error);
        Assert.NotNull(_devices.Pair(_devices.NewCode("admin").Code, "Chrome", Devices.SessionKind).Error);
    }

    [Fact]
    public void WebsiteSessionIsAdminAndPairedDeviceIsNot()
    {
        var (session, sessionToken) = _devices.CreateSession("Chrome on Windows", "jordan");
        Assert.Equal("jordan", session.PairedBy);
        Assert.True(_auth.Authorize(WebRequest(sessionToken))?.IsAdmin);

        var phone = _devices.Pair(_devices.NewCode("jordan").Code, "Pixel 9", "phone");
        Assert.False(_auth.Authorize(Request("Bearer " + phone.Token))?.IsAdmin);
    }

    [Fact]
    public void AComputerIsYoursLikeAPhone()
    {
        var pc = _devices.Pair(_devices.NewCode("jordan").Code, "DESK", "pc");
        var device = _auth.Authorize(Request("Bearer " + pc.Token));
        Assert.NotNull(device);
        Assert.Equal(Who.Owner, Devices.WhoseKind("pc"));  // what's asked there is the owner's question
        Assert.False(device.IsAdmin);
    }

    [Fact]
    public void SessionCookieNeedsTheWebHeader()
    {
        var (_, token) = _devices.CreateSession("Chrome", "jordan");
        Assert.NotNull(_auth.Authorize(WebRequest(token)));
        Assert.Null(_auth.Authorize(WebRequest(token, header: false)));  // another site posting with the cookie
    }

    [Fact]
    public void ASessionCookieFromBeforeIsReadAndMovedToItsNameNow()
    {
        var (_, token) = _devices.CreateSession("Chrome", "jordan");
        var http = WebRequest(token, cookie: DeviceAuth.OldSessionCookie);

        Assert.NotNull(_auth.Authorize(http));
        var set = http.Response.Headers.SetCookie.ToString();
        Assert.Contains($"{DeviceAuth.SessionCookie}={token}", set);
        Assert.Contains($"{DeviceAuth.OldSessionCookie}=;", set);  // the old one is cleared
        Assert.Null(_auth.Authorize(WebRequest(token, header: false, cookie: DeviceAuth.OldSessionCookie)));
    }

    [Fact]
    public void FirstAccountOnlyOnceAndPasswordsVerify()
    {
        var accounts = new Accounts(_options);
        Assert.True(accounts.NeedsSetup);
        Assert.NotNull(accounts.CreateFirst("jordan", "short"));
        Assert.Null(accounts.CreateFirst("jordan", "correct horse battery"));
        Assert.False(accounts.NeedsSetup);
        Assert.NotNull(accounts.CreateFirst("intruder", "another long password"));  // setup is closed now

        Assert.Equal("jordan", accounts.Verify("JORDAN", "correct horse battery"));
        Assert.Null(accounts.Verify("jordan", "wrong password!"));
        Assert.Null(accounts.Verify("nobody", "correct horse battery"));

        Assert.Null(accounts.SetPassword("jordan", "a brand new password"));
        Assert.Null(accounts.Verify("jordan", "correct horse battery"));
        Assert.Equal("jordan", accounts.Verify("jordan", "a brand new password"));
    }

    private static HttpContext WebRequest(string token, bool header = true, string cookie = DeviceAuth.SessionCookie)
    {
        var http = Request(null);
        http.Request.Headers.Cookie = $"{cookie}={token}";
        if (header)
        {
            http.Request.Headers[DeviceAuth.WebHeader] = "1";
        }
        return http;
    }

    [Fact]
    public void HomeAssistantTokensAndJunkAreRejected()
    {
        Assert.Null(_auth.Authorize(Request("Bearer eyJhbGciOiJIUzI1NiJ9.a-home-assistant-token.sig")));
        Assert.Null(_auth.Authorize(Request("Bearer dlt_madeup")));
        Assert.Null(_auth.Authorize(Request(null)));
    }

    [Fact]
    public void PairedDeviceIsLetIn()
    {
        var paired = _devices.Pair(_devices.NewCode("server").Code, "Pixel 9", "phone");
        var caller = _auth.Authorize(Request("Bearer " + paired.Token));
        Assert.Equal(paired.Device!.Id, caller?.Device?.Id);
    }

    [Fact]
    public void BridgeKeyOnlyHandsOverTexts()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "bridge"));
        File.WriteAllText(Path.Combine(_dir, "bridge", "bridge-key.txt"), "abc123");

        Assert.True(_auth.Authorize(Request(null, bridgeKey: "abc123", path: "/api/texts"))?.IsBridge);
        Assert.Null(_auth.Authorize(Request(null, bridgeKey: "abc123", path: "/api/offline/claude", method: "GET")));
        Assert.Null(_auth.Authorize(Request(null, bridgeKey: "wrong", path: "/api/texts")));
    }

    [Fact]
    public void RepeatedFailuresLockTheAddressOut()
    {
        var paired = _devices.Pair(_devices.NewCode("server").Code, "Pixel 9", "phone");
        for (var i = 0; i < 10; i++)
        {
            _auth.Authorize(Request("Bearer dlt_guess" + i));
        }
        Assert.Null(_auth.Authorize(Request("Bearer " + paired.Token)));  // even a good token, from that address
        Assert.NotNull(_auth.Authorize(Request("Bearer " + paired.Token, from: "10.0.0.9")));
    }

    private static HttpContext Request(string? authorization, string? bridgeKey = null, string path = "/api/thread",
        string method = "POST", string from = "10.0.0.5")
    {
        var http = new DefaultHttpContext();
        http.Request.Method = method;
        http.Request.Path = path;
        http.Connection.RemoteIpAddress = IPAddress.Parse(from);
        if (authorization is not null)
        {
            http.Request.Headers.Authorization = authorization;
        }
        if (bridgeKey is not null)
        {
            http.Request.Headers["X-Bridge-Key"] = bridgeKey;
        }
        return http;
    }
}
