using System.Globalization;
using System.Text.Json.Nodes;
using Delta.Agent.Data;
using Delta.Agent.Picture;
using Delta.Workspaces;
using Microsoft.EntityFrameworkCore;

namespace Delta.Agent;

/// <summary>
/// Something in a shared workspace one person hid from others there (docs/architecture/household.md, "Surprises"): a package,
/// or a plan (an event or a booking). It's kept by what it is, not by its number: read again, or told by another email, it's
/// still hidden. Never in the change log, which others may read.
/// </summary>
public sealed class HiddenThing
{
    public long Id { get; set; }

    /// <summary>
    /// <see cref="RecordKinds.Package"/>, <see cref="RecordKinds.Event"/>, <see cref="RecordKinds.Booking"/>, <see cref="RecordKinds.Loop"/>,
    /// <see cref="RecordKinds.Note"/>, <see cref="RecordKinds.Shopping"/> or <see cref="RecordKinds.Transaction"/> (its title is the merchant).
    /// </summary>
    public string Kind { get; set; } = "";

    /// <summary>Its own id there when it was hidden.</summary>
    public string Local { get; set; } = "";

    /// <summary>Who hid it: a member's id, "" for whoever runs the workspace.</summary>
    public string By { get; set; } = "";

    /// <summary>Who doesn't see it, by id; null: everyone but who hid it.</summary>
    public List<string>? From { get; set; }

    /// <summary>The day the others see it again; null: until it's shown again by hand.</summary>
    public DateOnly? Until { get; set; }

    public string Title { get; set; } = "";

    /// <summary>A plan's start (UTC).</summary>
    public DateTimeOffset? Start { get; set; }

    public string Tracking { get; set; } = "";

    public string Store { get; set; } = "";

    public string OrderRef { get; set; } = "";

    public string Items { get; set; } = "";

    /// <summary>A transaction's amount, day and account, and whether it was still pending: it comes back under another number once it posts.</summary>
    public double? Amount { get; set; }

    public DateOnly? Date { get; set; }

    public string Account { get; set; } = "";

    public bool Pending { get; set; }

    public DateTimeOffset Created { get; set; }

    public bool HidesFrom(string viewer) => viewer != By && From?.Contains(viewer) != false;

    /// <summary>
    /// The same package: its tracking number, its order, or the same things from the same store. By number only when the store is
    /// the same too: packages are numbered anew when they're all read again.
    /// </summary>
    public bool Is(long id, string tracking, string store, string orderRef, string items)
    {
        var same = Packages.StoreKey(store) == Packages.StoreKey(Store);
        return Kind == RecordKinds.Package && (Tracking.Length > 0 && tracking == Tracking
            || same && (OrderRef.Length > 0 && orderRef == OrderRef || Items.Length > 0 && Packages.SimilarItems(items, Items) || Local == id.ToString(CultureInfo.InvariantCulture)));
    }

    public bool Is(Package p) => Is(p.Id, p.Tracking, p.Store, p.OrderRef, p.Items);

    /// <summary>
    /// The same plan, told by the calendar or an email: the same title, on any day (it was moved, or it repeats), or about the
    /// same time with a word of its own in common.
    /// </summary>
    public bool Is(string title, DateTimeOffset? start) => Kind is RecordKinds.Event or RecordKinds.Booking && (Watchtower.Norm(title) == Watchtower.Norm(Title)
        || start is { } a && Start is { } b && (a - b).Duration() <= TimeSpan.FromHours(4) && Itineraries.Words(title).Overlaps(Itineraries.Words(Title)));

    /// <summary>The same to-do: itself, or one <paramref name="found"/> again that says the same. What someone adds in the same words is their own.</summary>
    public bool Is(long loop, string what, bool found) => Is(RecordKinds.Loop, loop)
        || Kind == RecordKinds.Loop && found && Watchtower.Norm(what) == Watchtower.Norm(Title);

    /// <summary>
    /// The same transaction: itself, one that says all the same (the other person's copy of it, or charged twice), or what a
    /// pending one became when it posted: within days, at the same merchant for about as much (a tip was added), or for the same on the same account.
    /// </summary>
    public bool Is(MonarchTransaction t)
    {
        if (Kind != RecordKinds.Transaction || Date is not { } day || Amount is not { } amount)
        {
            return false;
        }
        var (merchant, exact) = (MailNotices.Key(t.Merchant) == MailNotices.Key(Title), Math.Abs(t.Amount - amount) < 0.005);
        return Local == t.Id || merchant && exact && t.Date == day
            || Pending && t.Date.DayNumber - day.DayNumber is >= -3 and <= 10
                && (merchant && t.Amount * amount > 0 && Math.Abs(t.Amount - amount) <= Math.Abs(amount) * 0.3
                    || exact && (t.Account.StartsWith(Account, StringComparison.OrdinalIgnoreCase) || Account.StartsWith(t.Account, StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>The very one, by its number: a to-do, a note or something to buy keeps it.</summary>
    public bool Is(string kind, long id) => Kind == kind && Local == id.ToString(CultureInfo.InvariantCulture);
}

/// <summary>
/// Whom the workspace is answering now, carried along by the async flow: set for every call and page a person's Delta asks
/// for, and read where packages and plans are listed. None: the workspace itself is at work, and sees everything.
/// </summary>
public static class Viewer
{
    private static readonly AsyncLocal<string?> Flow = new();

    public static string? Current => Flow.Value;

    public static IDisposable As(string? person)
    {
        var scope = new Scope(Flow.Value);
        Flow.Value = person;
        return scope;
    }

    private sealed class Scope(string? before) : IDisposable
    {
        public void Dispose() => Flow.Value = before;
    }
}

/// <summary>What's hidden from one person now, and what gives it away.</summary>
public sealed class HiddenSet
{
    public static readonly HiddenSet None = new([], []);

    private readonly List<HiddenThing> _things;
    private readonly HashSet<string> _mail;
    private readonly HashSet<long> _packages = [];
    private readonly HashSet<long> _bookings = [];
    private readonly HashSet<long> _loops = [];
    private readonly HashSet<long> _notes = [];
    private readonly HashSet<long> _shopping = [];

    private HiddenSet(List<HiddenThing> things, HashSet<string> mail) => (_things, _mail) = (things, mail);

    /// <summary>All the money here is what they shared: what the checks find in it, their own workspace tells them (<see cref="SharedMoney.AllFrom"/>).</summary>
    private bool _ownMoney;

    /// <summary>The hidden transactions as they are now, whatever number they have.</summary>
    private List<MonarchTransaction> _charges = [];

    public bool Any => _things.Count > 0 || _ownMoney || _charges.Count > 0;

    /// <summary>What's hidden from <paramref name="viewer"/>; null: from whom the workspace is answering now (<see cref="Viewer"/>).</summary>
    public static HiddenSet Of(DeltaOptions options, string? viewer = null)
    {
        if ((viewer ?? Viewer.Current) is not { } who || !options.Engine)
        {
            return None;
        }
        using var db = EngineDb.Open(options);
        var things = Hiding.Now(db).Where(h => h.HidesFrom(who)).ToList();
        var ownMoney = SharedMoney.AllFrom(db, who);
        // Transactions are apart from the rest: a shop's name in some other text isn't the purchase.
        var hidden = things.Where(h => h.Kind == RecordKinds.Transaction).ToList();
        things.RemoveAll(h => h.Kind == RecordKinds.Transaction);
        var charges = hidden.Count == 0 ? [] : SharedMoney.Every(db, hidden.Min(h => h.Date ?? Days.Today).AddDays(-3)).Where(t => hidden.Any(h => h.Is(t))).ToList();
        if (things.Count == 0)
        {
            return ownMoney || charges.Count > 0 ? new HiddenSet([], []) { _ownMoney = ownMoney, _charges = charges } : None;
        }
        var set = new HiddenSet(things, []) { _ownMoney = ownMoney, _charges = charges };
        // Those it is now, and the emails that tell of them: a finding or a notification names them by number.
        foreach (var p in db.Packages.AsNoTracking().Select(p => new { p.Id, p.Tracking, p.Store, p.OrderRef, p.Items }).AsEnumerable()
            .Where(p => things.Any(h => h.Is(p.Id, p.Tracking, p.Store, p.OrderRef, p.Items))))
        {
            set._packages.Add(p.Id);
        }
        set._mail.UnionWith(db.PackageEvents.AsNoTracking().Where(e => set._packages.Contains(e.PackageId) && e.MessageId != null).Select(e => e.MessageId!));
        foreach (var b in db.Bookings.AsNoTracking().Select(b => new { b.Id, b.Title, b.StartsAt, b.MessageId }).AsEnumerable()
            .Where(b => things.Any(h => h.Kind == RecordKinds.Booking && h.Local == b.Id.ToString(CultureInfo.InvariantCulture) || h.Is(b.Title, b.StartsAt))))
        {
            set._bookings.Add(b.Id);
            if (b.MessageId.Length > 0)
            {
                set._mail.Add(b.MessageId);
            }
        }
        // These by number, deleted ones too: the change log still names them.
        foreach (var (kind, ids) in new[] { (RecordKinds.Loop, set._loops), (RecordKinds.Note, set._notes), (RecordKinds.Shopping, set._shopping) })
        {
            ids.UnionWith(things.Where(h => h.Kind == kind).Select(h => long.TryParse(h.Local, CultureInfo.InvariantCulture, out var id) ? id : 0));
        }
        // A to-do found in an email or a note about one of them would tell of it just as well.
        foreach (var l in db.Loops.AsNoTracking().Select(l => new { l.Id, l.What, l.SourceRef, l.Source }).AsEnumerable()
            .Where(l => l.SourceRef is { } from && (set._mail.Contains(from) || Captures.IdOf(from) is { } note && set._notes.Contains(note))
                || things.Any(h => h.Is(l.Id, l.What, l.Source != LoopSource.Manual))))
        {
            set._loops.Add(l.Id);
        }
        return set;
    }

    public bool Hides(Package p) => _packages.Contains(p.Id) || _things.Any(h => h.Is(p));

    public bool Hides(Booking b) => _bookings.Contains(b.Id) || _things.Any(h => h.Is(b.Title, b.StartsAt));

    /// <summary>Whether they may see a to-do.</summary>
    public bool Sees(long loop) => !_loops.Contains(loop);

    /// <summary>The notes they may not see, by number.</summary>
    public IReadOnlyCollection<long> Notes => _notes;

    /// <summary>What's on the shopping list, or was, that they may not see, by number.</summary>
    public IReadOnlyCollection<long> Shopping => _shopping;

    /// <summary>What's hidden, by what the change log calls it and its number there.</summary>
    public IEnumerable<(string Kind, List<string> Ids)> Logged() => new[] { ("package", _packages), ("booking", _bookings), ("loop", _loops), ("capture", _notes), ("shopping", _shopping) }
        .Where(k => k.Item2.Count > 0).Select(k => (k.Item1, k.Item2.Select(id => id.ToString(CultureInfo.InvariantCulture)).ToList()));

    public bool HidesPlan(string title, DateTimeOffset? start) => _things.Any(h => h.Is(title, start));

    /// <summary>Whether a finding is about one of them, by its key (<see cref="Watchtower"/>'s name what they're about), or says its name.</summary>
    public bool HidesFinding(string key, string? title, string? detail)
    {
        if (!Any)
        {
            return false;
        }
        if (_ownMoney && SharedMoney.IsFinding(key))
        {
            return true;
        }
        var parts = key.Split(':');
        // One about the purchase, or the budget it's in, which would say how much.
        if (_charges.Count > 0 && (parts is ["budget", ..] && _charges.Any(t => t.Date >= new DateOnly(Days.Today.Year, Days.Today.Month, 1))
            || _charges.Any(t => t.Id.Length > 0 && key.Split(':', '|').Contains(t.Id)
                || Watchtower.Norm(t.Merchant) is { Length: >= 3 } shop && new[] { key, title, detail }.Any(x => x is not null && Watchtower.Norm(x).Contains(shop, StringComparison.Ordinal)))))
        {
            return true;
        }
        return parts is [("pickup" or "package-problem" or "package-address"), var package, ..] && long.TryParse(package, out var id) && _packages.Contains(id)
            || parts is ["checkin", var booking, ..] && long.TryParse(booking, out var b) && _bookings.Contains(b)
            || parts is ["delivery" or "money" or "mail", ..] && _mail.Any(m => key.Contains(m, StringComparison.Ordinal))
            || Tells(key) || Tells(title) || Tells(detail);
    }

    /// <summary>Whether a text says the name of one, or a number it's known by.</summary>
    public bool Tells(string? text)
    {
        if (!Any || string.IsNullOrEmpty(text))
        {
            return false;
        }
        var said = Watchtower.Norm(text);
        return _things.Any(h => new[] { h.Title, h.Tracking, h.OrderRef, h.Items }.Select(Watchtower.Norm).Any(w => w.Length >= 4 && said.Contains(w, StringComparison.Ordinal)));
    }

    /// <param name="finding">A finding's key, title and detail, by its id (for a notification about it).</param>
    public bool Hides(PictureRecord record, Func<long, StoredInsight?> finding)
    {
        if (!Any || record.Deleted)
        {
            return false;
        }
        string Text(string name) => (string?)record.Content?[name] ?? "";
        DateTimeOffset? At(string name) => record.Structure[name] is JsonValue v && v.TryGetValue<long>(out var ms) ? DateTimeOffset.FromUnixTimeMilliseconds(ms)
            : DateTimeOffset.TryParse((string?)record.Structure["startsAt"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var at) ? at : null;
        switch (record.Kind)
        {
            case RecordKinds.Package:
                return long.TryParse(record.Id.Local, out var p) && _packages.Contains(p);
            case RecordKinds.Booking:
                return long.TryParse(record.Id.Local, out var b) && _bookings.Contains(b) || HidesPlan(Text("title"), At("startsAt"));
            case RecordKinds.Event or RecordKinds.Shared:
                return HidesPlan(Text("title"), At("startUtc"));
            case RecordKinds.Loop:
                return long.TryParse(record.Id.Local, out var l) && _loops.Contains(l);
            case RecordKinds.Note:
                return long.TryParse(record.Id.Local, out var note) && _notes.Contains(note);
            // What the house usually does: something bought is by its number, the rest by what it says.
            case RecordKinds.Activity:
                return Text("ref").Split(':') is ["shopping", var bought, ..] && long.TryParse(bought, out var item) ? _shopping.Contains(item)
                    : Tells(Text("entity")) || _mail.Any(m => Text("ref").Contains(m, StringComparison.Ordinal));
            case RecordKinds.Message or RecordKinds.Notice:
                return _mail.Contains(Text("messageId")) || _mail.Contains(record.Id.Local);
            case RecordKinds.Insight:
                return HidesFinding((string?)record.Structure["key"] ?? "", Text("title"), Text("detail"))
                    || ((string?)record.Structure["about"] ?? "").Split(',').Any(part => ItemId.TryParse(part, out var id) && long.TryParse(id.Local, out var n) && id.Kind switch
                    {
                        RecordKinds.Insight => finding(n) is { } i && HidesFinding(i.Key, i.Title, i.Detail),
                        RecordKinds.Loop => _loops.Contains(n),
                        RecordKinds.Package => _packages.Contains(n),
                        RecordKinds.Booking => _bookings.Contains(n),
                        RecordKinds.Note => _notes.Contains(n),
                        _ => false,
                    });
            default:
                return false;
        }
    }
}

/// <param name="Id">What it is there: its id in the workspace.</param>
/// <param name="From">Who shouldn't see it, by id; none: everyone else.</param>
/// <param name="Until">The day they see it again (YYYY-MM-DD); none: until it's shown again.</param>
/// <param name="Show">Show it to them again.</param>
public sealed record HideRequest(string Kind, string Id, string? Title = null, string? Start = null, IReadOnlyList<string>? From = null, string? Until = null, bool Show = false);

/// <summary>Who shouldn't see something that's put in a shared workspace, by id, and until which day (YYYY-MM-DD).</summary>
public sealed record HiddenFrom(IReadOnlyList<string>? From, string? Until = null);

/// <summary>The workspace's part of hiding something that stays there: those it's hidden from aren't given it.</summary>
public static class Hiding
{
    /// <summary>The pages, one for each area: who may change what's in it may hide something in it.</summary>
    public const string PackagesPage = "/api/hidden/packages", PlansPage = "/api/hidden/plans", ListsPage = "/api/hidden/lists", MoneyPage = "/api/hidden/money";

    /// <summary>What's hidden today; what was hidden until a day that's come is shown again.</summary>
    public static List<HiddenThing> Now(EngineDb db)
    {
        var today = Days.Today;
        return [.. db.Hidden.AsNoTracking().Where(h => h.Until == null || h.Until > today)];
    }

    /// <summary>
    /// Hides something from some of them as it's put here by whoever the workspace is answering, in the same transaction: they're
    /// never given it. Put here again, it's as it's asked now.
    /// </summary>
    public static void Place(EngineDb db, string kind, long id, string title, HiddenFrom? hide)
    {
        var (by, local) = (Viewer.Current ?? "", id.ToString(CultureInfo.InvariantCulture));
        db.Hidden.RemoveRange(db.Hidden.Where(h => h.Kind == kind && h.Local == local && h.By == by));
        if (hide?.From?.Where(p => p != by).Distinct().ToList() is { Count: > 0 } from && Days.Parse(hide.Until) is var until && !(until <= Days.Today))
        {
            db.Hidden.Add(new HiddenThing { Kind = kind, Local = local, By = by, From = from, Until = until, Title = title, Created = DateTimeOffset.Now });
        }
        db.SaveChanges();
    }

    /// <summary>It isn't here any more: neither is what was hidden of it.</summary>
    public static void Forget(EngineDb db, string kind, long id)
    {
        var local = id.ToString(CultureInfo.InvariantCulture);
        db.Hidden.Where(h => h.Kind == kind && h.Local == local).ExecuteDelete();
    }

    /// <summary>From whom something is hidden, as <see cref="Mark"/> says it: what whoever asks hid first. Null: from nobody.</summary>
    public static JsonObject? MarkOf(EngineDb db, string kind, long id) =>
        Now(db).Where(h => h.Is(kind, id)).OrderByDescending(h => h.By == (Viewer.Current ?? "")).FirstOrDefault() is { } h ? Mark(h) : null;

    /// <summary>The same for all of a kind, by number.</summary>
    public static Dictionary<long, JsonObject> Marks(EngineDb db, string kind) => Now(db).Where(h => h.Kind == kind)
        .OrderByDescending(h => h.By == (Viewer.Current ?? "")).DistinctBy(h => h.Local).ToDictionary(h => long.Parse(h.Local, CultureInfo.InvariantCulture), Mark);

    /// <summary>For those who do see it: who doesn't, as a record says it.</summary>
    public static JsonObject Mark(HiddenThing h) => new()
    {
        ["by"] = h.By, ["from"] = h.From is null ? null : new JsonArray([.. h.From.Select(p => (JsonNode)p)]), ["until"] = h.Until.Iso(),
    };

    public static void Map(RouteGroupBuilder api)
    {
        foreach (var (page, kinds) in new[] { (PackagesPage, new[] { RecordKinds.Package, RecordKinds.Shopping }), (PlansPage, new[] { RecordKinds.Event, RecordKinds.Booking }), (ListsPage, new[] { RecordKinds.Loop, RecordKinds.Note }), (MoneyPage, new[] { RecordKinds.Transaction }) })
        {
            api.MapPost(page["/api".Length..], (HideRequest request, DeltaOptions options, Packages packages, Itineraries itineraries, Loops loops, Captures captures, Shopping shopping, MonarchData monarch, IServiceProvider services) =>
            {
                if (!kinds.Contains(request.Kind))
                {
                    return Results.BadRequest(new { error = "That can't be hidden here." });
                }
                var problem = Hide(request, options, packages, itineraries, loops, captures, shopping, monarch, services.GetService<Delta.Workspaces.Spoke.WorkspaceInstance>()?.Config.Members.Select(m => m.Id).ToList());
                if (problem is not null)
                {
                    return Results.BadRequest(new { error = problem });
                }
                services.GetService<HouseDoers>()?.Settle();  // nothing waits for the part of someone who can't see it
                services.GetService<Publisher>()?.Poke();
                return Results.Ok(new { ok = true });
            });
        }
    }

    private static string? Hide(HideRequest r, DeltaOptions options, Packages packages, Itineraries itineraries, Loops loops, Captures captures, Shopping shopping, MonarchData monarch, IReadOnlyList<string>? members)
    {
        var by = Viewer.Current ?? "";
        string? addedBy = null;
        var found = false;
        MonarchTransaction? charge = null;
        using var db = EngineDb.Open(options);
        var thing = new HiddenThing { Kind = r.Kind, Local = r.Id, By = by, Created = DateTimeOffset.Now, Title = r.Title?.Trim() ?? "" };
        switch (r.Kind)
        {
            // Read as the one who asks sees it: what's hidden from them isn't there.
            case RecordKinds.Package when long.TryParse(r.Id, out var id) && packages.Get(id) is { } p:
                (thing.Title, thing.Tracking, thing.Store, thing.OrderRef, thing.Items) = (p.What, p.Tracking, p.Store, p.OrderRef, p.Items);
                break;
            case RecordKinds.Booking when long.TryParse(r.Id, out var id) && itineraries.Get(id) is { } b:
                (thing.Title, thing.Start) = (b.Title, b.StartsAt?.ToUniversalTime());
                break;
            case RecordKinds.Loop when long.TryParse(r.Id, out var id) && loops.Source(id) is { } l:
                (thing.Title, found) = (l.Loop.What, l.Loop.Source != LoopSource.Manual);
                addedBy = db.Loops.Where(x => x.Id == id).Select(x => x.AddedBy).FirstOrDefault();
                break;
            case RecordKinds.Note when long.TryParse(r.Id, out var id) && captures.Get(id) is { } note:
                (thing.Title, addedBy) = (note.Title, captures.AddedBy(id));
                break;
            case RecordKinds.Shopping when long.TryParse(r.Id, out var id) && shopping.Get(id) is { Status: ShoppingStatus.Open } item:
                thing.Title = item.Name;
                addedBy = db.ShoppingItems.Where(x => x.Id == id).Select(x => x.AddedBy).FirstOrDefault();
                break;
            case RecordKinds.Transaction when monarch.Transactions(DateOnly.MinValue).FirstOrDefault(t => t.Id == r.Id) is { } t:
                (thing.Title, thing.Amount, thing.Date, thing.Account, thing.Pending) = (t.Merchant, t.Amount, t.Date, t.Account, t.Pending);
                if (!r.Show && monarch.Holders(t.Account).Any(p => p != by && (r.From is not { Count: > 0 } from || from.Contains(p))))
                {
                    return "They have that account themselves, so it can't be hidden from them.";
                }
                charge = t;
                break;
            case RecordKinds.Event when thing.Title.Length > 0 && r.Id.EndsWith("-" + Watchtower.Norm(thing.Title), StringComparison.Ordinal):
                thing.Start = DateTimeOffset.TryParse(r.Start, CultureInfo.InvariantCulture, DateTimeStyles.None, out var at) ? at.ToUniversalTime() : null;
                break;
            default:
                return "It isn't there any more.";
        }
        var number = long.TryParse(r.Id, CultureInfo.InvariantCulture, out var n) ? n : 0;
        var same = db.Hidden.ToList().Where(h => r.Kind switch
        {
            RecordKinds.Package => h.Is(number, thing.Tracking, thing.Store, thing.OrderRef, thing.Items),
            RecordKinds.Loop => h.Is(number, thing.Title, found),
            RecordKinds.Transaction => h.Is(charge!),
            RecordKinds.Note or RecordKinds.Shopping => h.Is(r.Kind, number),
            _ => h.Is(thing.Title, thing.Start),
        }).ToList();
        // An event is found by its title alone: hidden from the one who asks, it isn't there, and nothing says why.
        if (same.Any(h => h.HidesFrom(by) && !(h.Until <= Days.Today)))
        {
            return "It isn't there any more.";
        }
        if (r.Show)
        {
            if (same.All(h => h.By != by))
            {
                return same.Count == 0 ? "It isn't hidden." : "Only whoever hid it can show it again.";
            }
            db.Hidden.RemoveRange(same.Where(h => h.By == by));
            db.SaveChanges();
            return null;
        }
        if (r.Until is { Length: > 0 })
        {
            if (!DateOnly.TryParseExact(r.Until, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var until) || until <= Days.Today)
            {
                return "Give a day after today (YYYY-MM-DD).";
            }
            thing.Until = until;
        }
        if (r.From is { Count: > 0 })
        {
            thing.From = [.. r.From.Distinct()];
            if (thing.From.Contains(by))
            {
                return "It can't be hidden from you.";
            }
            if (members is not null && thing.From.Any(f => f.Length > 0 && !members.Contains(f)))
            {
                return "That isn't someone here.";
            }
        }
        if (addedBy is not null && addedBy != by && thing.HidesFrom(addedBy))
        {
            return "They added it themselves, so it can't be hidden from them.";
        }
        db.Hidden.RemoveRange(same.Where(h => h.By == by));  // asked again: as it's asked now
        db.Hidden.Add(thing);
        db.SaveChanges();
        return null;
    }
}
