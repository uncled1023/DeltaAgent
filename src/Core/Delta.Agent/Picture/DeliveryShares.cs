using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Delta.Agent.Data;
using Delta.Workspaces;
using Microsoft.EntityFrameworkCore;

namespace Delta.Agent.Picture;

/// <summary>
/// What one person at home sees of the user's own packages: of all of them, or of one. One is known by what it is
/// (<see cref="Is"/>), not by its number alone: packages are numbered anew when they're all read again.
/// </summary>
[Logged("deliveryShare", "Packages shared at home", nameof(Name))]
public sealed class StoredPackageShare
{
    [Key]
    public long Id { get; set; }

    /// <summary>Who it's for, by id; "" for whoever runs the install.</summary>
    public string Person { get; set; } = "";

    /// <summary>What they see (<see cref="DeliveryLevels"/>); "": nothing, whatever they see of the rest.</summary>
    public string Level { get; set; } = "";

    /// <summary>The package's global id when it was picked; "": all of them, with those to come.</summary>
    public string Gid { get; set; } = "";

    /// <summary>What it was called when it was picked.</summary>
    public string Name { get; set; } = "";

    public string Tracking { get; set; } = "";

    public string Store { get; set; } = "";

    public string OrderRef { get; set; } = "";

    public string Items { get; set; } = "";

    /// <summary>For one that's kept from them: the day they see it again.</summary>
    public DateOnly? Until { get; set; }

    [NotMapped]
    public bool Every => Gid.Length == 0;

    /// <summary>The very package: its number, its order, or its id while nothing says it's another by now.</summary>
    public bool Is(Package p, string gid)
    {
        if (Every)
        {
            return false;
        }
        var store = Packages.StoreKey(p.Store) == Packages.StoreKey(Store);
        static bool Differ(string a, string b) => a.Length > 0 && b.Length > 0 && a != b;
        return Tracking.Length > 0 && Tracking == p.Tracking || store && OrderRef.Length > 0 && OrderRef == p.OrderRef && !Differ(Tracking, p.Tracking)
            || Gid == gid && (store || Store.Length == 0) && !Differ(Tracking, p.Tracking) && !Differ(OrderRef, p.OrderRef);
    }

    /// <summary>What's kept from someone stays so when another email tells it: the rest of its order, and the same things from the same store.</summary>
    public bool Hides(Package p, string gid) => Level.Length == 0 && !Every
        && (Is(p, gid) || Packages.StoreKey(p.Store) == Packages.StoreKey(Store)
            && (OrderRef.Length > 0 && OrderRef == p.OrderRef || Items.Length > 0 && Packages.SimilarItems(p.Items, Items)));
}

/// <summary>Who sees a package, or all of them, from now on and as how much, by id: whoever isn't in it, or has "", sees nothing.</summary>
public sealed record DeliveryShareRequest(Dictionary<string, string?>? People);

/// <summary>
/// The user's own packages shared at home, all of them or one by one, and person by person (docs/architecture/household.md,
/// "Sharing deliveries"). This is their Delta's side: it keeps what they picked, sends the house a copy that follows the
/// packages, with no more in it than somebody there may see, and marks those the others say have arrived.
/// </summary>
/// <param name="commands">Asked for when it's needed: what carries them out reads packages too.</param>
/// <remarks>Only what's in an Open workspace of the user's own: not the house's (there already), a Sealed one's, or what others shared.</remarks>
public sealed class DeliveryShares(DeltaOptions options, WorkspaceHub hub, EngineForward forward, SharingView sharing, Others elsewhere, PictureStore picture,
    Func<IItemCommands> commands, ILogger<DeliveryShares> log) : Job
{
    /// <summary>How long a package stays at home after it came.</summary>
    public const int BackDays = 7;

    private readonly HouseCopy _copy = new(options, hub, forward, log, MemberAccess.SharedDeliveriesPage);
    private readonly Lock _choose = new();

    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/delivery-shares", (DeliveryShares shares) => Results.Ok(shares.State()));
        api.MapPut("/delivery-shares", async (DeliveryShareRequest request, DeliveryShares shares, CancellationToken ct) => Answer(await shares.ChooseAsync(request, ct)));
        api.MapGet("/delivery-shares/{gid}", (string gid, DeliveryShares shares) => shares.State(Uri.UnescapeDataString(gid)) is { } state ? Results.Ok(state) : Results.NotFound());
        api.MapPut("/delivery-shares/{gid}", async (string gid, DeliveryShareRequest request, DeliveryShares shares, CancellationToken ct) =>
            Answer(await shares.ChooseAsync(Uri.UnescapeDataString(gid), request, ct)));

        static IResult Answer((string? Error, bool Moving) done) => done.Error is null ? Results.Ok(new { ok = true, moving = done.Moving }) : Results.BadRequest(new { error = done.Error });
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ArrivedAsync(stoppingToken);
                await PassAsync(stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                log.LogWarning(ex, "Keeping shared packages the same failed; trying again shortly.");
            }
            await Task.Delay(HouseCopy.Listen, stoppingToken);
        }
    }

    // ---- what there is ---------------------------------------------------------------------------------------------------

    /// <summary>Who else at home may see deliveries.</summary>
    public List<HousePerson> With => options.HasHouse ? [.. sharing.Among(options.House, Areas.Shopping)] : [];

    private string? WhyNot() => !options.HasHouse ? "The house needs a workspace of its own first."
        : With.Count == 0 ? "Nobody else at home may see shopping and deliveries yet. Whoever runs the server turns that on in Settings, under People." : null;

    private HashSet<string> Sources() => [.. hub.Linked().Where(w => w.Open && w.Name != options.House).Select(w => w.Name)];

    /// <summary>The user's own to share.</summary>
    private List<(Package Package, ItemId Gid)> Mine()
    {
        var sources = Sources();
        return [.. elsewhere.Packages().Where(x => x.Package.Theirs is null && !x.Sealed && sources.Contains(x.Gid.Owner)).Select(x => (x.Package, x.Gid))];
    }

    private (Package Package, ItemId Gid)? Own(ItemId id) => id.Kind != RecordKinds.Package || id.Owner == options.House ? null
        : Mine().FirstOrDefault(x => x.Gid == id) is { Package: not null } found ? found : null;

    /// <summary>What <paramref name="said"/> could mean, by its global id or words in it: one of the user's own packages.</summary>
    public List<(string Gid, string What)> Find(string said)
    {
        var words = said.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries).Except(["the", "my", "package", "order", "delivery", "from"]).ToList();
        var mine = Mine();
        var shown = Packages.Shown(mine.Select(x => x.Package), DateTimeOffset.Now, BackDays).ToHashSet();
        return [.. mine.Where(x => shown.Contains(x.Package) && (x.Gid.ToString() == said.Trim() || words.Count > 0
                && words.All(w => $"{x.Package.Store} {x.Package.Items} {Packages.CarrierName(x.Package.Carrier)} {x.Package.OrderRef}".Contains(w, StringComparison.OrdinalIgnoreCase))))
            .Select(x => (x.Gid.ToString(), x.Package.What))];
    }

    /// <summary>Of what the others share with the user, what's still on its way and <paramref name="said"/> could mean: its id there, or words in it.</summary>
    public List<(Package Package, ItemId Gid)> FindTheirs(string said) => said.Trim(' ', '[', ']') is not { Length: > 0 } words ? []
        : [.. elsewhere.Packages().Where(x => x.Package is { Theirs: not null, State: PackageState.Active } && x.Package.Status != PackageStatus.Delivered
                && (x.Gid.Local == words || x.Package.What.Contains(words, StringComparison.OrdinalIgnoreCase)))
            .Select(x => (x.Package, x.Gid))];

    // ---- what the user picks ---------------------------------------------------------------------------------------------

    /// <summary>What was picked, and what it comes to for each package.</summary>
    private sealed class Picked(List<StoredPackageShare> rows)
    {
        public static Picked Now(DeltaOptions options)
        {
            var today = Days.Today;
            using var db = DeltaDb.Open(options);
            return new Picked([.. db.PackageShares.AsNoTracking().Where(s => s.Until == null || s.Until > today).OrderBy(s => s.Id)]);
        }

        public bool Any => rows.Count > 0;

        /// <summary>What someone sees of all of them.</summary>
        public string Every(string person) => rows.LastOrDefault(r => r.Every && r.Person == person)?.Level ?? "";

        /// <summary>What they'd see of one if it weren't kept from them.</summary>
        public string Given(string person, Package p, string gid) => rows.LastOrDefault(r => r.Person == person && r.Level.Length > 0 && r.Is(p, gid))?.Level ?? Every(person);

        public StoredPackageShare? Hidden(string person, Package p, string gid) => rows.LastOrDefault(r => r.Person == person && r.Hides(p, gid));

        /// <summary>What they do see of it; "" is nothing.</summary>
        public string Seen(string person, Package p, string gid) => Hidden(person, p, gid) is not null ? "" : Given(person, p, gid);
    }

    private JsonObject Told(Func<HousePerson, JsonObject> of) => new()
    {
        ["why"] = WhyNot(), ["problem"] = _copy.Problem, ["with"] = new JsonArray([.. With.Select(p => (JsonNode)of(p))]),
    };

    /// <summary>Who sees all of the user's packages, and who could, for the page that asks.</summary>
    public JsonObject State()
    {
        var picked = Picked.Now(options);
        return Told(p => new JsonObject { ["id"] = p.Id, ["name"] = p.Said, ["level"] = picked.Every(p.Id) });
    }

    /// <summary>The same for one, with what they see of the rest; null when it isn't the user's to share.</summary>
    public JsonObject? State(string gid)
    {
        if (!ItemId.TryParse(gid, out var id) || Own(id) is not { } x)
        {
            return null;
        }
        var picked = Picked.Now(options);
        var state = Told(p => new JsonObject { ["id"] = p.Id, ["name"] = p.Said, ["level"] = picked.Seen(p.Id, x.Package, gid), ["every"] = picked.Every(p.Id) });
        state["name"] = x.Package.What;
        return state;
    }

    private string? Problem(DeliveryShareRequest request)
    {
        var people = request.People ?? [];
        return people.Values.Any(l => l is { Length: > 0 } && !DeliveryLevels.All.Contains(l)) ? "Say for each person what they see: coming or details."
            : people.Keys.Any(p => With.All(w => w.Id != p)) ? WhyNot() ?? "That isn't someone at home who may see deliveries." : null;
    }

    /// <summary>The user picked who sees all of their packages. What was picked for one of them stays. <c>Moving</c>: it's on its way.</summary>
    public async Task<(string? Error, bool Moving)> ChooseAsync(DeliveryShareRequest request, CancellationToken ct)
    {
        if (Problem(request) is { } problem)
        {
            return (problem, false);
        }
        lock (_choose)
        {
            using var db = DeltaDb.Open(options);
            foreach (var p in With)
            {
                var level = request.People?.GetValueOrDefault(p.Id) ?? "";
                var had = db.PackageShares.Where(s => s.Gid == "" && s.Person == p.Id).ToList();
                if (level.Length > 0 && had.Count > 0)
                {
                    had[0].Level = level;
                    continue;
                }
                db.PackageShares.RemoveRange(had);
                if (level.Length > 0)
                {
                    db.PackageShares.Add(new StoredPackageShare { Person = p.Id, Level = level, Name = "All of your packages" });
                }
            }
            db.SaveChanges();
        }
        return (null, !await NowAsync(ct));
    }

    /// <summary>The user picked who sees one package. Whoever sees it as before keeps it that way, following what they see of the rest.</summary>
    public async Task<(string? Error, bool Moving)> ChooseAsync(string gid, DeliveryShareRequest request, CancellationToken ct)
    {
        if (!ItemId.TryParse(gid, out var id) || Own(id) is not { } x)
        {
            return ("That isn't one of your own packages, or it isn't there any more.", false);
        }
        if (Problem(request) is { } problem)
        {
            return (problem, false);
        }
        lock (_choose)
        {
            var picked = Picked.Now(options);
            using var db = DeltaDb.Open(options);
            var its = db.PackageShares.Where(s => s.Gid != "").AsEnumerable().Where(s => s.Is(x.Package, gid) || s.Hides(x.Package, gid)).ToList();
            foreach (var p in With)
            {
                var level = request.People?.GetValueOrDefault(p.Id) ?? "";
                if (level == picked.Seen(p.Id, x.Package, gid))
                {
                    continue;
                }
                db.PackageShares.RemoveRange(its.Where(s => s.Person == p.Id));
                if (level != picked.Every(p.Id))
                {
                    db.PackageShares.Add(RowOf(x.Package, gid, p.Id, level));
                }
            }
            db.SaveChanges();
        }
        return (null, !await NowAsync(ct));
    }

    private static StoredPackageShare RowOf(Package p, string gid, string person, string level, DateOnly? until = null) => new()
    {
        Person = person, Level = level, Gid = gid, Name = p.What, Tracking = p.Tracking, Store = p.Store, OrderRef = p.OrderRef, Items = p.Items, Until = until,
    };

    // ---- the copy at home ------------------------------------------------------------------------------------------------

    /// <summary>One round: what's at home is what's picked, and as it is now. Whether the house has it so.</summary>
    public Task<bool> PassAsync(CancellationToken ct, bool force = false) => _copy.PassAsync(ToHouse, force, ct);

    public Task<bool> NowAsync(CancellationToken ct) => _copy.NowAsync(ToHouse, ct);

    /// <summary>An order gets its tracking number later, and is known by it from then on.</summary>
    private void Follow(List<(Package Package, ItemId Gid)> mine)
    {
        lock (_choose)
        {
            using var db = DeltaDb.Open(options);
            foreach (var row in db.PackageShares.Where(s => s.Gid != "").ToList())
            {
                if (mine.FirstOrDefault(x => row.Is(x.Package, x.Gid.ToString())) is not { Package: { } p } x)
                {
                    continue;
                }
                static string Fill(string old, string value) => old.Length > 0 ? old : value;
                (row.Gid, row.Tracking, row.Store, row.OrderRef, row.Items) =
                    (x.Gid.ToString(), Fill(row.Tracking, p.Tracking), Fill(row.Store, p.Store), Fill(row.OrderRef, p.OrderRef), Fill(row.Items, p.Items));
            }
            db.SaveChanges();
        }
    }

    /// <summary>Everything that's shared, as the house gets it: nothing of a package that nobody there may see. Null: nothing is.</summary>
    private JsonNode? ToHouse()
    {
        var with = With;
        if (with.Count == 0 || !Picked.Now(options).Any)
        {
            return null;
        }
        var mine = Mine();
        Follow(mine);
        var picked = Picked.Now(options);
        // One that the house's own email tells of is there already, seen or hidden as it is there.
        var there = elsewhere.Packages().Where(x => x.Gid.Owner == options.House && x.Package.Theirs is null).Select(x => x.Package).ToList();
        var shown = Packages.Shown(mine.Select(x => x.Package), DateTimeOffset.Now, BackDays).ToHashSet();
        var list = new List<HandedPackage>();
        foreach (var (p, id) in mine.Where(x => shown.Contains(x.Package) && !there.Any(t => Same(t, x.Package))))
        {
            var gid = id.ToString();
            var levels = with.Select(w => (w.Id, Level: picked.Seen(w.Id, p, gid))).Where(l => l.Level.Length > 0).ToDictionary(l => l.Id, l => l.Level);
            if (levels.Count == 0)
            {
                continue;
            }
            var all = new HandedPackage(HouseCopy.NameOf(gid), levels, p.Carrier, p.Status, p.State, p.Expected, p.Location, p.Signature, p.HeldSince, p.PickupBy, p.DeliveredAt, p.ToPoBox,
                p.Updated, p.Store, p.Items, p.OrderRef, p.Tracking, p.Detail);
            list.Add(all.Told(levels.ContainsValue(DeliveryLevels.Details) ? DeliveryLevels.Details : DeliveryLevels.Coming));
        }
        return list.Count == 0 ? null : JsonSerializer.SerializeToNode(new SharedDeliveriesRequest([.. list.OrderBy(p => p.Key, StringComparer.Ordinal)]), JsonSerializerOptions.Web);
    }

    /// <summary>Whether two are one package: one number, or one order from one store while one of them has no number.</summary>
    internal static bool Same(Package a, Package b) => a.Tracking.Length > 0 && a.Tracking == b.Tracking
        || a.OrderRef.Length > 0 && a.OrderRef == b.OrderRef && Packages.StoreKey(a.Store) == Packages.StoreKey(b.Store) && (a.Tracking.Length == 0 || b.Tracking.Length == 0);

    // ---- what the pages say of it ----------------------------------------------------------------------------------------

    /// <summary>For each package shown: whether it's the user's to share, and who sees it ("Shared with Robin"); null when nobody else does.</summary>
    public Func<Package, ItemId, (bool Shareable, string? Seen)> Sayer()
    {
        var with = With;
        if (with.Count == 0)
        {
            return (_, _) => (false, null);
        }
        var (sources, picked) = (Sources(), Picked.Now(options));
        return (p, id) =>
        {
            if (p.Theirs is not null || !sources.Contains(id.Owner))
            {
                return (false, null);
            }
            var gid = id.ToString();
            var see = with.Where(w => picked.Seen(w.Id, p, gid).Length > 0).Select(w => w.Said).ToList();
            var not = with.Where(w => picked.Given(w.Id, p, gid).Length > 0 && picked.Hidden(w.Id, p, gid) is not null).Select(w => w.Said).ToList();
            return (true, see.Count == 0 ? not.Count == 0 ? null : $"Hidden from {Doing.And(not)}" : $"Shared with {Doing.And(see)}{(not.Count == 0 ? "" : $", not {Doing.And(not)}")}");
        };
    }

    // ---- one that some of them don't see ---------------------------------------------------------------------------------

    /// <summary>Whether one of the user's own is shared, and from whom it's hidden; null when nobody would see it.</summary>
    public HideState? StateOf(ItemId id)
    {
        if (Own(id) is not { } x)
        {
            return null;
        }
        var (picked, gid) = (Picked.Now(options), id.ToString());
        var others = With.Where(p => picked.Given(p.Id, x.Package, gid).Length > 0).ToList();
        if (others.Count == 0)
        {
            return null;
        }
        var from = others.Where(p => picked.Hidden(p.Id, x.Package, gid) is not null).ToList();
        if (from.Count == 0)
        {
            return new HideState(false, null, others);
        }
        var until = picked.Hidden(from[0].Id, x.Package, gid)!.Until;
        return new HideState(true, Hides.Say(from.Select(p => p.Name), until), others, false, [.. from.Select(p => p.Id)], until.Iso());
    }

    /// <summary>Keeps one of the user's packages from some or all of them, or shows it again. Why not, for the user.</summary>
    public async Task<string?> HideAsync(ItemId id, HideAsk ask, CancellationToken ct)
    {
        if (StateOf(id) is not { } state || Own(id) is not { } x)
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
        lock (_choose)
        {
            using var db = DeltaDb.Open(options);
            var gid = id.ToString();
            var people = state.Others.Select(o => o.Id).ToHashSet(StringComparer.Ordinal);
            db.PackageShares.RemoveRange(db.PackageShares.Where(s => s.Gid != "" && s.Level == "").AsEnumerable().Where(s => people.Contains(s.Person) && s.Hides(x.Package, gid)));
            if (!ask.Show)
            {
                db.PackageShares.AddRange(people.Where(p => ask.From is not { Count: > 0 } from || from.Contains(p)).Select(p => RowOf(x.Package, gid, p, "", until)));
            }
            db.SaveChanges();
        }
        return await NowAsync(ct) ? null : "Saved, but the house can't be reached now: it's done there as soon as it can be.";
    }

    // ---- what the others took in -----------------------------------------------------------------------------------------

    /// <summary>Marks the user's packages that others at home say they have, each once.</summary>
    public Task ArrivedAsync(CancellationToken ct) => _copy.ChangesAsync<DeliveryAsk>(
        options.HasHouse ? picture.Get(ItemId.Of(options.House, RecordKinds.Package, HouseDeliveryProjector.AskedLocal)) : null, ask => MarkAsync(ask, ct), ct);

    private async Task<string?> MarkAsync(DeliveryAsk ask, CancellationToken ct)
    {
        // What's picked here decides, whatever the house still has.
        if (With.All(p => p.Id != ask.By) || Mine().FirstOrDefault(m => HouseCopy.NameOf(m.Gid.ToString()) == ask.Key) is not { Package: { } p } x
            || Picked.Now(options).Seen(ask.By, p, x.Gid.ToString()).Length == 0)
        {
            return "That package isn't shared with you any more.";
        }
        if (p.State != PackageState.Active)
        {
            return null;  // somebody was first
        }
        var (result, _) = commands().Send(ItemCommand.New(x.Gid, "picked-up", new JsonObject { ["by"] = ask.ByName }));
        if (!result.Ok)
        {
            return result.Error ?? "That package isn't there any more.";
        }
        // The house hears it as it is now, not at the next look.
        for (var until = DateTimeOffset.UtcNow.AddSeconds(10); Own(x.Gid) is { Package.State: PackageState.Active } && DateTimeOffset.UtcNow < until;)
        {
            await Task.Delay(150, ct);
        }
        await PassAsync(ct, force: true);
        return null;
    }

    /// <summary>
    /// Tells the one whose package it is that the user has it. Null: it isn't one that someone shares. Else why it wasn't marked,
    /// for the user, or "" when it was.
    /// </summary>
    public async Task<string?> GotTheirsAsync(ItemId id, CancellationToken ct)
    {
        if (id.Kind != RecordKinds.Package || id.Owner != options.House || !id.Local.StartsWith(HouseTripProjector.Prefix, StringComparison.Ordinal))
        {
            return null;
        }
        Package? Theirs() => elsewhere.Packages().FirstOrDefault(x => x.Gid == id).Package;
        if (Theirs() is not { Theirs: { } theirs })
        {
            return "That package isn't there any more.";
        }
        var (status, body, problem) = await forward.SendAsync(options.House, "POST", $"{MemberAccess.SharedDeliveriesPage}/got",
            JsonSerializer.SerializeToNode(new DeliveryAskRequest(theirs.Person, theirs.Key), JsonSerializerOptions.Web), ct);
        if (status != 200)
        {
            return problem ?? (string?)(body as JsonObject)?["error"] ?? string.Create(CultureInfo.InvariantCulture, $"It couldn't be done (HTTP {status}).");
        }
        for (var until = DateTimeOffset.UtcNow.AddSeconds(5); Theirs() is { State: PackageState.Active } && DateTimeOffset.UtcNow < until;)
        {
            await Task.Delay(150, ct);
        }
        return "";
    }
}
