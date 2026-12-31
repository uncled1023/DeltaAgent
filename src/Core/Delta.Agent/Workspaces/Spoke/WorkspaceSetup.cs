using System.Net.Http.Headers;
using System.Text.Json.Nodes;

namespace Delta.Workspaces.Spoke;

/// <summary>What a setup request answers (sealed for the user's devices), and whether the workspace restarts to use it.</summary>
public sealed record SetupResult(JsonObject Reply, bool Restart = false)
{
    public static SetupResult Failed(string error) => new(new JsonObject { ["ok"] = false, ["error"] = error });
}

/// <summary>
/// Setting a workspace up from the user's devices (Settings → Workspaces → Connectors on the website), instead of on its
/// machine: its model key and its connectors (Home Assistant, mail). Each request comes sealed for this workspace and signed
/// by one of the user's approved devices (<see cref="HubLink"/> checks that), so the tokens and passwords in it pass through
/// Delta unreadable; the answer goes back sealed for the user's devices. Every request is tried before it's saved (a token
/// that doesn't work isn't kept), and a change restarts the workspace so its engine uses it.
/// </summary>
/// <param name="handler">Its HTTP (tests).</param>
/// <param name="defaults">The settings its engine starts from (appsettings.json when not given; tests).</param>
public sealed class WorkspaceSetup(WorkspaceInstance instance, WorkspaceSecrets secrets, Func<string> engineState, HttpMessageHandler? handler = null,
    Microsoft.Extensions.Configuration.IConfiguration? defaults = null, Delta.Agent.ClaudeCodeSources? claudeCode = null)
{
    public async Task<SetupResult> RunAsync(JsonObject request, CancellationToken ct)
    {
        // A member's own devices: what waits for them, and nothing of how it's set up.
        if (Asker is not null && !HandOver.MembersMay((string?)request["op"]))
        {
            return SetupResult.Failed($"Only whoever {instance.Name} belongs to can set it up.");
        }
        try
        {
            return (string?)request["op"] switch
            {
                "handed" when Hand() is { } hand => hand.List(),
                "hand-pack" when Hand() is { } hand => hand.Pack(request),
                "hand-keep" when Hand() is { } hand => hand.Keep(request),
                "hand-done" when Hand() is { } hand => hand.Done(request),
                "hand-out" when Hand() is { } hand => hand.Out(request),
                "hand-take" when Hand() is { } hand => await hand.TakeAsync(request, ct),
                "hand-taken" when Hand() is { } hand => hand.Taken(request),
                "connectors" => new SetupResult(Describe()),
                "ha-probe" => await ProbeHomeAssistantAsync(request, ct),
                "ha-save" => await SaveHomeAssistantAsync(request, ct),
                "ha-remove" => RemoveHomeAssistant(),
                "home-offer" when Move() is { } move => await move.OfferAsync(ct),
                "home-pack" when Move() is { } move => move.Pack(request),
                "home-take" when Move() is { } move => await move.TakeAsync(request, ct),
                "home-done" when Move() is { } move => move.Done(request),
                "mail-save" => await SaveMailAsync(request, ct),
                "mail-remove" => RemoveMail((string?)request["name"]),
                "mail-folders" => await MailFoldersAsync((string?)request["name"], ct),
                "mail-folders-save" => await SaveMailFoldersAsync((string?)request["name"], request["folders"] as JsonArray, ct),
                "monarch-start" => await StartMonarchAsync((string?)request["redirect"], ct),
                "monarch-complete" => await CompleteMonarchAsync((string?)request["state"], (string?)request["code"], ct),
                "monarch-remove" => await RemoveMonarchAsync(ct),
                "monarch-accounts" => await MonarchAccountsAsync(ct),
                "monarch-accounts-save" => await SaveMonarchAccountsAsync(request["accounts"] as JsonArray, ct),
                "bridge-status" => new SetupResult(new JsonObject { ["ok"] = true, ["status"] = await Bridge().StatusAsync(ct) }),
                "bridge-connect" => await ConnectBridgeAsync(ct),
                "bridge-remove" => await RemoveBridgeAsync(ct),
                "bridge-pair" => await PairBridgeAsync(ct),
                "bridge-messenger" => await MessengerAsync(request["cookies"] as JsonObject, ct),
                "update-apply" => ApplyUpdate(),
                "update-mode" => UpdateMode(request),
                "update-check" => await CheckUpdateAsync(ct),
                "google-start" => StartGoogle(request),
                "google-complete" => await CompleteGoogleAsync(request, ct),
                "google-status" => await GoogleStatusAsync(ct),
                "google-remove" => await RemoveGoogleAsync(ct),
                "gcal-start" => StartGoogleCalendar(request),
                "gcal-complete" => await CompleteGoogleCalendarAsync(request, ct),
                "gcal-status" => GoogleCalendarStatus(),
                "gcal-remove" => await RemoveGoogleCalendarAsync(ct),
                "garmin-login" => await LoginGarminAsync(request, ct),
                "garmin-remove" => RemoveGarmin(),
                "calendars" => await CalendarsHereAsync(ct),
                "calendars-give" => await GiveCalendarsAsync(request, ct),
                "ical-save" => await SaveIcalAsync(request, ct),
                "ical-remove" => RemoveIcal((string?)request["name"]),
                "maps-save" => await SaveMapsAsync((string?)request["key"], ct),
                "maps-remove" => RemoveMaps(),
                "local-probe" => await LocalProbeAsync((string?)request["url"], ct),
                "local-save" => await LocalSaveAsync((string?)request["url"], (string?)request["model"], ct),
                "local-remove" => LocalRemove(),
                "desks-save" => SaveDesks(request["desks"] as JsonArray),
                "model-save" => SaveModel((string?)request["model"], (string?)request["cleaner"], request["budget"]),
                "match-key" => MatchKey((string?)request["key"]),
                "set-key" => await SetKeyAsync((string?)request["key"], ct),
                "foundry-save" => await SaveFoundryAsync(request, ct),
                var op => SetupResult.Failed($"This workspace doesn't know \"{op}\" (it may need updating)."),
            };
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or System.Net.Sockets.SocketException
            or MailKit.Security.AuthenticationException or MailKit.ServiceNotConnectedException or InvalidOperationException or FormatException)
        {
            return SetupResult.Failed(ex.Message);
        }
    }

    /// <summary>What it's connected to (no secrets: only whether each one is set).</summary>
    public JsonObject Describe()
    {
        var c = instance.Config.Connectors;
        return new JsonObject
        {
            ["ok"] = true,
            ["engine"] = engineState(),
            ["key"] = secrets.HasModel,
            ["serversKey"] = secrets.OnServersKey,
            // Its Claude through a company's Microsoft Foundry: where, and what each model is deployed as (never the key).
            ["foundry"] = instance.Config.Foundry is { } foundry ? DescribeFoundry(foundry) : null,
            ["homeAssistant"] = c.HomeAssistantUrl is { } url && secrets.Has(WorkspaceSecrets.HomeAssistant)
                ? new JsonObject
                {
                    ["url"] = url,
                    ["calendars"] = Strings(c.Calendars),
                    ["shared"] = new JsonObject(c.SharedCalendars.Select(x => KeyValuePair.Create(x.Key, (JsonNode?)Strings(x.Value)))),
                    ["birthdays"] = Strings(c.Birthdays),
                    ["todos"] = new JsonObject(c.TodoLists.Select(x => KeyValuePair.Create(x.Key, (JsonNode?)JsonValue.Create(x.Value)))),
                    ["people"] = Strings(c.People),
                    ["homeControl"] = c.HomeControl,
                    ["shoppingInbox"] = c.ShoppingInbox,
                }
                : null,
            // Whether others are in it too: then a calendar can be one person's.
            ["others"] = instance.Config.Members.Count > 0,
            ["members"] = new JsonArray([.. instance.Config.Members.Select(m => new JsonObject { ["id"] = m.Id, ["name"] = m.Name })]),
            ["handed"] = Hand()?.Waiting(),
            ["maps"] = secrets.Has(WorkspaceSecrets.GoogleMaps),
            // Its program's version and updates, where it updates itself.
            ["update"] = Updates?.Describe(),
            // Its Google account, read live through Google's MCP servers: whose (never the client or the sign-in).
            ["google"] = c.GoogleAccount is { } account && secrets.Has(GoogleWork.RefreshSecret)
                ? new JsonObject
                {
                    ["account"] = account, ["needs"] = SignInNeeds.For(instance.Name).Of("google"),
                    ["kind"] = GoogleWork.Client.From(secrets.Get(GoogleWork.ClientSecret))?.Kind ?? "desktop",
                } : null,
            // Direct personal Google Calendar (read/write + proactive time blocking).
            ["googleCalendar"] = c.GoogleCalendarAccount is { } gcalAccount && secrets.Has(Delta.Agent.GoogleCalendar.RefreshSecret)
                ? new JsonObject
                {
                    ["account"] = gcalAccount,
                    ["kind"] = GoogleWork.Client.From(secrets.Get(Delta.Agent.GoogleCalendar.ClientSecret))?.Kind ?? "web",
                } : null,
            // Garmin Connect (sleep, HRV, Body Battery, resting HR, stress, steps and workouts).
            ["garmin"] = DescribeGarmin(c),
            ["garminPython"] = Delta.Agent.GarminConnector.HasPython(WorkspaceEngine.Options(instance, secrets, defaults)),
            // Calendars read from their secret iCal address (never the address).
            ["ical"] = new JsonArray([.. c.Ical.Select(i => (JsonNode)new JsonObject { ["name"] = i.Name, ["whose"] = i.Whose })]),
            // The models it answers and cleans with (on its own key), and those it may choose.
            ["model"] = instance.Config.Model,
            ["cleanerModel"] = instance.Config.CleanerModel,
            ["budget"] = instance.Config.Budget,
            ["models"] = new JsonArray([.. Delta.Agent.ModelSelection.ClaudeModels.Select(m => (JsonNode)new JsonObject { ["model"] = m.Model, ["label"] = m.Label })]),
            ["localModel"] = instance.Config.LocalModel is { } local ? new JsonObject { ["url"] = local.Url, ["model"] = local.Model } : null,
            ["sealed"] = !instance.Settings.Open,
            ["matchKeyId"] = Delta.Agent.Picture.MatchTokens.IdIn(instance.DataDirectory),
            ["monarch"] = c.Monarch && Monarch().Connected,
            ["monarchAccounts"] = c.MonarchAccounts is { } some ? Strings(some) : null,
            ["bridge"] = c.Bridge,
            // The desks there are, and the ones it runs on its own data.
            // (Not the daily review: it reads every workspace, so it's Delta's.)
            ["desks"] = new JsonArray([.. Delta.Agent.SpecialistDefinition.Load(WorkspaceEngine.Options(instance, secrets, defaults))
                .Where(d => !Delta.Agent.Specialists.Joins(d)).Select(d => (JsonNode)new JsonObject
            {
                ["name"] = d.Name, ["title"] = d.Title, ["on"] = instance.Config.Desks.Contains(d.Name, StringComparer.OrdinalIgnoreCase),
            })]),
            ["mail"] = new JsonArray([.. c.Mail.Select(m => new JsonObject
            {
                ["name"] = m.Name, ["address"] = m.Address, ["imapHost"] = m.ImapHost, ["imapPort"] = m.ImapPort,
                ["folders"] = Strings(m.Folders.Count > 0 ? m.Folders : ["INBOX"]),
            })]),
        };
    }

    /// <summary>Its keys, to move the home to or from another workspace (<see cref="HomeMove"/>); null: it can't.</summary>
    public WorkspaceIdentity? Identity { get; init; }

    /// <summary>The member whose devices ask, on a shared workspace's link to their Delta; null: whoever's workspace it is.</summary>
    public string? Asker { get; init; }

    private HandOver? Hand() => Identity is null ? null : new HandOver(instance, secrets, Identity, () => WorkspaceEngine.Options(instance, secrets, defaults), Asker,
        async (mail, password, ct) => await ListFolders(mail, password, ct),
        async (address, ct) =>
        {
            using var http = handler is null ? null : new HttpClient(handler, disposeHandler: false);
            await Delta.Agent.IcalFeeds.GetAsync(address, ct, http, fresh: true);
        });

    /// <summary>Whose a new mailbox or calendar is from the start, when it's a member's own.</summary>
    private static string? For(JsonObject request) => (string?)request["for"] is { Length: > 0 } person ? person : null;

    private SetupResult Described(SetupResult result) => (bool?)result.Reply["ok"] == true ? new SetupResult(Describe()) : result;

    private HomeMove? Move() => Identity is null ? null : new HomeMove(instance, secrets, Identity, () => WorkspaceEngine.Options(instance, secrets, defaults),
        EntitiesAsync, async (address, ct) =>
        {
            using var http = handler is null ? null : new HttpClient(handler, disposeHandler: false);
            await Delta.Agent.IcalFeeds.GetAsync(address, ct, http, fresh: true);
        });

    // ---- Home Assistant ------------------------------------------------------------------------------------------------

    /// <summary>
    /// What it can reach there that the workspace may use, and what's chosen now: its calendars (each yours, someone else's
    /// by whose, or birthdays) and its to-do lists (each by the name the model uses).
    /// </summary>
    private async Task<SetupResult> ProbeHomeAssistantAsync(JsonObject request, CancellationToken ct)
    {
        var (url, token) = HomeAssistantFrom(request);
        var entities = await EntitiesAsync(url, token, ct);
        var c = instance.Config.Connectors;
        var same = c.HomeAssistantUrl == url;
        string? Whose(string id) => same ? c.SharedCalendars.FirstOrDefault(x => x.Value.Contains(id)).Key : null;
        string? Role(string id) => !same ? null : c.Calendars.Contains(id) ? "mine" : Whose(id) is not null ? "shared" : c.Birthdays.Contains(id) ? "birthdays" : null;
        string? ListName(string id) => same ? c.TodoLists.FirstOrDefault(x => x.Value == id).Key : null;
        return new SetupResult(new JsonObject
        {
            ["ok"] = true,
            ["url"] = url,
            ["calendars"] = new JsonArray([.. entities.Where(x => x.Id.StartsWith("calendar.", StringComparison.Ordinal))
                .Select(x => new JsonObject { ["id"] = x.Id, ["name"] = x.Name, ["role"] = Role(x.Id), ["whose"] = Whose(x.Id) })]),
            ["todos"] = new JsonArray([.. entities.Where(x => x.Id.StartsWith("todo.", StringComparison.Ordinal))
                .Select(x => new JsonObject { ["id"] = x.Id, ["name"] = x.Name, ["list"] = ListName(x.Id), ["shopping"] = same && c.ShoppingInbox == x.Id })]),
            ["people"] = new JsonArray([.. entities.Where(x => x.Id.StartsWith("person.", StringComparison.Ordinal))
                .Select(x => new JsonObject { ["id"] = x.Id, ["name"] = x.Name, ["followed"] = same && c.People.Contains(x.Id) })]),
            ["homeControl"] = same && c.HomeControl,
        });
    }

    /// <summary>
    /// Keeps the token and what was chosen: <c>calendars</c> (the user's own), <c>shared</c> ({ whose: [calendars] }),
    /// <c>birthdays</c>, <c>todos</c> ({ name: list }), <c>people</c> (whose coming and going it follows) and
    /// <c>homeControl</c> (whether it runs the house) and <c>shoppingInbox</c> (a to-do list whose items move onto its
    /// shopping list). Each must be one the token can see.
    /// </summary>
    private async Task<SetupResult> SaveHomeAssistantAsync(JsonObject request, CancellationToken ct)
    {
        var (url, token) = HomeAssistantFrom(request);
        static List<string> Ids(JsonNode? node) => (node as JsonArray ?? []).Select(n => (string?)n).OfType<string>().Distinct().ToList();
        var mine = Ids(request["calendars"]);
        var shared = (request["shared"] as JsonObject ?? [])
            .Select(x => (Whose: x.Key.Trim(), Ids: Ids(x.Value)))
            .Where(x => x.Whose.Length > 0 && x.Ids.Count > 0)
            .ToDictionary(x => x.Whose, x => x.Ids);
        var birthdays = Ids(request["birthdays"]);
        var people = Ids(request["people"]);
        var homeControl = (bool?)request["homeControl"] == true;
        var todos = new Dictionary<string, string>();
        foreach (var (name, node) in request["todos"] as JsonObject ?? [])
        {
            var list = name.Trim().ToLowerInvariant();
            if ((string?)node is not { } id)
            {
                continue;
            }
            if (!WorkspaceHub.NamePattern().IsMatch(list))
            {
                return SetupResult.Failed($"A to-do list's name, like errands: lowercase letters, digits and dashes (not \"{name}\").");
            }
            todos[list] = id;
        }
        var shopping = ((string?)request["shoppingInbox"])?.Trim() is { Length: > 0 } inbox ? inbox : null;
        if (shopping is not null && !shopping.StartsWith("todo.", StringComparison.Ordinal))
        {
            return SetupResult.Failed("The shopping list is fed from a to-do list (todo.…).");
        }
        if (shopping is not null && todos.ContainsValue(shopping))
        {
            return SetupResult.Failed($"{shopping} feeds the shopping list, so it's emptied as it's read: it can't be a to-do list too.");
        }
        if (mine.Count + shared.Count + birthdays.Count + todos.Count + people.Count == 0 && !homeControl && shopping is null)
        {
            return SetupResult.Failed("Choose something for it to read there (or remove Home Assistant).");
        }
        var found = (await EntitiesAsync(url, token, ct)).Select(x => x.Id).ToHashSet();
        var wanted = mine.Concat(shared.Values.SelectMany(x => x)).Concat(birthdays).Concat(todos.Values).Concat(people)
            .Concat(shopping is null ? [] : [shopping]).ToList();
        if (wanted.FirstOrDefault(w => !found.Contains(w)) is { } missing)
        {
            return SetupResult.Failed($"That token can't see {missing}.");
        }
        if (wanted.Where(w => w.StartsWith("calendar.", StringComparison.Ordinal)).GroupBy(w => w).FirstOrDefault(g => g.Count() > 1) is { } twice)
        {
            return SetupResult.Failed($"{twice.Key} is chosen twice: a calendar is yours, someone else's or birthdays.");
        }
        secrets.Set(WorkspaceSecrets.HomeAssistant, token);
        instance.Update(c => c with
        {
            Connectors = c.Connectors with
            {
                HomeAssistantUrl = url, Calendars = mine, SharedCalendars = shared, Birthdays = birthdays, TodoLists = todos, People = people,
                HomeControl = homeControl, ShoppingInbox = shopping,
            },
        });
        return new SetupResult(Describe(), Restart: true);
    }

    private SetupResult RemoveHomeAssistant()
    {
        secrets.Delete(WorkspaceSecrets.HomeAssistant);
        instance.Update(c => c with { Connectors = c.Connectors with { HomeAssistantUrl = null, Calendars = [], SharedCalendars = [], Birthdays = [], TodoLists = [], People = [], HomeControl = false, ShoppingInbox = null } });
        return new SetupResult(Describe(), Restart: true);
    }

    /// <summary>The address and token asked for; without a token, the one it has (choosing other calendars on the same server).</summary>
    private (string Url, string Token) HomeAssistantFrom(JsonObject request)
    {
        var url = ((string?)request["url"] ?? "").Trim().TrimEnd('/');
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
        {
            throw new FormatException("Home Assistant's address, like http://192.168.1.10:8123.");
        }
        var token = ((string?)request["token"])?.Trim() is { Length: > 0 } given ? given
            : instance.Config.Connectors.HomeAssistantUrl == url && secrets.Get(WorkspaceSecrets.HomeAssistant) is { } saved ? saved
            : throw new InvalidOperationException("A long-lived access token from Home Assistant (your profile → Security).");
        return (url, token);
    }

    public async Task<IReadOnlyList<(string Id, string Name)>> CalendarsAsync(string url, string token, CancellationToken ct) =>
        [.. (await EntitiesAsync(url, token, ct)).Where(x => x.Id.StartsWith("calendar.", StringComparison.Ordinal))];

    /// <summary>The calendars, to-do lists and people the token can see there, by name.</summary>
    public async Task<IReadOnlyList<(string Id, string Name)>> EntitiesAsync(string url, string token, CancellationToken ct)
    {
        using var http = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        http.BaseAddress = new Uri(url + "/");
        http.Timeout = TimeSpan.FromSeconds(20);
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await http.GetAsync("api/states", ct);
        if (response.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
        {
            throw new InvalidOperationException("Home Assistant didn't accept that token.");
        }
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Home Assistant answered {(int)response.StatusCode}.");
        }
        var states = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct)) as JsonArray ?? [];
        return [.. states.OfType<JsonObject>()
            .Select(s => ((string?)s["entity_id"] ?? "", (string?)s["attributes"]?["friendly_name"]))
            .Where(s => s.Item1.StartsWith("calendar.", StringComparison.Ordinal) || s.Item1.StartsWith("todo.", StringComparison.Ordinal)
                || s.Item1.StartsWith("person.", StringComparison.Ordinal))
            .Select(s => (s.Item1, s.Item2 ?? s.Item1))
            .OrderBy(s => s.Item2, StringComparer.OrdinalIgnoreCase)];
    }

    // ---- mail ----------------------------------------------------------------------------------------------------------

    private async Task<SetupResult> SaveMailAsync(JsonObject request, CancellationToken ct)
    {
        var address = ((string?)request["address"] ?? "").Trim().ToLowerInvariant();
        if (!address.Contains('@'))
        {
            return SetupResult.Failed("The mailbox's address.");
        }
        var existing = instance.Config.Connectors.Mail.FirstOrDefault(m => m.Address.Equals(address, StringComparison.OrdinalIgnoreCase));
        var name = ((string?)request["name"])?.Trim().ToLowerInvariant() is { Length: > 0 } n ? n : existing?.Name ?? instance.Name;
        if (!WorkspaceHub.NamePattern().IsMatch(name))
        {
            return SetupResult.Failed("A short name for it: lowercase letters, digits and dashes.");
        }
        var host = ((string?)request["imapHost"])?.Trim() is { Length: > 0 } h ? h : "imap.gmail.com";
        var port = (int?)request["imapPort"] ?? 993;
        var password = ((string?)request["password"])?.Replace(" ", "") is { Length: > 0 } p ? p
            : existing is not null && secrets.Get(existing.Secret) is { } saved ? saved
            : throw new InvalidOperationException("Its app password (for Gmail: Google account → Security → App passwords).");
        await TryMailAsync(host, port, address, password, ct);
        if (For(request) is { } person && Hand() is { } hand)
        {
            return Described(hand.KeepMail(person, new MailConnector(name, address, host, port), password));
        }
        var connector = new MailConnector(name, address, host, port) { Folders = existing?.Folders ?? [] };
        if (existing is not null && existing.Name != name)
        {
            secrets.Delete(existing.Secret);
        }
        secrets.Set(connector.Secret, password);
        instance.Update(c => c with
        {
            Connectors = c.Connectors with { Mail = [.. c.Connectors.Mail.Where(m => m.Name != name && m.Address != address), connector] },
        });
        return new SetupResult(Describe(), Restart: true);
    }

    public static async Task TryMailAsync(string host, int port, string address, string password, CancellationToken ct)
    {
        using var client = new MailKit.Net.Imap.ImapClient();
        await client.ConnectAsync(host, port, MailKit.Security.SecureSocketOptions.SslOnConnect, ct);
        await client.AuthenticateAsync(address, password, ct);
        await client.DisconnectAsync(true, ct);
    }

    /// <summary>
    /// The folders a mailbox has that it may read (not Sent, Drafts, Trash, Spam or All Mail), and which it reads now. Its
    /// own messages only: a message in two of them is read once.
    /// </summary>
    private async Task<SetupResult> MailFoldersAsync(string? name, CancellationToken ct)
    {
        if (instance.Config.Connectors.Mail.FirstOrDefault(m => m.Name == name) is not { } mail || secrets.Get(mail.Secret) is not { } password)
        {
            return SetupResult.Failed("It has no such mailbox.");
        }
        var chosen = mail.Mailboxes().Select(f => f.Folder).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var folders = await ListFolders(mail, password, ct);
        return new SetupResult(new JsonObject
        {
            ["ok"] = true,
            ["name"] = mail.Name,
            ["folders"] = new JsonArray([.. folders.Select(f => new JsonObject { ["name"] = f, ["chosen"] = chosen.Contains(f) })]),
        });
    }

    private async Task<SetupResult> SaveMailFoldersAsync(string? name, JsonArray? folders, CancellationToken ct)
    {
        if (instance.Config.Connectors.Mail.FirstOrDefault(m => m.Name == name) is not { } mail || secrets.Get(mail.Secret) is not { } password)
        {
            return SetupResult.Failed("It has no such mailbox.");
        }
        var wanted = (folders ?? []).Select(f => (string?)f).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (wanted.Count == 0)
        {
            return SetupResult.Failed("Choose at least one folder (or remove the mailbox).");
        }
        var there = await ListFolders(mail, password, ct);
        if (wanted.FirstOrDefault(w => !there.Contains(w, StringComparer.OrdinalIgnoreCase)) is { } missing)
        {
            return SetupResult.Failed($"It has no folder \"{missing}\" it can read.");
        }
        // The Inbox first when it's chosen: that entry keeps the mailbox's name and reads Sent.
        wanted = [.. wanted.OrderBy(w => w.Equals("INBOX", StringComparison.OrdinalIgnoreCase) ? 0 : 1)];
        var saved = mail with { Folders = wanted.SequenceEqual(["INBOX"], StringComparer.OrdinalIgnoreCase) ? [] : wanted };
        instance.Update(c => c with { Connectors = c.Connectors with { Mail = [.. c.Connectors.Mail.Select(m => m.Name == mail.Name ? saved : m)] } });
        return new SetupResult(Describe(), Restart: true);
    }

    /// <summary>The folders a mailbox can read (tests replace it: there's no IMAP server in them).</summary>
    public Func<MailConnector, string, CancellationToken, Task<IReadOnlyList<string>>> ListFolders { get; init; } = ListFoldersAsync;

    private static async Task<IReadOnlyList<string>> ListFoldersAsync(MailConnector mail, string password, CancellationToken ct)
    {
        using var client = new MailKit.Net.Imap.ImapClient();
        await client.ConnectAsync(mail.ImapHost, mail.ImapPort, MailKit.Security.SecureSocketOptions.SslOnConnect, ct);
        await client.AuthenticateAsync(mail.Address, password, ct);
        const MailKit.FolderAttributes skip = MailKit.FolderAttributes.All | MailKit.FolderAttributes.Drafts | MailKit.FolderAttributes.Junk
            | MailKit.FolderAttributes.Sent | MailKit.FolderAttributes.Trash | MailKit.FolderAttributes.Flagged | MailKit.FolderAttributes.NoSelect
            | MailKit.FolderAttributes.NonExistent;
        var folders = await client.GetFoldersAsync(client.PersonalNamespaces[0], subscribedOnly: false, cancellationToken: ct);
        var names = folders.Where(f => (f.Attributes & skip) == 0).Select(f => f.FullName).ToList();
        await client.DisconnectAsync(true, ct);
        return [.. names.OrderBy(n => n.Equals("INBOX", StringComparison.OrdinalIgnoreCase) ? 0 : 1).ThenBy(n => n, StringComparer.OrdinalIgnoreCase)];
    }

    private SetupResult RemoveMail(string? name)
    {
        if (instance.Config.Connectors.Mail.FirstOrDefault(m => m.Name == name) is not { } mail)
        {
            return SetupResult.Failed("It has no such mailbox.");
        }
        secrets.Delete(mail.Secret);
        instance.Update(c => c with { Connectors = c.Connectors with { Mail = [.. c.Connectors.Mail.Where(m => m.Name != name)] } });
        return new SetupResult(Describe(), Restart: true);
    }

    // ---- Monarch ---------------------------------------------------------------------------------------------------------
    // Monarch's sign-in (docs/orchestrator.md, "Connectors"): this workspace registers with Monarch and holds the PKCE
    // verifier; the device opens Monarch's page, and Monarch sends the browser back to Delta with a code. Delta keeps the
    // code for the device (it can't use it: only the verifier here can), and the device brings it here sealed.

    private Delta.Agent.Monarch? _monarch;

    private Delta.Agent.Monarch Monarch() => _monarch ??= new Delta.Agent.Monarch(WorkspaceEngine.Options(instance, secrets, defaults), new SetupHttp(handler),
        Microsoft.Extensions.Logging.Abstractions.NullLogger<Delta.Agent.Monarch>.Instance);

    private async Task<SetupResult> StartMonarchAsync(string? redirect, CancellationToken ct)
    {
        if (!Uri.TryCreate(redirect, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || uri.AbsolutePath != "/api/monarch/callback")
        {
            return SetupResult.Failed("Monarch's return address: Delta's /api/monarch/callback.");
        }
        try
        {
            var url = await Monarch().StartAsync(uri.ToString(), ct);
            var state = System.Web.HttpUtility.ParseQueryString(new Uri(url).Query)["state"];
            return new SetupResult(new JsonObject { ["ok"] = true, ["url"] = url, ["state"] = state });
        }
        catch (Delta.Agent.Monarch.RedirectNotApprovedException ex)
        {
            return SetupResult.Failed(ex.Message);
        }
    }

    private async Task<SetupResult> CompleteMonarchAsync(string? state, string? code, CancellationToken ct)
    {
        if (state is not { Length: > 0 } || code is not { Length: > 0 })
        {
            return SetupResult.Failed("Monarch didn't send a code back.");
        }
        if (!await Monarch().CompleteAsync(state, code, ct))
        {
            return SetupResult.Failed("That sign-in is too old (or this workspace restarted since). Connect again.");
        }
        instance.Update(c => c with { Connectors = c.Connectors with { Monarch = true } });
        return new SetupResult(Describe(), Restart: true);
    }

    /// <summary>Monarch's accounts, and which it reads (all, unless only some were chosen).</summary>
    private async Task<SetupResult> MonarchAccountsAsync(CancellationToken ct)
    {
        if (!instance.Config.Connectors.Monarch || !Monarch().Connected)
        {
            return SetupResult.Failed("Connect Monarch first.");
        }
        var chosen = instance.Config.Connectors.MonarchAccounts;
        var accounts = Delta.Agent.MonarchData.ParseAccounts(await Monarch().CallAsync("GetAccounts", new JsonObject { ["intent"] = "cash_flow_planning" }, ct));
        return new SetupResult(new JsonObject
        {
            ["ok"] = true,
            ["all"] = chosen is null,
            ["accounts"] = new JsonArray([.. accounts.Select(a => new JsonObject
            {
                ["id"] = a.Id, ["name"] = a.Name, ["institution"] = a.Institution, ["type"] = a.Type, ["chosen"] = chosen?.Contains(a.Id) ?? true,
            })]),
        });
    }

    /// <summary><c>accounts</c>: the ids it reads; null (or every one): all, the budget included.</summary>
    private async Task<SetupResult> SaveMonarchAccountsAsync(JsonArray? ids, CancellationToken ct)
    {
        if (!instance.Config.Connectors.Monarch || !Monarch().Connected)
        {
            return SetupResult.Failed("Connect Monarch first.");
        }
        List<string>? chosen = null;
        if (ids is not null)
        {
            var wanted = ids.Select(i => (string?)i).OfType<string>().Distinct().ToList();
            var there = Delta.Agent.MonarchData.ParseAccounts(await Monarch().CallAsync("GetAccounts", new JsonObject { ["intent"] = "cash_flow_planning" }, ct))
                .Select(a => a.Id).ToHashSet();
            if (wanted.Count == 0)
            {
                return SetupResult.Failed("Choose at least one account (or remove Monarch).");
            }
            if (wanted.FirstOrDefault(w => !there.Contains(w)) is { } missing)
            {
                return SetupResult.Failed($"Monarch has no account {missing}.");
            }
            chosen = there.All(wanted.Contains) ? null : wanted;
        }
        instance.Update(c => c with { Connectors = c.Connectors with { MonarchAccounts = chosen } });
        return new SetupResult(Describe(), Restart: true);
    }

    private async Task<SetupResult> RemoveMonarchAsync(CancellationToken ct)
    {
        await Monarch().DisconnectAsync(ct);
        instance.Update(c => c with { Connectors = c.Connectors with { Monarch = false, MonarchAccounts = null } });
        return new SetupResult(Describe(), Restart: true);
    }

    /// <summary>Monarch's HTTP client for setup: the handler given (tests), and a User-Agent (Monarch's firewall wants one).</summary>
    private sealed class SetupHttp(HttpMessageHandler? handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name)
        {
            var http = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
            http.Timeout = TimeSpan.FromSeconds(90);
            http.DefaultRequestHeaders.UserAgent.ParseAdd("Delta/1.0 (personal assistant)");
            return http;
        }
    }

    // ---- the message bridge --------------------------------------------------------------------------------------------
    // The bridge on this machine (Google Messages, Messenger). Claimed, its messages wait there for this workspace, which
    // fetches them itself; removed, they go to Delta again. Pairing and Messenger's login cookies come sealed from a device.

    private BridgeLink? _bridge;

    private BridgeLink Bridge() => _bridge ??= new BridgeLink(WorkspaceEngine.Options(instance, secrets, defaults), handler);

    private async Task<SetupResult> ConnectBridgeAsync(CancellationToken ct)
    {
        await Bridge().ClaimAsync(ct);
        instance.Update(c => c with { Connectors = c.Connectors with { Bridge = true } });
        var reply = Describe();
        reply["status"] = await Bridge().StatusAsync(ct);
        return new SetupResult(reply, Restart: true);
    }

    private async Task<SetupResult> RemoveBridgeAsync(CancellationToken ct)
    {
        await Bridge().ReleaseAsync(ct);
        instance.Update(c => c with { Connectors = c.Connectors with { Bridge = false } });
        return new SetupResult(Describe(), Restart: true);
    }

    private async Task<SetupResult> PairBridgeAsync(CancellationToken ct)
    {
        if (!instance.Config.Connectors.Bridge)
        {
            return SetupResult.Failed("Connect the message bridge to this workspace first.");
        }
        await Bridge().PairGoogleMessagesAsync(ct);
        return new SetupResult(new JsonObject { ["ok"] = true, ["status"] = await Bridge().StatusAsync(ct) });
    }

    private async Task<SetupResult> MessengerAsync(JsonObject? cookies, CancellationToken ct)
    {
        if (!instance.Config.Connectors.Bridge)
        {
            return SetupResult.Failed("Connect the message bridge to this workspace first.");
        }
        if (cookies is not { Count: > 0 })
        {
            return SetupResult.Failed("Messenger's login didn't give any cookies.");
        }
        var said = await Bridge().MessengerCookiesAsync(cookies, ct);
        return new SetupResult(new JsonObject { ["ok"] = true, ["account"] = (string?)said["account"], ["status"] = await Bridge().StatusAsync(ct) });
    }

    // ---- updates (the workspace for another computer) ------------------------------------------------------------------

    /// <summary>Its updates from Delta, where it updates itself (null: on Delta's server, updated with Delta).</summary>
    public WorkspaceUpdates? Updates { get; init; }

    private const string NotHere = "This workspace is updated with Delta (Settings → Overview → Delta Host → Update them).";

    /// <summary>A device said go: the new version goes in now (this workspace starts again with it).</summary>
    private SetupResult ApplyUpdate()
    {
        if (Updates is null)
        {
            return SetupResult.Failed(NotHere);
        }
        if (Updates.Ready is not { } ready)
        {
            return SetupResult.Failed("There's no new version waiting.");
        }
        // After the answer is on its way: putting it in place stops this process.
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(3));
            Updates.Apply();
        });
        return new SetupResult(new JsonObject { ["ok"] = true, ["updating"] = ready.Manifest.Version });
    }

    private SetupResult UpdateMode(JsonObject request)
    {
        if (Updates is null)
        {
            return SetupResult.Failed(NotHere);
        }
        Updates.SetMode((string?)request["mode"] ?? "ask");
        return new SetupResult(Describe());
    }

    private async Task<SetupResult> CheckUpdateAsync(CancellationToken ct)
    {
        if (Updates is null)
        {
            return SetupResult.Failed(NotHere);
        }
        await Updates.CheckAsync(ct);
        return new SetupResult(Describe());
    }

    // ---- Google, through its MCP servers ---------------------------------------------------------------------------------

    /// <summary>How the sign-in page is opened on this machine (tests: not at all). False when it couldn't be.</summary>
    public Func<string, bool> OpenBrowser { get; init; } = url =>
    {
        if (!Environment.UserInteractive || !OperatingSystem.IsWindows())
        {
            return false;  // a service has no desktop to open it on
        }
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
            return true;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return false;
        }
    };

    /// <summary>Where the sign-in comes back to (tests: a fixed port).</summary>
    public Func<int>? GooglePort { get; init; }

    /// <summary>
    /// Starts signing in with the user's own OAuth client (a Desktop client from Google's "personal mode" onboarding): kept
    /// as a secret, then Google's sign-in opens in this machine's browser. The device asks how it went (google-status).
    /// </summary>
    private SetupResult StartGoogle(JsonObject request)
    {
        var id = ((string?)request["clientId"])?.Trim() ?? "";
        var given = ((string?)request["clientSecret"])?.Trim() ?? "";
        var kept = GoogleWork.Client.From(secrets.Get(GoogleWork.ClientSecret));
        var kind = (string?)request["kind"] is { } k ? (k == "web" ? "web" : "desktop") : kept?.Kind ?? "desktop";
        var client = id.Length == 0 && given.Length == 0 && kept is not null ? kept with { Kind = kind }
            : new GoogleWork.Client(id, given.Length > 0 ? given : kept?.Id == id ? kept.Secret : "", kind);
        if (GoogleWork.Client.Problem(client.Id, client.Secret) is { } problem)
        {
            return SetupResult.Failed(problem);
        }
        if (client.Web)
        {
            // Back to Delta, for the device that started it: the device opens the page, and brings back the code (google-complete).
            var redirect = (string?)request["redirect"];
            if (GoogleWork.RedirectProblem(redirect) is { } wrong)
            {
                return SetupResult.Failed(wrong);
            }
            secrets.Set(GoogleWork.ClientSecret, client.ToJson());
            var (address, state) = GoogleWebSignIn.Start(instance.Name, client, redirect!);
            return new SetupResult(new JsonObject { ["ok"] = true, ["web"] = true, ["url"] = address, ["state"] = state });
        }
        secrets.Set(GoogleWork.ClientSecret, client.ToJson());
        var signIn = GoogleSignIn.Start(instance.Name, client, (refresh, account) =>
        {
            secrets.Set(GoogleWork.RefreshSecret, refresh);
            instance.Update(c => c with { Connectors = c.Connectors with { GoogleAccount = account ?? "Google" } });
            return SignInNeeds.For(instance.Name).FineAsync("google");
        }, handler, GooglePort);
        var opened = OpenBrowser(signIn.Url);
        return new SetupResult(new JsonObject { ["ok"] = true, ["url"] = signIn.Url, ["opened"] = opened, ["machine"] = Environment.MachineName });
    }

    /// <summary>A Web client's sign-in, finished with the code Google sent back to Delta (brought by the device, sealed).</summary>
    private async Task<SetupResult> CompleteGoogleAsync(JsonObject request, CancellationToken ct)
    {
        if (GoogleWork.Client.From(secrets.Get(GoogleWork.ClientSecret)) is not { Web: true } client)
        {
            return SetupResult.Failed("Start the sign-in again.");
        }
        if ((string?)request["state"] is not { Length: > 0 } state || (string?)request["code"] is not { Length: > 0 } code)
        {
            return SetupResult.Failed("Google didn't send a code back.");
        }
        try
        {
            var (refresh, account) = await GoogleWebSignIn.CompleteAsync(instance.Name, client, state, code, handler);
            secrets.Set(GoogleWork.RefreshSecret, refresh);
            instance.Update(c => c with { Connectors = c.Connectors with { GoogleAccount = account ?? "Google" } });
            await SignInNeeds.For(instance.Name).FineAsync("google");
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return SetupResult.Failed(ex.Message);
        }
        var reply = Describe();
        reply["state"] = "connected";
        reply["servers"] = await GoogleServersAsync(ct);
        return new SetupResult(reply, Restart: true);
    }

    /// <summary>
    /// How the sign-in went. Once it's done, each of Google's servers is tried (listing its tools), so what the organization
    /// allows shows at once; the first time it's told, the workspace restarts to use it.
    /// </summary>
    private async Task<SetupResult> GoogleStatusAsync(CancellationToken ct)
    {
        var signIn = GoogleSignIn.Of(instance.Name);
        var signedIn = instance.Config.Connectors.GoogleAccount is not null && secrets.Has(GoogleWork.RefreshSecret);
        if (signIn?.State == "waiting" || signIn is null && !signedIn)
        {
            return new SetupResult(new JsonObject { ["ok"] = true, ["state"] = signIn is null ? "none" : "waiting" });
        }
        if (signIn?.State == "failed")
        {
            return new SetupResult(new JsonObject { ["ok"] = true, ["state"] = "failed", ["error"] = signIn!.Error });
        }
        var reply = Describe();
        reply["state"] = "connected";
        reply["servers"] = await GoogleServersAsync(ct);
        var first = signIn is { Told: false };  // signed in just now (not a check later)
        if (signIn is not null)
        {
            signIn.Told = true;
        }
        return new SetupResult(reply, Restart: first);
    }

    /// <summary>Each of Google's servers, tried: how many read-only tools it offers, or what it said.</summary>
    private async Task<JsonArray> GoogleServersAsync(CancellationToken ct)
    {
        var tokens = new GoogleTokens(() => GoogleWork.Client.From(secrets.Get(GoogleWork.ClientSecret)), () => secrets.Get(GoogleWork.RefreshSecret), handler);
        var servers = new JsonArray();
        foreach (var (product, title, url) in GoogleWork.Servers)
        {
            try
            {
                var tools = await new McpHttpClient(url, tokens.GetAsync, handler).ListToolsAsync(ct);
                servers.Add(new JsonObject
                {
                    ["name"] = title,
                    ["reads"] = tools.Count(t => t["annotations"]?["readOnlyHint"]?.GetValue<bool>() == true),
                });
            }
            catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or System.Text.Json.JsonException)
            {
                servers.Add(new JsonObject { ["name"] = title, ["error"] = ex.Message });
            }
        }
        return servers;
    }

    /// <summary>Signs out: the sign-in is revoked at Google (so nothing of it lasts) and forgotten here, with the client.</summary>
    private async Task<SetupResult> RemoveGoogleAsync(CancellationToken ct)
    {
        if (secrets.Get(GoogleWork.RefreshSecret) is { } refresh)
        {
            try
            {
                using var http = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
                http.Timeout = TimeSpan.FromSeconds(20);
                using var _ = await http.PostAsync(GoogleWork.RevokeUrl, new FormUrlEncodedContent(new Dictionary<string, string> { ["token"] = refresh }), ct);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                // Forgotten here all the same; it can be removed at myaccount.google.com too.
            }
        }
        secrets.Delete(GoogleWork.RefreshSecret);
        secrets.Delete(GoogleWork.ClientSecret);
        instance.Update(c => c with { Connectors = c.Connectors with { GoogleAccount = null } });
        await SignInNeeds.For(instance.Name).FineAsync("google");
        return new SetupResult(Describe(), Restart: true);
    }

    // ---- Personal Google Calendar (direct OAuth read/write + managed time blocking) --------------------------------------

    private string GoogleCalendarPendingKey => $"{instance.Name}:gcal";

    private SetupResult StartGoogleCalendar(JsonObject request)
    {
        var id = ((string?)request["clientId"])?.Trim() ?? "";
        var given = ((string?)request["clientSecret"])?.Trim() ?? "";
        var kept = GoogleWork.Client.From(secrets.Get(Delta.Agent.GoogleCalendar.ClientSecret));
        var kind = (string?)request["kind"] is { } k ? (k == "web" ? "web" : "desktop") : kept?.Kind ?? "web";
        var client = id.Length == 0 && given.Length == 0 && kept is not null ? kept with { Kind = kind }
            : new GoogleWork.Client(id, given.Length > 0 ? given : kept?.Id == id ? kept.Secret : "", kind);
        if (GoogleWork.Client.Problem(client.Id, client.Secret) is { } problem)
        {
            return SetupResult.Failed(problem);
        }
        if (client.Web)
        {
            var redirect = (string?)request["redirect"];
            if (GoogleWork.RedirectProblem(redirect) is { } wrong)
            {
                return SetupResult.Failed(wrong);
            }
            secrets.Set(Delta.Agent.GoogleCalendar.ClientSecret, client.ToJson());
            var (address, state) = GoogleWebSignIn.Start(GoogleCalendarPendingKey, client, redirect!, Delta.Agent.GoogleCalendar.Scopes);
            return new SetupResult(new JsonObject { ["ok"] = true, ["web"] = true, ["url"] = address, ["state"] = state });
        }
        secrets.Set(Delta.Agent.GoogleCalendar.ClientSecret, client.ToJson());
        var signIn = GoogleSignIn.Start(GoogleCalendarPendingKey, client, (refresh, account) =>
        {
            secrets.Set(Delta.Agent.GoogleCalendar.RefreshSecret, refresh);
            instance.Update(c => c with { Connectors = c.Connectors with { GoogleCalendarAccount = account ?? "Google Calendar" } });
            return Task.CompletedTask;
        }, handler, GooglePort, Delta.Agent.GoogleCalendar.Scopes);
        var opened = OpenBrowser(signIn.Url);
        return new SetupResult(new JsonObject { ["ok"] = true, ["url"] = signIn.Url, ["opened"] = opened, ["machine"] = Environment.MachineName });
    }

    private async Task<SetupResult> CompleteGoogleCalendarAsync(JsonObject request, CancellationToken ct)
    {
        if (GoogleWork.Client.From(secrets.Get(Delta.Agent.GoogleCalendar.ClientSecret)) is not { Web: true } client)
        {
            return SetupResult.Failed("Start the Google Calendar sign-in again.");
        }
        if ((string?)request["state"] is not { Length: > 0 } state || (string?)request["code"] is not { Length: > 0 } code)
        {
            return SetupResult.Failed("Google didn't send a code back.");
        }
        try
        {
            var (refresh, account) = await GoogleWebSignIn.CompleteAsync(GoogleCalendarPendingKey, client, state, code, handler);
            secrets.Set(Delta.Agent.GoogleCalendar.RefreshSecret, refresh);
            instance.Update(c => c with { Connectors = c.Connectors with { GoogleCalendarAccount = account ?? "Google Calendar" } });
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return SetupResult.Failed(ex.Message);
        }
        var reply = Describe();
        reply["state"] = "connected";
        return new SetupResult(reply, Restart: true);
    }

    private SetupResult GoogleCalendarStatus()
    {
        var signIn = GoogleSignIn.Of(GoogleCalendarPendingKey);
        var signedIn = instance.Config.Connectors.GoogleCalendarAccount is not null && secrets.Has(Delta.Agent.GoogleCalendar.RefreshSecret);
        if (signIn?.State == "waiting" || signIn is null && !signedIn)
        {
            return new SetupResult(new JsonObject { ["ok"] = true, ["state"] = signIn is null ? "none" : "waiting" });
        }
        if (signIn?.State == "failed")
        {
            return new SetupResult(new JsonObject { ["ok"] = true, ["state"] = "failed", ["error"] = signIn.Error });
        }
        var reply = Describe();
        reply["state"] = "connected";
        var first = signIn is { Told: false };
        if (signIn is not null)
        {
            signIn.Told = true;
        }
        return new SetupResult(reply, Restart: first);
    }

    private async Task<SetupResult> RemoveGoogleCalendarAsync(CancellationToken ct)
    {
        if (secrets.Get(Delta.Agent.GoogleCalendar.RefreshSecret) is { } refresh)
        {
            try
            {
                using var http = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
                http.Timeout = TimeSpan.FromSeconds(20);
                using var _ = await http.PostAsync(GoogleWork.RevokeUrl, new FormUrlEncodedContent(new Dictionary<string, string> { ["token"] = refresh }), ct);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
            {
            }
        }
        secrets.Delete(Delta.Agent.GoogleCalendar.RefreshSecret);
        secrets.Delete(Delta.Agent.GoogleCalendar.ClientSecret);
        instance.Update(c => c with { Connectors = c.Connectors with { GoogleCalendarAccount = null } });
        return new SetupResult(Describe(), Restart: true);
    }

    // ---- Garmin Connect --------------------------------------------------------------------------------------------------

    /// <summary>Executes Garmin Connect sign-in or token import (overridden in tests so Python isn't spawned).</summary>
    public Func<Delta.Agent.DeltaOptions, string?, string?, string?, string?, string?, CancellationToken, Task<Delta.Agent.GarminLoginResult>> GarminLogin { get; init; }
        = Delta.Agent.GarminConnector.LoginAsync;

    private JsonObject? DescribeGarmin(WorkspaceConnectors c)
    {
        var opts = WorkspaceEngine.Options(instance, secrets, defaults);
        var hasTokens = Delta.Agent.GarminConnector.HasTokens(opts);
        if (c.GarminAccount is null && !hasTokens)
        {
            return null;
        }
        return new JsonObject
        {
            ["account"] = c.GarminAccount ?? "Garmin Connect",
            ["hasTokens"] = hasTokens,
            ["pythonReady"] = Delta.Agent.GarminConnector.HasPython(opts),
        };
    }

    private async Task<SetupResult> LoginGarminAsync(JsonObject request, CancellationToken ct)
    {
        var opts = WorkspaceEngine.Options(instance, secrets, defaults);
        var email = (string?)request["email"];
        var password = (string?)request["password"];
        var mfaCode = (string?)request["mfaCode"];
        var oauth1 = (string?)request["oauth1"];
        var oauth2 = (string?)request["oauth2"];
        var result = await GarminLogin(opts, email, password, mfaCode, oauth1, oauth2, ct);
        if (!result.Ok)
        {
            return SetupResult.Failed(result.Error ?? "Garmin Connect sign-in failed.");
        }
        if (result.MfaRequired)
        {
            return new SetupResult(new JsonObject { ["ok"] = true, ["mfaRequired"] = true, ["account"] = result.Account });
        }
        var account = string.IsNullOrWhiteSpace(result.Account) ? (email?.Trim() is { Length: > 0 } e ? e : "Garmin Connect") : result.Account.Trim();
        instance.Update(c => c with { Connectors = c.Connectors with { GarminAccount = account } });
        var reply = Describe();
        reply["mfaRequired"] = false;
        return new SetupResult(reply, Restart: true);
    }

    private SetupResult RemoveGarmin()
    {
        var opts = WorkspaceEngine.Options(instance, secrets, defaults);
        Delta.Agent.GarminConnector.Disconnect(opts);
        instance.Update(c => c with { Connectors = c.Connectors with { GarminAccount = null } });
        return new SetupResult(Describe(), Restart: true);
    }

    // ---- calendars by their iCal address -----------------------------------------------------------------------------------

    /// <summary>
    /// A calendar by its secret iCal address: read first (it has to give a calendar), then kept, with whose it is. Without an
    /// address, an existing one's whose changes.
    /// </summary>
    private async Task<SetupResult> SaveIcalAsync(JsonObject request, CancellationToken ct)
    {
        var name = ((string?)request["name"])?.Trim().ToLowerInvariant() is { Length: > 0 } n ? n : instance.Name;
        if (!WorkspaceHub.NamePattern().IsMatch(name))
        {
            return SetupResult.Failed("A short name for it: lowercase letters, digits and dashes.");
        }
        var whose = ((string?)request["whose"])?.Trim() is { Length: > 0 } w ? w : IcalConnector.Mine;
        whose = whose.Equals(IcalConnector.Mine, StringComparison.OrdinalIgnoreCase) ? IcalConnector.Mine
            : whose.Equals(IcalConnector.Birthdays, StringComparison.OrdinalIgnoreCase) ? IcalConnector.Birthdays
            : whose.Length <= 60 ? whose : throw new InvalidOperationException("Whose calendar it is, in a few words.");
        var connector = new IcalConnector(name, whose);
        var address = ((string?)request["url"])?.Trim() is { Length: > 0 } u ? u
            : instance.Config.Connectors.Ical.Any(i => i.Name == name) && secrets.Get(connector.Secret) is { } saved ? saved
            : throw new InvalidOperationException("The calendar's secret address in iCal format (Google Calendar on a computer → Settings → the calendar → Integrate calendar).");
        if (Delta.Agent.IcalFeeds.Address(address) is null)
        {
            return SetupResult.Failed("That isn't an iCal address: it starts with https:// (or webcal://) and usually ends in .ics.");
        }
        using var http = handler is null ? null : new HttpClient(handler, disposeHandler: false);
        var feed = await Delta.Agent.IcalFeeds.GetAsync(address, ct, http, fresh: true);
        if (For(request) is { } person && Hand() is { } hand)
        {
            return Described(hand.KeepCalendar(person, connector with { Whose = IcalConnector.Mine }, address));
        }
        secrets.Set(connector.Secret, address);
        instance.Update(c => c with { Connectors = c.Connectors with { Ical = [.. c.Connectors.Ical.Where(i => i.Name != name), connector] } });
        var reply = Describe();
        reply["found"] = new JsonObject { ["name"] = name, ["calendar"] = feed.Name, ["events"] = feed.Count };
        return new SetupResult(reply, Restart: true);
    }

    /// <summary>Every calendar it reads, by name, whose each is, and who here could be given one.</summary>
    private async Task<SetupResult> CalendarsHereAsync(CancellationToken ct)
    {
        var c = instance.Config.Connectors;
        var names = new Dictionary<string, string>();
        if (c.HomeAssistantUrl is { } url && secrets.Get(WorkspaceSecrets.HomeAssistant) is { } token)
        {
            try
            {
                names = (await CalendarsAsync(url, token, ct)).ToDictionary(e => e.Id, e => e.Name);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException && !ct.IsCancellationRequested)
            {
                // Out of touch: they're still known by their ids.
            }
        }
        var given = c.GivenNow.ToDictionary(g => g.Key, g => g.Value);
        return new SetupResult(new JsonObject
        {
            ["ok"] = true,
            ["calendars"] = new JsonArray([.. c.Calendars.Concat(c.SharedCalendars.Values.SelectMany(s => s)).Concat(c.Birthdays)
                .Select(id => (Id: id, Name: names.GetValueOrDefault(id, id))).Concat(c.Ical.Select(i => (i.Id, i.Name)))
                .Select(x => (JsonNode)new JsonObject
                {
                    ["id"] = x.Id, ["name"] = x.Name, ["person"] = given.GetValueOrDefault(x.Id)?.Person, ["seen"] = given.GetValueOrDefault(x.Id)?.Seen,
                })]),
            ["people"] = new JsonArray([.. instance.Config.Members.Select(m => (m.Id, m.Name)).Prepend((Id: "", Name: WorkspaceEngine.NameOf(instance, "")!))
                .Select(p => (JsonNode)new JsonObject { ["id"] = p.Id, ["name"] = p.Name, ["sees"] = SeesCalendars(p.Id) })]),
        });
    }

    private bool SeesCalendars(string person) => person.Length == 0 || instance.Settings.AccessOf(person).May(Areas.Calendars);

    /// <summary>
    /// Whose some of its calendars are, all or none: <c>give</c>, a list of <c>calendar</c> with <c>person</c> (a member's id, ""
    /// for whoever runs it; none: what it was before) and <c>seen</c> (whether the others see it, as that person's).
    /// </summary>
    private async Task<SetupResult> GiveCalendarsAsync(JsonObject request, CancellationToken ct)
    {
        var given = instance.Config.Connectors.GivenNow.ToDictionary(g => g.Key, g => g.Value);
        foreach (var each in (request["give"] as JsonArray ?? []).OfType<JsonObject>())
        {
            if ((string?)each["calendar"] is not { } id || !instance.Config.Connectors.Reads(id))
            {
                return SetupResult.Failed("It has no such calendar.");
            }
            given.Remove(id);
            if ((string?)each["person"] is not { } person)
            {
                continue;
            }
            if (WorkspaceEngine.NameOf(instance, person) is not { } name)
            {
                return SetupResult.Failed("They aren't in this workspace.");
            }
            if (!SeesCalendars(person))
            {
                return SetupResult.Failed($"{name} may not see calendars here. Allow that first, in what {name} may do.");
            }
            given[id] = new CalendarFor(person, (bool?)each["seen"] == true);
        }
        instance.Update(c => c with { Connectors = c.Connectors with { Given = given } });
        return await CalendarsHereAsync(ct) with { Restart = true };
    }

    private SetupResult RemoveIcal(string? name)
    {
        var connector = instance.Config.Connectors.Ical.FirstOrDefault(i => i.Name == name);
        if (connector is null)
        {
            return SetupResult.Failed("It has no calendar by that name.");
        }
        secrets.Delete(connector.Secret);
        instance.Update(c => c with { Connectors = c.Connectors with { Ical = [.. c.Connectors.Ical.Where(i => i.Name != name)] } });
        return new SetupResult(Describe(), Restart: true);
    }

    // ---- Google Maps -----------------------------------------------------------------------------------------------------

    /// <summary>A Google Maps key for travel times with traffic: tried on one short route first, then kept.</summary>
    private async Task<SetupResult> SaveMapsAsync(string? key, CancellationToken ct)
    {
        key = key?.Trim();
        if (key is not { Length: > 20 })
        {
            return SetupResult.Failed("A Google Maps API key with the Routes API on (Google Cloud console → APIs & Services → Credentials).");
        }
        using var http = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        http.Timeout = TimeSpan.FromSeconds(20);
        using var check = new HttpRequestMessage(HttpMethod.Post, "https://routes.googleapis.com/directions/v2:computeRoutes")
        {
            Content = System.Net.Http.Json.JsonContent.Create(new
            {
                origin = new { location = new { latLng = new { latitude = 40.7580, longitude = -73.9855 } } },
                destination = new { location = new { latLng = new { latitude = 40.7484, longitude = -73.9857 } } },
                travelMode = "DRIVE",
            }),
        };
        check.Headers.Add("X-Goog-Api-Key", key);
        check.Headers.Add("X-Goog-FieldMask", "routes.duration");
        using var response = await http.SendAsync(check, ct);
        if (!response.IsSuccessStatusCode)
        {
            var said = await response.Content.ReadAsStringAsync(ct);
            string? message = null;
            try
            {
                message = (string?)JsonNode.Parse(said)?["error"]?["message"];
            }
            catch (System.Text.Json.JsonException)
            {
            }
            return SetupResult.Failed($"Google didn't take that key{(message is null ? $" ({(int)response.StatusCode})" : $": {message}")}");
        }
        secrets.Set(WorkspaceSecrets.GoogleMaps, key);
        return new SetupResult(Describe(), Restart: true);
    }

    /// <summary>Where Ollama is looked for when no address is given: on this machine.</summary>
    public const string LocalDefault = "http://127.0.0.1:11434";

    /// <summary>The models Ollama at <paramref name="url"/> has (a Sealed workspace's must be on its own machine).</summary>
    private async Task<SetupResult> LocalProbeAsync(string? url, CancellationToken ct)
    {
        url = string.IsNullOrWhiteSpace(url) ? LocalDefault : url.Trim().TrimEnd('/');
        if (LocalProblem(url) is { } problem)
        {
            return SetupResult.Failed(problem);
        }
        var models = await OllamaModelsAsync(url, ct);
        return models is null
            ? SetupResult.Failed($"No Ollama answered at {url}. Install it on this machine (ollama.com), then pull a model (ollama pull …).")
            : new SetupResult(new JsonObject
            {
                ["ok"] = true, ["url"] = url, ["models"] = new JsonArray([.. models.Select(m => JsonValue.Create(m))]),
                ["chosen"] = instance.Config.LocalModel?.Model,
            });
    }

    private async Task<SetupResult> LocalSaveAsync(string? url, string? model, CancellationToken ct)
    {
        url = string.IsNullOrWhiteSpace(url) ? LocalDefault : url.Trim().TrimEnd('/');
        if (LocalProblem(url) is { } problem)
        {
            return SetupResult.Failed(problem);
        }
        if (string.IsNullOrWhiteSpace(model))
        {
            return SetupResult.Failed("Choose a model.");
        }
        var models = await OllamaModelsAsync(url, ct);
        if (models is null || !models.Contains(model))
        {
            return SetupResult.Failed(models is null ? $"No Ollama answered at {url}." : $"Ollama at {url} has no model \"{model}\".");
        }
        instance.Update(c => c with { LocalModel = new LocalModel(url, model) });
        return new SetupResult(Describe());  // used from its next answer; what comes in for it, from Delta's next refresh
    }

    /// <summary>The desks it runs (each one there is, by name); the engine restarts to run them.</summary>
    private SetupResult SaveDesks(JsonArray? desks)
    {
        var known = Delta.Agent.SpecialistDefinition.Load(WorkspaceEngine.Options(instance, secrets, defaults))
            .Where(d => !Delta.Agent.Specialists.Joins(d)).Select(d => d.Name).ToList();
        var chosen = (desks ?? []).Select(d => (string?)d ?? "").Select(d => known.FirstOrDefault(k => k.Equals(d, StringComparison.OrdinalIgnoreCase)))
            .OfType<string>().Distinct(StringComparer.Ordinal).ToList();
        instance.Update(c => c with { Desks = chosen });
        return new SetupResult(Describe(), Restart: true);
    }

    /// <summary>Which Claude models it answers and cleans with; the engine restarts to use them.</summary>
    /// <param name="budget">Its background reading's tokens a day; null for Delta's.</param>
    private SetupResult SaveModel(string? model, string? cleaner, JsonNode? budget)
    {
        var known = Delta.Agent.ModelSelection.ClaudeModels.Select(m => m.Model).ToHashSet(StringComparer.Ordinal);
        if (model is null || !known.Contains(model) || (cleaner is not null && !known.Contains(cleaner)))
        {
            return SetupResult.Failed($"Choose one of {string.Join(", ", known)}.");
        }
        long? tokens = budget is null ? null : long.TryParse(budget.ToJsonString(), System.Globalization.CultureInfo.InvariantCulture, out var t) && t >= 0 ? t : -1;
        if (tokens < 0)
        {
            return SetupResult.Failed("The budget is a number of tokens a day (0 or more), or empty for Delta's.");
        }
        instance.Update(c => c with { Model = model, CleanerModel = cleaner ?? c.CleanerModel, Budget = tokens });
        return new SetupResult(Describe(), Restart: true);
    }

    private SetupResult LocalRemove()
    {
        instance.Update(c => c with { LocalModel = null });
        return new SetupResult(Describe());
    }

    /// <summary>A Sealed workspace's content is processed only on its own machine: its local model must be there too.</summary>
    private string? LocalProblem(string url) =>
        !Uri.TryCreate(url, UriKind.Absolute, out var u) || (u.Scheme != "http" && u.Scheme != "https")
            ? "That isn't an address (http://127.0.0.1:11434)."
            : !instance.Settings.Open && !LocalModel.OnThisMachine(url)
                ? $"{instance.Name} is Sealed: its content is processed only on its own machine, so its local model must run there (127.0.0.1 or localhost)."
                : null;

    private async Task<List<string>?> OllamaModelsAsync(string url, CancellationToken ct)
    {
        using var http = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        http.Timeout = TimeSpan.FromSeconds(10);
        try
        {
            var tags = JsonNode.Parse(await http.GetStringAsync(new Uri(new Uri(url + "/"), "api/tags"), ct));
            return [.. (tags?["models"] as JsonArray ?? []).Select(m => (string?)m?["name"]).OfType<string>()
                .Where(n => !n.Contains("embed", StringComparison.OrdinalIgnoreCase)).Order(StringComparer.Ordinal)];
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// The match key a device made (docs/orchestrator.md, "Structure crosses"): tokens made with it match every other
    /// workspace's. Kept in its data folder; it restarts so every token is made with it.
    /// </summary>
    private SetupResult MatchKey(string? key)
    {
        byte[] bytes;
        try
        {
            bytes = Delta.Sealing.SealFormat.FromB64u(key ?? "");
        }
        catch (FormatException)
        {
            return SetupResult.Failed("That isn't a match key.");
        }
        if (bytes.Length != 32)
        {
            return SetupResult.Failed("That isn't a match key.");
        }
        var restart = Delta.Agent.Picture.MatchTokens.IdIn(instance.DataDirectory) != Delta.Agent.Picture.MatchTokens.IdOf(bytes);
        Delta.Agent.Picture.MatchTokens.Save(instance.DataDirectory, bytes);
        return new SetupResult(Describe(), Restart: restart);
    }

    private SetupResult RemoveMaps()
    {
        secrets.Delete(WorkspaceSecrets.GoogleMaps);
        return new SetupResult(Describe(), Restart: true);
    }

    private static JsonArray Strings(IEnumerable<string> values) => new([.. values.Select(v => JsonValue.Create(v))]);

    // ---- the model key ---------------------------------------------------------------------------------------------------

    /// <summary>Its own Anthropic key: tried first (listing the models it can use), then kept.</summary>
    private async Task<SetupResult> SetKeyAsync(string? key, CancellationToken ct)
    {
        key = key?.Trim();
        if (key is not { Length: > 20 })
        {
            return SetupResult.Failed("An Anthropic API key (sk-ant-…).");
        }
        using var http = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        http.Timeout = TimeSpan.FromSeconds(20);
        using var check = new HttpRequestMessage(HttpMethod.Get, "https://api.anthropic.com/v1/models?limit=1");
        check.Headers.Add("x-api-key", key);
        check.Headers.Add("anthropic-version", "2023-06-01");
        using var response = await http.SendAsync(check, ct);
        if (!response.IsSuccessStatusCode)
        {
            return SetupResult.Failed(response.StatusCode == System.Net.HttpStatusCode.Unauthorized
                ? "Anthropic didn't accept that key." : $"Anthropic answered {(int)response.StatusCode}.");
        }
        secrets.Set(WorkspaceSecrets.Anthropic, key);
        secrets.Delete(Delta.Agent.FoundryAccess.KeySecret);
        instance.Update(c => c with { Foundry = null });
        return new SetupResult(Describe(), Restart: true);
    }

    /// <summary>
    /// Its Claude through its company's Microsoft Foundry: each deployment is asked for a word first, then it's kept and an
    /// Anthropic key it had is forgotten. No key typed keeps the one it has for the same resource.
    /// </summary>
    private async Task<SetupResult> SaveFoundryAsync(JsonObject request, CancellationToken ct)
    {
        if ((bool?)request["claudeCode"] == true)
        {
            return await SaveClaudeCodeAsync(ct);
        }
        string? Text(string name) => ((string?)request[name])?.Trim() is { Length: > 0 } v ? v : null;
        if (Delta.Agent.FoundryAccess.ResourceFrom(Text("resource")) is not { } resource)
        {
            return SetupResult.Failed("The Foundry resource's name, or its address (https://….services.ai.azure.com).");
        }
        var foundry = new Delta.Agent.FoundryAccess
        {
            Resource = resource, Account = (bool?)request["account"] ?? false, Haiku = Text("haiku"), Sonnet = Text("sonnet"), Opus = Text("opus"),
        };
        if (foundry.Deployments.Count == 0)
        {
            return SetupResult.Failed("Say what at least one Claude model is deployed as (Foundry's Deployments page shows the names).");
        }
        if (foundry.Account && instance.MachineScope)
        {
            return SetupResult.Failed("This workspace runs as a service, which has no Azure account signed in: use an API key.");
        }
        var key = foundry.Account ? null
            : Text("key") ?? (instance.Config.Foundry?.Resource == resource ? secrets.Get(Delta.Agent.FoundryAccess.KeySecret) : null);
        if (!foundry.Account && key is null)
        {
            return SetupResult.Failed("The Foundry resource's API key.");
        }
        if (await Delta.Agent.ClaudeAccess.ProblemAsync(foundry, key, handler, ct) is { } problem)
        {
            return SetupResult.Failed(problem);
        }
        if (key is not null)
        {
            secrets.Set(Delta.Agent.FoundryAccess.KeySecret, key);
        }
        else
        {
            secrets.Delete(Delta.Agent.FoundryAccess.KeySecret);
        }
        instance.Update(c => c with { Foundry = foundry });
        secrets.Delete(WorkspaceSecrets.Anthropic);
        return new SetupResult(Describe(), Restart: true);
    }

    /// <summary>
    /// Its Claude as this computer's Claude Code reaches Microsoft Foundry: nothing typed, and nothing copied (Claude Code's
    /// settings are read again each time). A model Claude Code's settings don't name is tried under its own name, and kept only
    /// when it's deployed so.
    /// </summary>
    private async Task<SetupResult> SaveClaudeCodeAsync(CancellationToken ct)
    {
        if (instance.MachineScope)
        {
            return SetupResult.Failed("This workspace runs as a service, which has no Claude Code settings of its own: type in the Foundry resource instead.");
        }
        var (found, problem) = Delta.Agent.ClaudeCodeFoundry.Read(claudeCode);
        if (found is null)
        {
            return SetupResult.Failed(problem!);
        }
        var own = new Delta.Agent.FoundryAccess { Resource = found.Resource, Haiku = "claude-haiku-5-5", Sonnet = "claude-sonnet-5-5", Opus = "claude-opus-5-5" };
        var tried = found.Over(own);
        var guessed = new[] { (found.Haiku, own.Haiku), (found.Sonnet, own.Sonnet), (found.Opus, own.Opus) }
            .Where(x => x.Item1 is null).Select(x => x.Item2!).ToList();
        var account = found.Token ? new Delta.Agent.ClaudeCodeFoundry.Tokens(claudeCode) : null;
        var (failed, missing) = await Delta.Agent.ClaudeAccess.CheckAsync(tried, found.Key, handler, ct, account, guessed);
        if (failed is not null)
        {
            return SetupResult.Failed($"As Claude Code here is set up: {failed}");
        }
        string? Kept(string? said, string usual) => said is null && !missing.Contains(usual) ? usual : null;
        var foundry = new Delta.Agent.FoundryAccess
        {
            Resource = found.Resource, Account = found.Key is null, ClaudeCode = true,
            Haiku = Kept(found.Haiku, own.Haiku!), Sonnet = Kept(found.Sonnet, own.Sonnet!), Opus = Kept(found.Opus, own.Opus!),
        };
        secrets.Delete(Delta.Agent.FoundryAccess.KeySecret);
        instance.Update(c => c with { Foundry = foundry });
        secrets.Delete(WorkspaceSecrets.Anthropic);
        return new SetupResult(Describe(), Restart: true);
    }

    /// <summary>Where its Foundry is and how it signs in, never a key; for one set up as Claude Code is, as its settings are now.</summary>
    private JsonObject DescribeFoundry(Delta.Agent.FoundryAccess foundry)
    {
        if (!foundry.ClaudeCode)
        {
            return new JsonObject
            {
                ["resource"] = foundry.Resource, ["account"] = foundry.Account, ["haiku"] = foundry.Haiku, ["sonnet"] = foundry.Sonnet, ["opus"] = foundry.Opus,
            };
        }
        var (found, problem) = Delta.Agent.ClaudeCodeFoundry.Read(claudeCode);
        var now = found?.Over(foundry) ?? foundry;
        return new JsonObject
        {
            ["claudeCode"] = true, ["resource"] = now.Resource, ["account"] = now.Account, ["signIn"] = found?.SignIn, ["problem"] = problem,
            ["haiku"] = now.Haiku, ["sonnet"] = now.Sonnet, ["opus"] = now.Opus,
        };
    }
}
