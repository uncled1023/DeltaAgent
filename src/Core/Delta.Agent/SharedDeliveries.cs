using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Delta.Agent.Compartments;
using Delta.Agent.Data;
using Delta.Agent.Picture;
using Microsoft.EntityFrameworkCore;

namespace Delta.Agent;

/// <summary>What someone at home sees of a package another person shares with them.</summary>
public static class DeliveryLevels
{
    /// <summary>That something's coming, who brings it, and when: not what it is or who it's from.</summary>
    public const string Coming = "coming";

    /// <summary>The same, with the store, what's in it, its order and its tracking number.</summary>
    public const string Details = "details";

    /// <summary>From least to most.</summary>
    public static readonly string[] All = [Coming, Details];
}

/// <summary>
/// A package of their own that someone at home shared with others there (docs/architecture/household.md, "Sharing deliveries"):
/// a copy that follows theirs, kept by whose it is.
/// </summary>
[PrimaryKey(nameof(Person), nameof(Key))]
public sealed class SharedPackage
{
    /// <summary>Who shared it, by id; "" for whoever runs the workspace.</summary>
    public string Person { get; set; } = "";

    /// <summary>What their Delta calls it: nothing of where it is.</summary>
    public string Key { get; set; } = "";

    /// <summary>The package (<see cref="HandedPackage"/>), as JSON.</summary>
    public string Given { get; set; } = "{}";

    public HandedPackage? Now() => JsonSerializer.Deserialize<HandedPackage>(Given, JsonSerializerOptions.Web);
}

/// <param name="Levels">What each of the others sees of it (<see cref="DeliveryLevels"/>), by id. Whoever isn't in it sees nothing.</param>
/// <param name="Store">Null when nobody it's shared with sees what it is; so are what's in it, its order, its number and what was said of it.</param>
public sealed record HandedPackage(string Key, Dictionary<string, string> Levels, PackageCarrier Carrier, PackageStatus Status, PackageState State,
    DateOnly? Expected, string Location, bool Signature, DateOnly? HeldSince, DateOnly? PickupBy, DateTimeOffset? DeliveredAt, bool ToPoBox, DateTimeOffset Updated,
    string? Store = null, string? Items = null, string? OrderRef = null, string? Tracking = null, string? Detail = null)
{
    public HandedPackage Told(string level) => level == DeliveryLevels.Details ? this : this with { Store = null, Items = null, OrderRef = null, Tracking = null, Detail = null };

    /// <summary>As the pages and tools show a package: it has no number here, and says whose it is.</summary>
    public Package ToPackage(string person, string name, bool details) => new(0, Key, Carrier, Tracking ?? "", Store ?? "", Items ?? "", OrderRef ?? "", Status, Expected, Location,
        Signature, HeldSince, PickupBy, DeliveredAt, ToPoBox, State, Updated, Updated, Updated, Detail ?? "") { Theirs = new TheirPackage(person, name, Key, details) };
}

/// <summary>Whose a package is, when someone else at home shares it.</summary>
/// <param name="Key">What their Delta calls it.</param>
/// <param name="Details">Whether what it is may be told.</param>
public sealed record TheirPackage(string Person, string Name, string Key, bool Details);

/// <summary>Every package someone shares, as their Delta sends it to the house: what isn't in it goes.</summary>
public sealed record SharedDeliveriesRequest(List<HandedPackage>? Packages);

/// <summary>Someone it's shared with has it in hand: they took it in, or picked it up.</summary>
public sealed record DeliveryAskRequest(string? Person, string? Key);

/// <summary>The same, waiting for its owner's Delta.</summary>
public sealed record DeliveryAsk(string Id, string By, string ByName, string Key);

/// <summary>What the owner's Delta said of it. <c>Error</c>: why it wasn't done.</summary>
public sealed record DeliveryAskDone(string? Error);

/// <summary>
/// The packages people at home shared with each other, on the house's side: what each of them sees of the others', and word that
/// one has arrived (<see cref="HouseAsks{T}"/>). What the house's own email tells is its own, and isn't here.
/// </summary>
/// <param name="nameOf">What the others call someone.</param>
/// <param name="poke">Something changed that the others' Deltas should hear of.</param>
public sealed class HouseDeliveries(DeltaOptions options, Func<string, string?>? nameOf = null, Action? poke = null)
{
    /// <summary>The most packages of one person that are kept.</summary>
    public const int Most = 300;

    public TimeSpan Reach { get; init; } = TimeSpan.FromSeconds(20);

    public TimeSpan Finish { get; init; } = TimeSpan.FromSeconds(40);

    public HouseAsks<DeliveryAsk> Asks { get; } = new(poke);

    /// <summary>What <paramref name="viewer"/> sees of the others' packages, with whose each is.</summary>
    public List<(string Person, string Name, HandedPackage Package, string Level)> For(string viewer)
    {
        if (!options.Engine)
        {
            return [];
        }
        using var db = EngineDb.Open(options);
        var list = new List<(string, string, HandedPackage, string)>();
        foreach (var row in db.SharedPackages.AsNoTracking().Where(p => p.Person != viewer).OrderBy(p => p.Person).ThenBy(p => p.Key).AsEnumerable())
        {
            if (nameOf?.Invoke(row.Person) is { Length: > 0 } name  // still here
                && row.Now() is { } p && p.Levels.GetValueOrDefault(viewer) is { } level && DeliveryLevels.All.Contains(level))
            {
                list.Add((row.Person, name, p.Told(level), level));
            }
        }
        return list;
    }

    /// <summary>The same as packages, those worth showing now, most pressing first.</summary>
    public List<Package> Current(string viewer, DateTimeOffset now, int recentDays = 3) =>
        Packages.Shown(For(viewer).Select(x => x.Package.ToPackage(x.Person, x.Name, x.Level == DeliveryLevels.Details)), now, recentDays);

    /// <summary>Takes what <paramref name="person"/> shares now, in place of what they shared before. Why not, when it makes no sense.</summary>
    public string? Take(string person, SharedDeliveriesRequest request)
    {
        var given = request.Packages ?? [];
        if (given.Any(p => p is not { Key.Length: > 0, Levels: not null, Location: not null }) || given.Select(p => p.Key).Distinct().Count() != given.Count)
        {
            return "Those aren't packages.";
        }
        static string? Clip(string? text, int most) => text is null ? null : Quarantine.Clip(text, most);
        using (var db = EngineDb.Open(options))
        {
            using var tx = db.Database.BeginTransaction();
            db.SharedPackages.Where(p => p.Person == person).ExecuteDelete();
            db.SharedPackages.AddRange(given.Take(Most).Select(p => new SharedPackage
            {
                Person = person, Key = p.Key,
                Given = JsonSerializer.Serialize(p with
                {
                    Levels = p.Levels.Where(l => l.Key != person && DeliveryLevels.All.Contains(l.Value)).ToDictionary(l => l.Key, l => l.Value),
                    Location = Quarantine.Clip(p.Location, 60), Store = Clip(p.Store, 100), Items = Clip(p.Items, 200), OrderRef = Clip(p.OrderRef, 60),
                    Tracking = Clip(p.Tracking, 60), Detail = Clip(p.Detail, 200),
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
            db.SharedPackages.Where(p => p.Person == person).ExecuteDelete();
        }
        poke?.Invoke();
    }

    /// <summary>The same for everyone who isn't among <paramref name="here"/> (or whoever runs it).</summary>
    public void Keep(IReadOnlyCollection<string> here)
    {
        List<string> gone;
        using (var db = EngineDb.Open(options))
        {
            gone = [.. db.SharedPackages.Select(p => p.Person).Distinct().AsEnumerable().Where(p => p.Length > 0 && !here.Contains(p))];
        }
        gone.ForEach(Forget);
    }

    /// <summary>
    /// Tells the owner's Delta that it's in hand, and waits until it's marked. Why it wasn't, for whoever said it; null when it
    /// was. Whoever sees a package may say so. Their Delta checks again that they do.
    /// </summary>
    public async Task<string?> GotAsync(string by, DeliveryAskRequest r, CancellationToken ct)
    {
        if (r.Person is not { } owner || For(by).FirstOrDefault(p => p.Person == owner && p.Package.Key == r.Key) is not { Package: not null } theirs)
        {
            return "That package isn't shared with you, or isn't there any more.";
        }
        var ask = new DeliveryAsk(Guid.NewGuid().ToString("N"), by, nameOf?.Invoke(by) ?? "Someone at home", theirs.Package.Key);
        return await Asks.AskAsync(owner, theirs.Name, "the package", ask.Id, ask, Reach, Finish, ct);
    }

    public static void Map(RouteGroupBuilder api)
    {
        // Whoever sends it, it's theirs: only they replace it, take it back, or mark what the others say arrived.
        api.MapPut("/shared-deliveries", (SharedDeliveriesRequest request, HouseDeliveries house) =>
            house.Take(Viewer.Current ?? "", request) is { } problem ? Results.BadRequest(new { error = problem }) : Results.Ok(new { ok = true }));
        api.MapDelete("/shared-deliveries", (HouseDeliveries house) =>
        {
            house.Forget(Viewer.Current ?? "");
            return Results.Ok(new { ok = true });
        });
        api.MapPost("/shared-deliveries/asked/{id}/start", (string id, HouseDeliveries house) =>
            house.Asks.Start(Viewer.Current ?? "", id) is { } ask ? Results.Ok(ask) : Results.NotFound(new { error = "Nobody waits for that any more." }));
        api.MapPost("/shared-deliveries/asked/{id}/done", (string id, DeliveryAskDone done, HouseDeliveries house) =>
            house.Asks.Answer(Viewer.Current ?? "", id, done.Error) ? Results.Ok(new { ok = true }) : Results.NotFound(new { error = "Nobody waits for that any more." }));
        // Someone else's is in hand.
        api.MapPost("/shared-deliveries/got", async (DeliveryAskRequest request, HouseDeliveries house, CancellationToken ct) =>
            await house.GotAsync(Viewer.Current ?? "", request, ct) is { } problem ? Results.BadRequest(new { error = problem }) : Results.Ok(new { ok = true }));
    }
}

/// <summary>The others' packages as each person's Delta gets them, never someone's own.</summary>
public sealed class HouseDeliveryProjector(HouseDeliveries house, Owners owners, RecordShape shape) : IProjector
{
    /// <summary>The local id of the record that says what waits for someone's Delta. It's no package: it has no dates.</summary>
    public const string AskedLocal = HouseTripProjector.Prefix + "asked";

    public string Kind => RecordKinds.Package;

    public string Name => "deliveries-shared";

    public static string LocalOf(string person, string key) => $"{HouseTripProjector.Prefix}{(person.Length > 0 ? person : "-")}-{key}";

    public Task<IReadOnlyList<PictureRecord>?> ProjectAsync(CancellationToken ct) => ProjectForAsync("", ct);

    public Task<IReadOnlyList<PictureRecord>?> ProjectForAsync(string person, CancellationToken ct)
    {
        var list = new List<PictureRecord>();
        foreach (var (owner, name, p, level) in house.For(person))
        {
            var structure = new JsonObject
            {
                ["status"] = p.Status.Name(), ["state"] = p.State.Name(), ["expected"] = p.Expected.Iso(), ["heldSince"] = p.HeldSince.Iso(), ["pickupBy"] = p.PickupBy.Iso(),
                ["delivered"] = p.DeliveredAt?.ToString("o", CultureInfo.InvariantCulture), ["poBox"] = p.ToPoBox, ["signature"] = p.Signature,
                ["updated"] = p.Updated.ToString("o", CultureInfo.InvariantCulture),
            };
            var content = new JsonObject
            {
                ["carrier"] = p.Carrier.Name(), ["tracking"] = p.Tracking ?? "", ["store"] = p.Store ?? "", ["items"] = p.Items ?? "", ["order"] = p.OrderRef ?? "",
                ["location"] = p.Location, ["detail"] = p.Detail ?? "",
                ["whose"] = name, ["person"] = owner, ["key"] = p.Key, ["details"] = level == DeliveryLevels.Details,
            };
            list.Add(shape.Make(ItemId.Of(owners.Self, Kind, LocalOf(owner, p.Key)), structure, content));
        }
        if (house.Asks.Asked(person) is { Count: > 0 } asked)
        {
            list.Add(shape.Make(ItemId.Of(owners.Self, Kind, AskedLocal), new JsonObject { ["kind"] = "asked" }, new JsonObject { ["ids"] = new JsonArray([.. asked.Select(id => (JsonNode)id)]) }));
        }
        return Task.FromResult<IReadOnlyList<PictureRecord>?>(list);
    }
}
