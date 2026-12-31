using System.Text.Json;
using System.Text.Json.Nodes;
using Delta.Agent.Compartments;
using Delta.Agent.Data;
using Delta.Agent.Picture;
using Microsoft.EntityFrameworkCore;

namespace Delta.Agent;

/// <summary>What someone at home sees of a booking another person shares with them.</summary>
public static class TripLevels
{
    /// <summary>What, when and where.</summary>
    public const string Plan = "plan";

    /// <summary>The same, with its confirmation number and notes: enough to check in, or to cancel it.</summary>
    public const string Details = "details";

    /// <summary>The same, and they may change it.</summary>
    public const string Change = "change";

    /// <summary>From least to most.</summary>
    public static readonly string[] All = [Plan, Details, Change];

    public static bool Tells(string? level) => level is Details or Change;

    public static string Most(IEnumerable<string> levels) => levels.MaxBy(l => Array.IndexOf(All, l)) ?? "";
}

/// <summary>
/// A booking of their own that someone at home shared with others there (docs/architecture/household.md, "Sharing a trip"): a
/// copy that follows theirs, kept by whose it is.
/// </summary>
[PrimaryKey(nameof(Person), nameof(Key))]
public sealed class SharedBooking
{
    /// <summary>Who shared it, by id; "" for whoever runs the workspace.</summary>
    public string Person { get; set; } = "";

    /// <summary>What their Delta calls it: nothing of where it is.</summary>
    public string Key { get; set; } = "";

    /// <summary>The booking (<see cref="HandedBooking"/>), as JSON.</summary>
    public string Given { get; set; } = "{}";

    public HandedBooking? Now() => JsonSerializer.Deserialize<HandedBooking>(Given, JsonSerializerOptions.Web);
}

/// <param name="Trip">What it's part of: those of one trip say the same.</param>
/// <param name="Levels">What each of the others sees of it (<see cref="TripLevels"/>), by id. Whoever isn't in it sees nothing.</param>
/// <param name="Going">Who of them it's for too, by id: it joins their own trips. The others only see that it's there.</param>
/// <param name="Start">As booked, on the venue's clock.</param>
/// <param name="Flight">A flight's latest status, as its records say it.</param>
/// <param name="Confirmation">Null when nobody it's shared with sees it; the notes and what the airline said too.</param>
public sealed record HandedBooking(string Key, string Trip, Dictionary<string, string> Levels, List<string>? Going, BookingKind Kind, string Title, string Provider,
    string? Start, string? End, DateTimeOffset? StartsAt, DateTimeOffset? EndsAt, string? FlightNumber, string FromPlace, string ToPlace, string Address,
    JsonObject? Flight = null, string? Confirmation = null, string? Details = null, string? FlightSummary = null);

/// <summary>Every booking someone shares, as their Delta sends it to the house: what isn't in it goes.</summary>
public sealed record SharedTripsRequest(List<HandedBooking>? Bookings);

/// <summary>A change to someone's own booking, asked for by another person it's shared with.</summary>
/// <param name="Do">"change" or "remove".</param>
public sealed record TripAskRequest(string? Person, string? Key, string? Do, BookingEdit? Edit = null);

/// <summary>The same, waiting for its owner's Delta.</summary>
public sealed record TripAsk(string Id, string By, string ByName, string Key, string Do, BookingEdit? Edit);

/// <summary>What the owner's Delta said of it. <c>Error</c>: why it wasn't done.</summary>
public sealed record TripAskDone(string? Error);

/// <summary>
/// The trips and plans people at home shared with each other, on the house's side: what each of them sees of the others', and
/// the changes they ask for (<see cref="HouseAsks{T}"/>). The house's own checks don't look at them: each person's Delta has
/// what's theirs to know, and says what follows from it.
/// </summary>
/// <param name="nameOf">What the others call someone.</param>
/// <param name="poke">Something changed that the others' Deltas should hear of.</param>
public sealed class HouseTrips(DeltaOptions options, Func<string, string?>? nameOf = null, Action? poke = null)
{
    /// <summary>The most bookings of one person that are kept.</summary>
    public const int Most = 1000;

    public TimeSpan Reach { get; init; } = TimeSpan.FromSeconds(20);

    public TimeSpan Finish { get; init; } = TimeSpan.FromSeconds(40);

    public HouseAsks<TripAsk> Asks { get; } = new(poke);

    /// <summary>What <paramref name="viewer"/> sees of the others' bookings, with whose each is and what they may see of it.</summary>
    public List<(string Person, string Name, HandedBooking Booking, string Level)> For(string viewer)
    {
        if (!options.Engine)
        {
            return [];
        }
        using var db = EngineDb.Open(options);
        var list = new List<(string, string, HandedBooking, string)>();
        foreach (var row in db.SharedBookings.AsNoTracking().Where(b => b.Person != viewer).OrderBy(b => b.Person).ThenBy(b => b.Key).AsEnumerable())
        {
            if (nameOf?.Invoke(row.Person) is not { Length: > 0 } name  // not here any more
                || row.Now() is not { } b || b.Levels.GetValueOrDefault(viewer) is not { } level || !TripLevels.All.Contains(level))
            {
                continue;
            }
            list.Add((row.Person, name, TripLevels.Tells(level) ? b : b with { Confirmation = null, Details = null, FlightSummary = null }, level));
        }
        return list;
    }

    /// <summary>Takes what <paramref name="person"/> shares now, in place of what they shared before. Why not, when it makes no sense.</summary>
    public string? Take(string person, SharedTripsRequest request)
    {
        var given = request.Bookings ?? [];
        if (given.Any(b => b is not { Key.Length: > 0, Trip: not null, Levels: not null, Title: not null, Provider: not null, FromPlace: not null, ToPlace: not null, Address: not null })
            || given.Select(b => b.Key).Distinct().Count() != given.Count)
        {
            return "Those aren't bookings.";
        }
        using (var db = EngineDb.Open(options))
        {
            using var tx = db.Database.BeginTransaction();
            db.SharedBookings.Where(b => b.Person == person).ExecuteDelete();
            db.SharedBookings.AddRange(given.Take(Most).Select(b => new SharedBooking
            {
                Person = person, Key = b.Key,
                Given = JsonSerializer.Serialize(b with
                {
                    Levels = b.Levels.Where(l => l.Key != person && TripLevels.All.Contains(l.Value)).ToDictionary(l => l.Key, l => l.Value),
                    Title = Quarantine.Clip(b.Title, 300), Provider = Quarantine.Clip(b.Provider, 200), FromPlace = Quarantine.Clip(b.FromPlace, 200),
                    ToPlace = Quarantine.Clip(b.ToPlace, 200), Address = Quarantine.Clip(b.Address, 300),
                    Confirmation = b.Confirmation is null ? null : Quarantine.Clip(b.Confirmation, 100), Details = b.Details is null ? null : Quarantine.Clip(b.Details, 2000),
                }, JsonSerializerOptions.Web),
            }));
            db.SaveChanges();
            tx.Commit();
        }
        poke?.Invoke();
        return null;
    }

    /// <summary>Everything someone shared goes: they stopped, or they aren't a member any more.</summary>
    public void Forget(string person)
    {
        using (var db = EngineDb.Open(options))
        {
            db.SharedBookings.Where(b => b.Person == person).ExecuteDelete();
        }
        poke?.Invoke();
    }

    /// <summary>The same for everyone who isn't among <paramref name="here"/> (or whoever runs it).</summary>
    public void Keep(IReadOnlyCollection<string> here)
    {
        List<string> gone;
        using (var db = EngineDb.Open(options))
        {
            gone = [.. db.SharedBookings.Select(b => b.Person).Distinct().AsEnumerable().Where(p => p.Length > 0 && !here.Contains(p))];
        }
        gone.ForEach(Forget);
    }

    /// <summary>
    /// Asks the owner's Delta for a change, and waits until it's made. Why it wasn't, for whoever asked; null when it was. Their
    /// Delta checks again that they may: the choice is kept there.
    /// </summary>
    public async Task<string?> AskAsync(string by, TripAskRequest r, CancellationToken ct)
    {
        if (r.Person is not { } owner || For(by).FirstOrDefault(b => b.Person == owner && b.Booking.Key == r.Key) is not { Booking: not null } theirs || theirs.Level != TripLevels.Change)
        {
            return "That booking isn't shared with you to change, or isn't there any more.";
        }
        if (r.Do is not ("change" or "remove") || r.Do == "change" && r.Edit is null)
        {
            return "Say what to change.";
        }
        if (r.Edit is { } edit && EngineApi.BookingProblem(edit, adding: false) is { } problem)
        {
            return problem;
        }
        var ask = new TripAsk(Guid.NewGuid().ToString("N"), by, nameOf?.Invoke(by) ?? "Someone at home", theirs.Booking.Key, r.Do, r.Do == "change" ? r.Edit : null);
        return await Asks.AskAsync(owner, theirs.Name, "the booking", ask.Id, ask, Reach, Finish, ct);
    }

    public static void Map(RouteGroupBuilder api)
    {
        // Whoever sends it, it's theirs: only they replace it, take it back, or make the changes asked of them.
        api.MapPut("/shared-trips", (SharedTripsRequest request, HouseTrips house) =>
            house.Take(Viewer.Current ?? "", request) is { } problem ? Results.BadRequest(new { error = problem }) : Results.Ok(new { ok = true }));
        api.MapDelete("/shared-trips", (HouseTrips house) =>
        {
            house.Forget(Viewer.Current ?? "");
            return Results.Ok(new { ok = true });
        });
        api.MapPost("/shared-trips/asked/{id}/start", (string id, HouseTrips house) =>
            house.Asks.Start(Viewer.Current ?? "", id) is { } ask ? Results.Ok(ask) : Results.NotFound(new { error = "Nobody waits for that any more." }));
        api.MapPost("/shared-trips/asked/{id}/done", (string id, TripAskDone done, HouseTrips house) =>
            house.Asks.Answer(Viewer.Current ?? "", id, done.Error) ? Results.Ok(new { ok = true }) : Results.NotFound(new { error = "Nobody waits for that any more." }));
        // A change to someone else's.
        api.MapPost("/shared-trips/ask", async (TripAskRequest request, HouseTrips house, CancellationToken ct) =>
            await house.AskAsync(Viewer.Current ?? "", request, ct) is { } problem ? Results.BadRequest(new { error = problem }) : Results.Ok(new { ok = true }));
    }
}

/// <summary>
/// The others' bookings as each person's Delta gets them, never someone's own. One they're going on is a booking of theirs like
/// any other (<see cref="RecordKinds.Booking"/>). One they aren't is somebody else's plan, like an event on a shared calendar
/// (<see cref="RecordKinds.Shared"/>): nothing that asks where the user will be, or what they have on, reads it.
/// </summary>
public sealed class HouseTripProjector(HouseTrips house, Owners owners, RecordShape shape, bool going) : IProjector
{
    /// <summary>What a booking they aren't going on says it is, among the other things people share.</summary>
    public const string Theirs = "booking";

    /// <summary>What these records' local ids start with.</summary>
    public const string Prefix = "theirs-";

    /// <summary>The local id of the record that says which changes wait for someone's Delta.</summary>
    public const string AskedLocal = "trip-changes-asked";

    public string Kind => going ? RecordKinds.Booking : RecordKinds.Shared;

    public string Name => going ? "trips-shared-going" : "trips-shared";

    public Task<IReadOnlyList<PictureRecord>?> ProjectAsync(CancellationToken ct) => ProjectForAsync("", ct);

    public Task<IReadOnlyList<PictureRecord>?> ProjectForAsync(string person, CancellationToken ct)
    {
        var list = new List<PictureRecord>();
        foreach (var (owner, name, b, level) in house.For(person).Where(b => (b.Booking.Going?.Contains(person) == true) == going))
        {
            var structure = new JsonObject
            {
                ["kind"] = going ? b.Kind.Name() : Theirs, ["booking"] = b.Kind.Name(), ["status"] = BookingStatus.Confirmed.Name(), ["start"] = b.Start, ["end"] = b.End,
                ["startsAt"] = b.StartsAt?.ToString("O"), ["endsAt"] = b.EndsAt?.ToString("O"), ["away"] = going && b.Kind.IsTravel(),
                ["source"] = BookingSource.Manual.Name(), ["flightStatus"] = b.Flight?.DeepClone(),
            };
            var content = new JsonObject
            {
                ["title"] = b.Title, ["provider"] = b.Provider, ["confirmation"] = b.Confirmation ?? "", ["flight"] = b.FlightNumber, ["from"] = b.FromPlace, ["to"] = b.ToPlace,
                ["address"] = b.Address, ["details"] = b.Details ?? "", ["flightSummary"] = b.FlightSummary,
                ["whose"] = name, ["person"] = owner, ["key"] = b.Key, ["trip"] = b.Trip, ["change"] = level == TripLevels.Change,
            };
            list.Add(shape.Make(ItemId.Of(owners.Self, Kind, $"{Prefix}{(going ? "" : "trip-")}{(owner.Length > 0 ? owner : "-")}-{b.Key}"), structure, content));
        }
        if (!going && house.Asks.Asked(person) is { Count: > 0 } asked)
        {
            list.Add(shape.Make(ItemId.Of(owners.Self, Kind, AskedLocal), new JsonObject { ["kind"] = "asked" }, new JsonObject { ["ids"] = new JsonArray([.. asked.Select(id => (JsonNode)id)]) }));
        }
        return Task.FromResult<IReadOnlyList<PictureRecord>?>(list);
    }
}
