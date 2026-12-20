using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Delta.Agent;
using Delta.Sealing;
using Delta.Workspaces;
using Delta.Workspaces.Spoke;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Delta.Agent.Tests;

/// <summary>
/// Workspaces (docs/workspaces.md): the allowlist gate, the settings only a device can loosen, a workspace's pairing that
/// reaches only its own endpoints, and a question asked through Delta and answered by a workspace, where Delta's model gets
/// only the cleaned part and the full answer reaches only the user's devices.
/// </summary>
public sealed class WorkspaceTests : IDisposable
{
    private const string Canary = "northwind renewal: Dana Quillmere wants the 40% discount by Friday";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "delta-ws-" + Guid.NewGuid().ToString("N"));
    private readonly DeltaOptions _options;

    public WorkspaceTests()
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

    // ---- the gate ------------------------------------------------------------------------------------------------------

    private static readonly WorkspaceSettings Labels = new() { Names = ["Talia Chen", "Atlas"] };
    private static readonly WorkspaceSettings Answers = Labels with { Crossing = "answers" };

    [Theory]
    [InlineData("3 action items, the first due Friday")]
    [InlineData("Talia Chen wants the Atlas review moved to Thursday 2pm")]
    [InlineData("Free Thursday from 2 to 4.")]
    [InlineData("Meeting with a customer at 10am, 30min, Q3 planning")]
    [InlineData("Nothing due this week.")]
    public void TheGateLetsPlainCleanedTextThrough(string text) => Assert.Empty(WorkspaceGate.Check(text, Answers, "work"));

    [Theory]
    [InlineData("reply to dana@northwind.com today", "an email address")]
    [InlineData("see https://linear.app/acme/issue/1", "a link or web address")]
    [InlineData("the notes are on northwind.io", "a link or web address")]
    [InlineData("call back at 415-555-0134", "a phone number")]
    [InlineData("ENG-1234 is blocked", "an id or code")]
    [InlineData("ticket #4521 waits on you", "an id or code")]
    [InlineData("renewal worth $40,000", "an amount of money")]
    [InlineData("they said \"we will cancel next month\"", "a quotation")]
    [InlineData("account 12345678 is past due", "a long number")]
    public void TheGateHoldsWhatMayNeverCross(string text, string reason) =>
        Assert.Contains(reason, WorkspaceGate.Check(text, Answers, "work"));

    [Theory]
    [InlineData("call with Northwind on Friday", "Northwind")]
    [InlineData("Northwind wants a call", "Northwind")]
    [InlineData("Dana asked about the renewal", "Dana")]
    [InlineData("the Atlas review with Bob", "Bob")]
    public void TheGateHoldsNamesNotOnTheList(string text, string name) =>
        Assert.Contains(WorkspaceGate.Check(text, Answers, "work"), r => r.Contains($"\"{name}\""));

    [Fact]
    public void TheGateCapsTheLength()
    {
        Assert.Contains(WorkspaceGate.Check(new string('a', 30) + " " + new string('b', 120), Labels, "work"), r => r.Contains("longer"));
        Assert.Empty(WorkspaceGate.Check(string.Join(' ', Enumerable.Repeat("item", 100)), Answers, "work"));
    }

    // ---- settings ------------------------------------------------------------------------------------------------------

    [Fact]
    public void OnlyADeviceCanLetMoreThrough()
    {
        var current = new WorkspaceSettings { Crossing = "labels", Names = ["Talia"] };
        Assert.True((current with { Crossing = "answers" }).LooserThan(current));
        Assert.True((current with { Names = ["Talia", "Bob"] }).LooserThan(current));
        Assert.True((current with { Actions = "draft" }).LooserThan(current));
        Assert.False((current with { Crossing = "busy", Names = [] }).LooserThan(current));
        Assert.False((current with { Speak = true, KeepDays = 90 }).LooserThan(current));  // Delta enforces those itself
        // Kept with no limit unless a number of days is set (1 to 365).
        Assert.Null(current.KeepDays);
        Assert.Null(current.ExpiresFrom(DateTimeOffset.UtcNow));
        Assert.Null(WorkspaceSettings.Parse("""{"keepDays":null}""")!.KeepDays);
        Assert.Equal(365, WorkspaceSettings.Parse("""{"keepDays":1000}""")!.KeepDays);
        var sent = DateTimeOffset.UtcNow;
        Assert.Equal(sent.AddDays(30), new WorkspaceSettings { KeepDays = 30 }.ExpiresFrom(sent));
        // What comes in from the others: by openness until set; letting more in is a loosening too.
        Assert.Equal(["busy", "howIWork", "rules"], current.Incoming);
        Assert.Equal(WorkspaceSettings.InParts, new WorkspaceSettings { Out = "full" }.Incoming);
        Assert.True((current with { In = ["busy", "howIWork", "directory"] }).LooserThan(current));
        Assert.False((current with { In = ["busy"] }).LooserThan(current));
        Assert.Equal(["busy"], (current with { In = ["busy", "secrets", "busy"] }).Normalized().In);

        using var phone = new SealingTests.TestDevice("Pixel");
        var (ownerPub, _, owner) = SealFormat.NewOwner();
        using var _ = owner;
        var valid = new[] { phone.Entry() };
        var looser = current with { Crossing = "answers" };
        var json = looser.ToJson();
        var at = SealFormat.Now();
        var signature = new KeySignature(phone.KeyId, at, SealFormat.B64u(phone.Sign(SealFormat.SettingsStatement("work", json, at, phone.KeyId))));

        Assert.Equal((true, true), HubLink.Consider("work", current, looser, json, signature, valid, ownerPub, held: null));
        Assert.Equal((false, false), HubLink.Consider("work", current, looser, json, null, valid, ownerPub, null));  // the server alone
        Assert.Equal((false, false), HubLink.Consider("hgc", current, looser, json, signature, valid, ownerPub, null));  // another workspace's
        Assert.Equal((false, false), HubLink.Consider("work", current, looser, json + " ", signature, valid, ownerPub, null));  // changed after signing
        var tighter = current with { Crossing = "busy" };
        Assert.Equal((true, false), HubLink.Consider("work", current, tighter, tighter.ToJson(), null, valid, ownerPub, null));
    }

    /// <summary>
    /// Settings the user signed once can't be sent again to undo a later change: signed ones count only when they're newer
    /// than the newest the workspace took (their version, signed with them).
    /// </summary>
    [Fact]
    public void OldSignedSettingsSentAgainCountAsUnsigned()
    {
        using var phone = new SealingTests.TestDevice("Pixel");
        var (ownerPub, _, owner) = SealFormat.NewOwner();
        using var _ = owner;
        var valid = new[] { phone.Entry() };
        (WorkspaceSettings Settings, string Json, KeySignature Signature) Signed(WorkspaceSettings settings)
        {
            var json = settings.ToJson();
            var at = SealFormat.Now();
            return (settings, json, new KeySignature(phone.KeyId, at, SealFormat.B64u(phone.Sign(SealFormat.SettingsStatement("work", json, at, phone.KeyId)))));
        }
        var now = DateTimeOffset.UtcNow;
        var open = Signed(new WorkspaceSettings { Out = "full", Version = SealFormat.NextSettingsVersion(0, now) });
        var closed = Signed(new WorkspaceSettings { Out = "structure", Version = SealFormat.NextSettingsVersion(open.Settings.Version, now) });
        Assert.True(closed.Settings.Version > open.Settings.Version);  // the same second: still one more

        // Open taken, then closed: the old Open, signed as it is, is now older than what it holds.
        Assert.Equal((true, true), HubLink.Consider("work", WorkspaceSettings.Default, open.Settings, open.Json, open.Signature, valid, ownerPub, null));
        Assert.Equal((true, true), HubLink.Consider("work", open.Settings, closed.Settings, closed.Json, closed.Signature, valid, ownerPub,
            open.Settings.Version));
        Assert.Equal((false, false), HubLink.Consider("work", closed.Settings, open.Settings, open.Json, open.Signature, valid, ownerPub,
            closed.Settings.Version));
        // The same version again isn't newer either; a tighter old one is still taken (as unsigned, which tighter always is).
        Assert.Equal((false, false), HubLink.Consider("work", closed.Settings, open.Settings, open.Json, open.Signature, valid, ownerPub,
            open.Settings.Version));
        var busy = Signed(new WorkspaceSettings { Out = "structure", Crossing = "busy", Version = 1 });
        Assert.Equal((true, false), HubLink.Consider("work", closed.Settings, busy.Settings, busy.Json, busy.Signature, valid, ownerPub,
            closed.Settings.Version));
        // Settings signed before versions existed are version 0: taken once (nothing held), then only newer ones.
        var legacy = Signed(new WorkspaceSettings { Out = "full" });
        Assert.Equal(0, WorkspaceSettings.Parse("""{"out":"full"}""")!.Version);
        Assert.Equal((true, true), HubLink.Consider("work", WorkspaceSettings.Default, legacy.Settings, legacy.Json, legacy.Signature, valid, ownerPub, null));
        Assert.Equal((false, false), HubLink.Consider("work", WorkspaceSettings.Default, legacy.Settings, legacy.Json, legacy.Signature, valid, ownerPub, 0));
        // A device's next version: one more than what it changed, or the time now when that's more.
        Assert.Equal(now.ToUnixTimeSeconds(), SealFormat.NextSettingsVersion(5, now));
        Assert.Equal(now.ToUnixTimeSeconds() + 100, SealFormat.NextSettingsVersion(now.ToUnixTimeSeconds() + 99, now));
    }

    /// <summary>
    /// What workspace.json holds is checked every time it's read: the settings the user signed last when the signature still
    /// checks out against the pinned owner key and they're no older than the newest taken; tighter unsigned ones on top of
    /// those; anything else isn't taken.
    /// </summary>
    [Fact]
    public void TheSettingsKeptOnDiskAreCheckedAtEveryRead()
    {
        using var phone = new SealingTests.TestDevice("Pixel");
        var (ownerPub, _, owner) = SealFormat.NewOwner();
        using var _ = owner;
        var at = SealFormat.Now();
        var phoneEntry = phone.Entry(new KeySignature(SealFormat.Owner, at, SealFormat.SignWith(owner,
            SealFormat.EnrollStatement(phone.KeyId, phone.AgreePub, phone.SignPub, phone.Name, at, SealFormat.Owner))));
        var valid = SealFormat.ValidKeys([phoneEntry], ownerPub);
        var open = new WorkspaceSettings { Out = "full", Version = 1000 };
        var json = open.ToJson();
        var signature = new KeySignature(phone.KeyId, at, SealFormat.B64u(phone.Sign(SealFormat.SettingsStatement("work", json, at, phone.KeyId))));
        var kept = new WorkspaceConfig
        {
            OwnerPub = ownerPub, Settings = json, SettingsBy = phone.KeyId, SignedSettings = json, SettingsSignature = signature,
            SettingsChain = SealFormat.ChainOf(phone.KeyId, valid), SettingsVersion = 1000,
        };
        Assert.Equal(phone.KeyId, Assert.Single(kept.SettingsChain!).KeyId);
        Assert.Equal((open.ToJson(), (string?)null), (WorkspaceInstance.Checked("work", kept).Settings.ToJson(), WorkspaceInstance.Checked("work", kept).Problem));

        // Never signed: the defaults, and unsigned settings only when tighter.
        Assert.Equal(WorkspaceSettings.Default.ToJson(), WorkspaceInstance.Checked("work", new WorkspaceConfig()).Settings.ToJson());
        Assert.Equal(WorkspaceSettings.Default.ToJson(), WorkspaceInstance.Checked("work", new WorkspaceConfig { Settings = json }).Settings.ToJson());
        var busy = new WorkspaceSettings { Out = "structure", Crossing = "busy" };
        Assert.Equal(busy.ToJson(), WorkspaceInstance.Checked("work", new WorkspaceConfig { Settings = busy.ToJson(), SettingsBy = WorkspaceInstance.UnsignedBy }).Settings.ToJson());
        // Tighter ones Delta sent on top of the signed ones.
        Assert.Equal(busy.ToJson(), WorkspaceInstance.Checked("work", kept with { Settings = busy.ToJson(), SettingsBy = WorkspaceInstance.UnsignedBy }).Settings.ToJson());

        // Changed on the disk: Open written in without a signature that covers it, a different owner key, an approval chain
        // emptied, the version held raised past them, or the signed copy taken away while it says a device signed: the tightest.
        var looser = (open with { Names = ["Northwind"] }).ToJson();
        foreach (var changed in new[]
        {
            kept with { SignedSettings = looser, Settings = looser },
            kept with { OwnerPub = SealFormat.NewOwner().OwnerPub },
            kept with { SettingsChain = [] },
            kept with { SettingsVersion = 2000 },
            kept with { SignedSettings = null, SettingsSignature = null, SettingsChain = null, SettingsVersion = null },
        })
        {
            var (settings, problem) = WorkspaceInstance.Checked("work", changed);
            Assert.Equal(WorkspaceSettings.Tightest.ToJson(), settings.ToJson());
            Assert.NotNull(problem);
        }
        // Unsigned Open laid over signed tighter ones isn't taken: the signed ones stand.
        var sealedSigned = new WorkspaceSettings { Out = "structure", Version = 1000 };
        var sealedJson = sealedSigned.ToJson();
        var sealedSig = new KeySignature(SealFormat.Owner, at, SealFormat.SignWith(owner, SealFormat.SettingsStatement("work", sealedJson, at, SealFormat.Owner)));
        var sealedKept = kept with { Settings = json, SignedSettings = sealedJson, SettingsSignature = sealedSig, SettingsChain = [] };
        var (stood, why) = WorkspaceInstance.Checked("work", sealedKept);
        Assert.Equal(sealedSigned.ToJson(), stood.ToJson());
        Assert.NotNull(why);
    }

    // ---- a workspace's pairing ------------------------------------------------------------------------------------------

    [Fact]
    public void AWorkspaceReachesOnlyItsOwnEndpoints()
    {
        var devices = new Devices(_options, NullLogger<Devices>.Instance);
        var auth = new DeviceAuth(devices, _options, NullLogger<DeviceAuth>.Instance);
        var workspace = devices.Pair(devices.NewCode("me", "work").Code, "work", Devices.WorkspaceKind).Token!;
        var phone = devices.Pair(devices.NewCode("me").Code, "Pixel", "phone").Token!;

        Caller? As(string token, string path)
        {
            var http = new DefaultHttpContext();
            http.Request.Path = path;
            http.Request.Headers.Authorization = $"Bearer {token}";
            return auth.Authorize(http);
        }

        Assert.NotNull(As(workspace, "/api/spoke/next"));
        Assert.Null(As(workspace, "/api/keys"));
        Assert.Null(As(workspace, "/api/chat"));
        Assert.Null(As(workspace, "/api/sealed/work:T1"));
        Assert.NotNull(As(phone, "/api/keys"));
        Assert.Null(As(phone, "/api/spoke/next"));
    }

    [Fact]
    public void AWorkspacePairsOnlyWithACodeMadeForItByName()
    {
        var devices = new Devices(_options, NullLogger<Devices>.Instance);

        // A device's code doesn't pair a workspace, and stays good for the device.
        var deviceCode = devices.NewCode("me").Code;
        Assert.Null(devices.Pair(deviceCode, "hgc", Devices.WorkspaceKind).Token);
        Assert.NotNull(devices.Pair(deviceCode, "Pixel", "phone").Token);

        // A workspace's code pairs only that workspace: not a phone, not another workspace.
        var code = devices.NewCode("me", "hgc").Code;
        Assert.Contains("hgc workspace", devices.Pair(code, "Pixel", "phone").Error);
        Assert.Contains("not this one", devices.Pair(code, "work", Devices.WorkspaceKind).Error);
        var paired = devices.Pair(code, "hgc", Devices.WorkspaceKind);
        Assert.Equal(Devices.WorkspaceDeviceName("hgc"), paired.Device!.Name);
        Assert.Null(devices.Pair(code, "hgc", Devices.WorkspaceKind).Token);  // used up
    }

    // ---- asking a workspace, end to end -------------------------------------------------------------------------------

    private sealed class FakeModel(string forDelta, string cleaned) : IWorkspaceModel
    {
        public List<string> CleanerSaw { get; } = [];

        public Task<AgentDraft> AnswerAsync(Delta.Agent.Compartments.Prompt system, Delta.Agent.Compartments.Prompt question, IReadOnlyList<IWorkspaceSource> sources, CancellationToken ct) =>
            Task.FromResult(new AgentDraft(forDelta, new ForYou("Renewal call", Canary, [("When", "Friday 10am")])));

        public Task<string> CleanAsync(Delta.Agent.Compartments.Prompt system, Delta.Agent.Compartments.Prompt text, CancellationToken ct)
        {
            CleanerSaw.Add(text.Text);
            return Task.FromResult(cleaned);
        }
    }

    private (KeyDirectory Keys, SealedStore Sealed, WorkspaceHub Hub) Hub(SealingTests.TestDevice phone)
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
        var sealedStore = new SealedStore(_options, NullLogger<SealedStore>.Instance);
        return (keys, sealedStore, new WorkspaceHub(_options, sealedStore, keys, NullLogger<WorkspaceHub>.Instance));
    }

    [Fact]
    public async Task DeltaGetsOnlyTheCleanedPartAndTheDevicesGetTheRest()
    {
        using var phone = new SealingTests.TestDevice("Pixel");
        var (keys, sealedStore, hub) = Hub(phone);
        var instance = new WorkspaceInstance("work", Path.Combine(_dir, "work"), machineScope: false);
        using var identity = WorkspaceIdentity.Load(new WorkspaceSecrets(instance));
        var store = new WorkspaceStore(instance);

        // Registering: signed by the workspace's key, with a fresh time.
        var at = SealFormat.Now();
        Assert.NotNull(hub.Register(7, "work", identity.SignPub, at, identity.Sign(SealFormat.SpokeStatement("work", "register", "hgc", at, identity.SignPub))));
        Assert.Null(hub.Register(7, "work", identity.SignPub, at, identity.Sign(SealFormat.SpokeStatement("work", "register", "work", at, identity.SignPub))));
        Assert.NotNull(hub.Register(8, "work", identity.SignPub, at, identity.Sign(SealFormat.SpokeStatement("work", "register", "work", at, identity.SignPub))));  // name taken
        Assert.Equal("work", hub.NameOf(7));

        // Approved on the phone.
        var wsAt = SealFormat.Now();
        Assert.Null(sealedStore.ApproveWorkspace("work", new KeySignature(phone.KeyId, wsAt,
            SealFormat.B64u(phone.Sign(SealFormat.WorkspaceStatement("work", identity.SignPub, wsAt, phone.KeyId)))), keys));

        // Offline until it polls.
        Assert.Contains("isn't connected", (await hub.AskAsync("work", "what's due Friday?", CancellationToken.None)).Problem);
        var poll = hub.NextAsync("work", CancellationToken.None);
        await Task.Delay(50);
        var asking = hub.AskAsync("work", "what's due Friday?", CancellationToken.None);
        var asks = await poll;
        var ask = Assert.Single(asks);
        Assert.Equal("what's due Friday?", ask.Question);

        // The workspace answers: the agent's draft goes through the cleaner and the gate; the full answer is sealed for the phone.
        TestSettings.Put(instance, Answers);
        var model = new FakeModel(forDelta: "Dana Quillmere at Northwind wants the discount by Friday", cleaned: "a customer call is due Friday");
        var agent = new WorkspaceAgent(instance, identity, store, model, [], NullLogger.Instance);
        var answer = await agent.AnswerAsync(ask, new SealTrust(keys.ValidKeys(), null), CancellationToken.None);
        Assert.Equal(["Dana Quillmere at Northwind wants the discount by Friday"], model.CleanerSaw);
        Assert.Equal("a customer call is due Friday", answer.ForDelta);
        Assert.NotNull(answer.Sealed);

        // A changed answer isn't accepted; the real one is.
        Assert.NotNull(hub.Answer("work", answer with { ForDelta = "something else" }));
        Assert.Null(hub.Answer("work", answer));
        var result = await asking;
        Assert.Null(result.Problem);
        Assert.Equal("a customer call is due Friday", result.ForDelta);
        Assert.Equal(answer.Sealed!.Ref, result.Ref);

        // The phone opens the full answer; Delta's database never has it in the clear.
        var forPhone = sealedStore.Get(result.Ref!, phone.KeyId)!;
        var opened = JsonDocument.Parse(SealFormat.Open(forPhone, identity.SignPub, phone)!);
        Assert.Equal(Canary, opened.RootElement.GetProperty("body").GetString());
        SqliteConnection.ClearAllPools();
        var hubBytes = File.ReadAllBytes(_options.DataPath("delta.db"));
        Assert.Equal(-1, hubBytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes("Quillmere")));

        // The audit log has what crossed and the question; not the full answer.
        var audit = Assert.Single(store.RecentAudit(10));
        Assert.Equal("a customer call is due Friday", audit.ForDelta);
        Assert.Equal(answer.Sealed.Ref, audit.Ref);
        SqliteConnection.ClearAllPools();
        Assert.Equal(-1, File.ReadAllBytes(instance.PathOf("workspace.db")).AsSpan().IndexOf(Encoding.UTF8.GetBytes("Quillmere")));
    }

    /// <summary>
    /// The cleaner writes in lowercase, so a capital can't be all that gives a name away: the names the workspace's own data
    /// holds (who wrote to it, its loops' people, their mail domains) are held however they're written.
    /// </summary>
    [Fact]
    public async Task NamesTheWorkspaceKnowsAreHeldInAnyCase()
    {
        var instance = new WorkspaceInstance("work", Path.Combine(_dir, "names"), machineScope: false);
        var engine = new DeltaOptions { DataDirectory = instance.DataDirectory };
        using (var mail = Delta.Agent.Data.EngineDb.Open(engine))
        {
            StoredLoop Loop(string person, string? address) => new()
            {
                Direction = Loops.Mine, Source = LoopSource.Email, Person = person, Address = address, What = "Reply to " + person,
                Created = DateTimeOffset.Now, SourceRef = person,
            };
            mail.Loops.AddRange(Loop("Acme Corp", "ap@acme.com"), Loop("Mark", null));
            var uid = 0;
            StoredEmail From(string name, string address, bool bulk = false) =>
                new() { Account = "work", Uid = ++uid, FromName = name, FromAddress = address, Bulk = bulk, Date = DateTimeOffset.Now };
            mail.Emails.AddRange(From("Dana Quillmere", "dana@mail.northwind.co.uk"), From("Sam Okafor", "sam.okafor@gmail.com"),
                From("Big Sale", "deals@shopmart.com", bulk: true));
            mail.SaveChanges();
        }
        SqliteConnection.ClearAllPools();
        var known = new WorkspaceNames(engine, contacts: null).Words();
        Assert.Contains("northwind", known);  // the domain the name came from
        Assert.Contains("quillmere", known);
        Assert.Contains("okafor", known);
        Assert.Contains("acme", known);
        Assert.DoesNotContain("gmail", known);  // a mail provider says nothing about who wrote
        Assert.DoesNotContain("shopmart", known);  // bulk mail isn't someone
        Assert.DoesNotContain("corp", known);  // a suffix alone isn't a name
        Assert.DoesNotContain("mark", known);  // nor an everyday word, in lowercase
        Assert.Equal("northwind", WorkspaceNames.Domain("dana@mail.northwind.co.uk"));
        Assert.Null(WorkspaceNames.Domain("someone@outlook.com"));

        var settings = Answers with { Names = ["Dana"] };
        // Without what it knows, lowercase passes (only capitals count); with it, held however it's written.
        Assert.Empty(WorkspaceGate.Check("the acme corp renewal is due friday", settings, "work"));
        var held = WorkspaceGate.Check("the acme corp renewal is due friday, and northwind wants it too", settings, "work", known);
        Assert.Contains(held, r => r.Contains("\"acme\""));
        Assert.Contains(held, r => r.Contains("\"northwind\""));
        Assert.DoesNotContain(held, r => r.Contains("\"corp\""));
        Assert.Single(WorkspaceGate.Check("QUILLMERE wants the discount", settings, "work", known));  // one reason, not two
        // A name on the allowlist still crosses; an everyday word that's also a name, in lowercase, is a word.
        Assert.Empty(WorkspaceGate.Check("dana will mark it done friday", settings, "work", known));
        Assert.Empty(WorkspaceGate.Check("a customer call is due friday", settings, "work", known));

        // The agent's cleaning uses them: lowercase "acme" doesn't cross, twice.
        var model = new FakeModel(forDelta: "acme wants it Friday", cleaned: "acme wants it friday");
        var store = new WorkspaceStore(instance);
        using var identity = WorkspaceIdentity.Load(new WorkspaceSecrets(instance));
        TestSettings.Put(instance, settings);
        var answer = await new WorkspaceAgent(instance, identity, store, model, [], NullLogger.Instance) { KnownNames = known }
            .AnswerAsync(new PendingAsk("a1", "anything Friday?", SealFormat.Now()), SealTrust.None("not approved"), CancellationToken.None);
        Assert.DoesNotContain("acme", answer.ForDelta);
        Assert.Equal(AuditOutcome.Held, Assert.Single(store.RecentAudit(5)).Outcome);
    }

    [Fact]
    public async Task WhatTheGateHoldsTwiceNeverCrosses()
    {
        var instance = new WorkspaceInstance("work", Path.Combine(_dir, "held"), machineScope: false);
        using var identity = WorkspaceIdentity.Load(new WorkspaceSecrets(instance));
        TestSettings.Put(instance, Answers);
        var store = new WorkspaceStore(instance);
        var model = new FakeModel(forDelta: "Northwind call Friday", cleaned: "Northwind call Friday");  // the cleaner didn't help
        var answer = await new WorkspaceAgent(instance, identity, store, model, [], NullLogger.Instance)
            .AnswerAsync(new PendingAsk("a1", "anything Friday?", SealFormat.Now()), SealTrust.None("the workspace isn't approved on a device yet"), CancellationToken.None);
        Assert.Equal(2, model.CleanerSaw.Count);
        Assert.DoesNotContain("Northwind", answer.ForDelta);
        Assert.Null(answer.Sealed);  // not approved: nothing sealed, and Delta is told why only in fixed words
        Assert.Contains("isn't approved", answer.ForDelta);
        Assert.Empty(WorkspaceGate.Structural(answer.ForDelta));
        Assert.Equal(AuditOutcome.Held, Assert.Single(store.RecentAudit(5)).Outcome);

        // Busy only: the cleaner isn't even asked.
        instance.Update(c => c with { Settings = (Answers with { Crossing = "busy" }).ToJson() });
        var quiet = new FakeModel("Northwind call Friday", "a call Friday");
        var busy = await new WorkspaceAgent(instance, identity, store, quiet, [], NullLogger.Instance)
            .AnswerAsync(new PendingAsk("a2", "anything Friday?", SealFormat.Now()), SealTrust.None("no device is approved"), CancellationToken.None);
        Assert.Empty(quiet.CleanerSaw);
        Assert.DoesNotContain("call", busy.ForDelta);
    }

    [Fact]
    public void DeltaRefusesAnAnswerWithWhatMayNeverCross()
    {
        using var phone = new SealingTests.TestDevice("Pixel");
        var (_, _, hub) = Hub(phone);
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var pub = SealFormat.B64u(key.ExportSubjectPublicKeyInfo());
        string Sign(string kind, string id, string at, string body) =>
            SealFormat.SignWith(key, SealFormat.SpokeStatement("work", kind, id, at, body));
        var at = SealFormat.Now();
        Assert.Null(hub.Register(3, "work", pub, at, Sign("register", "work", at, pub)));
        var text = "write to dana@northwind.com";
        Assert.Contains("email", hub.Answer("work", new SpokeAnswer("x", at, text, null, Sign("answer", "x", at, $"{text}\n"))));
    }
}
