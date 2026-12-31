using System.Text.Json.Nodes;
using Delta.Agent.Data;
using Microsoft.EntityFrameworkCore;

namespace Delta.Agent;

/// <summary>One thing on the shopping list, or bought or taken off it before (the history buy-again reads).</summary>
/// <param name="Key">The name as it's compared (<see cref="TodoMatch.Normalize"/>): one open item per key.</param>
/// <param name="Store">A store the user wants it from ("Costco"), or "" for anywhere that sells it.</param>
public sealed record ShoppingItem(long Id, string Name, string Key, string Quantity, string Note, string Store, DateTimeOffset Added,
    ShoppingSource Source, ShoppingStatus Status, DateTimeOffset? DoneAt)
{
    /// <summary>"Ground beef (2 lbs)".</summary>
    public string Text => ShoppingText.Display(Name, Quantity);

    /// <summary>From whom it's hidden at home, for those who do see it (<see cref="Hiding.Mark"/>).</summary>
    public JsonObject? Hidden { get; init; }
}

/// <summary>Something bought often enough that it's about due again ("milk, about every 9 days").</summary>
public sealed record BuyAgainIdea(string Key, string Name, string Quantity, string Store, int EveryDays, int DaysSince, int Times);

/// <summary>
/// The shopping list, Delta's own (<see cref="StoredShoppingItem"/>, an engine's): a kind of to-do with what shopping needs, how much, a note,
/// a store it should come from, and the history of what was bought when (for buy-again). Every way in (chat, the app, the
/// website, the phone offline, the watch) lands here, so they all show the same list. Anything still added to Home
/// Assistant's list (<see cref="DeltaOptions.ShoppingInbox"/>: HA's app, voice, someone else) is moved in. Going on and
/// coming off the list is also in the activity log, as before, so habits still show up.
/// </summary>
public sealed class Shopping(DeltaOptions options, Activity activity, ILogger<Shopping> log)
{
    private EngineDb Db() => EngineDb.Open(options);

    /// <summary>What a read finds: the engine's, or <paramref name="none"/> in Delta's process.</summary>
    private T Read<T>(Func<EngineDb, T> read, T none)
    {
        if (!options.Engine)  // read now: Delta's process is told it isn't one as it starts
        {
            return none;
        }
        using var db = Db();
        return read(db);
    }

    // ---- reading ---------------------------------------------------------------------------

    /// <summary>What's on the list now, oldest first.</summary>
    public List<ShoppingItem> OpenItems() => Query(q => q.Where(i => i.Status == ShoppingStatus.Open).OrderBy(i => i.Added).ThenBy(i => i.Id));

    public ShoppingItem? Get(long id) => Query(q => q.Where(i => i.Id == id)) is [var item] ? item : null;

    /// <summary>Bought in the last <paramref name="days"/> days, newest first, one per thing, not on the list again.</summary>
    public List<ShoppingItem> RecentlyBought(int days, DateTimeOffset now)
    {
        var open = OpenItems().Select(i => i.Key).ToHashSet();
        var since = now.AddDays(-days);
        return [.. Query(q => q.Where(i => i.Status == ShoppingStatus.Bought && i.DoneAt >= since).OrderByDescending(i => i.DoneAt))
            .Where(i => !open.Contains(i.Key)).DistinctBy(i => i.Key)];
    }

    /// <summary>Stores items have been pinned to before, most used first (for the store picker).</summary>
    public List<string> Stores() => Read(db => HiddenSet.Of(options).Shopping is var hidden ? db.ShoppingItems.Where(i => i.Store != "" && !hidden.Contains(i.Id)).GroupBy(i => i.Store.ToLower())
        .OrderByDescending(g => g.Count()).ThenByDescending(g => g.Max(i => i.Added)).Take(20)
        .Select(g => g.OrderByDescending(i => i.Id).Select(i => i.Store).First()).ToList() : [], []);

    /// <summary>The open item the user means by what they said ("the cheese" → "Cheese and crackers"), if exactly one fits.</summary>
    public ShoppingItem? Find(string said)
    {
        var open = OpenItems();
        return TodoMatch.Find(said, [.. open.Select(i => i.Name)]) is { } index ? open[index] : null;
    }

    // ---- changing ------------------------------------------------------------------------

    /// <summary>
    /// Puts something on the list. With no quantity given, one is read from the text ("2 lbs ground beef"). If it's on the list
    /// already, that item is updated with whatever's given (a new quantity, note or store) instead of a second one. Merged: true then.
    /// </summary>
    /// <param name="reference">A ref the phone made offline: the same add sent twice makes one item.</param>
    public (ShoppingItem Item, bool Merged) Add(string text, string? quantity, string? note, string? store, ShoppingSource source,
        DateTimeOffset? at = null, string? reference = null)
    {
        // Quantity given separately (chat, the app's field): the text is the name as it is, only tidied.
        var (name, parsed) = string.IsNullOrWhiteSpace(quantity) ? ShoppingText.Parse(text) : (Cap(text.Trim().TrimEnd('.', ',')), quantity.Trim());
        note = string.IsNullOrWhiteSpace(note) ? null : note.Trim();
        store = string.IsNullOrWhiteSpace(store) ? null : store.Trim();
        if (name.Length == 0)
        {
            throw new ArgumentException("Nothing to add.");
        }
        var key = TodoMatch.Normalize(name);
        var when = at ?? DateTimeOffset.Now;
        using var db = Db();
        if (reference is not null && db.ShoppingItems.AsNoTracking().FirstOrDefault(i => i.Ref == reference) is { } already)
        {
            return (already.ToItem(), true);
        }
        if (Same(db, key) is { } existing)
        {
            Update(existing, null, parsed.Length > 0 ? parsed : null, note, store);
            db.SaveChanges();
            return (existing.ToItem(), true);
        }
        var row = db.ShoppingItems.Add(new StoredShoppingItem
        {
            Name = name, Key = key, Quantity = parsed, Note = note ?? "", Store = store ?? "", Added = when, Source = source,
            Status = ShoppingStatus.Open, Ref = reference, AddedBy = source == ShoppingSource.HomeAssistant ? null : Viewer.Current,
        }).Entity;
        db.SaveChanges();
        var id = row.Id;
        activity.Record(new ActivityEvent(ActivityStream.List, name.ToLowerInvariant(), "added", when, Ref: $"shopping:{id}:added", Label: "shopping"));
        return (Get(id)!, false);
    }

    /// <summary>
    /// Puts something on the list for a guest (<see cref="GuestHouse"/>). What's there already stays as those who live here
    /// wrote it: only what's blank is filled in, and another amount goes in the note. Nothing is said of what was there, and
    /// it's no habit of theirs. False when there's nothing to add.
    /// </summary>
    public bool AddForGuest(string text, string? quantity, string? note)
    {
        text = Quarantine.Clip(text, 80);
        quantity = Quarantine.Clip(quantity, 40);
        note = Quarantine.Clip(note, 120);
        var (name, amount) = quantity.Length == 0 ? ShoppingText.Parse(text) : (Cap(text.TrimEnd('.', ',')), quantity);
        var key = TodoMatch.Normalize(name);
        if (key.Length == 0)
        {
            return false;
        }
        using var db = Db();
        if (Same(db, key) is not { } item)
        {
            db.ShoppingItems.Add(new StoredShoppingItem
            {
                Name = name, Key = key, Quantity = amount, Note = note, Added = DateTimeOffset.Now, Source = ShoppingSource.Guest, Status = ShoppingStatus.Open,
            });
        }
        else
        {
            if (item.Quantity.Length == 0)
            {
                item.Quantity = amount;
            }
            else if (amount.Length > 0 && !amount.Equals(item.Quantity, StringComparison.OrdinalIgnoreCase))
            {
                AddNote(item, $"a guest asked for {amount}");
            }
            AddNote(item, note);
        }
        db.SaveChanges();
        return true;
    }

    /// <summary>Adds to an item's note what isn't in it, up to a length: asking again and again doesn't fill it.</summary>
    private static void AddNote(StoredShoppingItem item, string note)
    {
        if (note.Length > 0 && !item.Note.Contains(note, StringComparison.OrdinalIgnoreCase) && item.Note.Length + note.Length < 400)
        {
            item.Note = item.Note.Length == 0 ? note : $"{item.Note}; {note}";
        }
    }

    /// <summary>Changes an item's name, quantity, note or store (null leaves it; "" clears quantity, note or store).</summary>
    public bool Edit(long id, string? name, string? quantity, string? note, string? store)
    {
        using var db = Db();
        if (HiddenSet.Of(options).Shopping.Contains(id) || db.ShoppingItems.Find(id) is not { } item)
        {
            return false;
        }
        Update(item, name, quantity, note, store);
        db.SaveChanges();
        return true;
    }

    /// <summary>Bought, taken off (removed) or back on the list (open). Returns false if there's no such item.</summary>
    public bool SetStatus(long id, ShoppingStatus status, DateTimeOffset? at = null)
    {
        using var db = Db();
        if (HiddenSet.Of(options).Shopping.Contains(id) || db.ShoppingItems.Find(id) is not { } item)
        {
            return false;
        }
        if (item.Status == status)
        {
            return true;
        }
        var when = at ?? DateTimeOffset.Now;
        if (status == ShoppingStatus.Open && Same(db, item.Key, id) is not null)
        {
            return true;  // it's back on the list already (added again since)
        }
        (item.Status, item.DoneAt) = (status, status == ShoppingStatus.Open ? null : when);
        db.SaveChanges();
        if (status == ShoppingStatus.Bought)
        {
            activity.Record(new ActivityEvent(ActivityStream.List, item.Name.ToLowerInvariant(), "bought", when, Ref: $"shopping:{id}:bought", Label: "shopping"));
        }
        return true;
    }

    /// <summary>Back on the list as it was last bought (the same quantity and store): buy-again and "recently bought".</summary>
    public (ShoppingItem Item, bool Merged)? Again(string key, ShoppingSource source)
    {
        var normal = TodoMatch.Normalize(key);
        var last = Query(q => q.Where(i => i.Key == normal).OrderByDescending(i => i.DoneAt ?? i.Added).Take(1)).FirstOrDefault();
        return last is null ? null : Add(last.Name, last.Quantity, null, last.Store, source);
    }

    /// <summary>Not now: the buy-again idea stays away for about another of its intervals (at least a week).</summary>
    public void Dismiss(string key, int days, DateTimeOffset now)
    {
        var normal = TodoMatch.Normalize(key);
        using var db = Db();
        var dismissal = db.ShoppingDismissals.Find(normal) ?? db.ShoppingDismissals.Add(new ShoppingDismissal { Key = normal }).Entity;
        dismissal.Until = now.AddDays(Math.Max(7, days));
        db.SaveChanges();
    }

    // ---- between workspaces (Handover) ---------------------------------------------------

    /// <summary>
    /// Takes in an item from another workspace. The same key again changes the one already here; one that's on the list by that
    /// name already gets what it lacks. It isn't a habit of anyone's: nothing goes in the activity log.
    /// </summary>
    /// <param name="hide">Who shouldn't see it here: it's an item of its own then, and they're never given it.</param>
    public long TakeIn(string key, HandedItem item, HiddenFrom? hide = null)
    {
        var (reference, name) = ($"share:{key}", Cap(item.Name.Trim()));
        var normal = TodoMatch.Normalize(name);
        using var db = Db();
        using var tx = db.Database.BeginTransaction();
        if (db.ShoppingItems.FirstOrDefault(i => i.Ref == reference) is { } sent)
        {
            Update(sent, name, item.Quantity ?? "", item.Note ?? "", item.Store ?? "");
        }
        else if ((sent = hide?.From is { Count: > 0 } ? null : Same(db, normal)) is not null)
        {
            Update(sent, null, sent.Quantity.Length > 0 ? null : item.Quantity, sent.Note.Length > 0 ? null : item.Note, sent.Store.Length > 0 ? null : item.Store);
            sent.Ref ??= reference;
        }
        else
        {
            sent = db.ShoppingItems.Add(new StoredShoppingItem
            {
                Name = name, Key = normal, Quantity = item.Quantity?.Trim() ?? "", Note = item.Note?.Trim() ?? "", Store = item.Store?.Trim() ?? "",
                Added = item.Added, Source = ShoppingSource.Web, Status = ShoppingStatus.Open, Ref = reference, AddedBy = Viewer.Current,
            }).Entity;
        }
        db.SaveChanges();
        Hiding.Place(db, Picture.RecordKinds.Shopping, sent.Id, sent.Name, hide);
        tx.Commit();
        return sent.Id;
    }

    // ---- buy again ---------------------------------------------------------------------

    /// <summary>What's about due again, from the history of what was bought when (see <see cref="FindBuyAgain"/>).</summary>
    public List<BuyAgainIdea> BuyAgain(DateTimeOffset now)
    {
        var since = now.AddDays(-400);
        var history = Query(q => q.Where(i => i.Status == ShoppingStatus.Bought && i.DoneAt != null && i.DoneAt >= since).OrderBy(i => i.DoneAt));
        var dismissed = Read(db => db.ShoppingDismissals.AsNoTracking().ToDictionary(d => d.Key, d => d.Until), []);
        return FindBuyAgain(history, OpenItems().Select(i => i.Key).ToHashSet(), dismissed, now);
    }

    /// <summary>
    /// Things bought at least three times (on different days) whose usual gap, the median, is 2 to 120 days, and it's been
    /// at least about that long (85%) since the last time; not on the list now, not dismissed. Most overdue first.
    /// </summary>
    public static List<BuyAgainIdea> FindBuyAgain(IReadOnlyList<ShoppingItem> bought, IReadOnlySet<string> open,
        IReadOnlyDictionary<string, DateTimeOffset> dismissed, DateTimeOffset now)
    {
        var ideas = new List<(BuyAgainIdea Idea, double Overdue)>();
        foreach (var group in bought.Where(b => b.DoneAt is not null).GroupBy(b => b.Key))
        {
            if (open.Contains(group.Key) || dismissed.TryGetValue(group.Key, out var until) && until > now)
            {
                continue;
            }
            var days = group.Select(b => b.DoneAt!.Value.ToOffset(now.Offset).Date).Distinct().Order().ToList();
            if (days.Count < 3)
            {
                continue;
            }
            var gaps = days.Zip(days.Skip(1), (a, b) => (b - a).TotalDays).Order().ToList();
            var median = gaps.Count % 2 == 1 ? gaps[gaps.Count / 2] : (gaps[gaps.Count / 2 - 1] + gaps[gaps.Count / 2]) / 2;
            if (median is < 2 or > 120)
            {
                continue;
            }
            var since = (now.Date - days[^1]).TotalDays;
            if (since < Math.Round(median * 0.85))
            {
                continue;
            }
            var last = group.OrderBy(b => b.DoneAt).Last();
            ideas.Add((new BuyAgainIdea(group.Key, last.Name, last.Quantity, last.Store, (int)Math.Round(median), (int)since, days.Count), since / median));
        }
        return [.. ideas.OrderByDescending(i => i.Overdue).Select(i => i.Idea).Take(10)];
    }

    // ---- Home Assistant's list ------------------------------------------------------------

    /// <summary>
    /// Moves what's on Home Assistant's shopping list (<see cref="DeltaOptions.ShoppingInbox"/>) onto Delta's, then takes it off
    /// HA's, so things added with HA's app, by voice, or by someone else sharing it still land here. Returns how many moved.
    /// </summary>
    public async Task<int> MoveInFromHomeAssistantAsync(HomeAssistant ha, CancellationToken ct)
    {
        var entity = options.ShoppingInbox;
        if (string.IsNullOrWhiteSpace(entity))
        {
            return 0;
        }
        var response = await ha.CallServiceAsync("todo", "get_items", new JsonObject { ["entity_id"] = entity, ["status"] = "needs_action" },
            returnResponse: true, ct);
        var moved = 0;
        foreach (var item in response?[entity]?["items"]?.AsArray() ?? [])
        {
            if ((string?)item?["summary"] is not { Length: > 0 } text)
            {
                continue;
            }
            var uid = (string?)item?["uid"];
            Add(text, null, (string?)item?["description"] is { Length: > 0 } d ? d : null, null, ShoppingSource.HomeAssistant,
                reference: uid is { Length: > 0 } ? $"ha:{entity}:{uid}" : null);
            await ha.CallServiceAsync("todo", "remove_item", new JsonObject { ["entity_id"] = entity, ["item"] = uid ?? text }, ct: ct);
            moved++;
        }
        if (moved > 0)
        {
            log.LogInformation("Moved {Count} item(s) from Home Assistant's shopping list onto Delta's.", moved);
        }
        return moved;
    }

    // ---- helpers ------------------------------------------------------------------------------

    /// <summary>
    /// The open item by that name everyone sees, which another by it is added to. One that's hidden from anyone at home stays
    /// apart: they'd be told it's there, or not see what was added.
    /// </summary>
    private static StoredShoppingItem? Same(EngineDb db, string key, long but = 0)
    {
        var hidden = Hiding.Marks(db, Picture.RecordKinds.Shopping).Keys.ToList();
        return db.ShoppingItems.Where(i => i.Status == ShoppingStatus.Open && i.Key == key && i.Id != but && !hidden.Contains(i.Id)).OrderBy(i => i.Id).FirstOrDefault();
    }

    /// <summary>Changes what's given (null leaves it; "" clears quantity, note or store).</summary>
    private static void Update(StoredShoppingItem item, string? name, string? quantity, string? note, string? store)
    {
        if (name is not null && Cap(name.Trim()) is { Length: > 0 } n)
        {
            (item.Name, item.Key) = (n, TodoMatch.Normalize(n));
        }
        item.Quantity = quantity?.Trim() ?? item.Quantity;
        item.Note = note?.Trim() ?? item.Note;
        item.Store = store?.Trim() ?? item.Store;
    }

    private static string Cap(string s) => s.Length > 0 ? char.ToUpperInvariant(s[0]) + s[1..] : s;

    private List<ShoppingItem> Query(Func<IQueryable<StoredShoppingItem>, IQueryable<StoredShoppingItem>> which) =>
        Read(db =>
        {
            var (hidden, marks) = (HiddenSet.Of(options).Shopping, Hiding.Marks(db, Picture.RecordKinds.Shopping));
            return which(db.ShoppingItems.AsNoTracking().Where(i => !hidden.Contains(i.Id))).AsEnumerable().Select(i => i.ToItem() with { Hidden = marks.GetValueOrDefault(i.Id) }).ToList();
        }, []);
}
