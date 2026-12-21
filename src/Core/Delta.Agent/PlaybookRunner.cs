using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Delta.Agent.Data;
using Microsoft.EntityFrameworkCore;

namespace Delta.Agent;

/// <summary>Something that happened a playbook may be waiting for.</summary>
/// <param name="Occurrence">
/// Which one: the same event, flight or unlocked door is the same text on every pass, so a playbook runs for it once. It
/// carries when it began, so the next time is another.
/// </param>
/// <param name="Detail">What happened, in words.</param>
public sealed record PlaybookSignal(PlaybookTriggerKind Kind, string Occurrence, string Detail, IReadOnlyDictionary<string, string> Values);

/// <summary>
/// How long each thing in the house has been as it is, watched from pass to pass. Home Assistant's own <c>last_changed</c> starts
/// again whenever it restarts, and everything is "unavailable" for a moment: neither is a change here, so nobody "arrives
/// home" because Home Assistant restarted. Kept in the database, so Delta restarting isn't a change either.
/// </summary>
/// <param name="options">Where it's kept; null only remembers (tests).</param>
public sealed class StateWatch(DeltaOptions? options = null)
{
    /// <summary>
    /// Not looked at for this long (no playbook needed it, Delta or Home Assistant was off), what happened meanwhile isn't
    /// news: someone who got home hours ago doesn't "arrive" now.
    /// </summary>
    private static readonly TimeSpan Gap = TimeSpan.FromMinutes(15);

    private readonly Dictionary<string, (string State, DateTimeOffset Since, DateTimeOffset At)> _seen = [];
    private bool _loaded = options is null;
    private bool _changed;
    private DateTimeOffset _saved;

    /// <summary>Notes a state: since when it's been so, and whether it changed from another since the last pass.</summary>
    /// <param name="changedAt">When Home Assistant says it changed, if it does.</param>
    /// <returns>Null while the state isn't known, and never was.</returns>
    public (string State, DateTimeOffset Since, bool Changed)? Note(string id, string? state, DateTimeOffset? changedAt, DateTimeOffset now)
    {
        Load();
        var had = _seen.TryGetValue(id, out var last);
        var gap = had && now - last.At > Gap;
        if (state is null or "" or "unknown" or "unavailable")
        {
            return had && !gap ? (last.State, last.Since, false) : null;
        }
        // As before, unless it changed and changed back while nobody looked.
        if (had && last.State == state && !(gap && changedAt > last.At))
        {
            _seen[id] = (state, last.Since, now);
            return (state, last.Since, false);
        }
        var since = changedAt is { } at && at <= now ? at : now;
        _seen[id] = (state, since, now);
        _changed = true;
        return (state, since, had && !gap);
    }

    private void Load()
    {
        if (_loaded)
        {
            return;
        }
        using var db = LocalDb.Open(options!);
        foreach (var row in db.WatchedStates.AsNoTracking())
        {
            _seen[row.Id] = (row.State, row.Since, row.LookedAt);
        }
        _loaded = true;
    }

    /// <summary>Keeps it: when something changed, else every few minutes (when each was last looked at).</summary>
    public void Save(DateTimeOffset now)
    {
        if (options is null || _seen.Count == 0 || (!_changed && now - _saved < TimeSpan.FromMinutes(5)))
        {
            return;
        }
        using var db = LocalDb.Open(options);
        var rows = db.WatchedStates.ToDictionary(r => r.Id);
        foreach (var (id, (state, since, at)) in _seen)
        {
            if (!rows.TryGetValue(id, out var row))
            {
                db.WatchedStates.Add(row = new WatchedState { Id = id });
            }
            (row.State, row.Since, row.LookedAt) = (state, since, at);
        }
        db.SaveChanges();
        (_changed, _saved) = (false, now);
    }
}

/// <summary>How something a playbook waits for was when last looked at (<see cref="StateWatch"/>).</summary>
public sealed class WatchedState
{
    /// <summary>"presence:" and a name, or a Home Assistant entity.</summary>
    public required string Id { get; set; }

    public string State { get; set; } = "";

    public DateTimeOffset Since { get; set; }

    public DateTimeOffset LookedAt { get; set; }
}

/// <summary>What a pass over the house, the calendar, the flights and the findings says happened. Plain code over what's given.</summary>
public static class PlaybookSignals
{
    /// <summary>
    /// Someone arriving or leaving (seen changing between two passes), and nobody being home, with for how long: only when
    /// it's known of everyone that they're out.
    /// </summary>
    public static List<PlaybookSignal> Presence(IReadOnlyList<(string Name, string? State, DateTimeOffset? Changed)> people, StateWatch watch, DateTimeOffset now)
    {
        var found = new List<PlaybookSignal>();
        var known = people.Select(p => (p.Name, At: watch.Note($"presence:{p.Name}", p.State is null or "" or "unknown" or "unavailable" ? null
            : p.State == "home" ? "home" : "away", p.Changed, now))).ToList();
        foreach (var (name, at) in known)
        {
            if (at is not { Changed: true } a)
            {
                continue;
            }
            var arrived = a.State == "home";
            found.Add(new PlaybookSignal(PlaybookTriggerKind.Presence, $"{(arrived ? "arrivedHome" : "leftHome")}:{name}:{a.Since.ToUnixTimeSeconds()}",
                $"{name} {(arrived ? "got home" : "left home")}", new Dictionary<string, string> { ["event"] = arrived ? "arrivedHome" : "leftHome", ["person"] = name }));
        }
        if (known.Count > 0 && known.All(k => k.At is { State: "away" }))
        {
            var since = known.Max(k => k.At!.Value.Since);
            var minutes = (int)(now - since).TotalMinutes;
            found.Add(new PlaybookSignal(PlaybookTriggerKind.Presence, $"nobodyHomeFor:{since.ToUnixTimeSeconds()}", $"Nobody home for {Span(minutes)}",
                new Dictionary<string, string> { ["event"] = "nobodyHomeFor", ["minutes"] = minutes.ToString(CultureInfo.InvariantCulture) }));
        }
        return found;
    }

    /// <summary>How the things the playbooks name are, and for how long (<paramref name="wanted"/>: what they call them).</summary>
    public static List<PlaybookSignal> House(JsonArray states, IReadOnlyCollection<string> wanted, StateWatch watch, DateTimeOffset now)
    {
        var found = new List<PlaybookSignal>();
        foreach (var s in states.OfType<JsonObject>())
        {
            var id = (string?)s["entity_id"] ?? "";
            var name = (string?)s["attributes"]?["friendly_name"] ?? id;
            if (!wanted.Any(w => id.Contains(w, StringComparison.OrdinalIgnoreCase) || name.Contains(w, StringComparison.OrdinalIgnoreCase))
                || watch.Note(id, (string?)s["state"], Changed(s), now) is not { } at)
            {
                continue;
            }
            var minutes = (int)(now - at.Since).TotalMinutes;
            found.Add(new PlaybookSignal(PlaybookTriggerKind.HomeState, $"{id}:{at.State}:{at.Since.ToUnixTimeSeconds()}", $"{name} {at.State} for {Span(minutes)}",
                new Dictionary<string, string> { ["entity"] = id, ["name"] = name, ["state"] = at.State, ["minutes"] = minutes.ToString(CultureInfo.InvariantCulture) }));
        }
        return found;
    }

    /// <summary>Timed events coming up in the next day, with how long until each.</summary>
    public static List<PlaybookSignal> Events(IEnumerable<(string Title, DateTimeOffset Start)> events, DateTimeOffset now) =>
        [.. events.Where(e => e.Start >= now && e.Start - now <= TimeSpan.FromDays(1)).Select(e =>
        {
            var minutes = (int)(e.Start - now).TotalMinutes;
            return new PlaybookSignal(PlaybookTriggerKind.BeforeEvent, $"event:{Watchtower.Norm(e.Title)}@{e.Start.ToUnixTimeSeconds()}",
                $"{e.Title} in {Span(minutes)}", new Dictionary<string, string>
                {
                    ["title"] = e.Title, ["minutesUntil"] = minutes.ToString(CultureInfo.InvariantCulture), ["starts"] = e.Start.ToString("o"),
                });
        })];

    /// <summary>A booked flight cancelled, or leaving later than it was booked for.</summary>
    /// <param name="booked">When it was booked to leave, by the airport's clock (as the airline says the new time).</param>
    public static PlaybookSignal? Flight(long id, string title, DateTime booked, FlightState state)
    {
        if (state.Status == FlightStage.Cancelled)
        {
            return new PlaybookSignal(PlaybookTriggerKind.FlightChange, $"flight:{id}:cancelled", $"{title} was cancelled",
                new Dictionary<string, string> { ["cancelled"] = "true" });
        }
        if (Delay(booked, state.Departs) is not { } minutes || minutes <= 0)
        {
            return null;
        }
        return new PlaybookSignal(PlaybookTriggerKind.FlightChange, $"flight:{id}:delayed", $"{title} leaves {Span(minutes)} late",
            new Dictionary<string, string> { ["delayMinutes"] = minutes.ToString(CultureInfo.InvariantCulture) });
    }

    /// <summary>
    /// How late "8:25 PM" is for a flight booked at <paramref name="booked"/>: past midnight is the next day, and a time a
    /// little before it is early. Null when the airline gave no time.
    /// </summary>
    public static int? Delay(DateTime booked, string departs)
    {
        if (!DateTime.TryParse(departs, CultureInfo.InvariantCulture, DateTimeStyles.NoCurrentDateDefault, out var said))
        {
            return null;
        }
        var minutes = (int)(said.TimeOfDay - booked.TimeOfDay).TotalMinutes;
        return minutes < -6 * 60 ? minutes + 24 * 60 : minutes > 18 * 60 ? minutes - 24 * 60 : minutes;
    }

    /// <summary>When Home Assistant says a state began.</summary>
    public static DateTimeOffset? Changed(JsonNode state) =>
        DateTimeOffset.TryParse((string?)state["last_changed"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var at) ? at : null;

    private static string Span(int minutes) => minutes < 1 ? "a moment" : minutes < 90 ? $"{minutes} min" : $"{minutes / 60} h{(minutes % 60 > 0 ? $" {minutes % 60} min" : "")}";
}

/// <summary>
/// Runs the playbooks, every minute: the scheduled ones at their time, and the rest when what they wait for happens. It reads
/// only what an enabled playbook needs, so one without any costs nothing. A source out of touch is tried again next minute.
/// </summary>
public sealed class PlaybookRunner(Playbooks playbooks, DeltaOptions options, ILogger<PlaybookRunner> log, HomeAssistant? ha = null, Home? house = null,
    CalendarReader? calendar = null, Itineraries? itineraries = null, FlightStatus? flights = null, Insights? insights = null,
    IOtherEvents? otherEvents = null) : Job
{
    /// <summary>A finding this old isn't news to a playbook made or turned on since.</summary>
    private static readonly TimeSpan News = TimeSpan.FromHours(2);

    private readonly TimeZoneInfo _zone = TimeZoneInfo.FindSystemTimeZoneById(options.You.TimeZone);
    private readonly StateWatch _watch = new(options);

    /// <summary>Whether this process reads the house itself (an engine that runs one).</summary>
    private bool HasHouse => options.Engine && options.HomeControl && ha is { Connected: true };

    /// <summary>What can start a playbook here, and why not for one that can't.</summary>
    public string? CantTrigger(PlaybookTriggerKind kind) => kind switch
    {
        PlaybookTriggerKind.HomeState when !options.Engine => "Delta itself doesn't watch the house: make this one in the workspace that runs it.",
        PlaybookTriggerKind.HomeState or PlaybookTriggerKind.Presence when options.Engine && !HasHouse => "This workspace isn't connected to Home Assistant.",
        PlaybookTriggerKind.FlightChange when !options.Engine => "Flights are followed in the workspace that booked them: make this one there.",
        _ => null,
    };

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await PassAsync(TimeZoneInfo.ConvertTime(DateTimeOffset.Now, _zone), stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
            {
                log.LogWarning(ex, "Playbook pass failed.");
            }
            await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);
        }
    }

    /// <summary>One look at everything the enabled playbooks wait for. Returns what ran.</summary>
    public async Task<List<PlaybookRun>> PassAsync(DateTimeOffset now, CancellationToken ct, IActionExecutor? overrideExecutor = null)
    {
        var ran = new List<PlaybookRun>();
        var all = playbooks.All();
        if (all.Count == 0)
        {
            return ran;
        }
        var kinds = all.Select(p => p.TriggerKind).ToHashSet();
        var needHome = all.Any(p => p.Conditions().AtHomeOnly);

        // The house, once, for whoever needs it.
        JsonArray? states = null;
        if (HasHouse && (kinds.Contains(PlaybookTriggerKind.HomeState) || kinds.Contains(PlaybookTriggerKind.Presence) || needHome))
        {
            states = await TryAsync("the house", () => ha!.GetStatesAsync(ct), ct);
        }
        IReadOnlyList<(string Name, string? State, DateTimeOffset? Changed)>? people = null;
        if (states is not null)
        {
            people = [.. states.OfType<JsonObject>().Where(s => options.Follows((string?)s["entity_id"] ?? ""))
                .Select(s => ((string?)s["attributes"]?["friendly_name"] ?? (string)s["entity_id"]!, (string?)s["state"], PlaybookSignals.Changed(s)))];
        }
        else if (!options.Engine && house is not null && (kinds.Contains(PlaybookTriggerKind.Presence) || needHome))
        {
            people = (await TryAsync("who's home", () => house.PeopleAsync(ct), ct))?
                .Select(p => (p.Name, p.Home switch { true => "home", false => "away", null => (string?)null }, (DateTimeOffset?)null)).ToList();
        }
        // Not known to be home isn't home: "only when I'm home" then waits.
        var names = new[] { options.You.Name, options.You.FullName }.Concat(options.You.Nicknames).Where(n => n is { Length: > 0 }).ToList();
        var atHome = people?.Any(p => p.State == "home" && names.Any(n => n.Equals(p.Name.Trim(), StringComparison.OrdinalIgnoreCase))) == true;

        foreach (var pb in all.Where(p => p.TriggerKind == PlaybookTriggerKind.Schedule))
        {
            var occurrence = $"schedule:{now:yyyy-MM-dd}:{Time(pb)}";
            if (Playbooks.MatchesSchedule(pb, now.DateTime) && playbooks.CanFire(pb, now, atHome) && !playbooks.RanFor(pb.Id, occurrence))
            {
                ran.Add(await playbooks.ExecutePlaybookAsync(pb, now.ToString("ddd h:mm tt", CultureInfo.InvariantCulture), now, ct, overrideExecutor, occurrence));
            }
        }

        var signals = new List<PlaybookSignal>();
        if (people is not null && kinds.Contains(PlaybookTriggerKind.Presence))
        {
            signals.AddRange(PlaybookSignals.Presence(people, _watch, now));
        }
        if (states is not null && kinds.Contains(PlaybookTriggerKind.HomeState))
        {
            var wanted = all.Where(p => p.TriggerKind == PlaybookTriggerKind.HomeState).Select(p => PlaybookForm.Text(p.TriggerConfigJson, "entity"))
                .Where(e => e.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase);
            signals.AddRange(PlaybookSignals.House(states, wanted, _watch, now));
        }
        _watch.Save(now);
        if (kinds.Contains(PlaybookTriggerKind.BeforeEvent) && calendar is not null)
        {
            var own = await TryAsync("the calendar", () => calendar.EventsAsync(now.DateTime.Date, now.DateTime.Date.AddDays(2), ct), ct) ?? [];
            var events = CalendarEvent.Join(own, otherEvents?.Events(now.DateTime.Date, now.DateTime.Date.AddDays(2)) ?? [], null);
            signals.AddRange(PlaybookSignals.Events(events.Where(e => !e.AllDay).Select(e => (e.Title, calendar.Instant(e.Start))), now));
        }
        if (kinds.Contains(PlaybookTriggerKind.FlightChange) && options.Engine && itineraries is not null && flights is not null)
        {
            foreach (var f in itineraries.Bookings(now.AddDays(-1)).Where(b => b.Kind == BookingKind.Flight && b.StartsAt is { } at && at > now.AddHours(-12) && at < now.AddDays(3)))
            {
                if (f.Start is { HasTime: true } booked && flights.Get(f.Id) is { } state && PlaybookSignals.Flight(f.Id, f.FlightNumber ?? f.Title, booked.At, state) is { } change)
                {
                    signals.Add(change);
                }
            }
        }
        if (kinds.Contains(PlaybookTriggerKind.InsightKind) && insights is not null)
        {
            signals.AddRange(insights.Active().Where(i => i.Created > now - News).Select(i => new PlaybookSignal(PlaybookTriggerKind.InsightKind,
                $"insight:{i.Id}", i.Title, new Dictionary<string, string> { ["kind"] = i.Kind.Name() })));
        }

        foreach (var s in signals)
        {
            ran.AddRange(await playbooks.FireEventAsync(s.Kind, s.Values, now, ct, atHome, overrideExecutor, s.Occurrence, s.Detail));
        }
        return ran;
    }

    private static string Time(Playbook playbook) => PlaybookForm.Text(playbook.TriggerConfigJson, "time");

    private async Task<T?> TryAsync<T>(string what, Func<Task<T>> read, CancellationToken ct) where T : class?
    {
        try
        {
            return await read();
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            log.LogInformation("Playbooks: {What} can't be read ({Message}); trying again next time.", what, ex.Message);
            return null;
        }
    }
}
