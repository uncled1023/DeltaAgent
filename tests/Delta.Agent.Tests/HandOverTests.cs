using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Delta.Agent;
using Delta.Sealing;
using Delta.Workspaces;
using Delta.Workspaces.Spoke;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Delta.Agent.Tests;

/// <summary>
/// Giving someone at home a connector (docs/architecture/household.md, "Giving someone a connector"): from the workspace of
/// whoever runs the server to that person's own, through the shared one.
/// </summary>
public sealed class HandOverTests : IDisposable
{
    private const string Password = "made-up-Thistledown";
    private const string Feed = "https://calendar.test/private-Thistledown/basic.ics";
    private readonly string _dir = Directory.CreateTempSubdirectory("delta-hand-").FullName;
    private readonly List<IDisposable> _open = [];
    private readonly Place _jordans, _house, _robins;
    private string? _refuse;

    public HandOverTests()
    {
        (_jordans, _house, _robins) = (Make("personal", "jordans"), Make("household"), Make("personal", "robins"));
        _house.Instance.Update(c => c with { Members = [new MemberLink("robin", "Robin", "http://127.0.0.1:1"), new MemberLink("sam", "Sam", "http://127.0.0.1:1")] });
    }

    public void Dispose()
    {
        _open.ForEach(o => o.Dispose());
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
    public async Task AMailboxGoesToThemAndNobodyElseReadsItAnyMore()
    {
        Mail(_jordans, "robin", "robin@example.com", ["INBOX", "Bills"]);
        Mail(_jordans, "own", "jordan@example.com", []);
        Mail(_robins, "robin", "robin@work.example", []);  // the same short name as hers there: kept apart

        var (box, stamp) = await Pack(_jordans, "mail", "robin");
        Assert.DoesNotContain("Thistledown", box.ToJsonString());
        Assert.DoesNotContain("robin@", box.ToJsonString());
        var id = await Keep(box, "robin");
        // Until Jordan's lets go it's in both, and in the shared one it's only kept: never one of its mailboxes.
        Assert.Equal(2, _jordans.Connectors.Mail.Count);
        Assert.Empty(_house.Connectors.Mail);
        Assert.True((bool)(await Done("mail", "robin", stamp))["ok"]!);
        Assert.Equal("jordan@example.com", Assert.Single(_jordans.Connectors.Mail).Address);
        Assert.False(_jordans.Secrets.Has("mail-robin"));

        // Robin sees it by its name, without what it signs in with.
        var waiting = await _house.As("robin").Ask(new JsonObject { ["op"] = "handed" });
        Assert.Equal("robin@example.com", (string?)Assert.Single(waiting["handed"]!.AsArray())!["title"]);
        Assert.DoesNotContain("Thistledown", waiting.ToJsonString() + File.ReadAllText(Path.Combine(_house.Instance.DataDirectory, "workspace.json")));

        Assert.True((bool)(await Take("robin", id))["ok"]!);
        Assert.Equal(["robin@work.example", "robin@example.com"], _robins.Connectors.Mail.Select(m => m.Address));
        var got = _robins.Connectors.Mail[1];
        Assert.Equal(["INBOX", "Bills"], got.Folders);
        Assert.Equal(Password, _robins.Secrets.Get(got.Secret));
        // Taken twice (the last answer was lost): one mailbox still.
        Assert.True((bool)(await Take("robin", id))["ok"]!);
        Assert.Equal(2, _robins.Connectors.Mail.Count);

        await _house.As("robin").Ask(new JsonObject { ["op"] = "hand-taken", ["id"] = id });
        Assert.Empty(_house.Instance.Config.Handed);
        Assert.Empty(Directory.GetFiles(_house.Instance.DataDirectory, "handed-*"));
    }

    [Fact]
    public async Task OnlyWhoeverItsForGetsItAndTheyCanAskNothingElse()
    {
        Mail(_jordans, "robin", "robin@example.com", []);
        var (box, _) = await Pack(_jordans, "mail", "robin");
        var id = await Keep(box, "robin");

        Assert.Empty((await _house.As("sam").Ask(new JsonObject { ["op"] = "handed" }))["handed"]!.AsArray());
        Assert.Contains("isn't waiting", (string?)(await Take("sam", id))["error"]);
        await _house.As("sam").Ask(new JsonObject { ["op"] = "hand-taken", ["id"] = id });
        Assert.Single(_house.Instance.Config.Handed);

        foreach (var op in new[] { "connectors", "hand-pack", "hand-keep", "hand-done", "hand-take", "ha-remove", "set-key", "home-pack", "calendars-give", "mail-save", "made-up" })
        {
            Assert.Contains("Only whoever", (string?)(await _house.As("robin").Ask(new JsonObject { ["op"] = op }))["error"]);
        }
        // Not to someone who isn't here, nor by a workspace it isn't from, nor opened by one it wasn't sealed for.
        Assert.Contains("aren't in household", (string?)(await KeepReply(box, "alex"))["error"]);
        Assert.Contains("doesn't check out", (string?)(await KeepReply(box, "robin", sign: _robins.Identity.SignPub))["error"]);
        Assert.Contains("doesn't check out", (string?)(await _robins.Ask(new JsonObject
        {
            ["op"] = "hand-take", ["from"] = "personal", ["sign"] = _jordans.Identity.SignPub, ["box"] = box.DeepClone(),
        }))["error"]);
        Assert.Empty(_robins.Connectors.Mail);
    }

    [Fact]
    public async Task OneThatDoesntWorkStaysWaitingAndCanBeTakenBack()
    {
        Mail(_jordans, "robin", "robin@example.com", []);
        var (box, stamp) = await Pack(_jordans, "mail", "robin");
        var id = await Keep(box, "robin");
        await Done("mail", "robin", stamp);
        _refuse = "The password was refused.";
        Assert.Equal(_refuse, (string?)(await Take("robin", id))["error"]);
        Assert.Empty(_robins.Connectors.Mail);
        Assert.Single(_house.Instance.Config.Handed);

        _refuse = null;
        Assert.True((bool)(await Take(null, id, _jordans))["ok"]!);  // Jordan's own device
        Assert.Equal(Password, _jordans.Secrets.Get("mail-robin"));
    }

    [Fact]
    public async Task ANewOneCanBeTheirsFromTheStart()
    {
        var reply = await _house.Ask(new JsonObject { ["op"] = "ical-save", ["name"] = "choir", ["url"] = Feed, ["for"] = "robin" });
        Assert.True((bool)reply["ok"]!, (string?)reply["error"]);
        Assert.Empty(_house.Connectors.Ical);
        Assert.False(_house.Secrets.Has("ical-choir"));
        var id = (string)Assert.Single(reply["handed"]!.AsArray())!["id"]!;
        Assert.True((bool)(await Take("robin", id))["ok"]!);
        Assert.Equal(new IcalConnector("choir"), Assert.Single(_robins.Connectors.Ical));  // Robin's own plans
        Assert.Equal(Feed, _robins.Secrets.Get("ical-choir"));

        // One that doesn't read isn't kept for anybody.
        Assert.False((bool)(await _house.Ask(new JsonObject { ["op"] = "ical-save", ["name"] = "x", ["url"] = "https://broken.test/x.ics", ["for"] = "robin" }))["ok"]!);
        Assert.Single(_house.Instance.Config.Handed);
    }

    [Fact]
    public async Task ThoseWithASignInGoWithoutBeingSignedOut()
    {
        _jordans.Secrets.Set(GoogleCalendar.ClientSecret, "client-made-up");
        _jordans.Secrets.Set(GoogleCalendar.RefreshSecret, "refresh-made-up");
        File.WriteAllText(_jordans.Instance.PathOf("monarch.json"), """{"RefreshToken":"one"}""");
        Directory.CreateDirectory(_jordans.Instance.PathOf("garmin"));
        File.WriteAllText(_jordans.Instance.PathOf("garmin/oauth1_token.json"), "{}");
        _jordans.Instance.Update(c => c with { Connectors = c.Connectors with { GoogleCalendarAccount = "robin@example.com", Monarch = true, MonarchAccounts = ["a1"], GarminAccount = "robin" } });

        foreach (var kind in new[] { "googleCalendar", "monarch", "garmin" })
        {
            var (box, stamp) = await Pack(_jordans, kind, null);
            var id = await Keep(box, "robin");
            if (kind == "monarch")
            {
                // Renewed between the two: what was packed is stale, so it isn't let go of.
                File.WriteAllText(_jordans.Instance.PathOf("monarch.json"), """{"RefreshToken":"two"}""");
                Assert.Contains("Give it again", (string?)(await Done(kind, null, stamp))["error"]);
                Assert.True(_jordans.Connectors.Monarch);
                (box, stamp) = await Pack(_jordans, kind, null);
                id = await Keep(box, "robin");
                Assert.Single(_house.Instance.Config.Handed);  // in place of the stale one
            }
            Assert.True((bool)(await Done(kind, null, stamp))["ok"]!);
            Assert.True((bool)(await Take("robin", id))["ok"]!);
            await _house.As("robin").Ask(new JsonObject { ["op"] = "hand-taken", ["id"] = id });
        }
        Assert.False(_jordans.Connectors.Any);
        Assert.False(_jordans.Secrets.Has(GoogleCalendar.RefreshSecret));
        Assert.False(File.Exists(_jordans.Instance.PathOf("monarch.json")));
        Assert.Equal(("robin@example.com", true, "robin"), (_robins.Connectors.GoogleCalendarAccount, _robins.Connectors.Monarch, _robins.Connectors.GarminAccount));
        Assert.Equal(["a1"], _robins.Connectors.MonarchAccounts);
        Assert.Equal("refresh-made-up", _robins.Secrets.Get(GoogleCalendar.RefreshSecret));
        Assert.Contains("two", File.ReadAllText(_robins.Instance.PathOf("monarch.json")));
        Assert.True(File.Exists(_robins.Instance.PathOf("garmin/oauth1_token.json")));

        // One of those each: another account's isn't put over it.
        _jordans.Secrets.Set(GoogleCalendar.ClientSecret, "c");
        _jordans.Secrets.Set(GoogleCalendar.RefreshSecret, "r");
        _jordans.Instance.Update(c => c with { Connectors = c.Connectors with { GoogleCalendarAccount = "other@example.com" } });
        var other = await Keep((await Pack(_jordans, "googleCalendar", null)).Box, "robin");
        Assert.Contains("Remove that first", (string?)(await Take("robin", other))["error"]);
        Assert.Equal("refresh-made-up", _robins.Secrets.Get(GoogleCalendar.RefreshSecret));
        // Home Assistant's token opens the whole house: it isn't one of them.
        Assert.False((bool)(await _jordans.Ask(new JsonObject { ["op"] = "hand-pack", ["kind"] = "homeAssistant", ["to"] = "household", ["agree"] = Agree(_house) }))["ok"]!);
    }

    // ---- the browser's part ------------------------------------------------------------------------------------------------

    private static string Agree(Place p) => p.Identity.AgreePub;

    private async Task<(JsonNode Box, string Stamp)> Pack(Place from, string kind, string? name)
    {
        var reply = await from.Ask(new JsonObject { ["op"] = "hand-pack", ["kind"] = kind, ["name"] = name, ["to"] = "household", ["agree"] = Agree(_house) });
        Assert.True((bool)reply["ok"]!, (string?)reply["error"]);
        return (reply["box"]!, (string)reply["stamp"]!);
    }

    private Task<JsonObject> KeepReply(JsonNode box, string person, string? sign = null) => _house.Ask(new JsonObject
    {
        ["op"] = "hand-keep", ["from"] = "personal", ["sign"] = sign ?? _jordans.Identity.SignPub, ["box"] = box.DeepClone(), ["person"] = person,
    });

    private async Task<string> Keep(JsonNode box, string person)
    {
        var reply = await KeepReply(box, person);
        Assert.True((bool)reply["ok"]!, (string?)reply["error"]);
        return (string)reply["handed"]!.AsArray().Last()!["id"]!;
    }

    private Task<JsonObject> Done(string kind, string? name, string stamp) =>
        _jordans.Ask(new JsonObject { ["op"] = "hand-done", ["kind"] = kind, ["name"] = name, ["stamp"] = stamp });

    private async Task<JsonObject> Take(string? asker, string id, Place? to = null)
    {
        to ??= _robins;
        var from = asker is null ? _house : _house.As(asker);
        var reply = await from.Ask(new JsonObject { ["op"] = "hand-out", ["id"] = id, ["to"] = "personal", ["agree"] = Agree(to) });
        return (bool)reply["ok"]!
            ? await to.Ask(new JsonObject { ["op"] = "hand-take", ["from"] = "household", ["sign"] = _house.Identity.SignPub, ["box"] = reply["box"]!.DeepClone() })
            : reply;
    }

    private static void Mail(Place p, string name, string address, List<string> folders)
    {
        var mail = new MailConnector(name, address) { Folders = folders };
        p.Secrets.Set(mail.Secret, Password);
        p.Instance.Update(c => c with { Connectors = c.Connectors with { Mail = [.. c.Connectors.Mail, mail] } });
    }

    private Place Make(string name, string? folder = null)
    {
        var instance = new WorkspaceInstance(name, Path.Combine(_dir, folder ?? name), machineScope: false);
        TestSettings.Put(instance, new WorkspaceSettings { Out = "full", Actions = "act" });
        var secrets = new WorkspaceSecrets(instance);
        var identity = WorkspaceIdentity.Load(secrets);
        _open.Add(identity);
        var defaults = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Delta:DataDirectory"] = Path.Combine(_dir, "machine") }).Build();
        WorkspaceSetup Setup(string? asker) => new(instance, secrets, () => "running", new Web(), defaults)
        {
            Identity = identity, Asker = asker,
            ListFolders = (_, _, _) => _refuse is { } why ? throw new InvalidOperationException(why) : Task.FromResult<IReadOnlyList<string>>(["INBOX"]),
        };
        return new Place(instance, secrets, identity, Setup(null), Setup);
    }

    private sealed record Place(WorkspaceInstance Instance, WorkspaceSecrets Secrets, WorkspaceIdentity Identity, WorkspaceSetup Setup, Func<string?, WorkspaceSetup> For)
    {
        public WorkspaceConnectors Connectors => Instance.Config.Connectors;

        public Place As(string member) => this with { Setup = For(member) };

        public async Task<JsonObject> Ask(JsonObject request) => (await Setup.RunAsync((JsonObject)request.DeepClone(), CancellationToken.None)).Reply;
    }

    private sealed class Web : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(request.RequestUri!.Host == "calendar.test"
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("BEGIN:VCALENDAR\r\nVERSION:2.0\r\nPRODID:x\r\nEND:VCALENDAR\r\n", Encoding.UTF8, "text/calendar") }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
    }
}
