using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Delta.Agent.Data;
using Delta.Workspaces;
using Microsoft.EntityFrameworkCore;

namespace Delta.Agent.Picture;

/// <summary>What one person at home sees of one of the user's own calendars: chosen by the user, never by the model.</summary>
[Logged("calendarShare", "Calendar shared at home", nameof(Name))]
[Index(nameof(Workspace), nameof(Calendar), nameof(Person), IsUnique = true)]
public sealed class StoredCalendarShare
{
    [Key]
    public long Id { get; set; }

    /// <summary>The user's own workspace that reads it.</summary>
    public string Workspace { get; set; } = "";

    /// <summary>The calendar, as its events name it.</summary>
    public string Calendar { get; set; } = "";

    /// <summary>What it was called when it was shared.</summary>
    public string Name { get; set; } = "";

    /// <summary>Who it's shared with, by id; "" for whoever runs the install.</summary>
    public string Person { get; set; } = "";

    /// <summary>What they see (<see cref="CalendarLevels"/>).</summary>
    public string Level { get; set; } = "";

    /// <summary>Whether its events can be moved and removed from here, not only added to.</summary>
    public bool Edits { get; set; }
}

/// <summary>
/// An event on a shared calendar that some or all of the others don't see. It never reaches the house for them. Kept by what it
/// is, like <see cref="HiddenThing"/>, and not in the change log.
/// </summary>
public sealed class PrivateEvent
{
    public long Id { get; set; }

    public string Title { get; set; } = "";

    public DateTimeOffset Start { get; set; }

    /// <summary>From whom, by id; null: everyone at home.</summary>
    public List<string>? From { get; set; }

    /// <summary>The day they see it again; null: until the user shows it.</summary>
    public DateOnly? Until { get; set; }

    public bool Is(string title, DateTimeOffset start) => new HiddenThing { Kind = RecordKinds.Event, Title = Title, Start = Start }.Is(title, start);
}

/// <summary>Something another person at home changed on the user's own calendar, for the change log.</summary>
[Logged("calendarChange", "Your calendar changed by someone at home", nameof(What), Fixed = "It's on your calendar: change it there.")]
public sealed class StoredCalendarChange
{
    public long Id { get; set; }

    public string By { get; set; } = "";

    public string What { get; set; } = "";

    public string Calendar { get; set; } = "";

    public DateTimeOffset At { get; set; }
}

/// <param name="Levels">What each person sees of it, by id; whoever isn't in it sees nothing.</param>
public sealed record CalendarChoice(string Id, Dictionary<string, string>? Levels);

/// <summary>What's shared from one workspace from now on, all of it.</summary>
public sealed record CalendarShareRequest(string? Workspace, List<CalendarChoice>? Calendars);

/// <summary>
/// The user's own calendars shared at home, one by one and person by person (docs/architecture/household.md, "Sharing your own
/// calendar"). This is their Delta's side: it keeps what they picked, sends the house a copy that follows their calendar, with
/// no more in it than somebody there may see, and makes the changes that those who may ask for. Neither workspace knows of the other.
/// </summary>
public sealed class CalendarShares(DeltaOptions options, WorkspaceHub hub, EngineForward forward, SharingView sharing, PictureStore picture, ILogger<CalendarShares> log) : Job
{
    /// <summary>How often the user's own is looked at for something new. It's the picture that's looked at, not the calendar.</summary>
    public static readonly TimeSpan Every = TimeSpan.FromSeconds(15);

    /// <summary>How soon a change that's asked for is seen: someone waits for it.</summary>
    public static readonly TimeSpan Listen = TimeSpan.FromSeconds(1);

    /// <summary>The house is told again after this even when nothing is new: it may have been put back to an earlier day.</summary>
    public static readonly TimeSpan Again = TimeSpan.FromHours(6);

    private static readonly JsonSerializerOptions Web = JsonSerializerOptions.Web;

    private readonly TimeZoneInfo _zone = TimeZoneInfo.FindSystemTimeZoneById(options.You.TimeZone);
    private readonly SemaphoreSlim _one = new(1, 1);
    private string? _told;
    private DateTimeOffset _toldAt;
    private DateTimeOffset _looked;
    private string? _problem;

    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/calendar-shares", async (CalendarShares shares, CancellationToken ct) => Results.Ok(await shares.StateAsync(ct)));
        api.MapPut("/calendar-shares", async (CalendarShareRequest request, CalendarShares shares, CancellationToken ct) =>
        {
            var (error, moving) = await shares.ChooseAsync(request, ct);
            return error is null ? Results.Ok(new { ok = true, moving }) : Results.BadRequest(new { error });
        });
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ChangesAsync(stoppingToken);
                await PassAsync(stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                log.LogWarning(ex, "Keeping shared calendars the same failed; trying again shortly.");
            }
            await Task.Delay(Listen, stoppingToken);
        }
    }

    // ---- what the user picks ---------------------------------------------------------------------------------------------

    public List<StoredCalendarShare> All()
    {
        using var db = DeltaDb.Open(options);
        return [.. db.CalendarShares.AsNoTracking().OrderBy(s => s.Name).ThenBy(s => s.Id)];
    }

    /// <summary>Who else at home may see calendars.</summary>
    private List<HousePerson> With => options.HasHouse ? [.. sharing.Among(options.House, Areas.Calendars)] : [];

    /// <summary>Why nothing more can be shared now; null when it can.</summary>
    private string? WhyNot() => !options.HasHouse ? "The house needs a workspace of its own first."
        : With.Count == 0 ? "Nobody else at home may see calendars yet. Whoever runs the server turns that on in Settings, under People." : null;

    private List<string> Sources() => [.. hub.Linked().Where(w => w.Open && w.Name != options.House).Select(w => w.Name)
        .OrderBy(w => WhereThingsGo.Order(options, w)).ThenBy(w => w, StringComparer.Ordinal)];

    /// <summary>What there is to share, and what's shared with whom, for the page that asks.</summary>
    public async Task<JsonObject> StateAsync(CancellationToken ct)
    {
        var chosen = All();
        var workspaces = new JsonArray();
        foreach (var name in Sources())
        {
            var mine = chosen.Where(s => s.Workspace == name).ToList();
            var there = hub.Online(name) ? (await SourceAsync(name, ct)).Calendars ?? [] : [];
            var calendars = new JsonArray();
            // Shared, and not there now (it was disconnected, the workspace is off): it can still be stopped.
            foreach (var c in there.Concat(mine.Where(s => there.All(t => t.Id != s.Calendar)).DistinctBy(s => s.Calendar).Select(s => new OwnCalendar(s.Calendar, s.Name, false, false))))
            {
                calendars.Add(new JsonObject
                {
                    ["id"] = c.Id, ["name"] = c.Name, ["adds"] = c.Adds, ["edits"] = c.Edits, ["missing"] = there.All(t => t.Id != c.Id),
                    ["levels"] = new JsonObject(mine.Where(s => s.Calendar == c.Id).Select(s => KeyValuePair.Create(s.Person, (JsonNode?)s.Level))),
                });
            }
            if (calendars.Count > 0)
            {
                workspaces.Add(new JsonObject { ["workspace"] = name, ["calendars"] = calendars });
            }
        }
        return new JsonObject
        {
            ["house"] = options.HasHouse ? options.House : null,
            ["with"] = new JsonArray([.. With.Select(p => (JsonNode)new JsonObject { ["id"] = p.Id, ["name"] = p.Said })]),
            ["why"] = WhyNot(), ["workspaces"] = workspaces, ["problem"] = _problem,
        };
    }

    private async Task<(List<OwnCalendar>? Calendars, string? Problem)> SourceAsync(string workspace, CancellationToken ct)
    {
        var (status, body, problem) = await forward.SendAsync(workspace, "GET", "/api/calendar-source", null, ct);
        return status == 200 && body?["calendars"]?.Deserialize<List<OwnCalendar>>(Web) is { } list ? (list, null)
            : (null, problem ?? (status == 404 ? "That workspace doesn't know how to do this yet: update it first." : "The calendars can't be read right now."));
    }

    /// <summary>The user picked who sees what of one workspace's calendars. <c>Moving</c>: it's on its way.</summary>
    public async Task<(string? Error, bool Moving)> ChooseAsync(CalendarShareRequest request, CancellationToken ct)
    {
        if (request.Workspace is not { } workspace || !Sources().Contains(workspace))
        {
            return ("That isn't one of your own workspaces.", false);
        }
        var had = All().Where(s => s.Workspace == workspace).ToList();
        var want = (request.Calendars ?? []).SelectMany(c => (c.Levels ?? []).Select(l => (Calendar: c.Id, Person: l.Key, Level: l.Value))).ToList();
        if (want.Any(w => !CalendarLevels.All.Contains(w.Level)) || want.DistinctBy(w => (w.Calendar, w.Person)).Count() != want.Count)
        {
            return ("Say for each person what they see: busy, details or change.", false);
        }
        var fresh = want.Where(w => !had.Any(s => s.Calendar == w.Calendar && s.Person == w.Person && s.Level == w.Level)).ToList();
        List<OwnCalendar> there = [];
        if (fresh.Count > 0)
        {
            if (WhyNot() is { } why)
            {
                return (why, false);
            }
            var with = With;
            if (fresh.Any(w => with.All(p => p.Id != w.Person)))
            {
                return ("That isn't someone at home who may see calendars.", false);
            }
            var (list, problem) = await SourceAsync(workspace, ct);
            if (list is null)
            {
                return (problem, false);
            }
            there = list;
            if (fresh.Any(w => there.All(c => c.Id != w.Calendar)))
            {
                return ("That calendar isn't there any more.", false);
            }
            if (fresh.FirstOrDefault(w => w.Level == CalendarLevels.Change && !there.First(c => c.Id == w.Calendar).Adds) is { Calendar: not null } readOnly)
            {
                return ($"{there.First(c => c.Id == readOnly.Calendar).Name} can only be read, so nobody can change it from here.", false);
            }
        }
        using (var db = DeltaDb.Open(options))
        {
            foreach (var row in db.CalendarShares.Where(s => s.Workspace == workspace).ToList())
            {
                if (want.FirstOrDefault(w => w.Calendar == row.Calendar && w.Person == row.Person) is not { Level: { } level })
                {
                    db.CalendarShares.Remove(row);
                    continue;
                }
                row.Level = level;
                if (there.FirstOrDefault(c => c.Id == row.Calendar) is { } now)
                {
                    (row.Name, row.Edits) = (now.Name, now.Edits);
                }
            }
            db.CalendarShares.AddRange(fresh.Where(w => !had.Any(s => s.Calendar == w.Calendar && s.Person == w.Person)).Select(w => (w, Is: there.First(c => c.Id == w.Calendar)))
                .Select(x => new StoredCalendarShare { Workspace = workspace, Calendar = x.w.Calendar, Name = x.Is.Name, Person = x.w.Person, Level = x.w.Level, Edits = x.Is.Edits }));
            db.SaveChanges();
        }
        return (null, !await NowAsync(ct));
    }

    /// <summary>Carries it over at once, while the user waits a little. Whether it's there.</summary>
    private async Task<bool> NowAsync(CancellationToken ct)
    {
        var run = Task.Run(() => PassAsync(CancellationToken.None, force: true), CancellationToken.None);
        _ = run.ContinueWith(t => log.LogWarning(t.Exception, "Sharing calendars stopped; it's carried on with shortly."), TaskContinuationOptions.OnlyOnFaulted);
        return await Task.WhenAny(run, Task.Delay(Shares.Patience, ct)) == run && run.IsCompletedSuccessfully && run.Result;
    }

    // ---- the copy at home ------------------------------------------------------------------------------------------------

    /// <summary>What the house calls one of the user's calendars: always the same, and saying nothing of where it is.</summary>
    private static string At(string workspace, string calendar) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{workspace}\n{calendar}")))[..16];

    /// <summary>One round: what's at home is what's picked, and as it is now. Whether the house has it so.</summary>
    public async Task<bool> PassAsync(CancellationToken ct, bool force = false)
    {
        await _one.WaitAsync(ct);
        try
        {
            var now = DateTimeOffset.UtcNow;
            if (!options.HasHouse || !force && now - _looked < Every)
            {
                return false;
            }
            _looked = now;
            if (!hub.Online(options.House))
            {
                return false;
            }
            var given = Given();
            var sent = JsonSerializer.SerializeToNode(new SharedCalendarsRequest(given), Web)!;
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sent.ToJsonString())));
            if (hash == _told && now - _toldAt < Again)
            {
                return true;
            }
            // Told once each time Delta starts too: what was stopped while the house was off goes.
            var (status, answer, problem) = given.Count == 0 ? await forward.SendAsync(options.House, "DELETE", MemberAccess.SharedCalendarsPage, null, ct)
                : await forward.SendAsync(options.House, "PUT", MemberAccess.SharedCalendarsPage, sent, ct);
            if (status == 200 || given.Count == 0 && status == 404)
            {
                (_told, _toldAt, _problem) = (hash, now, null);
                return true;
            }
            _problem = problem ?? (string?)(answer as JsonObject)?["error"] ?? (status == 404 ? "The house's workspace doesn't know how to do this yet: update it first." : $"The house wouldn't take it (HTTP {status}).");
            log.LogInformation("Shared calendars aren't up to date at home: {Why}", _problem);
            return false;
        }
        finally
        {
            _one.Release();
        }
    }

    /// <summary>Everything that's shared, as the house gets it: no title, place or event that nobody there may see.</summary>
    private List<HandedCalendar> Given()
    {
        var with = With.Select(p => p.Id).ToHashSet(StringComparer.Ordinal);
        var shares = All().Where(s => with.Contains(s.Person)).ToList();
        var sources = shares.Count > 0 ? Sources() : [];
        var hidden = shares.Count > 0 ? Private() : [];
        var given = new List<HandedCalendar>();
        foreach (var source in shares.Where(s => sources.Contains(s.Workspace)).GroupBy(s => s.Workspace))
        {
            var records = picture.Records(RecordKinds.Event, source.Key).Where(r => !r.Deleted && r.Content is not null).ToList();
            foreach (var calendar in source.GroupBy(s => s.Calendar))
            {
                var levels = calendar.ToDictionary(s => s.Person, s => s.Level);
                var edits = calendar.Any(s => s.Edits);
                var events = new List<HandedEvent>();
                foreach (var r in records.Where(r => On(r).Contains(calendar.Key)))
                {
                    if (When(r) is not { } when)
                    {
                        continue;
                    }
                    var without = From(hidden, r, [.. levels.Keys]);
                    var see = levels.Where(l => !without.Contains(l.Key)).Select(l => l.Value).ToList();
                    if (see.Count == 0)
                    {
                        continue;
                    }
                    var tells = see.Any(CalendarLevels.Tells);
                    events.Add(new HandedEvent(edits && see.Contains(CalendarLevels.Change) && (string?)r.Content!["id"] is { Length: > 0 } ? r.Id.Local : null,
                        tells ? (string?)r.Content!["title"] : null, tells ? (string?)r.Content!["location"] : null, when.Start, when.End, when.AllDay,
                        without.Count > 0 ? without : null));
                }
                given.Add(new HandedCalendar(At(source.Key, calendar.Key), calendar.First().Name, levels, edits,
                    [.. events.OrderBy(e => e.Start).ThenBy(e => e.Title, StringComparer.Ordinal)]));
            }
        }
        return given;
    }

    /// <summary>The calendars an event is on.</summary>
    private static string[] On(PictureRecord r) => ((string?)r.Content?["calendar"] ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static (DateTimeOffset Start, DateTimeOffset End, bool AllDay)? When(PictureRecord r)
    {
        if ((bool?)r.Structure["allDay"] == true)  // a day is the same day wherever the house is
        {
            return DateTime.TryParse((string?)r.Structure["start"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var first)
                && DateTime.TryParse((string?)r.Structure["end"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var last)
                ? (new DateTimeOffset(DateTime.SpecifyKind(first, DateTimeKind.Unspecified), TimeSpan.Zero),
                    new DateTimeOffset(DateTime.SpecifyKind(last, DateTimeKind.Unspecified), TimeSpan.Zero), true) : null;
        }
        return (long?)r.Structure["startUtc"] is { } start && (long?)r.Structure["endUtc"] is { } end
            ? (DateTimeOffset.FromUnixTimeMilliseconds(start), DateTimeOffset.FromUnixTimeMilliseconds(end), false) : null;
    }

    // ---- one event that some of them don't see ---------------------------------------------------------------------------

    private List<PrivateEvent> Private()
    {
        var today = Days.Today;
        using var db = DeltaDb.Open(options);
        return [.. db.PrivateEvents.AsNoTracking().Where(e => e.Until == null || e.Until > today)];
    }

    /// <summary>Who of <paramref name="people"/> doesn't see an event.</summary>
    private static List<string> From(List<PrivateEvent> hidden, PictureRecord r, List<string> people) =>
        hidden.Count == 0 || StartOf(r) is not { } at ? []
            : [.. people.Where(p => hidden.Any(h => h.From?.Contains(p) != false && h.Is((string?)r.Content?["title"] ?? "", at)))];

    private static DateTimeOffset? StartOf(PictureRecord r) => (long?)r.Structure["startUtc"] is { } ms ? DateTimeOffset.FromUnixTimeMilliseconds(ms) : null;

    /// <summary>What each person at home sees of one of the user's own events, those it's kept from too.</summary>
    private static Dictionary<string, string> LevelsOf(PictureRecord r, List<StoredCalendarShare> shares)
    {
        var on = On(r);
        return shares.Where(s => s.Workspace == r.Id.Owner && on.Contains(s.Calendar)).GroupBy(s => s.Person)
            .ToDictionary(p => p.Key, p => p.MaxBy(s => Array.IndexOf(CalendarLevels.All, s.Level))!.Level);
    }

    /// <summary>
    /// Whether an event of the user's own is shared by its calendar, and from whom it's hidden; null when it isn't shared.
    /// </summary>
    public HideState? StateOf(ItemId id)
    {
        if (id.Kind != RecordKinds.Event || id.Owner == options.House || picture.Get(id) is not { Deleted: false, Content: not null } r)
        {
            return null;
        }
        var levels = LevelsOf(r, All());
        var others = levels.Count == 0 ? [] : With.Where(p => levels.ContainsKey(p.Id)).ToList();
        if (others.Count == 0)
        {
            return null;
        }
        var hidden = Private();
        var from = From(hidden, r, [.. others.Select(p => p.Id)]);
        if (from.Count == 0)
        {
            return new HideState(false, null, others);
        }
        var until = StartOf(r) is { } at ? hidden.FirstOrDefault(h => h.Is((string?)r.Content["title"] ?? "", at))?.Until : null;
        return new HideState(true, Hides.Say(others.Where(p => from.Contains(p.Id)).Select(p => p.Name), until), others, false, from, until.Iso());
    }

    /// <summary>Keeps one of the user's events from some or all of them, or shows it again. Why not, for the user.</summary>
    public async Task<string?> HideAsync(ItemId id, HideAsk ask, CancellationToken ct)
    {
        if (StateOf(id) is not { } state || picture.Get(id) is not { } r || StartOf(r) is not { } at)
        {
            return "Nobody else sees that one.";
        }
        var until = Days.Parse(ask.Until);
        if (!ask.Show && ask.Until is { Length: > 0 } && (until is null || until <= Days.Today))
        {
            return "Give a day after today (YYYY-MM-DD).";
        }
        if (ask.From?.Any(p => state.Others.All(o => o.Id != p)) == true)
        {
            return "That isn't someone who sees it.";
        }
        var title = (string?)r.Content?["title"] ?? "";
        using (var db = DeltaDb.Open(options))
        {
            db.PrivateEvents.RemoveRange(db.PrivateEvents.AsEnumerable().Where(h => h.Is(title, at)).ToList());
            if (!ask.Show)
            {
                db.PrivateEvents.Add(new PrivateEvent { Title = title, Start = at, From = ask.From is { Count: > 0 } from ? [.. from.Distinct()] : null, Until = until });
            }
            db.SaveChanges();
        }
        return await NowAsync(ct) ? null : "Saved, but the house can't be reached now: it's done there as soon as it can be.";
    }

    /// <summary>What to say of each of the user's own events, by its global id: who sees it at home. Null for one nobody does.</summary>
    public Func<string?, string?> Seen()
    {
        var shares = All();
        var with = shares.Count > 0 ? With : [];
        if (with.Count == 0)
        {
            return _ => null;
        }
        var hidden = Private();
        return gid =>
        {
            if (!ItemId.TryParse(gid, out var id) || id.Kind != RecordKinds.Event || shares.All(s => s.Workspace != id.Owner)
                || picture.Get(id) is not { Deleted: false, Content: not null } r)
            {
                return null;
            }
            var levels = LevelsOf(r, shares);
            var from = From(hidden, r, [.. levels.Keys]);
            string Names(Func<string, bool> which) => Doing.And([.. with.Where(p => levels.ContainsKey(p.Id) && which(p.Id)).Select(p => p.Said)]);
            var all = Names(p => !from.Contains(p) && CalendarLevels.Tells(levels[p]));
            var busy = Names(p => !from.Contains(p) && !CalendarLevels.Tells(levels[p]));
            var not = Names(from.Contains);
            var said = new List<string>();
            if (all.Length > 0)
            {
                said.Add($"shared with {all}");
            }
            if (busy.Length > 0)
            {
                said.Add($"busy times shared with {busy}");
            }
            if (not.Length > 0)
            {
                said.Add($"hidden from {not}");
            }
            return said.Count == 0 ? null : string.Join(", ", said) is var text ? char.ToUpperInvariant(text[0]) + text[1..] : null;
        };
    }

    // ---- changes the others ask for --------------------------------------------------------------------------------------

    /// <summary>Makes the changes to the user's calendars that wait at home, each once.</summary>
    public async Task ChangesAsync(CancellationToken ct)
    {
        if (!options.HasHouse || picture.Get(ItemId.Of(options.House, RecordKinds.Shared, HouseCalendarProjector.AskedLocal)) is not { Deleted: false, Content: { } asked }
            || !hub.Online(options.House))
        {
            return;
        }
        foreach (var id in (asked["ids"] as JsonArray ?? []).Select(n => (string?)n).OfType<string>())
        {
            // Started there first: stopped after this, it's never made twice.
            var page = $"{MemberAccess.SharedCalendarsPage}/asked/{Uri.EscapeDataString(id)}";
            var (status, body, _) = await forward.SendAsync(options.House, "POST", $"{page}/start", null, ct);
            if (status != 200 || body.Deserialize<CalendarAsk>(Web) is not { } ask)
            {
                continue;  // done already, or nobody waits for it any more
            }
            string? error;
            try
            {
                error = await MakeAsync(ask, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                log.LogWarning(ex, "A change to a shared calendar failed.");
                error = "It may not have been done. Look at the calendar before asking again.";
            }
            await forward.SendAsync(options.House, "POST", $"{page}/done", JsonSerializer.SerializeToNode(new CalendarAskDone(error), Web), ct);
        }
    }

    private async Task<string?> MakeAsync(CalendarAsk ask, CancellationToken ct)
    {
        // What's picked here decides, whatever the house still has.
        if (With.All(p => p.Id != ask.By)
            || All().FirstOrDefault(s => At(s.Workspace, s.Calendar) == ask.Calendar && s.Person == ask.By && s.Level == CalendarLevels.Change) is not { } share
            || !Sources().Contains(share.Workspace))
        {
            return "That calendar isn't shared with you to change any more.";
        }
        var (title, start, end) = (ask.Title, ask.Start, ask.End);
        string? eventId = null;
        var name = title ?? "";
        if (ask.Do != "add")
        {
            if (ask.Key is null || picture.Get(ItemId.Of(share.Workspace, RecordKinds.Event, ask.Key)) is not { Deleted: false, Content: not null } r || !On(r).Contains(share.Calendar)
                || When(r) is not { } when || (string?)r.Content["id"] is not { Length: > 0 } its || From(Private(), r, [ask.By]).Count > 0)
            {
                return "That event isn't there any more, or can't be changed from here.";
            }
            (eventId, name) = (its, (string?)r.Content["title"] ?? "");
            if (ask.Do == "change" && (start is not null || end is not null))
            {
                if (when.AllDay)
                {
                    return "It's an all-day event: its day can only be changed in the calendar itself.";
                }
                // Moved, it lasts as long as it did.
                end ??= start + (when.End - when.Start);
                start ??= when.Start;
                if (end <= start)
                {
                    return "It would end before it starts.";
                }
            }
        }
        var (status, body, problem) = await forward.SendAsync(share.Workspace, "POST", "/api/calendar-source/change",
            JsonSerializer.SerializeToNode(new CalendarChange(share.Calendar, ask.Do, eventId, title, start, end, ask.Location, ask.ByName), Web), ct);
        if (status != 200)
        {
            log.LogInformation("A change to a shared calendar wasn't made: {Why}", problem ?? (string?)(body as JsonObject)?["error"]);
            return (string?)(body as JsonObject)?["error"] ?? "The calendar can't be reached now.";
        }
        string Local(DateTimeOffset? at) => at is { } t ? TimeZoneInfo.ConvertTime(t, _zone).ToString("ddd MMM d h:mm tt", CultureInfo.InvariantCulture) : "";
        using var db = DeltaDb.Open(options);
        db.CalendarChanges.Add(new StoredCalendarChange
        {
            By = ask.ByName, Calendar = share.Name, At = DateTimeOffset.Now,
            What = ask.Do switch
            {
                "add" => $"{ask.ByName} added \"{name}\", {Local(start)}",
                "remove" => $"{ask.ByName} removed \"{name}\"",
                _ => $"{ask.ByName} changed \"{name}\"" + (start is null ? "" : $" to {Local(start)}") + (title is null ? "" : $", now \"{title}\"")
                    + (ask.Location is null ? "" : $", at {ask.Location}"),
            },
        });
        db.SaveChanges();
        return null;
    }

    // ---- changing someone else's -----------------------------------------------------------------------------------------

    private List<(string Person, string Name, List<(string Id, string Name)> Calendars)> Theirs() => !options.HasHouse ? [] :
        [.. picture.Records(RecordKinds.Shared, options.House)
            .Where(r => !r.Deleted && (string?)r.Structure["kind"] == "calendar" && r.Content?["adds"] is JsonArray { Count: > 0 })
            .Select(r => ((string?)r.Content!["person"] ?? "", (string?)r.Content["whose"] ?? "",
                ((JsonArray)r.Content["adds"]!).Select(a => ((string?)a?["id"] ?? "", (string?)a?["name"] ?? "")).ToList()))];

    /// <summary>Whether anyone at home lets the user change a calendar of theirs.</summary>
    public bool MayChangeTheirs => Theirs().Count > 0;

    /// <summary>Adds, moves or removes an event on a calendar someone else shares with the user to change. Whether it's done, and whose it is or why not.</summary>
    /// <param name="what">Words from the event's title, when it's there already.</param>
    /// <param name="day">Its day, when there are several.</param>
    public async Task<(bool Done, string Text)> ChangeTheirsAsync(string? who, string act, string? what, DateOnly? day, string? title, DateTime? start, DateTime? end,
        string? location, string? calendar, CancellationToken ct)
    {
        var all = Theirs();
        var said = who?.Trim() ?? "";
        var found = all.Where(t => t.Name.Equals(said, StringComparison.OrdinalIgnoreCase)).ToList();
        if (found.Count == 0 && said.Length > 0)
        {
            found = [.. all.Where(t => said.StartsWith(t.Name + " ", StringComparison.OrdinalIgnoreCase) || said.StartsWith(t.Name + "'", StringComparison.OrdinalIgnoreCase)
                || t.Name.StartsWith(said + " ", StringComparison.OrdinalIgnoreCase))];
        }
        if (found.Count != 1)
        {
            return (false, all.Count == 0 ? "Nobody shares a calendar the user may change."
                : $"The user may change a calendar of these people only: {string.Join(", ", all.Select(t => t.Name))}.");
        }
        var (person, name, calendars) = found[0];
        DateTimeOffset? Instant(DateTime? at) => at is { } t ? new DateTimeOffset(DateTime.SpecifyKind(t, DateTimeKind.Unspecified), _zone.GetUtcOffset(t)) : null;
        string id;
        string? key = null;
        if (act == "add")
        {
            var on = calendar is { Length: > 0 } ? calendars.Where(c => c.Name.Contains(calendar, StringComparison.OrdinalIgnoreCase)).ToList() : calendars;
            if (on.Count != 1)
            {
                return (false, $"Which of {name}'s calendars: {string.Join(", ", calendars.Select(c => c.Name))}? Ask the user.");
            }
            id = on[0].Id;
        }
        else
        {
            var words = (what ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var from = DateTimeOffset.Now.ToUnixTimeMilliseconds();
            var events = picture.Records(RecordKinds.Shared, options.House).Where(r => !r.Deleted && r.Content?["key"] is not null && (string?)r.Content["person"] == person
                    && (long?)r.Structure["endUtc"] >= from && words.Length > 0
                    && words.All(w => ((string?)r.Content["title"] ?? "").Contains(w, StringComparison.OrdinalIgnoreCase))
                    && (day is not { } d || ((string?)r.Structure["start"] ?? "").StartsWith(d.Iso(), StringComparison.Ordinal)))
                .OrderBy(r => (long?)r.Structure["startUtc"]).ToList();
            if (events.Count != 1)
            {
                return (false, events.Count == 0 ? $"Nothing coming up on {name}'s calendar that the user may change says that{(day is null ? "" : " on that day")}."
                    : "Which one? Ask the user, then give its day:\n" + string.Join("\n", events.Take(10).Select(r => $"- {(string?)r.Content!["title"]}, {(string?)r.Structure["start"]}")));
            }
            (id, key) = ((string?)events[0].Content!["calendar"] ?? "", (string?)events[0].Content!["key"]);
        }
        var (status, body, problem) = await forward.SendAsync(options.House, "POST", $"{MemberAccess.SharedCalendarsPage}/ask",
            JsonSerializer.SerializeToNode(new CalendarAskRequest(person, id, act, key, title, Instant(start), Instant(end), location), Web), ct);
        return status == 200 ? (true, name) : (false, problem ?? (string?)(body as JsonObject)?["error"] ?? $"It couldn't be done (HTTP {status}).");
    }
}
