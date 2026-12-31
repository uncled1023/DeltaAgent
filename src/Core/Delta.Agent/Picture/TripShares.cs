using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Text.Json.Nodes;
using Delta.Agent.Data;
using Delta.Workspaces;
using Microsoft.EntityFrameworkCore;

namespace Delta.Agent.Picture;

/// <summary>What one person at home sees of one of the user's own trips, or of a plan that's on none.</summary>
[Logged("tripShare", "Trip shared at home", nameof(Name))]
[Index(nameof(Trip), nameof(Person), IsUnique = true)]
public sealed class StoredTripShare
{
    [Key]
    public long Id { get; set; }

    /// <summary>What was shared (<see cref="TripShareBooking"/>): a trip is known by its bookings, as its dates may move.</summary>
    public string Trip { get; set; } = "";

    /// <summary>What it was called when it was shared.</summary>
    public string Name { get; set; } = "";

    /// <summary>A trip, with what's added to it later; else that one booking.</summary>
    public bool Whole { get; set; }

    /// <summary>Who it's shared with, by id; "" for whoever runs the install.</summary>
    public string Person { get; set; } = "";

    /// <summary>What they see (<see cref="TripLevels"/>).</summary>
    public string Level { get; set; } = "";

    /// <summary>They're going too: it's among their own trips.</summary>
    public bool Going { get; set; }
}

/// <summary>A booking of something shared: those it had then, and those that joined it since.</summary>
[PrimaryKey(nameof(Trip), nameof(Gid))]
public sealed class TripShareBooking
{
    public string Trip { get; set; } = "";

    public string Gid { get; set; } = "";
}

/// <summary>Something another person at home changed in the user's own bookings, for the change log.</summary>
[Logged("tripChange", "Your booking changed by someone at home", nameof(What), Fixed = "Change the booking itself, on the Trips page.")]
public sealed class StoredTripChange
{
    public long Id { get; set; }

    public string By { get; set; } = "";

    public string What { get; set; } = "";

    public DateTimeOffset At { get; set; }
}

/// <param name="Level">What they see (<see cref="TripLevels"/>); none or "": nothing.</param>
/// <param name="Going">They're going too.</param>
public sealed record TripFor(string? Level, bool Going = false);

/// <summary>Who sees a trip or plan from now on, by id: whoever isn't in it doesn't.</summary>
public sealed record TripShareRequest(Dictionary<string, TripFor>? People);

/// <summary>
/// The user's own trips and plans shared at home, one by one and person by person (docs/architecture/household.md, "Sharing a
/// trip"). This is their Delta's side: it keeps what they picked, sends the house a copy that follows the bookings, with no more
/// in it than somebody there may see, and makes the changes that those who may ask for. Neither workspace knows of the other.
/// </summary>
/// <param name="commands">Asked for when it's needed: what carries them out reads the trips too.</param>
/// <remarks>Only what's in an Open workspace of the user's own: not the house's (there already), a Sealed one's, or what others shared.</remarks>
public sealed class TripShares(DeltaOptions options, WorkspaceHub hub, EngineForward forward, SharingView sharing, Itineraries itineraries, Others elsewhere, PictureStore picture,
    Func<IItemCommands> commands, ILogger<TripShares> log) : Job
{
    /// <summary>How long after it's over a booking stays at home.</summary>
    public static readonly TimeSpan Back = TimeSpan.FromDays(30);

    private readonly HouseCopy _copy = new(options, hub, forward, log, MemberAccess.SharedTripsPage);
    private readonly Lock _follow = new();

    public static void Map(RouteGroupBuilder api)
    {
        // {key}: a trip's (as the Trips page names it), or a plan's booking's.
        api.MapGet("/trip-shares/{key}", (string key, TripShares shares) => shares.State(Uri.UnescapeDataString(key)) is { } state ? Results.Ok(state) : Results.NotFound());
        api.MapPut("/trip-shares/{key}", async (string key, TripShareRequest request, TripShares shares, CancellationToken ct) =>
        {
            var (error, moving) = await shares.ChooseAsync(Uri.UnescapeDataString(key), request, ct);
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
                log.LogWarning(ex, "Keeping shared trips the same failed; trying again shortly.");
            }
            await Task.Delay(HouseCopy.Listen, stoppingToken);
        }
    }

    // ---- what there is ---------------------------------------------------------------------------------------------------

    /// <summary>Who else at home may see plans.</summary>
    public List<HousePerson> With => options.HasHouse ? [.. sharing.Among(options.House, Areas.Calendars)] : [];

    private string? WhyNot() => !options.HasHouse ? "The house needs a workspace of its own first."
        : With.Count == 0 ? "Nobody else at home may see calendars and plans yet. Whoever runs the server turns that on in Settings, under People." : null;

    private HashSet<string> Sources() => [.. hub.Linked().Where(w => w.Open && w.Name != options.House).Select(w => w.Name)];

    /// <summary>The user's own to share, of these.</summary>
    private static List<Booking> Mine(IEnumerable<Booking> bookings, HashSet<string> sources) =>
        [.. bookings.Where(b => b.Theirs is null && b.Source != BookingSource.Workspace && ItemId.TryParse(b.Gid, out var id) && sources.Contains(id.Owner))];

    private static bool IsTrip(Trip t) => t.Title != "Plans";

    /// <summary>A trip, or a plan on none, by the key its page has.</summary>
    private (string Name, bool Whole, List<Booking> Mine, int Others)? Find(string key)
    {
        var sources = Sources();
        foreach (var t in itineraries.Trips(DateTimeOffset.Now.AddDays(-1)))
        {
            if (IsTrip(t) ? TripPlanner.Key(t) == key : t.Bookings.Any(b => b.Key == key))
            {
                var bookings = IsTrip(t) ? t.Bookings : [.. t.Bookings.Where(b => b.Key == key)];
                var mine = Mine(bookings, sources);
                return mine.Count == 0 ? null : (IsTrip(t) ? t.Title : bookings[0].Title, IsTrip(t), mine, bookings.Count - mine.Count);
            }
        }
        return null;
    }

    /// <summary>What <paramref name="said"/> could mean, by its key or words in it: a trip or plan of the user's own that's coming up.</summary>
    public List<(string Key, string What)> Find(string said, bool shared)
    {
        var sources = Sources();
        var words = said.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries).Except(["the", "my", "to", "trip"]).ToList();
        var seen = Seen();
        var found = new List<(string, string)>();
        void Add(string key, string what, List<Booking> mine)
        {
            if (mine.Count > 0 && (!shared || seen.Of(mine) is not null) && (key == said.Trim() || words.Count > 0
                && words.All(w => $"{what} {string.Join(" ", mine.Select(b => $"{b.Title} {b.ToPlace}"))}".Contains(w, StringComparison.OrdinalIgnoreCase))))
            {
                found.Add((key, $"{what}, {Itineraries.Pretty(mine[0].Start)}"));
            }
        }
        foreach (var t in itineraries.Trips(DateTimeOffset.Now.AddDays(-1)))
        {
            if (IsTrip(t))
            {
                Add(TripPlanner.Key(t), t.Title, Mine(t.Bookings, sources));
                continue;
            }
            Mine(t.Bookings, sources).ForEach(b => Add(b.Key, b.Title, [b]));
        }
        return found;
    }

    // ---- what the user picks ---------------------------------------------------------------------------------------------

    private (List<StoredTripShare> Shares, List<TripShareBooking> Bookings) All()
    {
        using var db = DeltaDb.Open(options);
        return ([.. db.TripShares.AsNoTracking().OrderBy(s => s.Id)], [.. db.TripShareBookings.AsNoTracking()]);
    }

    /// <summary>Who sees each booking that's shared, by its global id: the most they were given of it, whichever way.</summary>
    private Dictionary<string, (string Trip, Dictionary<string, TripFor> People)> Given()
    {
        var (shares, bookings) = All();
        var byTrip = shares.Where(s => TripLevels.All.Contains(s.Level)).GroupBy(s => s.Trip).ToDictionary(g => g.Key, g => g.ToList());
        return bookings.Where(b => byTrip.ContainsKey(b.Trip)).GroupBy(b => b.Gid).ToDictionary(g => g.Key, g =>
        {
            var its = g.SelectMany(b => byTrip[b.Trip]).ToList();
            return (its.OrderByDescending(s => s.Whole).ThenBy(s => s.Id).First().Trip,
                its.GroupBy(s => s.Person).ToDictionary(p => p.Key, p => new TripFor(TripLevels.Most(p.Select(s => s.Level)), p.Any(s => s.Going))));
        });
    }

    /// <summary>Who sees one trip or plan, and who could, for the page that asks; null when it isn't the user's to share.</summary>
    public JsonObject? State(string key)
    {
        if (Find(key) is not { } it)
        {
            return null;
        }
        var given = Given();
        var people = it.Mine.Select(b => given.GetValueOrDefault(b.Gid!).People).OfType<Dictionary<string, TripFor>>().SelectMany(p => p).ToLookup(p => p.Key, p => p.Value);
        return new JsonObject
        {
            ["name"] = it.Name, ["trip"] = it.Whole, ["bookings"] = it.Mine.Count, ["others"] = it.Others, ["why"] = WhyNot(), ["problem"] = _copy.Problem,
            ["with"] = new JsonArray([.. With.Select(p => (JsonNode)new JsonObject
            {
                ["id"] = p.Id, ["name"] = p.Said, ["level"] = TripLevels.Most(people[p.Id].Select(x => x.Level!)), ["going"] = people[p.Id].Any(x => x.Going),
            })]),
        };
    }

    /// <summary>The user picked who sees a trip or plan. <c>Moving</c>: it's on its way.</summary>
    public async Task<(string? Error, bool Moving)> ChooseAsync(string key, TripShareRequest request, CancellationToken ct)
    {
        if (Find(key) is not { } it)
        {
            return ("That isn't one of your own trips or plans, or it isn't there any more.", false);
        }
        var want = (request.People ?? []).Where(p => p.Value?.Level is { Length: > 0 }).ToDictionary(p => p.Key, p => p.Value);
        if (want.Values.Any(p => !TripLevels.All.Contains(p.Level!)))
        {
            return ("Say for each person what they see: plan, details or change.", false);
        }
        var with = With.Select(p => p.Id).ToHashSet(StringComparer.Ordinal);
        if (want.Keys.Any(p => !with.Contains(p)))
        {
            return (WhyNot() ?? "That isn't someone at home who may see plans.", false);
        }
        lock (_follow)
        {
            using var db = DeltaDb.Open(options);
            var gids = it.Mine.Select(b => b.Gid!).ToHashSet(StringComparer.Ordinal);
            var trips = db.TripShareBookings.Where(b => gids.Contains(b.Gid)).Select(b => b.Trip).Distinct().ToList();
            var had = db.TripShares.Where(s => trips.Contains(s.Trip)).OrderBy(s => s.Id).ToList();
            var trip = had.FirstOrDefault(s => s.Whole == it.Whole)?.Trip ?? Guid.NewGuid().ToString("N");
            // Picked for all of it: however else some of it was shared with them goes. Someone who may not see plans now keeps
            // what they were given, for when they may again.
            db.TripShares.RemoveRange(had.Where(s => with.Contains(s.Person) && (s.Trip != trip || !want.ContainsKey(s.Person))));
            foreach (var (person, to) in want)
            {
                if (had.FirstOrDefault(s => s.Trip == trip && s.Person == person) is { } row)
                {
                    (row.Name, row.Level, row.Going) = (it.Name, to.Level!, to.Going);
                    continue;
                }
                db.TripShares.Add(new StoredTripShare { Trip = trip, Name = it.Name, Whole = it.Whole, Person = person, Level = to.Level!, Going = to.Going });
            }
            if (want.Count > 0)
            {
                Remember(db, trip, gids);
            }
            db.SaveChanges();
        }
        return (null, !await NowAsync(ct));
    }

    private static void Remember(DeltaDb db, string trip, IEnumerable<string> gids)
    {
        var known = db.TripShareBookings.Where(b => b.Trip == trip).Select(b => b.Gid).ToHashSet();
        db.TripShareBookings.AddRange(gids.Where(g => !known.Contains(g)).Select(g => new TripShareBooking { Trip = trip, Gid = g }));
    }

    // ---- the copy at home ------------------------------------------------------------------------------------------------

    /// <summary>One round: what's at home is what's picked, and as it is now. Whether the house has it so.</summary>
    public Task<bool> PassAsync(CancellationToken ct, bool force = false) => _copy.PassAsync(ToHouse, force, ct);

    public Task<bool> NowAsync(CancellationToken ct) => _copy.NowAsync(ToHouse, ct);

    /// <summary>What's booked for a shared trip after it was shared is part of it too.</summary>
    private void Follow(List<Trip> trips, HashSet<string> sources)
    {
        lock (_follow)
        {
            using var db = DeltaDb.Open(options);
            var whole = db.TripShares.Where(s => s.Whole).Select(s => s.Trip).Distinct().ToList();
            var known = db.TripShareBookings.AsNoTracking().Where(b => whole.Contains(b.Trip)).AsEnumerable().ToLookup(b => b.Trip, b => b.Gid);
            foreach (var trip in whole)
            {
                var its = known[trip].ToHashSet(StringComparer.Ordinal);
                Remember(db, trip, trips.Where(IsTrip).Select(t => Mine(t.Bookings, sources).ConvertAll(b => b.Gid!)).Where(t => t.Any(its.Contains)).SelectMany(t => t).Distinct().ToList());
            }
            db.SaveChanges();
        }
    }

    /// <summary>Everything that's shared, as the house gets it: no booking, number or note that nobody there may see. Null: nothing is.</summary>
    private JsonNode? ToHouse()
    {
        var with = With.Select(p => p.Id).ToHashSet(StringComparer.Ordinal);
        using (var db = DeltaDb.Open(options))
        {
            if (with.Count == 0 || !db.TripShares.Any())
            {
                return null;
            }
        }
        var sources = Sources();
        var trips = itineraries.Trips(DateTimeOffset.Now - Back);
        Follow(trips, sources);
        var (given, hidden) = (Given(), PrivatePlans.Now(options));
        var list = new List<HandedBooking>();
        foreach (var b in Mine(trips.SelectMany(t => t.Bookings), sources).DistinctBy(b => b.Gid))
        {
            if (!given.TryGetValue(b.Gid!, out var to))
            {
                continue;
            }
            var without = PrivatePlans.From(hidden, b.Title, b.StartsAt, to.People.Keys);
            var people = to.People.Where(p => with.Contains(p.Key) && !without.Contains(p.Key)).ToDictionary(p => p.Key, p => p.Value);
            if (people.Count == 0)
            {
                continue;
            }
            var tells = people.Values.Any(p => TripLevels.Tells(p.Level));
            var flight = b.Gid is not null && ItemId.TryParse(b.Gid, out var id) ? picture.Get(id)?.Structure["flightStatus"]?.DeepClone() as JsonObject : null;
            list.Add(new HandedBooking(HouseCopy.NameOf(b.Gid!), HouseCopy.NameOf(to.Trip), people.ToDictionary(p => p.Key, p => p.Value.Level!),
                [.. people.Where(p => p.Value.Going).Select(p => p.Key)], b.Kind, b.Title, b.Provider, b.Start?.ToString(), b.End?.ToString(), b.StartsAt, b.EndsAt,
                b.FlightNumber, b.FromPlace, b.ToPlace, b.Address, flight, tells ? b.Confirmation : null, tells ? b.Details : null, tells ? b.Flight?.Summary : null));
        }
        return list.Count == 0 ? null
            : JsonSerializer.SerializeToNode(new SharedTripsRequest([.. list.OrderBy(b => b.StartsAt).ThenBy(b => b.Key, StringComparer.Ordinal)]), JsonSerializerOptions.Web);
    }

    // ---- what the pages say of it ----------------------------------------------------------------------------------------

    /// <summary>What to say of the user's own bookings: who sees them at home, and whether they could.</summary>
    public sealed class Sayer(Dictionary<string, (string Trip, Dictionary<string, TripFor> People)> given, List<PrivateEvent> hidden, List<HousePerson> with, Func<IEnumerable<Booking>, List<Booking>> mine)
    {
        /// <summary>Whether any of them is the user's to share, and there's someone to share it with.</summary>
        public bool Could(IEnumerable<Booking> bookings) => with.Count > 0 && mine(bookings).Count > 0;

        /// <summary>"Shared with Jordan (going too) and Sam"; null when nobody else sees any of them.</summary>
        public string? Of(IEnumerable<Booking> bookings)
        {
            var people = mine(bookings).Select(b => given.GetValueOrDefault(b.Gid!).People).OfType<Dictionary<string, TripFor>>().SelectMany(p => p).ToLookup(p => p.Key, p => p.Value.Going);
            var names = with.Where(p => people.Contains(p.Id)).Select(p => people[p.Id].Any(g => g) ? $"{p.Said} (going too)" : p.Said).ToList();
            return names.Count == 0 ? null : $"Shared with {Doing.And(names)}";
        }

        /// <summary>Who of those it's shared with doesn't see this one: "Hidden from Jordan"; null when they all do.</summary>
        public string? Hidden(Booking b)
        {
            if (mine([b]).Count == 0 || given.GetValueOrDefault(b.Gid!).People is not { } people)
            {
                return null;
            }
            var from = PrivatePlans.From(hidden, b.Title, b.StartsAt, people.Keys);
            return from.Count == 0 ? null : Hides.Say(with.Where(p => from.Contains(p.Id)).Select(p => p.Name), null);
        }

        /// <summary>Both, for one booking on its own.</summary>
        public string? One(Booking b)
        {
            if (Hidden(b) is not { } not)
            {
                return Of([b]);
            }
            var people = given[b.Gid!].People;
            var from = PrivatePlans.From(hidden, b.Title, b.StartsAt, people.Keys);
            var still = with.Where(p => people.ContainsKey(p.Id) && !from.Contains(p.Id)).Select(p => p.Said).ToList();
            return still.Count == 0 ? not : $"Shared with {Doing.And(still)}, {char.ToLowerInvariant(not[0])}{not[1..]}";
        }
    }

    public Sayer Seen()
    {
        var sources = Sources();
        return new Sayer(Given(), PrivatePlans.Now(options), With, b => Mine(b, sources));
    }

    // ---- one booking that some of them don't see -------------------------------------------------------------------------

    private Booking? Own(ItemId id) => id.Kind != RecordKinds.Booking || id.Owner == options.House ? null
        : Mine(elsewhere.Bookings(DateTimeOffset.Now - Back).Where(b => b.Gid == id.ToString()), Sources()).FirstOrDefault();

    /// <summary>Whether a booking of the user's own is shared, and from whom it's hidden; null when it isn't shared.</summary>
    public HideState? StateOf(ItemId id)
    {
        if (id.Kind != RecordKinds.Booking || id.Owner == options.House || !Given().TryGetValue(id.ToString(), out var to))
        {
            return null;
        }
        var others = With.Where(p => to.People.ContainsKey(p.Id)).ToList();
        return others.Count > 0 && Own(id) is { } b ? PrivatePlans.StateOf(options, b.Title, b.StartsAt, others) : null;
    }

    /// <summary>Keeps one of the user's bookings from some or all of them, or shows it again. Why not, for the user.</summary>
    public async Task<string?> HideAsync(ItemId id, HideAsk ask, CancellationToken ct) =>
        StateOf(id) is not { } state || Own(id) is not { } b ? "Nobody else sees that one."
            : PrivatePlans.Hide(options, b.Title, b.StartsAt, state, ask, [.. With.Select(p => p.Id)])
                ?? (await NowAsync(ct) ? null : "Saved, but the house can't be reached now: it's done there as soon as it can be.");

    // ---- changes the others ask for --------------------------------------------------------------------------------------

    /// <summary>Makes the changes to the user's bookings that wait at home, each once.</summary>
    public Task ChangesAsync(CancellationToken ct) => _copy.ChangesAsync<TripAsk>(
        options.HasHouse ? picture.Get(ItemId.Of(options.House, RecordKinds.Shared, HouseTripProjector.AskedLocal)) : null, ask => Task.FromResult(Make(ask)), ct);

    private string? Make(TripAsk ask)
    {
        // What's picked here decides, whatever the house still has.
        var sources = Sources();
        if (With.All(p => p.Id != ask.By)
            || Given().FirstOrDefault(g => HouseCopy.NameOf(g.Key) == ask.Key) is not { Key: { } gid, Value.People: { } people } || people.GetValueOrDefault(ask.By)?.Level != TripLevels.Change
            || !ItemId.TryParse(gid, out var id) || !sources.Contains(id.Owner) || Own(id) is not { } b
            || PrivatePlans.From(PrivatePlans.Now(options), b.Title, b.StartsAt, [ask.By]).Count > 0)
        {
            return "That booking isn't shared with you to change any more.";
        }
        if (ask.Do is not ("change" or "remove") || ask.Do == "change" && ask.Edit is null || ask.Edit is { } edit && EngineApi.BookingProblem(edit, adding: false) is not null)
        {
            return "That isn't a change to a booking.";
        }
        var (result, _) = commands().Send(ask.Do == "remove" ? ItemCommand.New(id, "remove")
            : ItemCommand.New(id, "edit", JsonSerializer.SerializeToNode(ask.Edit, JsonSerializerOptions.Web) as JsonObject));
        if (!result.Ok)
        {
            return result.Error ?? "That booking isn't there any more.";
        }
        using var db = DeltaDb.Open(options);
        db.TripChanges.Add(new StoredTripChange
        {
            By = ask.ByName, At = DateTimeOffset.Now,
            What = ask.Do == "remove" ? $"{ask.ByName} took \"{b.Title}\" off your trips" : $"{ask.ByName} changed \"{b.Title}\"{Changed(b, ask.Edit!)}",
        });
        db.SaveChanges();
        return null;
    }

    /// <summary>What an edit changes, in words: ": starts 2027-01-05T10:00, address 12 Elm St".</summary>
    private static string Changed(Booking b, BookingEdit e)
    {
        var said = new List<string>();
        void Add(string name, string? value, string was)
        {
            if (value is not null && value.Trim() != was)
            {
                said.Add(value.Trim().Length > 0 ? $"{name} {value.Trim()}" : $"no {name}");
            }
        }
        Add("name", e.Title, b.Title);
        Add("status", e.Status?.Name(), b.Status.Name());
        Add("start", e.Start, b.Start?.ToString() ?? "");
        Add("end", e.End, b.End?.ToString() ?? "");
        Add("from", e.FromPlace, b.FromPlace);
        Add("to", e.ToPlace, b.ToPlace);
        Add("address", e.Address, b.Address);
        Add("with", e.Provider, b.Provider);
        Add("confirmation", e.Confirmation, b.Confirmation);
        if (e.Details is { } details && details.Trim() != b.Details)
        {
            said.Add("its notes");
        }
        return said.Count > 0 ? $": {string.Join(", ", said)}" : "";
    }

    // ---- changing someone else's -----------------------------------------------------------------------------------------

    /// <summary>
    /// Changes a booking someone else shares with the user, or takes it off. Null: it isn't one of those. Else why not, for the
    /// user, or "" when it's done.
    /// </summary>
    public async Task<string?> ChangeTheirsAsync(string gid, string act, BookingEdit? edit, CancellationToken ct)
    {
        if (elsewhere.Theirs(gid) is not { Theirs: { } theirs })
        {
            return null;
        }
        if (!theirs.MayChange)
        {
            return $"It's {theirs.Name}'s booking: only they can change it.";
        }
        var (status, body, problem) = await forward.SendAsync(options.House, "POST", $"{MemberAccess.SharedTripsPage}/ask",
            JsonSerializer.SerializeToNode(new TripAskRequest(theirs.Person, theirs.Key, act, edit), JsonSerializerOptions.Web), ct);
        return status == 200 ? "" : problem ?? (string?)(body as JsonObject)?["error"] ?? $"It couldn't be done (HTTP {status}).";
    }
}
