using System.Net;
using System.Net.WebSockets;
using System.Text.Json.Nodes;
using Delta.Agent;
using Delta.Sealing;
using Delta.Workspaces;
using Delta.Workspaces.Spoke;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Delta.Agent.Tests;

/// <summary>
/// A workspace's link to Delta over the wire (docs/orchestrator.md, "The protocol between them"; build stages F1 and F2):
/// the WebSocket it keeps open and the same messages over HTTP, each test against both, on Delta's own endpoints.
/// </summary>
public sealed class WorkspaceLinkTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "delta-link-" + Guid.NewGuid().ToString("N"));
    private readonly DeltaOptions _options;
    private readonly WorkspaceInstance _instance;
    private readonly WorkspaceSecrets _secrets;

    public WorkspaceLinkTests()
    {
        Directory.CreateDirectory(_dir);
        _options = new DeltaOptions { DataDirectory = Path.Combine(_dir, "delta"), Engine = false };
        _instance = new WorkspaceInstance("work", Path.Combine(_dir, "work"), machineScope: false);
        _secrets = new WorkspaceSecrets(_instance);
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

    [Theory]
    [MemberData(nameof(SpokeServer.Transports), MemberType = typeof(SpokeServer))]
    public async Task AQuestionWithAJobGoesOutAndItsSignedAnswerComesBack(string transport)
    {
        await using var server = await SpokeServer.StartAsync(_options);
        using var connection = server.Connect(_instance, _secrets, transport);
        using var identity = WorkspaceIdentity.Load(_secrets);
        using var link = new HubLink(_instance, _secrets, identity, new WorkspaceStore(_instance), () => null, [], NullLogger<HubLink>.Instance, connection);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await link.StartAsync(cts.Token);
        var hub = server.Get<WorkspaceHub>();
        while (!hub.Online("work"))
        {
            await Task.Delay(50, cts.Token);
        }

        var job = new WorkspaceJob("conflict", new JsonObject { ["busy"] = new JsonObject { ["start"] = "2026-12-17T14:00:00Z" } });
        var answer = await hub.AskAsync("work", "Is Thursday 2-4 free?", cts.Token, job);
        await link.StopAsync(CancellationToken.None);

        // Signed by the workspace and checked on Delta (no model here, so it says so).
        Assert.Null(answer.Problem);
        Assert.Contains("has no model yet", answer.ForDelta);
        Assert.Empty(server.Errors);
        SpokeServer.AssertWent(connection, transport);
    }

    [Theory]
    [MemberData(nameof(SpokeServer.Transports), MemberType = typeof(SpokeServer))]
    public async Task DeltaAsksForEveryRecordAgainWhenItHasFewerThanWereSent(string transport)
    {
        await using var server = await SpokeServer.StartAsync(_options);
        using var connection = server.Connect(_instance, _secrets, transport);
        using var identity = WorkspaceIdentity.Load(_secrets);
        var asked = 0;
        connection.Feed.ResendAsked += () => Interlocked.Increment(ref asked);
        var hub = connection.Get()!;
        await hub.RegisterAsync("work", identity, CancellationToken.None);
        var delta = server.Get<WorkspaceHub>();

        // Delta has nothing yet and nothing was sent: no need.
        delta.Wake("work");  // the wait for news returns at once
        await hub.NextAsync(CancellationToken.None);
        Assert.Equal(0, asked);

        // The workspace sent up to #5 (Delta lost them): Delta asks for everything again, on the wait for news.
        connection.Feed.Sent = () => 5;
        delta.Wake("work");  // the wait for news returns at once
        await hub.NextAsync(CancellationToken.None);
        Assert.True(asked >= 1);

        // And a batch after a gap isn't taken: everything again, which starts the count over.
        var reply = await hub.PutRecordsAsync(6, [], reset: false, CancellationToken.None);
        Assert.True(reply.Resend);
        Assert.Equal(0, reply.Have);
        reply = await hub.PutRecordsAsync(6, [], reset: true, CancellationToken.None);
        Assert.False(reply.Resend);
        Assert.Equal(6, reply.Have);
        connection.Feed.Sent = () => 6;
        asked = 0;
        delta.Wake("work");  // the wait for news returns at once
        await hub.NextAsync(CancellationToken.None);
        Assert.Equal(0, asked);
        SpokeServer.AssertWent(connection, transport);
    }

    [Theory]
    [MemberData(nameof(SpokeServer.Transports), MemberType = typeof(SpokeServer))]
    public async Task ARemovedWorkspaceIsCutOffAtItsNextMessage(string transport)
    {
        await using var server = await SpokeServer.StartAsync(_options);
        using var connection = server.Connect(_instance, _secrets, transport);
        using var identity = WorkspaceIdentity.Load(_secrets);
        var hub = connection.Get()!;
        await hub.RegisterAsync("work", identity, CancellationToken.None);
        var (json, _) = await hub.SettingsAsync(CancellationToken.None);
        Assert.Equal(WorkspaceSettings.Default.ToJson(), json);
        SpokeServer.AssertWent(connection, transport);

        // Removed while the link is open: its next message is refused as unpaired.
        var devices = server.Get<Devices>();
        Assert.True(devices.Revoke(devices.List().Single(d => d.Kind == Devices.WorkspaceKind).Id));
        var refused = await Assert.ThrowsAsync<HubRefusedException>(() => hub.SettingsAsync(CancellationToken.None));
        Assert.Equal(HttpStatusCode.Unauthorized, refused.Status);
    }

    [Theory]
    [MemberData(nameof(SpokeServer.Transports), MemberType = typeof(SpokeServer))]
    public async Task ARefusalSaysWhyTheSameWayOverEither(string transport)
    {
        await using var server = await SpokeServer.StartAsync(_options);
        using var connection = server.Connect(_instance, _secrets, transport);
        var hub = connection.Get()!;

        // Not registered yet: only a registered workspace's messages are taken.
        var refused = await Assert.ThrowsAsync<HubRefusedException>(() => hub.SettingsAsync(CancellationToken.None));
        Assert.Equal(HttpStatusCode.Forbidden, refused.Status);
        Assert.Equal("Only a registered workspace can do that.", refused.Message);

        // An answer that isn't signed by the workspace: refused with Delta's reason.
        using var identity = WorkspaceIdentity.Load(_secrets);
        await hub.RegisterAsync("work", identity, CancellationToken.None);
        refused = await Assert.ThrowsAsync<HubRefusedException>(() => hub.AnswerAsync(new SpokeAnswer("nope", Delta.Sealing.SealFormat.Now(), "x", null, "bad"), CancellationToken.None));
        Assert.Equal(HttpStatusCode.BadRequest, refused.Status);
        SpokeServer.AssertWent(connection, transport);
    }

    [Fact]
    public async Task WithoutWebSocketsTheSameMessagesGoOverHttp()
    {
        // An older Delta, or a proxy in front of it that doesn't pass WebSockets on.
        await using var server = await SpokeServer.StartAsync(_options, webSockets: false);
        using var connection = server.Connect(_instance, _secrets, "socket");
        using var identity = WorkspaceIdentity.Load(_secrets);
        var socket = Assert.IsType<HubSocket>(connection.Get());
        await socket.RegisterAsync("work", identity, CancellationToken.None);
        Assert.True(socket.OverHttp);
        var (json, _) = await socket.SettingsAsync(CancellationToken.None);
        Assert.Equal(WorkspaceSettings.Default.ToJson(), json);
        Assert.Equal("work", server.Get<WorkspaceHub>().Link("work")?.Name);
    }

    /// <summary>
    /// A workspace pins the owner key Delta shows only when it's the one the user's device made the pairing code from (the
    /// owner check typed with the code): a Delta taken over before the workspace was paired can't give it an owner key of its own.
    /// </summary>
    [Fact]
    public async Task AWorkspaceTrustsOnlyTheOwnerKeyItsPairingCodeWasMadeFrom()
    {
        var (ownerPub, _, owner) = SealFormat.NewOwner();
        var (otherPub, _, other) = SealFormat.NewOwner();
        using var ownerKey = owner;
        using var otherKey = other;
        var check = SealFormat.OwnerCheck(ownerPub, "work");
        Assert.Matches("^[A-HJ-NP-Z2-9]{5}-[A-HJ-NP-Z2-9]{5}$", check);
        Assert.NotEqual(check, SealFormat.OwnerCheck(ownerPub, "hgc"));  // one workspace's check is no other's
        Assert.NotEqual(check, SealFormat.OwnerCheck(otherPub, "work"));
        // What's typed: the code and the check, in any case, with or without the dashes and spaces.
        Assert.Equal(("123456", check), SealFormat.SplitPairingCode($"123 456-{check.ToLowerInvariant()}"));
        Assert.Equal(("123456", check), SealFormat.SplitPairingCode("123456" + check.Replace("-", "")));
        Assert.Equal(("123456", (string?)null), SealFormat.SplitPairingCode("123456"));
        Assert.Equal(("123456", "23ABC-DEFGH"), SealFormat.SplitPairingCode("123456 23abc-defgh"));  // a check that starts with digits
        Assert.Equal(("123456", (string?)null), SealFormat.SplitPairingCode("123456-ABC"));
        Assert.True(HubLink.OwnerMatchesCheck("work", ownerPub, check, out _));
        Assert.False(HubLink.OwnerMatchesCheck("work", otherPub, check, out var why));
        Assert.Contains("doesn't match", why);
        Assert.False(HubLink.OwnerMatchesCheck("work", ownerPub, null, out why));
        Assert.Contains("no owner check", why);

        // Delta shows another owner key than the code's: nothing is pinned, nothing is sealed.
        await using var server = await SpokeServer.StartAsync(_options);
        var keys = server.Get<KeyDirectory>();
        using var phone = new SealingTests.TestDevice("Pixel");
        var at = SealFormat.Now();
        Assert.Null(keys.Register(1, phone.Name, phone.AgreePub, phone.SignPub, at, SealFormat.B64u(phone.Sign(SealFormat.RegisterStatement(phone.KeyId, 1, at)))).Error);
        Assert.Null(keys.Setup(otherPub, phone.KeyId, new KeySignature(SealFormat.Owner, at, SealFormat.SignWith(other,
            SealFormat.EnrollStatement(phone.KeyId, phone.AgreePub, phone.SignPub, phone.Name, at, SealFormat.Owner)))));
        _instance.Update(c => c with { OwnerCheck = check });
        using var connection = server.Connect(_instance, _secrets, "http");
        using var identity = WorkspaceIdentity.Load(_secrets);
        using (var link = new HubLink(_instance, _secrets, identity, new WorkspaceStore(_instance), () => null, [], NullLogger<HubLink>.Instance, connection))
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await link.StartAsync(cts.Token);
            var hub = server.Get<WorkspaceHub>();
            while (!hub.Online("work"))
            {
                await Task.Delay(50, cts.Token);
            }
            await Task.Delay(500, cts.Token);
            await link.StopAsync(CancellationToken.None);
        }
        Assert.Null(_instance.Config.OwnerPub);

        // The check for the key Delta shows (a code made on a device that trusts it): pinned.
        _instance.Update(c => c with { OwnerCheck = SealFormat.OwnerCheck(otherPub, "work") });
        using (var link = new HubLink(_instance, _secrets, identity, new WorkspaceStore(_instance), () => null, [], NullLogger<HubLink>.Instance, connection))
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await link.StartAsync(cts.Token);
            while (_instance.Config.OwnerPub is null)
            {
                await Task.Delay(50, cts.Token);
            }
            await link.StopAsync(CancellationToken.None);
        }
        Assert.Equal(otherPub, _instance.Config.OwnerPub);
    }

    [Fact]
    public async Task AnotherVersionOfTheProtocolIsTurnedAwayAtTheHandshake()
    {
        await using var server = await SpokeServer.StartAsync(_options);
        var token = server.Pair("work");
        using var ws = new ClientWebSocket();
        ws.Options.SetRequestHeader("Authorization", $"Bearer {token}");
        await ws.ConnectAsync(new Uri(server.Url.Replace("http:", "ws:") + "/api/spoke/socket"), CancellationToken.None);
        await SpokeSocket.SendAsync(ws, new SemaphoreSlim(1, 1), new JsonObject { ["type"] = "hello", ["version"] = 1 }, CancellationToken.None);
        var reply = await SpokeSocket.ReadAsync(ws, CancellationToken.None);
        Assert.Equal("error", (string?)reply?["type"]);
        Assert.Contains("version 2", (string?)reply?["error"]);
        Assert.Null(await SpokeSocket.ReadAsync(ws, CancellationToken.None));  // and it closes

        // A device's token doesn't open it at all.
        var devices = server.Get<Devices>();
        var phone = devices.Pair(devices.NewCode("test").Code, "Pixel", "phone").Token!;
        using var other = new ClientWebSocket();
        other.Options.SetRequestHeader("Authorization", $"Bearer {phone}");
        other.Options.CollectHttpResponseDetails = true;
        await Assert.ThrowsAsync<WebSocketException>(() => other.ConnectAsync(new Uri(server.Url.Replace("http:", "ws:") + "/api/spoke/socket"), CancellationToken.None));
        Assert.Equal(HttpStatusCode.Unauthorized, other.HttpStatusCode);
    }
}
