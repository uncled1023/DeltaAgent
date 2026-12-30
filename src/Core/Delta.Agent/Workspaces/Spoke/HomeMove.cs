using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Delta.Agent;
using Delta.Agent.Data;
using Delta.Agent.Picture;
using Delta.Sealing;
using Microsoft.EntityFrameworkCore;

namespace Delta.Workspaces.Spoke;

/// <summary>What was moved between two workspaces.</summary>
[JsonConverter(typeof(CamelCaseEnum<MovedKind>))]
public enum MovedKind
{
    /// <summary>An item of the shopping list, or of its history, by its id.</summary>
    Shopping,

    /// <summary>A whole list, by its name (<see cref="HomeMove.ShoppingList"/>: the shopping list).</summary>
    List,

    /// <summary>A playbook, by its id.</summary>
    Playbook,
}

/// <summary>
/// Something that moved between this workspace and another (<see cref="HomeMove"/>). Where it left, it says where it went, so
/// a change made offline to the old one still arrives; where it came, it says what it was, so moving it again makes no second one.
/// </summary>
[Index(nameof(Out), nameof(Kind), nameof(Local))]
public sealed class MovedThing
{
    [Key]
    public long Id { get; set; }

    /// <summary>It went from here (else it came here).</summary>
    public bool Out { get; set; }

    public MovedKind Kind { get; set; }

    /// <summary>What it's called here: its id, or a list's name.</summary>
    public required string Local { get; set; }

    /// <summary>The other workspace.</summary>
    public required string Workspace { get; set; }

    /// <summary>What it's called there.</summary>
    public required string There { get; set; }

    /// <summary>What it held when it came (a hash): the same again changes nothing.</summary>
    public string Stamp { get; set; } = "";

    public DateTimeOffset At { get; set; }
}

/// <summary>
/// Moving the home from the user's own workspace to the house's (docs/architecture/household.md, "Moving what's there"): the
/// Home Assistant connection with the home's control, the shopping list with its history, and the lists and calendars the
/// user picks. The user's device leads, in four sealed setup requests (<see cref="WorkspaceSetup"/>):
/// <list type="number">
/// <item><c>home-offer</c>: what this workspace could give.</item>
/// <item><c>home-pack</c>: what was picked, sealed by this workspace for the other one alone. Neither Delta nor the device can
/// open it (Home Assistant's token is in it).</item>
/// <item><c>home-take</c>: the other one tries it, copies its database aside, and takes it.</item>
/// <item><c>home-done</c>: this one lets go of what was taken, and remembers where it went.</item>
/// </list>
/// Until the last step it's in both, never in neither; done again from the start, nothing is doubled.
/// </summary>
public sealed class HomeMove(WorkspaceInstance instance, WorkspaceSecrets secrets, WorkspaceIdentity identity, Func<DeltaOptions> engine,
    Func<string, string, CancellationToken, Task<IReadOnlyList<(string Id, string Name)>>> entities,
    Func<string, CancellationToken, Task> tryCalendar)
{
    /// <summary>The shopping list, among the lists that moved.</summary>
    public const string ShoppingList = "shopping";

    /// <summary>A person's own, whatever else is shared: a reminder is for whoever asked for it.</summary>
    public const string Reminders = "reminders";

    /// <summary>How long a sealed package may take to arrive.</summary>
    private static readonly TimeSpan FreshFor = TimeSpan.FromMinutes(30);

    private static readonly JsonSerializerOptions Json = JsonSerializerOptions.Web;

    // ---- what travels ----------------------------------------------------------------------------------------------------

    private sealed record Item(long Id, string Name, string Key, string Quantity, string Note, string Store, DateTimeOffset Added, ShoppingSource Source,
        ShoppingStatus Status, DateTimeOffset? DoneAt, string? Ref, List<string> Refs)
    {
        /// <summary>Who added it, by id.</summary>
        public string? AddedBy { get; init; }

        /// <summary>From whom it's hidden there: it's hidden from them here too.</summary>
        public List<Hide> Hidden { get; init; } = [];

        /// <summary>What it says, as a hash: whether it changed while it was being moved.</summary>
        [JsonIgnore]
        public string Stamp => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            JsonSerializer.Serialize(new { Name, Quantity, Note, Store, Status, Done = DoneAt?.UtcDateTime }, Json))))[..16];
    }

    private sealed record Hide(string By, List<string>? From, DateOnly? Until);

    private sealed record Later(string Key, DateTimeOffset Until);

    private sealed record Play(long Id, string Name, string Description, bool Enabled, PlaybookTriggerKind Trigger, string TriggerConfig, string Conditions,
        string Steps, AutonomyTier Tier, int Cooldown);

    private sealed record Feed(string Name, string Whose, string Address);

    /// <param name="Url">Home Assistant's address, and with <paramref name="Token"/>, when anything picked is there.</param>
    /// <param name="Calendars">Each calendar there, by whose (<see cref="IcalConnector.Mine"/>, <see cref="IcalConnector.Birthdays"/>, a name).</param>
    private sealed record Package(string From, string? Url, string? Token, bool Home, List<string> People, string? Inbox, Dictionary<string, string> Lists,
        Dictionary<string, string> Calendars, List<Feed> Feeds, bool Shopping, List<Item> Items, List<Later> NotYet, List<Play> Playbooks);

    /// <summary>One thing taken: what it was where it came from, what it is now, and what it said.</summary>
    private sealed record Taken(string From, string To, string Stamp);

    private sealed record Receipt(bool Home, bool Shopping, List<Taken> Items, List<string> Lists, List<string> Calendars, List<string> Feeds, List<Taken> Playbooks);

    // ---- 1. what could move ----------------------------------------------------------------------------------------------

    public async Task<SetupResult> OfferAsync(CancellationToken ct)
    {
        var c = instance.Config.Connectors;
        var names = new Dictionary<string, string>();
        if (c.HomeAssistantUrl is { } url && secrets.Get(WorkspaceSecrets.HomeAssistant) is { } token)
        {
            try
            {
                names = (await entities(url, token, ct)).ToDictionary(e => e.Id, e => e.Name);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException && !ct.IsCancellationRequested)
            {
                // Out of touch: they're still known by their ids. Taking them tries the connection.
            }
        }
        using var db = EngineDb.Open(engine());
        var (move, stay) = HousePlaybooks(db);
        return new SetupResult(new JsonObject
        {
            ["ok"] = true,
            ["home"] = c.HomeAssistantUrl is not null && c.HomeControl,
            ["shopping"] = new JsonObject
            {
                ["open"] = db.ShoppingItems.Count(i => i.Status == ShoppingStatus.Open), ["history"] = db.ShoppingItems.Count(i => i.Status != ShoppingStatus.Open),
                ["inbox"] = c.ShoppingInbox is not null,
            },
            ["lists"] = Strings(c.TodoLists.Keys.Where(l => l != Reminders)),
            ["calendars"] = new JsonArray([.. CalendarsOf(c).Select(x => (JsonNode)new JsonObject
            {
                ["id"] = x.Key, ["name"] = names.GetValueOrDefault(x.Key, x.Key), ["whose"] = x.Value,
            }).Concat(c.Ical.Select(i => (JsonNode)new JsonObject { ["id"] = i.Id, ["name"] = i.Name, ["whose"] = i.Whose }))]),
            // Playbooks about nothing but the house go with it. One that does more can't, and would wait for a house that's gone.
            ["playbooks"] = new JsonObject { ["move"] = Strings(move.Select(p => p.Name)), ["stay"] = Strings(stay.Select(p => p.Name)) },
        });
    }

    private static JsonArray Strings(IEnumerable<string> values) => new([.. values.Select(v => (JsonNode)v)]);

    private static Dictionary<string, string> CalendarsOf(WorkspaceConnectors c) => c.Calendars.Select(id => (Id: id, Whose: IcalConnector.Mine))
        .Concat(c.SharedCalendars.SelectMany(s => s.Value.Select(id => (Id: id, Whose: s.Key))))
        .Concat(c.Birthdays.Select(id => (Id: id, Whose: IcalConnector.Birthdays)))
        .DistinctBy(x => x.Id).ToDictionary(x => x.Id, x => x.Whose);

    /// <summary>The playbooks that need the house: those about nothing else, and those that also do something of the user's own.</summary>
    private static (List<Playbook> Move, List<Playbook> Stay) HousePlaybooks(EngineDb db)
    {
        var uses = db.Playbooks.AsNoTracking().Where(p => !p.Removed).AsEnumerable()
            .Where(p => p.TriggerKind is PlaybookTriggerKind.HomeState or PlaybookTriggerKind.Presence || p.Conditions().AtHomeOnly
                || p.Steps().Any(s => s.Kind == ActionKind.HomeControl))
            .ToLookup(p => p.TriggerKind is PlaybookTriggerKind.HomeState or PlaybookTriggerKind.Presence or PlaybookTriggerKind.Schedule
                && p.Steps().All(s => s.Kind is ActionKind.HomeControl or ActionKind.Notify));
        return ([.. uses[true]], [.. uses[false]]);
    }

    // ---- 2. packed for the other workspace alone ---------------------------------------------------------------------------

    /// <param name="request"><c>to</c> and <c>agree</c>: the other workspace and its receiving key, which the device checked;
    /// <c>home</c>, <c>shopping</c>, <c>lists</c>, <c>calendars</c>: what was picked.</param>
    public SetupResult Pack(JsonObject request)
    {
        if ((string?)request["to"] is not { } to || !WorkspaceHub.NamePattern().IsMatch(to) || to == instance.Name || (string?)request["agree"] is not { } agree)
        {
            return SetupResult.Failed("Which workspace to move it to.");
        }
        if (!instance.Settings.Open)
        {
            return SetupResult.Failed($"The {instance.Name} workspace isn't Open: what's in it stays in it.");
        }
        var c = instance.Config.Connectors;
        var home = (bool?)request["home"] == true && c.HomeControl;
        var shopping = (bool?)request["shopping"] == true;
        var (picked, named) = (Texts(request["calendars"]), Texts(request["lists"]));
        var lists = c.TodoLists.Where(l => l.Key != Reminders && named.Contains(l.Key)).ToDictionary(l => l.Key, l => l.Value);
        var calendars = CalendarsOf(c).Where(x => picked.Contains(x.Key)).ToDictionary(x => x.Key, x => x.Value);
        var feeds = c.Ical.Where(i => picked.Contains(i.Id)).Select(i => (i.Name, i.Whose, Address: secrets.Get(i.Secret))).Where(x => x.Address is not null)
            .Select(x => new Feed(x.Name, x.Whose, x.Address!)).ToList();
        var inbox = shopping ? c.ShoppingInbox : null;
        if (!home && !shopping && lists.Count + calendars.Count + feeds.Count == 0)
        {
            return SetupResult.Failed("Choose something to move.");
        }
        var there = home || inbox is not null || lists.Count + calendars.Count > 0;
        if (there && (c.HomeAssistantUrl is null || !secrets.Has(WorkspaceSecrets.HomeAssistant)))
        {
            return SetupResult.Failed("It isn't connected to Home Assistant any more.");
        }
        using var db = EngineDb.Open(engine());
        var refs = db.SyncRefs.AsNoTracking().Where(r => r.Entity == SyncEntity.Shopping).ToLookup(r => r.ServerId, r => r.Ref);
        var hidden = Hiding.Now(db).Where(h => h.Kind == RecordKinds.Shopping).ToLookup(h => h.Local, h => new Hide(h.By, h.From, h.Until));
        var package = new Package(instance.Name, there ? c.HomeAssistantUrl : null, there ? secrets.Get(WorkspaceSecrets.HomeAssistant) : null,
            home, home ? c.People : [], inbox, lists, calendars, feeds, shopping,
            shopping ? [.. db.ShoppingItems.AsNoTracking().OrderBy(i => i.Id).AsEnumerable().Select(i => ToItem(i, [.. refs[i.Id]]) with { Hidden = [.. hidden[Text(i.Id)]] })] : [],
            shopping ? [.. db.ShoppingDismissals.AsNoTracking().AsEnumerable().Select(d => new Later(d.Key, d.Until))] : [],
            home ? [.. HousePlaybooks(db).Move.Select(p => new Play(p.Id, p.Name, p.Description, p.Enabled, p.TriggerKind, p.TriggerConfigJson, p.ConditionsJson,
                p.StepsJson, p.Tier, p.CooldownMinutes))] : []);
        var box = SealFormat.SealInbound(SealFormat.InboundRef(to), to, agree, SealFormat.WorkspaceKeyId(instance.Name), DateTimeOffset.UtcNow,
            JsonSerializer.SerializeToUtf8Bytes(package, Json), identity.SignBytes);
        return new SetupResult(new JsonObject { ["ok"] = true, ["box"] = JsonSerializer.SerializeToNode(box, Json) });
    }

    private static HashSet<string> Texts(JsonNode? node) => [.. (node as JsonArray ?? []).Select(n => (string?)n).OfType<string>()];

    private static Item ToItem(StoredShoppingItem i, List<string> refs) =>
        new(i.Id, i.Name, i.Key, i.Quantity, i.Note, i.Store, i.Added, i.Source, i.Status, i.DoneAt, i.Ref, refs) { AddedBy = i.AddedBy };

    // ---- 3. taken ----------------------------------------------------------------------------------------------------------

    /// <param name="request"><c>from</c> and <c>sign</c>: the workspace it's from and its identity key, which the device checked;
    /// <c>box</c>: what it packed.</param>
    public async Task<SetupResult> TakeAsync(JsonObject request, CancellationToken ct)
    {
        if ((string?)request["from"] is not { } from || !WorkspaceHub.NamePattern().IsMatch(from) || (string?)request["sign"] is not { } sign
            || request["box"].Deserialize<InboundEnvelope>(Json) is not { } box)
        {
            return SetupResult.Failed("There's nothing to take.");
        }
        if (box.By != SealFormat.WorkspaceKeyId(from) || SealFormat.OpenInbound(box, sign, identity.Receiving(instance.Name)) is not { } content
            || JsonSerializer.Deserialize<Package>(content, Json) is not { } p || p.From != from)
        {
            return SetupResult.Failed($"What came doesn't check out: it isn't from {from}, or wasn't meant for {instance.Name}.");
        }
        if (!DateTimeOffset.TryParse(box.Created, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var made)
            || (DateTimeOffset.UtcNow - made).Duration() > FreshFor)
        {
            return SetupResult.Failed("It took too long to arrive. Start the move again.");
        }
        if (!instance.Settings.Open)
        {
            return SetupResult.Failed($"Set {instance.Name} to Open first (its Privacy tab): each person's Delta reads the home there.");
        }
        if (!secrets.HasModel)
        {
            return SetupResult.Failed($"{instance.Name} isn't running yet: give it its model key first (its Model and desks tab).");
        }
        if (await ProblemAsync(p, ct) is { } problem)
        {
            return SetupResult.Failed(problem);
        }
        Backup(from);
        var receipt = Keep(p);
        if (p.Token is { } token && instance.Config.Connectors.HomeAssistantUrl is null)
        {
            secrets.Set(WorkspaceSecrets.HomeAssistant, token);
        }
        foreach (var f in p.Feeds)
        {
            secrets.Set(new IcalConnector(f.Name, f.Whose).Secret, f.Address);
        }
        var changed = p.Url is not null || p.Feeds.Count > 0;
        if (changed)
        {
            instance.Update(c => c with { Connectors = With(c.Connectors, p) });
        }
        return new SetupResult(new JsonObject { ["ok"] = true, ["receipt"] = JsonSerializer.SerializeToNode(receipt, Json) }, Restart: changed);
    }

    /// <summary>Why it can't be taken as it is; null when it can. Tried from here first, before anything changes.</summary>
    private async Task<string?> ProblemAsync(Package p, CancellationToken ct)
    {
        var c = instance.Config.Connectors;
        if (p.Url is { } url)
        {
            if (c.HomeAssistantUrl is { } own && own != url)
            {
                return $"{instance.Name} is connected to another Home Assistant ({own}).";
            }
            if (p.Inbox is not null && c.ShoppingInbox is { } inbox && inbox != p.Inbox)
            {
                return $"{instance.Name}'s shopping list is already fed from {inbox}.";
            }
            if (p.Lists.FirstOrDefault(l => c.TodoLists.TryGetValue(l.Key, out var has) && has != l.Value) is { Key: { } taken })
            {
                return $"{instance.Name} already has another list called {taken}. Rename one of them first.";
            }
            // What feeds the shopping list is emptied as it's read: it can't be a to-do list too.
            if ((p.Inbox ?? c.ShoppingInbox) is { } feed && c.TodoLists.Concat(p.Lists).FirstOrDefault(l => l.Value == feed) is { Key: { } both })
            {
                return $"{feed} would feed {instance.Name}'s shopping list and be its list called {both} too. Take one of them out first.";
            }
            var token = (c.HomeAssistantUrl is null ? p.Token : secrets.Get(WorkspaceSecrets.HomeAssistant)) ?? "";
            HashSet<string> found;
            try
            {
                found = [.. (await entities(url, token, ct)).Select(e => e.Id)];
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                return $"{instance.Name} can't reach Home Assistant at {url}: {ex.Message}";
            }
            if (p.Lists.Values.Concat(p.Calendars.Keys).FirstOrDefault(id => !found.Contains(id)) is { } missing)
            {
                return $"{instance.Name} can't see {missing} in Home Assistant.";
            }
        }
        foreach (var f in p.Feeds)
        {
            if (c.Ical.FirstOrDefault(i => i.Name == f.Name) is { } same && secrets.Get(same.Secret) != f.Address)
            {
                return $"{instance.Name} already has another calendar called {f.Name}.";
            }
            await tryCalendar(f.Address, ct);
        }
        return null;
    }

    private static WorkspaceConnectors With(WorkspaceConnectors c, Package p)
    {
        var known = CalendarsOf(c);
        var added = p.Calendars.Where(x => !known.ContainsKey(x.Key)).ToList();
        var shared = c.SharedCalendars.ToDictionary(s => s.Key, s => s.Value.ToList(), StringComparer.OrdinalIgnoreCase);
        foreach (var (id, whose) in added.Where(x => x.Value is not (IcalConnector.Mine or IcalConnector.Birthdays)))
        {
            if (!shared.TryGetValue(whose, out var theirs))
            {
                shared[whose] = theirs = [];
            }
            theirs.Add(id);
        }
        return c with
        {
            HomeAssistantUrl = p.Url ?? c.HomeAssistantUrl,
            Calendars = [.. c.Calendars, .. added.Where(x => x.Value == IcalConnector.Mine).Select(x => x.Key)],
            Birthdays = [.. c.Birthdays, .. added.Where(x => x.Value == IcalConnector.Birthdays).Select(x => x.Key)],
            SharedCalendars = shared,
            TodoLists = c.TodoLists.Concat(p.Lists).DistinctBy(l => l.Key).ToDictionary(l => l.Key, l => l.Value),
            People = [.. c.People.Union(p.People)],
            HomeControl = c.HomeControl || p.Home,
            ShoppingInbox = c.ShoppingInbox ?? p.Inbox,
            Ical = [.. c.Ical.Where(i => p.Feeds.All(f => f.Name != i.Name)), .. p.Feeds.Select(f => new IcalConnector(f.Name, f.Whose))],
        };
    }

    /// <summary>The shopping list and the playbooks, kept here, all or none; each thing that came before is the one it was.</summary>
    private Receipt Keep(Package p)
    {
        using var scope = ChangeScope.Begin(ChangeBy.You, $"moved from {p.From}");
        using var db = EngineDb.Open(engine());
        using var all = db.Database.BeginTransaction();
        var now = DateTimeOffset.Now;
        var came = db.Moved.Where(m => !m.Out && m.Workspace == p.From).ToDictionary(m => (m.Kind, m.There));
        var items = new List<Taken>();
        foreach (var i in p.Items)
        {
            var before = came.GetValueOrDefault((MovedKind.Shopping, Text(i.Id)));
            var row = before is null ? null : db.ShoppingItems.Find(Number(before.Local));
            if (row is not null)
            {
                if (before!.Stamp != i.Stamp)
                {
                    Fill(row, i);  // changed there since it first came
                }
            }
            else if (Same(db, i) is { } same)
            {
                // On both lists: one thing, with what either says about it.
                row = same;
                (row.Quantity, row.Note, row.Store) = (Or(row.Quantity, i.Quantity), Or(row.Note, i.Note), Or(row.Store, i.Store));
            }
            else
            {
                row = db.ShoppingItems.Add(new StoredShoppingItem { Name = i.Name, Key = i.Key, Added = i.Added, Source = i.Source, Ref = i.Ref, AddedBy = i.AddedBy }).Entity;
                Fill(row, i);
            }
            db.SaveChanges();
            var local = Text(row.Id);
            foreach (var h in i.Hidden.Where(h => !db.Hidden.Any(x => x.Kind == RecordKinds.Shopping && x.Local == local && x.By == h.By)).ToList())
            {
                db.Hidden.Add(new HiddenThing { Kind = RecordKinds.Shopping, Local = local, By = h.By, From = h.From, Until = h.Until, Title = row.Name, Created = now });
            }
            Came(db, before, MovedKind.Shopping, row.Id, p.From, Text(i.Id), i.Stamp, now);
            // What a phone called it offline still means it.
            foreach (var r in i.Refs.Where(r => db.SyncRefs.Find(r) is null))
            {
                db.SyncRefs.Add(new SyncRef { Ref = r, Entity = SyncEntity.Shopping, ServerId = row.Id });
            }
            db.SaveChanges();
            items.Add(new Taken(Text(i.Id), Text(row.Id), i.Stamp));
        }
        foreach (var d in p.NotYet)
        {
            var row = db.ShoppingDismissals.Find(d.Key) ?? db.ShoppingDismissals.Add(new ShoppingDismissal { Key = d.Key }).Entity;
            row.Until = d.Until > row.Until ? d.Until : row.Until;
        }
        var plays = new List<Taken>();
        foreach (var b in p.Playbooks)
        {
            var before = came.GetValueOrDefault((MovedKind.Playbook, Text(b.Id)));
            var row = before is null ? null : db.Playbooks.Find(Number(before.Local));
            if (row is null)
            {
                row = db.Playbooks.Add(new Playbook
                {
                    Name = b.Name, Description = b.Description, Enabled = b.Enabled, TriggerKind = b.Trigger, TriggerConfigJson = b.TriggerConfig,
                    ConditionsJson = b.Conditions, StepsJson = b.Steps, Tier = b.Tier, CooldownMinutes = b.Cooldown, Created = now,
                }).Entity;
                db.SaveChanges();
            }
            Came(db, before, MovedKind.Playbook, row.Id, p.From, Text(b.Id), "", now);
            plays.Add(new Taken(Text(b.Id), Text(row.Id), ""));
        }
        // What went from here before and is back is here again.
        List<string> back = [.. p.Lists.Keys];
        if (p.Shopping)
        {
            back.Add(ShoppingList);
        }
        db.Moved.RemoveRange(db.Moved.Where(m => m.Out && m.Kind == MovedKind.List && back.Contains(m.Local)));
        db.SaveChanges();
        all.Commit();
        return new Receipt(p.Home, p.Shopping, items, [.. p.Lists.Keys], [.. p.Calendars.Keys], [.. p.Feeds.Select(f => f.Name)], plays);

        static string Or(string own, string other) => own.Length > 0 ? own : other;
    }

    /// <summary>The item here that's the same thing: the one a phone sent to both, or one still to buy under the same name.
    /// One that's hidden from someone is never another by its name: joined, it would show or go.</summary>
    private static StoredShoppingItem? Same(EngineDb db, Item i)
    {
        if (i.Ref is not null && db.ShoppingItems.FirstOrDefault(x => x.Ref == i.Ref) is { } sent)
        {
            return sent;
        }
        if (i.Status != ShoppingStatus.Open || i.Hidden.Count > 0)
        {
            return null;
        }
        var hidden = Hiding.Marks(db, RecordKinds.Shopping);
        return db.ShoppingItems.Where(x => x.Status == ShoppingStatus.Open && x.Key == i.Key).AsEnumerable().FirstOrDefault(x => !hidden.ContainsKey(x.Id));
    }

    private static void Fill(StoredShoppingItem row, Item i) => (row.Name, row.Key, row.Quantity, row.Note, row.Store, row.Status, row.DoneAt)
        = (i.Name, i.Key, i.Quantity, i.Note, i.Store, i.Status, i.DoneAt);

    private static void Came(EngineDb db, MovedThing? before, MovedKind kind, long id, string from, string there, string stamp, DateTimeOffset now)
    {
        if (before is null)
        {
            db.Moved.Add(new MovedThing { Kind = kind, Local = Text(id), Workspace = from, There = there, Stamp = stamp, At = now });
        }
        else
        {
            (before.Local, before.Stamp, before.At) = (Text(id), stamp, now);
        }
    }

    private static string Text(long id) => id.ToString(CultureInfo.InvariantCulture);

    private static long Number(string id) => long.Parse(id, CultureInfo.InvariantCulture);

    // ---- 4. let go -----------------------------------------------------------------------------------------------------------

    /// <param name="request"><c>to</c>: who took it; <c>receipt</c>: what they took.</param>
    public SetupResult Done(JsonObject request)
    {
        if ((string?)request["to"] is not { } to || !WorkspaceHub.NamePattern().IsMatch(to) || to == instance.Name
            || request["receipt"].Deserialize<Receipt>(Json) is not { } r)
        {
            return SetupResult.Failed("What was taken, and by which workspace.");
        }
        Backup(to);
        var left = 0;
        using (ChangeScope.Begin(ChangeBy.You, $"moved to {to}"))
        using (var db = EngineDb.Open(engine()))
        using (var all = db.Database.BeginTransaction())
        {
            var items = db.ShoppingItems.ToDictionary(i => Text(i.Id));
            foreach (var t in r.Items)
            {
                if (!items.TryGetValue(t.From, out var row))
                {
                    continue;
                }
                if (ToItem(row, []).Stamp != t.Stamp)
                {
                    left++;  // changed while it was being moved: it goes with the next one
                    continue;
                }
                db.ShoppingItems.Remove(row);
                Hiding.Forget(db, RecordKinds.Shopping, row.Id);
                Went(db, MovedKind.Shopping, t.From, to, t.To);
            }
            foreach (var t in r.Playbooks)
            {
                if (db.Playbooks.Find(Number(t.From)) is { Removed: false } playbook)
                {
                    playbook.Removed = true;
                    Went(db, MovedKind.Playbook, t.From, to, t.To);
                }
            }
            if (r.Shopping)
            {
                left += items.Keys.Except(r.Items.Select(t => t.From)).Count();  // added meanwhile
                Went(db, MovedKind.List, ShoppingList, to, ShoppingList);
            }
            foreach (var list in r.Lists)
            {
                Went(db, MovedKind.List, list, to, list);
            }
            db.SaveChanges();
            all.Commit();
        }
        var c = instance.Config.Connectors;
        var after = Without(c, r);
        instance.Update(x => x with { Connectors = after });
        foreach (var gone in c.Ical.Except(after.Ical))
        {
            secrets.Delete(gone.Secret);
        }
        if (after.HomeAssistantUrl is null && c.HomeAssistantUrl is not null)
        {
            secrets.Delete(WorkspaceSecrets.HomeAssistant);
        }
        return new SetupResult(new JsonObject { ["ok"] = true, ["left"] = left },
            Restart: r.Home || r.Lists.Count + r.Calendars.Count + r.Feeds.Count > 0 || r.Shopping && c.ShoppingInbox is not null);
    }

    private static void Went(EngineDb db, MovedKind kind, string local, string to, string there)
    {
        var row = db.Moved.FirstOrDefault(m => m.Out && m.Kind == kind && m.Local == local)
            ?? db.Moved.Add(new MovedThing { Out = true, Kind = kind, Local = local, Workspace = to, There = there }).Entity;
        (row.Workspace, row.There, row.At) = (to, there, DateTimeOffset.Now);
    }

    private static WorkspaceConnectors Without(WorkspaceConnectors c, Receipt r)
    {
        var gone = r.Calendars.ToHashSet();
        var after = c with
        {
            Calendars = [.. c.Calendars.Where(x => !gone.Contains(x))],
            Birthdays = [.. c.Birthdays.Where(x => !gone.Contains(x))],
            SharedCalendars = c.SharedCalendars.Select(s => (s.Key, Ids: s.Value.Where(x => !gone.Contains(x)).ToList())).Where(s => s.Ids.Count > 0)
                .ToDictionary(s => s.Key, s => s.Ids),
            TodoLists = c.TodoLists.Where(l => !r.Lists.Contains(l.Key)).ToDictionary(l => l.Key, l => l.Value),
            People = r.Home ? [] : c.People,
            HomeControl = c.HomeControl && !r.Home,
            ShoppingInbox = r.Shopping ? null : c.ShoppingInbox,
            Ical = [.. c.Ical.Where(i => !r.Feeds.Contains(i.Name))],
        };
        // Nothing left to read there: it doesn't keep a key to the house.
        return after.HomeControl || after.ShoppingInbox is not null || CalendarsOf(after).Count + after.TodoLists.Count + after.People.Count > 0
            ? after : after with { HomeAssistantUrl = null };
    }

    // ---- where something went ------------------------------------------------------------------------------------------------

    /// <summary>
    /// Where a change to the shopping list or a to-do list goes, when what it's about moved from here; null: it's still here
    /// (or never was). <paramref name="id"/>: the shopping item it's about, for a change to one.
    /// </summary>
    public static (string Workspace, long? Id)? WentTo(DeltaOptions options, string? list, long? id)
    {
        if (!options.Engine || list is not { Length: > 0 })
        {
            return null;
        }
        list = WhereThingsGo.IsShopping(list) ? ShoppingList : list.Trim().ToLowerInvariant();
        using var db = EngineDb.Open(options);
        if (id is not { } item)
        {
            return db.Moved.AsNoTracking().FirstOrDefault(m => m.Out && m.Kind == MovedKind.List && m.Local == list) is { } whole ? (whole.Workspace, null) : null;
        }
        var local = Text(item);
        return db.Moved.AsNoTracking().FirstOrDefault(m => m.Out && m.Kind == MovedKind.Shopping && m.Local == local) is { } went
            ? (went.Workspace, Number(went.There)) : null;
    }

    /// <summary>The database and the settings as they are now, beside it: what the move changes can be looked up, or put back by hand.</summary>
    private void Backup(string other)
    {
        using var db = EngineDb.Open(engine());
        var folder = Path.Combine(instance.DataDirectory, "database-backups");
        Directory.CreateDirectory(folder);
        var name = Path.Combine(folder, $"before-move-{other}-{DateTime.UtcNow:yyyyMMdd-HHmmssfff}");
        var file = name + ".db";
        db.Database.ExecuteSql($"VACUUM INTO {file}");
        File.Copy(Path.Combine(instance.DataDirectory, "workspace.json"), name + ".json");  // holds no secrets
    }
}
