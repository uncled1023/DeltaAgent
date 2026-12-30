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

    /// <summary><see cref="RecordKinds.Package"/>, <see cref="RecordKinds.Event"/> or <see cref="RecordKinds.Booking"/>.</summary>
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
    public bool Is(string title, DateTimeOffset? start) => Kind != RecordKinds.Package && (Watchtower.Norm(title) == Watchtower.Norm(Title)
        || start is { } a && Start is { } b && (a - b).Duration() <= TimeSpan.FromHours(4) && Itineraries.Words(title).Overlaps(Itineraries.Words(Title)));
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

    private HiddenSet(List<HiddenThing> things, HashSet<string> mail) => (_things, _mail) = (things, mail);

    public bool Any => _things.Count > 0;

    /// <summary>What's hidden from <paramref name="viewer"/>; null: from whom the workspace is answering now (<see cref="Viewer"/>).</summary>
    public static HiddenSet Of(DeltaOptions options, string? viewer = null)
    {
        if ((viewer ?? Viewer.Current) is not { } who || !options.Engine)
        {
            return None;
        }
        using var db = EngineDb.Open(options);
        var things = Hiding.Now(db).Where(h => h.HidesFrom(who)).ToList();
        if (things.Count == 0)
        {
            return None;
        }
        var set = new HiddenSet(things, []);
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
        return set;
    }

    public bool Hides(Package p) => _packages.Contains(p.Id) || _things.Any(h => h.Is(p));

    public bool Hides(Booking b) => _bookings.Contains(b.Id) || _things.Any(h => h.Is(b.Title, b.StartsAt));

    public bool HidesPlan(string title, DateTimeOffset? start) => _things.Any(h => h.Is(title, start));

    /// <summary>Whether a finding is about one of them, by its key (<see cref="Watchtower"/>'s name what they're about), or says its name.</summary>
    public bool HidesFinding(string key, string? title, string? detail)
    {
        if (!Any)
        {
            return false;
        }
        var parts = key.Split(':');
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
            case RecordKinds.Message or RecordKinds.Notice:
                return _mail.Contains(Text("messageId")) || _mail.Contains(record.Id.Local);
            case RecordKinds.Insight:
                return HidesFinding((string?)record.Structure["key"] ?? "", Text("title"), Text("detail"))
                    || ((string?)record.Structure["about"] ?? "").Split(',').Any(part => ItemId.TryParse(part, out var id) && id.Kind == RecordKinds.Insight
                        && long.TryParse(id.Local, out var n) && finding(n) is { } i && HidesFinding(i.Key, i.Title, i.Detail));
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

/// <summary>The workspace's part of hiding something it reads itself: it stays there, and those it's hidden from aren't given it.</summary>
public static class Hiding
{
    /// <summary>The pages, one for each area: who may change what's in it may hide something in it.</summary>
    public const string PackagesPage = "/api/hidden/packages", PlansPage = "/api/hidden/plans";

    /// <summary>What's hidden today; what was hidden until a day that's come is shown again.</summary>
    public static List<HiddenThing> Now(EngineDb db)
    {
        var today = Days.Today;
        return [.. db.Hidden.AsNoTracking().Where(h => h.Until == null || h.Until > today)];
    }

    /// <summary>For those who do see it: who doesn't, as a record says it.</summary>
    public static JsonObject Mark(HiddenThing h) => new()
    {
        ["by"] = h.By, ["from"] = h.From is null ? null : new JsonArray([.. h.From.Select(p => (JsonNode)p)]), ["until"] = h.Until.Iso(),
    };

    public static void Map(RouteGroupBuilder api)
    {
        foreach (var (page, kinds) in new[] { (PackagesPage, new[] { RecordKinds.Package }), (PlansPage, new[] { RecordKinds.Event, RecordKinds.Booking }) })
        {
            api.MapPost(page["/api".Length..], (HideRequest request, DeltaOptions options, Packages packages, Itineraries itineraries, IServiceProvider services) =>
            {
                if (!kinds.Contains(request.Kind))
                {
                    return Results.BadRequest(new { error = "That can't be hidden here." });
                }
                var problem = Hide(request, options, packages, itineraries, services.GetService<Delta.Workspaces.Spoke.WorkspaceInstance>()?.Config.Members.Select(m => m.Id).ToList());
                if (problem is not null)
                {
                    return Results.BadRequest(new { error = problem });
                }
                services.GetService<Publisher>()?.Poke();
                return Results.Ok(new { ok = true });
            });
        }
    }

    private static string? Hide(HideRequest r, DeltaOptions options, Packages packages, Itineraries itineraries, IReadOnlyList<string>? members)
    {
        var by = Viewer.Current ?? "";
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
            case RecordKinds.Event when thing.Title.Length > 0 && r.Id.EndsWith("-" + Watchtower.Norm(thing.Title), StringComparison.Ordinal):
                thing.Start = DateTimeOffset.TryParse(r.Start, CultureInfo.InvariantCulture, DateTimeStyles.None, out var at) ? at.ToUniversalTime() : null;
                break;
            default:
                return "It isn't there any more.";
        }
        using var db = EngineDb.Open(options);
        var same = db.Hidden.ToList().Where(h => r.Kind == RecordKinds.Package
            ? h.Is(long.Parse(r.Id, CultureInfo.InvariantCulture), thing.Tracking, thing.Store, thing.OrderRef, thing.Items) : h.Is(thing.Title, thing.Start)).ToList();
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
        db.Hidden.RemoveRange(same.Where(h => h.By == by));  // asked again: as it's asked now
        db.Hidden.Add(thing);
        db.SaveChanges();
        return null;
    }
}
