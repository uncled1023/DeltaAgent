using System.Text.RegularExpressions;
using Delta.Agent.Data;
using Microsoft.EntityFrameworkCore;

namespace Delta.Agent;

/// <summary>A reminder for when the user is at a kind of store, a particular one, or home.</summary>
/// <param name="Kinds">Kinds of store it fires at (or the post office), or <see cref="PlaceKind.Home"/> alone.</param>
/// <param name="Store">A particular store's name ("Home Depot"), or "" for any store of those kinds.</param>
/// <param name="From">Not before this local time (null: right away).</param>
/// <param name="Until">Not after this local time.</param>
public sealed record PlaceReminder(long Id, string What, IReadOnlyList<PlaceKind> Kinds, string Store, DateTime? From, DateTime Until,
    DateTimeOffset Created, DateTimeOffset? DoneAt, string DonePlace)
{
    /// <summary>Where it fires, for a sentence ("a grocery or general store", "Home Depot").</summary>
    public string Where => Store.Length > 0 ? Store
        : Kinds.Contains(PlaceKind.Home) ? "home"
        : Kinds.Count == 0 ? "a store"
        : $"a {string.Join(" or ", Kinds.Select(k => k.Words()))}{(Kinds is [PlaceKind.PostOffice] ? "" : " store")}";
}

/// <summary>
/// "When we're near a pharmacy this weekend, remind me to get batteries", or "when we get home, remind me to put
/// the lasagna in the oven" (kind <see cref="Places.Home"/>). Kept in <see cref="DeltaDb.PlaceReminders"/>; fires
/// once, the first time the phone lingers at a matching store (its geofences, see <see cref="Places"/>) inside the reminder's
/// window, as part of the arrival nudge (<see cref="Proactive.ArrivedAsync"/>). Needs Location reminders on in the phone app.
/// </summary>
public sealed partial class PlaceReminders(DeltaOptions options)
{
    /// <summary>How long a reminder with no end waits for a matching store.</summary>
    public const int DefaultDays = 30;

    private DeltaDb Db() => DeltaDb.Open(options);

    /// <summary>The kinds a reminder can name: the store kinds, the post office, and home.</summary>
    public static readonly PlaceKind[] AllKinds = Enum.GetValues<PlaceKind>();

    /// <summary>
    /// Saves a reminder. Unknown kinds are dropped; with no kind and no store there's nothing to fire at (null). A day with no
    /// time: from its start, until its end.
    /// </summary>
    public PlaceReminder? Add(string what, IEnumerable<string> kinds, string? store, WallTime? from, WallTime? until, DateTime now)
    {
        var k = kinds.Select(x => EnumText.Parse<PlaceKind>(x.Trim())).OfType<PlaceKind>().Distinct().ToList();
        store = (store ?? "").Trim();
        if (k.Contains(PlaceKind.Home))
        {
            (k, store) = ([PlaceKind.Home], "");  // home is one place: no store or other kind goes with it
        }
        what = what.Trim();
        if (what.Length == 0 || (k.Count == 0 && store.Length == 0))
        {
            return null;
        }
        var end = until ?? WallTime.Of((from?.At ?? now).AddDays(DefaultDays));
        using var db = Db();
        var stored = db.PlaceReminders.Add(new StoredPlaceReminder
        {
            What = what, Kinds = k, Store = store, From = from, Until = end, Created = DateTimeOffset.Now,
        }).Entity;
        db.SaveChanges();
        return stored.ToReminder();
    }

    public PlaceReminder? Get(long id)
    {
        using var db = Db();
        return db.PlaceReminders.AsNoTracking().FirstOrDefault(r => r.Id == id)?.ToReminder();
    }

    /// <summary>Waiting to fire: not done and not past its end.</summary>
    public List<PlaceReminder> Active(DateTime now)
    {
        using var db = Db();
        return [.. db.PlaceReminders.AsNoTracking().Where(r => r.DoneAt == null).AsEnumerable().Select(r => r.ToReminder())
            .Where(r => r.Until >= now).OrderBy(r => r.From ?? r.Until)];
    }

    /// <summary>The ones that fire at this store now: in their window, and the store is of their kind or has their store's name.</summary>
    public List<PlaceReminder> Due(Place place, DateTime now) =>
        [.. Active(now).Where(r => (r.From is null || r.From <= now) && Matches(r, place))];

    public static bool Matches(PlaceReminder r, Place place) =>
        r.Store.Length > 0 ? SameStore(r.Store, place.Name) : r.Kinds.Contains(place.Kind);

    /// <summary>"Home Depot" is "The Home Depot"; "Trader Joe's" is "Trader Joe's #123".</summary>
    public static bool SameStore(string wanted, string name)
    {
        var w = Words(wanted);
        var n = Words(name);
        return w.Count > 0 && w.All(n.Contains);

        static HashSet<string> Words(string s) => [.. WordRegex().Matches(s.ToLowerInvariant().Replace("'", "")).Select(m => m.Value).Where(x => x != "the")];
    }

    /// <summary>Fired at <paramref name="place"/>: done.</summary>
    public void Done(IEnumerable<long> ids, string place)
    {
        var list = ids.ToList();
        var now = DateTimeOffset.Now;
        using var db = Db();
        db.PlaceReminders.Where(r => list.Contains(r.Id) && r.DoneAt == null)
            .ExecuteUpdate(s => s.SetProperty(r => r.DoneAt, now).SetProperty(r => r.DonePlace, place));
    }

    /// <summary>The user called it off. False if there's no such reminder waiting.</summary>
    public bool Cancel(long id)
    {
        using var db = Db();
        return db.PlaceReminders.Where(r => r.Id == id && r.DoneAt == null).ExecuteDelete() == 1;
    }

    [GeneratedRegex(@"[a-z0-9]+")]
    private static partial Regex WordRegex();
}
