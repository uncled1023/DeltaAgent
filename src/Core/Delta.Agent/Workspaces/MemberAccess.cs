using System.Text.Json;
using System.Text.Json.Nodes;
using Delta.Agent;
using Delta.Agent.Picture;

namespace Delta.Workspaces;

/// <summary>
/// The parts of a shared workspace a member may be let into, each off, see or change (docs/architecture/household.md,
/// "Accounts and access").
/// </summary>
public static class Areas
{
    /// <summary>Lights, plugs, TVs, the thermostat, who's home.</summary>
    public const string Home = "home";

    /// <summary>Locks, doors, covers, and everything else a guest may not touch. Only as far as <see cref="Home"/> goes too.</summary>
    public const string Locks = "locks";

    /// <summary>The shopping list, and packages.</summary>
    public const string Shopping = "shopping";

    /// <summary>Lists, to-dos, notes, facts about the house, and goals the others share.</summary>
    public const string Lists = "lists";

    /// <summary>Calendars, bookings and trips.</summary>
    public const string Calendars = "calendars";

    public const string Money = "money";

    public static readonly IReadOnlyList<string> All = [Home, Locks, Shopping, Lists, Calendars, Money];

    public const string Off = "off";
    public const string See = "see";
    public const string Change = "change";

    /// <summary>The levels from least to most.</summary>
    public static readonly IReadOnlyList<string> Levels = [Off, See, Change];

    /// <summary>How much a level lets through: an unknown one is off.</summary>
    public static int Rank(string? level) => Math.Max(0, Levels.ToList().IndexOf(level ?? Off));

    /// <summary>The area as a member reads it in a refusal.</summary>
    public static string Title(string area) => area switch
    {
        Home => "home control",
        Locks => "locks and doors",
        _ => area,
    };
}

/// <summary>
/// What one member may see and do in a shared workspace. The workspace asks this before it sends that member's Delta a
/// record and before it does anything their Delta asks for, so neither their Delta nor its model is what enforces it. What
/// isn't in an area here (mail, texts, people, health, what the workspace learned, how it runs) is no member's: something
/// new has to be put in an area before a member gets it.
/// </summary>
public sealed class MemberAccess(IReadOnlyDictionary<string, string>? levels)
{
    public static readonly MemberAccess None = new(null);

    private int Rank(string area) => levels is not null && levels.TryGetValue(area, out var level) ? Areas.Rank(level) : 0;

    /// <summary>Whether they may see <paramref name="area"/>, or with <paramref name="change"/>, change what's in it.</summary>
    public bool May(string? area, bool change = false)
    {
        var need = change ? 2 : 1;
        return area is not null && Rank(area) >= need && (area != Areas.Locks || Rank(Areas.Home) >= need);
    }

    /// <summary>Whether they may see anything at all.</summary>
    public bool Any => Areas.All.Any(a => May(a));

    // ---- records and what's done to them ---------------------------------------------------------------------------------

    /// <summary>The area a finding is in, by its kind; null: no member's.</summary>
    public static string? AreaOf(InsightKind kind) => kind switch
    {
        InsightKind.HomeBattery or InsightKind.HomeSafety or InsightKind.HomeAwayLights => Areas.Home,
        InsightKind.HomeOpen => Areas.Locks,
        InsightKind.DeliveryAway or InsightKind.PackagePickup or InsightKind.PackageProblem or InsightKind.PackageAddress => Areas.Shopping,
        InsightKind.ScheduleConflict or InsightKind.AwayConflict or InsightKind.TripLodging or InsightKind.Birthday or InsightKind.TravelTime
            or InsightKind.CheckIn or InsightKind.TheirClash => Areas.Calendars,
        InsightKind.Money or InsightKind.Budget or InsightKind.CashPlan or InsightKind.Finance => Areas.Money,
        _ => null,
    };

    /// <summary>The area a kind of record is in; null: no member's, or (a finding) it depends on the record.</summary>
    public static string? AreaOf(string recordKind) => recordKind switch
    {
        RecordKinds.Loop or RecordKinds.Note or RecordKinds.HouseFact or RecordKinds.SharedGoal => Areas.Lists,
        RecordKinds.Event or RecordKinds.Shared or RecordKinds.Booking or RecordKinds.SharedPerson => Areas.Calendars,
        RecordKinds.Package => Areas.Shopping,
        RecordKinds.Transaction => Areas.Money,
        _ => null,
    };

    /// <summary>Whether <paramref name="record"/> may go to their Delta.</summary>
    public bool Sees(PictureRecord record) => record.Kind switch
    {
        RecordKinds.Sharing => May(record.Id.Local),
        RecordKinds.Insight when (string?)record.Structure["kind"] == OutboxProjector.Notify => IsFor(record.Structure["areas"]),
        RecordKinds.Insight => May(EnumText.Parse<InsightKind>((string?)record.Structure["kind"]) is { } kind ? AreaOf(kind) : null),
        _ => May(AreaOf(record.Kind)),
    };

    /// <summary>
    /// Whether a notification is for them: everyone who may see all it's about. One that doesn't say what it's about, or is
    /// about something that's no member's, is only for whoever runs the workspace.
    /// </summary>
    private bool IsFor(JsonNode? areas) => areas is JsonArray { Count: > 0 } about
        && about.All(a => a is JsonValue v && v.TryGetValue<string>(out var area) && May(area));

    /// <summary>
    /// Whether any record of a kind could be theirs to see: what was sent of one that couldn't is taken back, even while its
    /// source can't be read.
    /// </summary>
    public bool SeesKind(string recordKind) => recordKind is RecordKinds.Insight or RecordKinds.Sharing ? Any : May(AreaOf(recordKind));

    /// <summary>
    /// Why they may not do <paramref name="command"/>; null when they may. <paramref name="insight"/> says what kind of
    /// finding one is (null: there's none).
    /// </summary>
    public string? Refuses(ItemCommand command, Func<long, InsightKind?> insight)
    {
        string? area = null;
        if (ItemId.TryParse(command.Target, out var target))
        {
            area = target.Kind != RecordKinds.Insight ? AreaOf(target.Kind)
                : long.TryParse(target.Local, out var id) && insight(id) is { } kind ? AreaOf(kind) : null;
        }
        return May(area, change: true) ? null : NotYours(area, change: true);
    }

    // ---- its tools -------------------------------------------------------------------------------------------------------

    private static readonly IReadOnlyDictionary<string, string> ToolAreas = Table(
        (Areas.Shopping, ["shoppingList", "addShopping", "gotShopping", "removeShopping", "packages", "pickedUp"]),
        (Areas.Lists, ["getTodos", "addTodo", "completeTodo", "openLoops", "trackLoop", "closeLoop", "whoDoesLoop", "searchNotes", "recentNotes", "readNote", "saveNote", DeltaTools.HouseMemory]),
        (Areas.Calendars, ["getCalendarEvents", "createCalendarEvent", "updateCalendarEvent", "deleteCalendarEvent", "theirCalendar", "freeEvenings", "trips"]),
        (Areas.Money, ["spending", "finances", "cashPlan", "cardPayoff", "moneyHistory", "cardTerms", "monarch"]));

    private static Dictionary<string, string> Table(params (string Area, string[] Names)[] rows) =>
        rows.SelectMany(r => r.Names.Select(n => (n, r.Area))).ToDictionary(p => p.n, p => p.Area, StringComparer.Ordinal);

    private static bool IsShopping(string? list) => WhereThingsGo.IsShopping(list);

    /// <summary>Whether they may use a tool at all (what it's asked is checked when it's used, <see cref="Tool"/>).</summary>
    public bool MayUse(string tool)
    {
        var change = !ToolAccess.OnlyReads(tool);
        return tool == "homeControl" ? May(Areas.Locks, change: true)
            : HomeTools.IsHaName(tool) ? May(Areas.Locks, change) || May(Areas.Home, change) && GuestHouse.May(tool)
            : ToolAreas.TryGetValue(tool, out var area) && May(area, change);
    }

    /// <summary>
    /// A tool as they may use it: its input, and what they're shown of its answer; or why not. Without the locks, Home
    /// Assistant is only told of the kinds of device a guest may see and change (<see cref="GuestHouse"/>).
    /// </summary>
    public (IReadOnlyDictionary<string, JsonElement> Input, Func<string, string> Shown, string? Problem) Tool(string tool,
        IReadOnlyDictionary<string, JsonElement> input)
    {
        static string Whole(string output) => output;
        var change = !ToolAccess.OnlyReads(tool);
        if (!MayUse(tool))
        {
            return (input, Whole, NotYours(tool == "homeControl" ? Areas.Locks : HomeTools.IsHaName(tool) ? May(Areas.Home, change) ? Areas.Locks : Areas.Home
                : ToolAreas.GetValueOrDefault(tool), change));
        }
        if (HomeTools.IsHaName(tool) && !May(Areas.Locks, change))
        {
            return GuestHouse.Limited(tool, input) is { } limited ? (limited, output => GuestHouse.Shown(tool, output), null)
                : (input, Whole, NotYours(Areas.Locks, change));
        }
        if (tool is "getTodos" or "addTodo" or "completeTodo" && input.TryGetValue("list", out var list) && IsShopping(list.ToString())
            && !May(Areas.Shopping, change))
        {
            return (input, Whole, NotYours(Areas.Shopping, change));
        }
        return (input, Whole, null);
    }

    // ---- its pages -------------------------------------------------------------------------------------------------------

    /// <summary>The page a device's offline changes go to: each change is checked by itself (<see cref="MaySync"/>).</summary>
    public const string SyncPage = "/api/sync/engine";

    /// <summary>What someone shared of their money: whoever they are and whatever they may see now, they may take back their own.</summary>
    public const string SharedMoneyPage = "/api/shared-money";

    /// <summary>
    /// The calendars someone shared of their own, and the changes others ask of them: theirs to give, change and take back,
    /// whoever may only look at the house's too. Whether they may change someone else's (<c>/ask</c>) is its owner's to say, and
    /// looked at there (<see cref="Delta.Agent.HouseCalendars.AskAsync"/>).
    /// </summary>
    public const string SharedCalendarsPage = "/api/shared-calendars";

    /// <summary>The same for the trips and plans someone shared.</summary>
    public const string SharedTripsPage = "/api/shared-trips";

    /// <summary>The same for the packages someone shared.</summary>
    public const string SharedDeliveriesPage = "/api/shared-deliveries";

    /// <summary>The same for the people someone shared from their contacts: birthdays are for whoever may see calendars.</summary>
    public const string SharedPeoplePage = "/api/shared-people";

    /// <summary>
    /// The same for the goals someone shared, for whoever may see lists. Whether they may change someone else's (<c>/ask</c>) is
    /// its owner's to say, and looked at there (<see cref="Delta.Agent.HouseGoals.AskAsync"/>).
    /// </summary>
    public const string SharedGoalsPage = "/api/shared-goals";

    /// <summary>The page with every list at once: only theirs are shown (<see cref="Lists"/>).</summary>
    public const string ListsPage = "/api/offline/lists";

    /// <summary>
    /// The area a page is in; null: no member's. Longer paths come first: a page that reads mail, or shows the message
    /// something came from, isn't anyone's even though what's around it is.
    /// </summary>
    private static readonly (string Path, string? Area)[] Pages =
    [
        ("/api/loops/ingest", null),
        ("/api/loops/*/quote", null),
        ("/api/loops", Areas.Lists),
        ("/api/captures/events", Areas.Calendars),
        ("/api/captures", Areas.Lists),
        ("/api/house-facts", Areas.Lists),
        ("/api/packages/scan", null),
        ("/api/packages", Areas.Shopping),
        ("/api/shopping", Areas.Shopping),
        ("/api/transactions", Areas.Money),
        (Hiding.MoneyPage, Areas.Money),
        (Hiding.PackagesPage, Areas.Shopping),
        (Hiding.PlansPage, Areas.Calendars),
        (Hiding.ListsPage, Areas.Lists),
        ("/api/bookings", Areas.Calendars),
        ("/api/spending", Areas.Money),
        ("/api/cashplan", Areas.Money),
        ("/api/cards", Areas.Money),
        ("/api/budget", Areas.Money),
        (SharedMoneyPage, Areas.Money),
        (SharedCalendarsPage, Areas.Calendars),
        (SharedTripsPage, Areas.Calendars),
        (SharedDeliveriesPage, Areas.Shopping),
        (SharedPeoplePage, Areas.Calendars),
        (SharedGoalsPage, Areas.Lists),
    ];

    /// <summary>Why they may not open a page or send it something; null when they may.</summary>
    public string? RefusesPage(string method, string path)
    {
        var change = !method.Equals("GET", StringComparison.OrdinalIgnoreCase);
        var plain = Plain(path);
        if (plain.Contains('%') || plain.Contains("..", StringComparison.Ordinal) || plain.Contains("//", StringComparison.Ordinal) || plain.Contains('\\'))
        {
            return NotYours(null, change);
        }
        if (plain is SharedMoneyPage or SharedCalendarsPage or SharedTripsPage or SharedDeliveriesPage or SharedPeoplePage or SharedGoalsPage && method.Equals("DELETE", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        if (new[] { SharedCalendarsPage, SharedTripsPage, SharedDeliveriesPage, SharedPeoplePage, SharedGoalsPage }.Any(p => plain == p || plain.StartsWith($"{p}/", StringComparison.Ordinal)))
        {
            change = false;
        }
        if (plain == SyncPage && change)
        {
            return Areas.All.Any(a => May(a, change: true)) ? null : NotYours(null, change: true);
        }
        if (plain == ListsPage && !change)
        {
            return May(Areas.Lists) || May(Areas.Shopping) ? null : NotYours(Areas.Lists, change: false);
        }
        var parts = plain.Split('/');
        var area = Pages.FirstOrDefault(p => Under(parts, p.Path.Split('/'))).Area;
        return May(area, change) ? null : NotYours(area, change);
    }

    /// <summary>A path as the pages' own routing reads it: decoded, in any case, with or without a slash at the end.</summary>
    public static string Plain(string path) => Uri.UnescapeDataString(path).TrimEnd('/').ToLowerInvariant();

    /// <summary>Whether a path is <paramref name="page"/> or below it (<c>*</c>: any one part).</summary>
    private static bool Under(string[] path, string[] page) =>
        path.Length >= page.Length && page.Zip(path).All(p => p.First == "*" || p.First == p.Second);

    /// <summary>Whether they may make one of a device's offline changes (<see cref="SyncOp"/>).</summary>
    public bool MaySync(string? kind, JsonNode? data) => May(kind switch
    {
        "todo.add" when IsShopping(data is JsonObject o && o["list"] is JsonValue v && v.TryGetValue<string>(out var list) ? list : null) => Areas.Shopping,
        "todo.add" or "loop.add" or "loop.status" or "loop.due" or "loop.deadline" or "loop.snooze" => Areas.Lists,
        "shopping.add" or "shopping.status" or "shopping.edit" or "shopping.got" or "shopping.dismiss" => Areas.Shopping,
        _ => null,
    }, change: true);

    /// <summary>Of every list (<see cref="ListsPage"/>), the ones they may see.</summary>
    public JsonObject Lists(JsonObject every) => new(every.Where(l => May(IsShopping(l.Key) ? Areas.Shopping : Areas.Lists))
        .Select(l => KeyValuePair.Create(l.Key, l.Value?.DeepClone())));

    /// <summary>Of what could be done at a store, what they may see. Never a gift: it may be for them.</summary>
    public IEnumerable<Errand> Errands(IEnumerable<Errand> all) => all.Where(e =>
        e.Why is Delta.Agent.Errands.ShoppingWhy or Delta.Agent.Errands.AgainWhy ? May(Areas.Shopping)
        : e.Why != Delta.Agent.Errands.GiftWhy && May(Areas.Lists));

    /// <summary>Said to their Delta, which tells them.</summary>
    public string NotYours(string? area, bool change) => area is null ? "That isn't shared with you here."
        : May(area) && change ? $"You may see {Areas.Title(area)} here, but not change it."
        : $"You don't have access to {Areas.Title(area)} here.";
}

/// <summary>Someone whose Delta a shared workspace connects to, and what they may see and do there now.</summary>
/// <param name="Access">Read each time: a change to it counts from the next thing sent or asked.</param>
public sealed record Member(string Id, string Name, Func<MemberAccess> Access)
{
    /// <summary>
    /// Who asked for a change, as their Delta said, with their name on the device: a workspace several people share would
    /// otherwise log everyone's changes alike. Which member it is comes from the connection, whatever their Delta said.
    /// </summary>
    public JsonObject Stamp(JsonNode? by)
    {
        var stamped = by is JsonObject said ? (JsonObject)said.DeepClone() : [];
        stamped["person"] = Id;
        var device = stamped["device"] is JsonValue v && v.TryGetValue<string>(out var text) ? text : "";
        stamped["device"] = device.Length > 0 ? $"{Name}: {device}" : Name;
        return stamped;
    }
}
