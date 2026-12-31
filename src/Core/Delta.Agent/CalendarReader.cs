using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Delta.Agent;

/// <summary>A calendar event, in local time. All-day events start at midnight with <see cref="AllDay"/> set.</summary>
/// <param name="Calendar">The calendar it's on (comma-separated when it's on several: an invite on the work and personal ones).</param>
/// <summary>
/// Calendar events from elsewhere that this process's checks take with its own: in Delta, the other workspaces' (from the
/// picture); in a workspace, your busy times from Delta.
/// </summary>
public interface IOtherEvents
{
    List<CalendarEvent> Events(DateTime from, DateTime to);
}

/// <summary>
/// What's on the calendars other people share with the user, and the birthdays calendar, as the workspaces that read them
/// publish them (<see cref="Picture.SharedEventProjector"/>): Delta without an engine holds no Home Assistant token, so it
/// reads these from the picture.
/// </summary>
public interface ISharedCalendars
{
    /// <summary>Whose calendars are shared with the user, as the workspaces name them ("Robin", "the council").</summary>
    IReadOnlyList<string> SharedNames();

    /// <summary>The events on <paramref name="whose"/>'s shared calendars overlapping [from, to), in start order.</summary>
    List<CalendarEvent> SharedEvents(string whose, DateTime from, DateTime to);

    /// <summary>The birthdays calendar's entries ("Pat's birthday", the user's own "Happy birthday!") overlapping [from, to).</summary>
    List<CalendarEvent> BirthdayEvents(DateTime from, DateTime to);
}

/// <param name="Match">From another workspace: the match token of its title (a Sealed one's title is only this).</param>
public sealed record CalendarEvent(string Title, DateTime Start, DateTime End, bool AllDay, string Location, string Description,
    string Calendar = "", string? Match = null)
{
    /// <summary>A Sealed workspace's: its sealed card's ref, which the user's devices open to show what it is (stage E).</summary>
    public string? Card { get; init; }

    /// <summary>Another workspace's: its global id.</summary>
    public string? Gid { get; init; }

    /// <summary>Another workspace's: from whom it's hidden there (<see cref="Hiding.Mark"/>).</summary>
    public System.Text.Json.Nodes.JsonObject? Hidden { get; init; }

    /// <summary>A Sealed workspace's: only its times are known here ("Busy (Work)").</summary>
    public bool Sealed { get; init; }

    /// <summary>Whether it's (also) on <paramref name="workspace"/>'s calendar, as the other workspaces' events say.</summary>
    public bool OnWorkspace(string workspace) => Calendar.Split(',').Contains($"workspace:{workspace}", StringComparer.Ordinal);

    /// <summary>
    /// The one workspace an event is said to be in; null for one on this process's own calendar. One on several is in the
    /// house's when that's one of them: what the others at home see too is what there is to say about it.
    /// </summary>
    public string? InWorkspace(string house) => !Calendar.StartsWith("workspace:", StringComparison.Ordinal) ? null
        : OnWorkspace(house) ? house : Calendar.Split(',')[0]["workspace:".Length..];

    /// <summary>
    /// This process's own events and another workspace's, the same thing once (docs/orchestrator.md, "The same thing twice"):
    /// an invite on two workspaces' calendars is merged as one on two calendars (<see cref="CalendarReader.Distinct"/>, the
    /// same title and start), and a Sealed one's copy of one of ours (the same start and end, and its title's token is our
    /// title's under the shared match key) is dropped. Own events are first, so a merged one keeps its own link.
    /// </summary>
    public static List<CalendarEvent> Join(IEnumerable<CalendarEvent> own, IEnumerable<CalendarEvent> theirs, Func<string, string?>? titleToken = null)
    {
        var mine = own.ToList();
        var rest = theirs.Where(t => t.Match is null || titleToken is null
            || !mine.Any(o => o.Start == t.Start && o.End == t.End && titleToken(o.Title) == t.Match));
        return CalendarReader.Distinct([.. mine, .. rest]);
    }

    /// <summary>Whether it's on any of <paramref name="calendars"/>.</summary>
    public bool On(IEnumerable<string> calendars) => calendars.Any(c => Calendar.Split(',').Contains(c, StringComparer.OrdinalIgnoreCase));
}

/// <summary>One day's evening (or other hours) for the user and someone else: what each has on then.</summary>
/// <param name="Mine">The user's timed events overlapping the hours.</param>
/// <param name="Theirs">The other person's timed events overlapping the hours.</param>
/// <param name="AllDay">All-day items on either calendar that day (not counted as busy: they're often reminders).</param>
public sealed record FreeSlot(DateOnly Day, List<string> Mine, List<string> Theirs, List<string> AllDay)
{
    public bool BothFree => Mine.Count == 0 && Theirs.Count == 0;
}

/// <summary>
/// Reads events from Home Assistant's calendars (Google Calendar), and from calendars' secret iCal addresses
/// (<see cref="DeltaOptions.IcalCalendars"/>, a workspace's without Home Assistant): the user's own
/// (<see cref="DeltaOptions.Calendars"/>, an invite on two of them counted once) and the ones other people share with them
/// (<see cref="DeltaOptions.SharedCalendars"/>), which are kept apart: their plans aren't the user's. Delta without an engine
/// reads no calendar itself: the shared calendars and the birthdays calendar are the workspaces' connectors, and come from
/// what they publish (<paramref name="shared"/>), whatever Delta's own settings still name.
/// </summary>
/// <param name="http">How iCal addresses are read (tests); the shared client by default.</param>
/// <param name="house">In a shared workspace: the calendars people there shared with each other.</param>
public sealed class CalendarReader(HomeAssistant ha, DeltaOptions options, ISharedCalendars? shared = null, HttpClient? http = null,
    GoogleCalendar? googleCalendar = null, HouseCalendars? house = null)
{
    private readonly TimeZoneInfo _zone = TimeZoneInfo.FindSystemTimeZoneById(options.You.TimeZone);

    /// <summary>
    /// Events from <paramref name="from"/> to <paramref name="to"/> (local), in start order; <paramref name="calendars"/> =
    /// Calendars by default. Delta without an engine reads no calendar of its own: your calendars are a workspace's connector.
    /// Reads direct personal Google Calendar OAuth when connected, retaining Home Assistant calendar as seamless fallback.
    /// </summary>
    /// <param name="whole">Fail when any of them can't be read, rather than leave its events out.</param>
    public async Task<List<CalendarEvent>> EventsAsync(DateTime from, DateTime to, CancellationToken ct, string[]? calendars = null, bool whole = false) =>
        Seen(await ReadAsync(from, to, ct, calendars, whole));

    /// <summary>Without what's hidden from whoever is answered now.</summary>
    private List<CalendarEvent> Seen(List<CalendarEvent> events)
    {
        var hidden = HiddenSet.Of(options);
        return hidden.Any ? [.. events.Where(e => !hidden.HidesPlan(e.Title, Instant(e.Start)))] : events;
    }

    /// <summary>Whether this process reads any calendar of <paramref name="person"/>'s own.</summary>
    public bool Reads(string? person) => options.CalendarsOf(person).Length > 0 || options.Engine && googleCalendar is { Connected: true };

    /// <summary>
    /// The events that are <paramref name="person"/>'s own plans here: everyone's, and those on the calendars given to them
    /// (<see cref="DeltaOptions.GivenCalendars"/>). Only for what goes to that person: <see cref="EventsAsync"/> never has them.
    /// </summary>
    public async Task<List<CalendarEvent>> EventsOfAsync(string? person, DateTime from, DateTime to, CancellationToken ct, bool whole = false)
    {
        var all = await EventsAsync(from, to, ct, whole: whole);
        var given = options.Engine && person is not null ? options.GivenCalendars.Where(g => g.Person == person).Select(g => g.Calendar).ToArray() : [];
        return given.Length == 0 ? all : Distinct([.. all, .. await EventsAsync(from, to, ct, given)]);
    }

    private async Task<List<CalendarEvent>> ReadAsync(DateTime from, DateTime to, CancellationToken ct, string[]? calendars, bool whole)
    {
        var list = new List<CalendarEvent>();
        var defaultMine = calendars is null;
        if (defaultMine && options.Engine && googleCalendar is { Connected: true })
        {
            try
            {
                list.AddRange(await googleCalendar.ListEventsAsync(from, to, ct));
            }
            catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException && !ct.IsCancellationRequested)
            {
                if (whole)
                {
                    throw new HttpRequestException($"Google Calendar can't be read now: {ex.Message}", ex);
                }
                // Fall back to configured iCal / Home Assistant calendars below.
            }
        }
        calendars ??= options.Engine ? options.Calendars : [];
        if (calendars.Length == 0)
        {
            return Distinct(list);
        }
        // Those read from their secret iCal address, then Home Assistant's.
        foreach (var id in calendars.Where(c => c.StartsWith(DeltaOptions.IcalPrefix, StringComparison.Ordinal)))
        {
            var name = id[DeltaOptions.IcalPrefix.Length..];
            if (!options.IcalCalendars.TryGetValue(name, out var secret) || options.ReadSecret(secret) is not { } address)
            {
                throw new HttpRequestException($"The {name} calendar's address isn't set (its workspace's Connectors).");
            }
            var feed = await IcalFeeds.GetAsync(address, ct, http);
            list.AddRange(feed.Events(from, to, _zone, id, options.MyAddresses()));
        }
        var entities = calendars.Where(c => !c.StartsWith(DeltaOptions.IcalPrefix, StringComparison.Ordinal)).ToArray();
        if (entities.Length == 0)
        {
            return Distinct(list);
        }
        var response = await ha.CallServiceAsync("calendar", "get_events", new JsonObject
        {
            ["entity_id"] = new JsonArray(entities.Select(c => (JsonNode)c).ToArray()),
            ["start_date_time"] = from.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
            ["end_date_time"] = to.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
        }, returnResponse: true, ct);
        foreach (var (entity, calendar) in response?.AsObject() ?? [])
        {
            foreach (var e in calendar?["events"]?.AsArray() ?? [])
            {
                var startText = (string?)e?["start"] ?? "";
                if (Local(startText) is not { } start)
                {
                    continue;
                }
                list.Add(new CalendarEvent((string?)e?["summary"] ?? "", start, Local((string?)e?["end"] ?? "") ?? start, startText.Length == 10,
                    ((string?)e?["location"] ?? "").Trim(), ((string?)e?["description"] ?? "").Trim(), entity));
            }
        }
        return Distinct(list);
    }

    /// <summary>
    /// In start order, an event on two calendars (a meeting invite on the work and the personal one) once: same title and
    /// start; the copy with a location (then a description) is kept, on all their calendars.
    /// </summary>
    public static List<CalendarEvent> Distinct(IEnumerable<CalendarEvent> events) =>
        [.. events.GroupBy(e => (Key: MailNotices.Key(e.Title), e.Start, e.AllDay))
            .Select(g => g.OrderByDescending(e => e.Location.Length > 0).ThenByDescending(e => e.Description.Length > 0).First() with
            {
                Calendar = string.Join(',', g.SelectMany(e => e.Calendar.Split(',', StringSplitOptions.RemoveEmptyEntries))
                    .Distinct(StringComparer.OrdinalIgnoreCase)),
                Gid = g.Select(e => e.Gid).FirstOrDefault(id => id is not null),  // Google's, whichever copy says where it is
            })
            .OrderBy(e => e.Start)];

    /// <summary>
    /// Whose calendars are shared with the user: those this engine reads itself (<see cref="DeltaOptions.SharedCalendars"/>), and
    /// those the workspaces publish. Delta without an engine has only the workspaces'.
    /// </summary>
    public IReadOnlyList<string> SharedNames =>
        [.. (options.Engine ? options.SharedCalendarsFor(Viewer.Current).Where(x => x.Value.Length > 0).Select(x => x.Key) : [])
            .Concat(house?.Names(Viewer.Current) ?? []).Concat(shared?.SharedNames() ?? []).Distinct(StringComparer.OrdinalIgnoreCase)];

    /// <summary>
    /// Whose shared calendar this is, as <see cref="SharedNames"/> names them, for a name as the user or the contacts say it
    /// ("Robin", "Robin Ellis", "council" for "the council"); null if no calendar of theirs is shared.
    /// </summary>
    public string? Whose(string name)
    {
        name = Bare(name);
        if (name.Length == 0)
        {
            return null;
        }
        var first = name.Split(' ')[0];
        var names = SharedNames;
        return names.FirstOrDefault(k => Bare(k).Equals(name, StringComparison.OrdinalIgnoreCase))
            ?? names.FirstOrDefault(k => Bare(k).Split(' ')[0].Equals(first, StringComparison.OrdinalIgnoreCase));

        // "the council", "my sister's" → "council", "sister".
        static string Bare(string s) => Regex.Replace(s.Trim(), @"^(the|my|our)\s+|('s|’s)$", "", RegexOptions.IgnoreCase).Trim();
    }

    /// <summary>
    /// The shared calendars to check each of the user's events against because of the calendar it's on
    /// (<see cref="DeltaOptions.SharedCalendarsAgainst"/>: the council's, for anything on the HGC calendar).
    /// </summary>
    public IEnumerable<string> Against(CalendarEvent e)
    {
        var names = SharedNames;
        return options.SharedCalendarsAgainst.Where(a => names.Contains(a.Key, StringComparer.OrdinalIgnoreCase) && e.On(a.Value)).Select(a => a.Key);
    }

    /// <summary>
    /// The events on <paramref name="person"/>'s shared calendars (see <see cref="Whose"/>); empty if none. This engine's own
    /// (read from Home Assistant) and the workspaces', an event on both once.
    /// </summary>
    public async Task<List<CalendarEvent>> TheirEventsAsync(string person, DateTime from, DateTime to, CancellationToken ct)
    {
        if (Whose(person) is not { } key)
        {
            return [];
        }
        var own = options.Engine && options.SharedCalendarsFor(Viewer.Current).FirstOrDefault(x => x.Key.Equals(key, StringComparison.OrdinalIgnoreCase)).Value is { Length: > 0 } calendars
            ? await EventsAsync(from, to, ct, calendars) : [];
        return Distinct([.. own, .. Seen(house?.EventsOf(Viewer.Current, key, from, to) ?? []), .. shared?.SharedEvents(key, from, to) ?? []]);
    }

    /// <summary>
    /// The birthdays calendar's entries overlapping [from, to): this engine's own (<see cref="DeltaOptions.BirthdayCalendars"/>)
    /// and the workspaces', an entry on both once. Delta without an engine reads only the workspaces'.
    /// </summary>
    public async Task<List<CalendarEvent>> BirthdayEventsAsync(DateTime from, DateTime to, CancellationToken ct)
    {
        var own = options.Engine && options.BirthdayCalendars.Length > 0 ? await EventsAsync(from, to, ct, options.BirthdayCalendars) : [];
        return Distinct([.. own, .. shared?.BirthdayEvents(from, to) ?? []]);
    }

    /// <summary>Whether there's a birthdays calendar to read: this engine's, or the workspaces' (in the picture).</summary>
    public bool HasBirthdays => options.Engine && options.BirthdayCalendars.Length > 0 || shared is not null;

    /// <summary>
    /// Each day from <paramref name="from"/> for <paramref name="days"/>, between <paramref name="start"/> and
    /// <paramref name="end"/> (the evening, say): what the user and the other person have on. A timed event overlapping the hours
    /// by more than 15 minutes counts as busy; all-day ones are listed, not counted, since they're often reminders ("School
    /// break starts") rather than plans.
    /// </summary>
    public static List<FreeSlot> Slots(IEnumerable<CalendarEvent> mine, IEnumerable<CalendarEvent> theirs, DateOnly from, int days, TimeOnly start, TimeOnly end)
    {
        var mineList = mine.ToList();
        var theirList = theirs.ToList();
        var slots = new List<FreeSlot>();
        for (var d = 0; d < days; d++)
        {
            var day = from.AddDays(d);
            var a = day.ToDateTime(start);
            var b = end > start ? day.ToDateTime(end) : day.AddDays(1).ToDateTime(end);
            slots.Add(new FreeSlot(day, Busy(mineList, a, b), Busy(theirList, a, b),
                [.. mineList.Concat(theirList).Where(e => e.AllDay && DateOnly.FromDateTime(e.Start) <= day && day <= LastDay(e))
                    .Select(e => e.Title).Distinct()]));
        }
        return slots;

        static List<string> Busy(List<CalendarEvent> events, DateTime a, DateTime b) =>
            [.. events.Where(e => !e.AllDay && (Min(e.End, b) - Max(e.Start, a)).TotalMinutes > 15)
                .Select(e => $"{e.Title} {e.Start.ToString("h:mm tt", CultureInfo.InvariantCulture)}-{e.End.ToString("h:mm tt", CultureInfo.InvariantCulture)}")];
        // An all-day event's end is the day after its last (Google's way).
        static DateOnly LastDay(CalendarEvent e) => DateOnly.FromDateTime(e.End > e.Start ? e.End.AddMinutes(-1) : e.Start);
        static DateTime Min(DateTime x, DateTime y) => x < y ? x : y;
        static DateTime Max(DateTime x, DateTime y) => x > y ? x : y;
    }

    /// <summary>A date ("2026-12-01") or a date and time with offset, in local time.</summary>
    public DateTime? Local(string text) =>
        text.Length == 10 && DateTime.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ? day
        : DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var t) ? TimeZoneInfo.ConvertTime(t, _zone).DateTime
        : null;

    /// <summary>A local time as an instant (for an event's start in UTC and the like).</summary>
    public DateTimeOffset Instant(DateTime local) => new(local, _zone.GetUtcOffset(local));
}
