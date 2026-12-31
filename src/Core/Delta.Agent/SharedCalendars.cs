using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Delta.Agent.Compartments;
using Delta.Agent.Data;
using Delta.Agent.Picture;
using Microsoft.EntityFrameworkCore;

namespace Delta.Agent;

/// <summary>What someone at home sees of a calendar another person shares with them.</summary>
public static class CalendarLevels
{
    /// <summary>When they're busy, and nothing else.</summary>
    public const string Busy = "busy";

    /// <summary>What, when and where.</summary>
    public const string Details = "details";

    /// <summary>The same, and they may change it.</summary>
    public const string Change = "change";

    /// <summary>From least to most.</summary>
    public static readonly string[] All = [Busy, Details, Change];

    /// <summary>What a busy time is called where its own title isn't known.</summary>
    public const string BusyTitle = "Busy";

    public static bool Tells(string? level) => level is Details or Change;
}

/// <summary>
/// A calendar of their own that someone at home shared with others there (docs/architecture/household.md, "Sharing your own
/// calendar"): a copy that follows theirs, kept by whose it is.
/// </summary>
[PrimaryKey(nameof(Person), nameof(Id))]
public sealed class SharedCalendar
{
    /// <summary>Who shared it, by id; "" for whoever runs the workspace.</summary>
    public string Person { get; set; } = "";

    /// <summary>What their Delta calls it: nothing of where it is.</summary>
    public string Id { get; set; } = "";

    public string Name { get; set; } = "";

    /// <summary>What each of the others sees of it (<see cref="CalendarLevels"/>), by id, as JSON. Whoever isn't in it sees nothing.</summary>
    public string Levels { get; set; } = "{}";

    /// <summary>Whether its events can be moved and removed, not only added to.</summary>
    public bool Edits { get; set; }

    public Dictionary<string, string> LevelsNow() => JsonSerializer.Deserialize<Dictionary<string, string>>(Levels) ?? [];
}

/// <summary>An event on a shared calendar, in this workspace's time.</summary>
[Index(nameof(Person), nameof(CalendarId))]
public sealed class SharedCalendarEvent
{
    public long Id { get; set; }

    public string Person { get; set; } = "";

    public string CalendarId { get; set; } = "";

    /// <summary>What their Delta knows it by; only on a calendar someone may change.</summary>
    public string Key { get; set; } = "";

    /// <summary>"" when nobody it's shared with sees more than that they're busy.</summary>
    public string Title { get; set; } = "";

    public string Location { get; set; } = "";

    public DateTime Start { get; set; }

    public DateTime End { get; set; }

    public bool AllDay { get; set; }

    /// <summary>Who doesn't see this one, by id.</summary>
    public List<string> Without { get; set; } = [];
}

/// <param name="Start">In their own time: an all-day event's day is the day it says, wherever this is.</param>
/// <param name="Without">Who doesn't see this one, by id.</param>
public sealed record HandedEvent(string? Key, string? Title, string? Location, DateTimeOffset Start, DateTimeOffset End, bool AllDay, List<string>? Without = null);

public sealed record HandedCalendar(string Id, string Name, Dictionary<string, string> Levels, bool Edits, List<HandedEvent> Events);

/// <summary>Every calendar someone shares, as their Delta sends it to the house: what isn't in it goes.</summary>
public sealed record SharedCalendarsRequest(List<HandedCalendar>? Calendars);

/// <summary>A change to someone's own calendar, asked for by another person it's shared with.</summary>
/// <param name="Do">"add", "change" or "remove".</param>
/// <param name="Key">The event (not when it's added).</param>
/// <param name="Start">Local, YYYY-MM-DDTHH:MM:SS with its offset.</param>
public sealed record CalendarAskRequest(string? Person, string? Calendar, string? Do, string? Key = null, string? Title = null, DateTimeOffset? Start = null,
    DateTimeOffset? End = null, string? Location = null);

/// <summary>The same, waiting for its owner's Delta.</summary>
public sealed record CalendarAsk(string Id, string By, string ByName, string Calendar, string Do, string? Key, string? Title, DateTimeOffset? Start, DateTimeOffset? End, string? Location);

/// <summary>What the owner's Delta said of it. <c>Error</c>: why it wasn't done.</summary>
public sealed record CalendarAskDone(string? Error);

/// <summary>What someone sees of another person's calendars.</summary>
/// <param name="Adds">The calendars they may add to, by id and name.</param>
public sealed record TheirCalendar(string Person, string Name, IReadOnlyList<(string Id, string Name)> Adds, IReadOnlyList<TheirEvent> Events);

/// <param name="Key">For one they may move or remove: which it is, and on which calendar.</param>
public sealed record TheirEvent(CalendarEvent Event, string? Key, string? Calendar);

/// <summary>
/// The calendars people at home shared with each other, on the house's side: what each of them sees of the others', and the
/// changes they ask for. The house never reaches the calendar itself. A change waits here for its owner's Delta, which makes
/// it, or doesn't.
/// </summary>
/// <param name="members">Who besides whoever runs the workspace may see calendars in it now, by id.</param>
/// <param name="nameOf">What the others call someone.</param>
/// <param name="poke">Something changed that the others' Deltas should hear of.</param>
public sealed class HouseCalendars(DeltaOptions options, Func<IReadOnlyList<string>>? members = null, Func<string, string?>? nameOf = null, Action? poke = null)
{
    /// <summary>The most events of one calendar that are kept: far more than anyone has in half a year.</summary>
    public const int Most = 5000;

    /// <summary>How long a change waits for its owner's Delta to start on it, and then to be done.</summary>
    public TimeSpan Reach { get; init; } = TimeSpan.FromSeconds(20);

    public TimeSpan Finish { get; init; } = TimeSpan.FromSeconds(40);

    private readonly TimeZoneInfo _zone = TimeZoneInfo.FindSystemTimeZoneById(options.You.TimeZone);

    // ---- who sees what ---------------------------------------------------------------------------------------------------

    /// <summary>
    /// What <paramref name="viewer"/> sees of the others' calendars. Null: the workspace itself is at work. What it finds goes to
    /// everyone who may see calendars here, so it knows only what all of them see.
    /// </summary>
    public List<TheirCalendar> For(string? viewer, DateTime from, DateTime to)
    {
        if (!options.Engine)
        {
            return [];
        }
        using var db = EngineDb.Open(options);
        var calendars = db.SharedCalendars.AsNoTracking().AsEnumerable().Where(c => c.Person != viewer)
            .Select(c => (Row: c, Level: LevelFor(c.LevelsNow(), c.Person, viewer))).Where(c => c.Level is not null).ToList();
        var list = new List<TheirCalendar>();
        foreach (var theirs in calendars.GroupBy(c => c.Row.Person).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            if (nameOf?.Invoke(theirs.Key) is not { Length: > 0 } name)
            {
                continue;  // not here any more
            }
            var levels = theirs.ToDictionary(c => c.Row.Id, c => c);
            var told = new List<TheirEvent>();
            var busy = new Dictionary<(DateTime Start, bool AllDay), DateTime>();
            foreach (var e in db.SharedCalendarEvents.AsNoTracking().Where(e => e.Person == theirs.Key && e.Start < to).AsEnumerable()
                .Where(e => (e.End > e.Start ? e.End : e.Start.AddMinutes(1)) > from && levels.ContainsKey(e.CalendarId)
                    && (viewer is null ? e.Without.Count == 0 : !e.Without.Contains(viewer))))
            {
                var (row, level) = levels[e.CalendarId];
                if (CalendarLevels.Tells(level) && e.Title.Length > 0)
                {
                    told.Add(new TheirEvent(new CalendarEvent(e.Title, e.Start, e.End, e.AllDay, e.Location, ""),
                        level == CalendarLevels.Change && row.Edits && e.Key.Length > 0 ? e.Key : null, e.CalendarId));
                }
                else if (!busy.TryGetValue((e.Start, e.AllDay), out var end) || end < e.End)
                {
                    busy[(e.Start, e.AllDay)] = e.End;  // two at once: until the last of them ends
                }
            }
            // The same thing on a calendar whose details they do see says it already.
            told.AddRange(busy.Where(b => !told.Any(t => t.Event.AllDay == b.Key.AllDay && t.Event.Start == b.Key.Start && t.Event.End >= b.Value))
                .Select(b => new TheirEvent(new CalendarEvent(CalendarLevels.BusyTitle, b.Key.Start, b.Value, b.Key.AllDay, "", ""), null, null)).ToList());
            list.Add(new TheirCalendar(theirs.Key, name, [.. theirs.Where(c => c.Level == CalendarLevels.Change).Select(c => (c.Row.Id, c.Row.Name))],
                [.. told.OrderBy(t => t.Event.Start)]));
        }
        return list;
    }

    /// <summary>Whose calendars <paramref name="viewer"/> sees something of, by name.</summary>
    public IReadOnlyList<string> Names(string? viewer) => [.. For(viewer, DateTime.MinValue, DateTime.MinValue).Select(c => c.Name)];

    /// <summary>The events of the one called <paramref name="whose"/>, as <paramref name="viewer"/> sees them.</summary>
    public List<CalendarEvent> EventsOf(string? viewer, string whose, DateTime from, DateTime to) =>
        [.. For(viewer, from, to).Where(c => c.Name.Equals(whose, StringComparison.OrdinalIgnoreCase)).SelectMany(c => c.Events).Select(e => e.Event)];

    private string? LevelFor(Dictionary<string, string> levels, string owner, string? viewer)
    {
        if (viewer is not null)
        {
            return Known(levels.GetValueOrDefault(viewer));
        }
        var all = (members?.Invoke() ?? []).Append("").Where(p => p != owner).Distinct().Select(p => Known(levels.GetValueOrDefault(p))).ToList();
        return all.Count == 0 || all.Contains(null) ? null : all.MinBy(l => Array.IndexOf(CalendarLevels.All, l));

        static string? Known(string? level) => CalendarLevels.All.Contains(level) ? level : null;
    }

    // ---- what each person's Delta sends ----------------------------------------------------------------------------------

    /// <summary>Takes what <paramref name="person"/> shares now, in place of what they shared before. Why not, when it makes no sense.</summary>
    public string? Take(string person, SharedCalendarsRequest request)
    {
        var given = request.Calendars ?? [];
        if (given.Any(c => c is not { Id.Length: > 0, Name: not null, Levels: not null, Events: not null }) || given.Select(c => c.Id).Distinct().Count() != given.Count)
        {
            return "Those aren't calendars.";
        }
        using (var db = EngineDb.Open(options))
        {
            using var tx = db.Database.BeginTransaction();
            db.SharedCalendarEvents.Where(e => e.Person == person).ExecuteDelete();
            db.SharedCalendars.Where(c => c.Person == person).ExecuteDelete();
            foreach (var c in given)
            {
                var levels = c.Levels.Where(l => l.Key != person && CalendarLevels.All.Contains(l.Value)).ToDictionary(l => l.Key, l => l.Value);
                db.SharedCalendars.Add(new SharedCalendar
                {
                    Person = person, Id = c.Id, Name = Quarantine.Clip(c.Name, 200), Levels = JsonSerializer.Serialize(levels), Edits = c.Edits,
                });
                db.SharedCalendarEvents.AddRange(c.Events.Take(Most).Select(e => new SharedCalendarEvent
                {
                    Person = person, CalendarId = c.Id, Key = e.Key ?? "", Title = Quarantine.Clip(e.Title ?? "", 300), Location = Quarantine.Clip(e.Location ?? "", 300),
                    Start = Local(e.Start, e.AllDay), End = Local(e.End, e.AllDay), AllDay = e.AllDay, Without = e.Without ?? [],
                }));
            }
            db.SaveChanges();
            tx.Commit();
        }
        poke?.Invoke();
        return null;
    }

    private DateTime Local(DateTimeOffset at, bool allDay) => DateTime.SpecifyKind(allDay ? at.DateTime : TimeZoneInfo.ConvertTime(at, _zone).DateTime, DateTimeKind.Unspecified);

    /// <summary>Everything someone shared goes: they stopped, or they aren't a member any more.</summary>
    public void Forget(string person)
    {
        using (var db = EngineDb.Open(options))
        {
            using var tx = db.Database.BeginTransaction();
            db.SharedCalendarEvents.Where(e => e.Person == person).ExecuteDelete();
            db.SharedCalendars.Where(c => c.Person == person).ExecuteDelete();
            tx.Commit();
        }
        poke?.Invoke();
    }

    /// <summary>The same for everyone who isn't among <paramref name="here"/> (or whoever runs it).</summary>
    public void Keep(IReadOnlyCollection<string> here)
    {
        List<string> gone;
        using (var db = EngineDb.Open(options))
        {
            gone = [.. db.SharedCalendars.Select(c => c.Person).Distinct().AsEnumerable().Where(p => p.Length > 0 && !here.Contains(p))];
        }
        gone.ForEach(Forget);
    }

    // ---- changes the others ask for --------------------------------------------------------------------------------------

    private sealed class Waiting(string owner, CalendarAsk ask)
    {
        public string Owner => owner;

        public CalendarAsk Ask => ask;

        public TaskCompletionSource Taken { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<string?> Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>Only while someone waits for the answer: a change nobody waits for any more is never made.</summary>
    private readonly Dictionary<string, Waiting> _waiting = [];

    /// <summary>
    /// Asks the owner's Delta for a change, and waits until it's made. Why it wasn't, for whoever asked; null when it was. Their
    /// Delta checks again that they may: the choice is kept there.
    /// </summary>
    public async Task<string?> AskAsync(string by, CalendarAskRequest r, CancellationToken ct)
    {
        if (r.Person is not { } owner || For(by, DateTime.MinValue, DateTime.MaxValue).FirstOrDefault(c => c.Person == owner) is not { } theirs
            || theirs.Adds.All(c => c.Id != r.Calendar))
        {
            return "That calendar isn't shared with you to change.";
        }
        if (r.Do is not ("add" or "change" or "remove") || r.Do == "add" && (string.IsNullOrWhiteSpace(r.Title) || r.Start is null)
            || r.End is { } end && r.Start is { } start && end <= start)
        {
            return "Say what to add, change or remove, and when: it ends after it starts.";
        }
        if (r.Do != "add" && theirs.Events.All(e => e.Key != r.Key || e.Calendar != r.Calendar || r.Key is null))
        {
            return "That event isn't there any more, or can't be changed from here.";
        }
        var ask = new CalendarAsk(Guid.NewGuid().ToString("N"), by, nameOf?.Invoke(by) ?? "Someone at home", r.Calendar!, r.Do, r.Key,
            r.Title is null ? null : Quarantine.Clip(r.Title.Trim(), 300), r.Start, r.End, r.Location is null ? null : Quarantine.Clip(r.Location.Trim(), 300));
        var waiting = new Waiting(owner, ask);
        lock (_waiting)
        {
            _waiting[ask.Id] = waiting;
        }
        poke?.Invoke();
        try
        {
            if (await Task.WhenAny(waiting.Taken.Task, Task.Delay(Reach, ct)) != waiting.Taken.Task)
            {
                lock (_waiting)
                {
                    if (!waiting.Taken.Task.IsCompleted)
                    {
                        _waiting.Remove(ask.Id);  // from now on their Delta doesn't start on it either
                        return $"{theirs.Name}'s Delta can't be reached now, so nothing was changed. Try again later.";
                    }
                }
            }
            return await Task.WhenAny(waiting.Done.Task, Task.Delay(Finish, ct)) == waiting.Done.Task ? await waiting.Done.Task
                : $"{theirs.Name}'s Delta started on it but didn't say whether it's done. Look at the calendar before asking again.";
        }
        finally
        {
            lock (_waiting)
            {
                _waiting.Remove(ask.Id);
            }
            poke?.Invoke();
        }
    }

    /// <summary>The changes waiting for someone's Delta, by id.</summary>
    public List<string> Asked(string owner)
    {
        lock (_waiting)
        {
            return [.. _waiting.Values.Where(w => w.Owner == owner && !w.Taken.Task.IsCompleted).Select(w => w.Ask.Id).Order(StringComparer.Ordinal)];
        }
    }

    /// <summary>Their Delta starts on one: from now on it's made once, or not at all. Null: nobody waits for it any more.</summary>
    public CalendarAsk? Start(string owner, string id)
    {
        lock (_waiting)
        {
            return _waiting.GetValueOrDefault(id) is { } w && w.Owner == owner && w.Taken.TrySetResult() ? w.Ask : null;
        }
    }

    public bool Answer(string owner, string id, string? error)
    {
        lock (_waiting)
        {
            return _waiting.GetValueOrDefault(id) is { } w && w.Owner == owner && w.Taken.Task.IsCompleted && w.Done.TrySetResult(error);
        }
    }

    public static void Map(RouteGroupBuilder api)
    {
        // Whoever sends it, it's theirs: only they replace it, take it back, or make the changes asked of them.
        api.MapPut("/shared-calendars", (SharedCalendarsRequest request, HouseCalendars house) =>
            house.Take(Viewer.Current ?? "", request) is { } problem ? Results.BadRequest(new { error = problem }) : Results.Ok(new { ok = true }));
        api.MapDelete("/shared-calendars", (HouseCalendars house) =>
        {
            house.Forget(Viewer.Current ?? "");
            return Results.Ok(new { ok = true });
        });
        api.MapPost("/shared-calendars/asked/{id}/start", (string id, HouseCalendars house) =>
            house.Start(Viewer.Current ?? "", id) is { } ask ? Results.Ok(ask) : Results.NotFound(new { error = "Nobody waits for that any more." }));
        api.MapPost("/shared-calendars/asked/{id}/done", (string id, CalendarAskDone done, HouseCalendars house) =>
            house.Answer(Viewer.Current ?? "", id, done.Error) ? Results.Ok(new { ok = true }) : Results.NotFound(new { error = "Nobody waits for that any more." }));
        // A change to someone else's.
        api.MapPost("/shared-calendars/ask", async (CalendarAskRequest request, HouseCalendars house, CancellationToken ct) =>
            await house.AskAsync(Viewer.Current ?? "", request, ct) is { } problem ? Results.BadRequest(new { error = problem }) : Results.Ok(new { ok = true }));

        CalendarSource.Map(api);
    }
}

/// <summary>
/// The others' calendars as each person's Delta gets them (<see cref="RecordKinds.Shared"/>, like <see cref="SharedEventProjector"/>'s):
/// never someone's own, which they have already. It's apart from the calendars this workspace reads itself, so what someone stops
/// sharing goes even while those can't be read. It also tells an owner's Delta that a change is asked of them.
/// </summary>
public sealed class HouseCalendarProjector(HouseCalendars house, Owners owners, CalendarReader calendar, RecordShape shape) : IProjector
{
    /// <summary>The local id of the record that says which changes wait for someone's Delta.</summary>
    public const string AskedLocal = "calendar-changes-asked";

    public string Kind => RecordKinds.Shared;

    public string Name => "shared-by-people";

    public Task<IReadOnlyList<PictureRecord>?> ProjectAsync(CancellationToken ct) => ProjectForAsync("", ct);

    public Task<IReadOnlyList<PictureRecord>?> ProjectForAsync(string person, CancellationToken ct)
    {
        var list = new List<PictureRecord>();
        foreach (var c in house.For(person, DateTime.Today.AddDays(-SharedEventProjector.DaysBack), DateTime.Today.AddDays(SharedEventProjector.DaysAhead)))
        {
            var who = c.Person.Length > 0 ? c.Person : "-";
            list.Add(shape.Make(ItemId.Of(owners.Self, Kind, $"theirs-{who}"), new JsonObject { ["kind"] = "calendar" }, new JsonObject
            {
                ["whose"] = c.Name, ["title"] = $"{c.Name}'s calendar", ["person"] = c.Person,
                ["adds"] = new JsonArray([.. c.Adds.Select(a => (JsonNode)new JsonObject { ["id"] = a.Id, ["name"] = a.Name })]),
            }));
            foreach (var (e, key, on) in c.Events)
            {
                var content = new JsonObject { ["whose"] = c.Name, ["title"] = e.Title, ["location"] = e.Location };
                if (key is not null)
                {
                    (content["key"], content["calendar"], content["person"]) = (key, on, c.Person);
                }
                list.Add(shape.Make(ItemId.Of(owners.Self, Kind, $"theirs-{who}-{e.Start:yyyyMMddTHHmm}-{Watchtower.Norm(e.Title)}"), new JsonObject
                {
                    ["kind"] = "event",
                    ["start"] = e.Start.ToString("s", CultureInfo.InvariantCulture),
                    ["end"] = e.End.ToString("s", CultureInfo.InvariantCulture),
                    ["startUtc"] = calendar.Instant(e.Start).ToUnixTimeMilliseconds(),
                    ["endUtc"] = calendar.Instant(e.End).ToUnixTimeMilliseconds(),
                    ["allDay"] = e.AllDay,
                }, content));
            }
        }
        if (house.Asked(person) is { Count: > 0 } asked)
        {
            list.Add(shape.Make(ItemId.Of(owners.Self, Kind, AskedLocal), new JsonObject { ["kind"] = "asked" },
                new JsonObject { ["ids"] = new JsonArray([.. asked.Select(id => (JsonNode)id)]) }));
        }
        return Task.FromResult<IReadOnlyList<PictureRecord>?>([.. list.DistinctBy(r => r.Id)]);
    }
}

/// <summary>A calendar of the user's own, to choose what others see of it.</summary>
/// <param name="Id">As its events name it (<see cref="CalendarEvent.Calendar"/>).</param>
/// <param name="Adds">Events can be added to it.</param>
/// <param name="Edits">Its events can be moved and removed too.</param>
public sealed record OwnCalendar(string Id, string Name, bool Adds, bool Edits);

/// <param name="By">Who asked for it, by name.</param>
public sealed record CalendarChange(string? Calendar, string? Do, string? EventId, string? Title, DateTimeOffset? Start, DateTimeOffset? End, string? Location, string? By);

/// <summary>
/// The user's own calendars, in the workspace that reads them: which there are, and a change to one that someone at home asked
/// for and may make. Google Calendar connected directly takes every change; Home Assistant can only add; an iCal address is read only.
/// </summary>
public sealed class CalendarSource(DeltaOptions options, HomeAssistant ha, GoogleCalendar google, IServiceProvider services)
{
    /// <summary>What the events of the directly connected Google Calendar are on.</summary>
    public const string Google = "google:primary";

    private readonly TimeZoneInfo _zone = TimeZoneInfo.FindSystemTimeZoneById(options.You.TimeZone);

    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/calendar-source", async (CalendarSource source, CancellationToken ct) => Results.Ok(new { calendars = await source.ListAsync(ct) }));
        api.MapPost("/calendar-source/change", async (CalendarChange change, CalendarSource source, CancellationToken ct) =>
            await source.ChangeAsync(change, ct) is { } problem ? Results.BadRequest(new { error = problem }) : Results.Ok(new { ok = true }));
    }

    public async Task<List<OwnCalendar>> ListAsync(CancellationToken ct)
    {
        var list = new List<OwnCalendar>();
        if (google.Connected)
        {
            list.Add(new OwnCalendar(Google, "Google Calendar", true, true));
        }
        foreach (var id in options.Calendars)
        {
            if (id.StartsWith(DeltaOptions.IcalPrefix, StringComparison.Ordinal))
            {
                list.Add(new OwnCalendar(id, id[DeltaOptions.IcalPrefix.Length..], false, false));
                continue;
            }
            string? name = null;
            try
            {
                name = (string?)(await ha.GetStateAsync(id, ct))?["attributes"]?["friendly_name"];
            }
            catch (Exception ex) when (ex is HttpRequestException or HomeAssistantNotConnectedException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                // Out of reach now: its id says which it is.
            }
            list.Add(new OwnCalendar(id, name is { Length: > 0 } ? name : id[(id.IndexOf('.') + 1)..].Replace('_', ' '), true, false));
        }
        return list;
    }

    /// <summary>Makes a change. Why not, when it can't be.</summary>
    public async Task<string?> ChangeAsync(CalendarChange c, CancellationToken ct)
    {
        var direct = c.Calendar == Google && google.Connected;
        if (!direct && (c.Calendar is null || !options.Calendars.Contains(c.Calendar) || c.Calendar.StartsWith(DeltaOptions.IcalPrefix, StringComparison.Ordinal)))
        {
            return "That calendar can only be read.";
        }
        var (start, end) = (Local(c.Start), Local(c.End));
        var from = $"Added by {(string.IsNullOrWhiteSpace(c.By) ? "someone at home" : c.By)}, through Delta";
        try
        {
            switch (c.Do)
            {
                case "add" when c.Title is { Length: > 0 } title && start is { } at:
                    if (direct)
                    {
                        await google.CreateEventAsync(title, at, end ?? at.AddHours(1), c.Location, from, ct: ct);
                    }
                    else
                    {
                        var data = new JsonObject
                        {
                            ["entity_id"] = c.Calendar, ["summary"] = title, ["description"] = from,
                            ["start_date_time"] = at.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                            ["end_date_time"] = (end ?? at.AddHours(1)).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                        };
                        if (c.Location is { Length: > 0 } place)
                        {
                            data["location"] = place;
                        }
                        await ha.CallServiceAsync("calendar", "create_event", data, ct: ct);
                    }
                    break;
                case "change" or "remove" when !direct:
                    return "Events on this calendar can be added from here, but not moved or removed.";
                case "change" when c.EventId is { Length: > 0 } id:
                    if (!await google.UpdateEventAsync(id, c.Title, start, end, c.Location, ct: ct))
                    {
                        return "Google Calendar wouldn't change it.";
                    }
                    break;
                case "remove" when c.EventId is { Length: > 0 } id:
                    if (!await google.DeleteEventAsync(id, ct: ct))
                    {
                        return "Google Calendar wouldn't remove it.";
                    }
                    break;
                default:
                    return "Say what to add, change or remove.";
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or HomeAssistantNotConnectedException or InvalidOperationException && !ct.IsCancellationRequested)
        {
            return "The calendar can't be reached now.";
        }
        services.GetService<Publisher>()?.Poke();
        return null;
    }

    private DateTime? Local(DateTimeOffset? at) => at is { } t ? TimeZoneInfo.ConvertTime(t, _zone).DateTime : null;
}
