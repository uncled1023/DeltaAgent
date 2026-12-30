using System.Text.Json;
using System.Text.Json.Nodes;
using Delta.Agent.Compartments;

namespace Delta.Agent.Picture;

/// <summary>
/// The loops page from every workspace (docs/orchestrator.md, "The picture"): Delta's own engine's loops, and the other
/// workspaces' from the picture, each with its global id (<c>gid</c>, what the actions take) and its workspace. A Sealed
/// workspace's read "Something in Work" with their dates. One with a command still on its way is <c>pending</c>.
/// <c>id</c> is set only on Delta's own (the actions that read its source, like the quote, need it).
/// </summary>
public sealed class LoopsView(Loops loops, SourceLinks links, Owners owners, PictureStore picture, IPendingCommands commands, MatchTokens? tokens = null,
    LoopGroups? groups = null, DeltaOptions? options = null, SharingView? sharing = null, ShareStore? shares = null) : IOtherLoops
{
    /// <summary>Whose Delta this is, as a shared workspace names people.</summary>
    private readonly string _me = options?.Person ?? "";

    List<Loop> IOtherLoops.Loops(LoopDirection? direction, bool includeClosed) => [.. Others(direction, includeClosed).Select(o => o.Loop)];

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public List<JsonObject> List(LoopDirection? direction, bool includeClosed)
    {
        var pending = commands.Pending();
        var merged = loops.Origins();
        var grouped = groups?.Groups() ?? [];
        var rows = new List<JsonObject>();
        // One task in two workspaces (a loop group) is one row, Delta's own first: the others are among its origins.
        var first = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        void Add(JsonObject row)
        {
            if (grouped.TryGetValue((string?)row["original"] ?? (string)row["gid"]!, out var group))
            {
                if (first.TryGetValue(group, out var into) && (string?)into["status"] == (string?)row["status"])
                {
                    Fold(into, row);
                    return;
                }
                first.TryAdd(group, row);
            }
            rows.Add(row);
        }
        foreach (var l in loops.List(direction, includeClosed))
        {
            Add(OwnRow(l, merged, pending));
        }
        var cards = picture.Cards(RecordKinds.Loop);
        var people = sharing?.Doers();
        var copies = shares?.Copies() ?? [];
        var byMe = shares?.All().Where(s => s.Done && s.Into == options?.House).Select(s => s.To).ToHashSet() ?? [];
        foreach (var (l, gid, isSealed) in Others(direction, includeClosed, fold: false, everyones: true))
        {
            var hidden = picture.Get(gid)?.Structure["hidden"] as JsonObject;
            var row = OtherRow(l, gid, isSealed, pending, people, hidden);
            row["byMe"] = byMe.Contains(gid.ToString());  // the user shared it, and may take it back
            if (copies.GetValueOrDefault(gid.ToString()) is { } original && ItemId.TryParse(original, out var from))
            {
                // Their own to-do, which the house has a copy of: where it came from is asked of, and opened in, the user's own.
                row["original"] = original;
                row["link"] = SourceLinks.InWorkspace(links.For(l), from.Owner);
                row["pending"] = (bool)row["pending"]! || pending.Contains(original);
            }
            row["card"] = cards.GetValueOrDefault(gid.ToString());  // a Sealed workspace's: what it says, opened on the device
            Add(row);
        }
        return rows;
    }

    /// <summary>Another workspace's loop in the same group joins <paramref name="into"/>'s origins (with what it came from).</summary>
    private static void Fold(JsonObject into, JsonObject row)
    {
        if (into["origins"] is not JsonArray origins || origins.Count == 0)
        {
            into["origins"] = origins = [Origin(into)];
        }
        foreach (var o in row["origins"] is JsonArray more && more.Count > 0 ? [.. more.Select(m => m!.DeepClone().AsObject())] : new List<JsonObject> { Origin(row) })
        {
            origins.Add(o);
        }
    }

    private static JsonObject Origin(JsonObject row) => new()
    {
        ["id"] = row["id"]?.DeepClone(), ["gid"] = (string?)row["gid"], ["workspace"] = (string?)row["workspace"],
        ["source"] = (string?)row["source"], ["account"] = (string?)row["account"], ["person"] = (string?)row["person"],
        ["what"] = (string?)row["what"], ["since"] = row["since"]?.DeepClone(), ["context"] = (string?)row["context"],
        ["quote"] = (string?)row["quote"], ["link"] = (string?)row["link"],
    };

    /// <summary>
    /// Loops Delta closed as not the user's that the user hasn't looked at yet, every workspace's, newest first, as
    /// <c>/api/loops/closed-by-delta</c> gives them (each row also has <c>reason</c> and <c>note</c>). Confirming or reopening
    /// one is a status (notMine + confirm, open + reopened), which goes to the workspace that holds it.
    /// </summary>
    public List<JsonObject> DeltaClosures(int days = 60)
    {
        var since = DateTimeOffset.Now.AddDays(-days);
        var pending = commands.Pending();
        var merged = loops.Origins();
        var rows = loops.DeltaClosures(days).Select(c =>
        {
            var row = OwnRow(c.Loop, merged, pending);
            row["reason"] = c.Reason.Name();
            row["note"] = c.Note;
            return (At: c.Loop.ResolvedAt ?? c.Loop.Since, Row: row);
        }).ToList();
        foreach (var r in picture.RecordsFromOthers(RecordKinds.Loop, owners.Self))
        {
            var s = r.Structure;
            if (EnumText.Parse<LoopStatus>((string?)s["status"]) != LoopStatus.NotMine || EnumText.Parse<LoopCloser>((string?)s["closedBy"]) != LoopCloser.Delta
                || (bool?)s["reviewed"] != false
                || !DateTimeOffset.TryParse((string?)s["resolved"] ?? (string?)s["since"], out var at) || at < since)
            {
                continue;
            }
            var (loop, gid, isSealed) = Shape(r);
            var row = OtherRow(loop, gid, isSealed, pending);
            row["reason"] = (EnumText.Parse<LoopReason>((string?)s["closeReason"]) ?? LoopReason.Other).Name();
            row["note"] = (string?)r.Content?["closeNote"];
            rows.Add((at, row));
        }
        return [.. rows.OrderByDescending(x => x.At).Select(x => x.Row)];
    }

    private JsonObject OwnRow(Loop l, IReadOnlyDictionary<long, List<Loop>> merged, HashSet<string> pending)
    {
        object Origin(Loop o) => new { o.Id, gid = Gid(o).ToString(), workspace = Gid(o).Owner, o.Source, o.Account, o.Person, o.What, o.Since, o.Context, o.Quote, link = links.For(o) };
        var row = JsonSerializer.SerializeToNode(new
        {
            l.Id, l.Direction, l.Source, l.Account, l.Person, l.What, l.Due, l.Deadline, l.Since, l.Status, l.ResolvedAt, l.Context,
            l.Quote, l.SnoozedUntil,
            link = links.For(l),
            origins = (merged.TryGetValue(l.Id, out var more) ? more : []).Prepend(l).Select(Origin),
        }, Json)!.AsObject();
        var gid = Gid(l);
        row["gid"] = gid.ToString();
        row["workspace"] = gid.Owner;
        row["pending"] = pending.Contains(gid.ToString());
        return row;
    }

    /// <summary>
    /// Another workspace's loop: no id (its global id; the workspace's own pages take <c>?in=</c> and its local id), and where
    /// it came from (its email, its note: <c>delta://notes/</c>, opened in that workspace) unless it's Sealed.
    /// </summary>
    private JsonObject OtherRow(Loop l, ItemId gid, bool isSealed, HashSet<string> pending,
        IReadOnlyDictionary<string, IReadOnlyList<HousePerson>>? people = null, JsonObject? hidden = null) => new()
    {
        ["id"] = null,
        ["gid"] = gid.ToString(),
        ["workspace"] = gid.Owner,
        ["sealed"] = isSealed,
        ["pending"] = pending.Contains(gid.ToString()),
        ["direction"] = l.Direction.Name(),
        ["source"] = l.Source.Name(),
        ["account"] = l.Account,
        ["person"] = l.Person,
        ["what"] = l.What,
        ["due"] = l.Due.Iso(),
        ["deadline"] = l.Deadline.Iso(),
        ["since"] = l.Since,
        ["status"] = l.Status.Name(),
        ["resolvedAt"] = l.ResolvedAt,
        ["context"] = l.Context,
        ["quote"] = l.Quote,
        ["snoozedUntil"] = l.SnoozedUntil?.ToString(),
        ["link"] = isSealed ? null : SourceLinks.InWorkspace(links.For(l), gid.Owner),
        ["origins"] = new JsonArray(),
        // Where several people share it: who does it, whether that's still the user, and how it's said.
        ["doing"] = l.Doing.Name(),
        ["doer"] = l.Doer,
        ["forMe"] = l.IsFor(_me),
        ["myPartDone"] = l.Did.Contains(_me),
        ["doingText"] = people?.GetValueOrDefault(gid.Owner) is { } doers ? Doing.Text(l, [.. doers.Where(d => !IsHiddenFrom(hidden, d.Id))], _me) : null,
        ["hidden"] = hidden?.DeepClone(),  // from whom, when it isn't everyone's there (Hiding.Mark)
    };

    private static bool IsHiddenFrom(JsonObject? hidden, string person) => hidden is not null
        && ((hidden["from"] as JsonArray)?.Any(p => (string?)p == person) ?? person != (string?)hidden["by"]);

    /// <summary>A loop of Delta's own engine's, by its global id.</summary>
    public ItemId Gid(Loop l) => ItemId.Of(owners.OfSource(l.Source, l.Account), RecordKinds.Loop, l.Id);

    /// <summary>
    /// The other workspaces' loops, as loops (Id 0: act on them by their global id), by the same rules as Delta's own list.
    /// A Sealed workspace's say "Something in Work".
    /// </summary>
    /// <remarks>
    /// One in a loop group with one of Delta's own, or with one listed before it, isn't listed again unless
    /// <paramref name="fold"/> is false (the loops page folds it into the first's origins). What's someone else's to do in a
    /// shared workspace, or was done by them, isn't here unless <paramref name="everyones"/> (the loops page, which says whose
    /// it is): whatever reminds the user, or learns from them, reads this.
    /// </remarks>
    public List<(Loop Loop, ItemId Gid, bool Sealed)> Others(LoopDirection? direction, bool includeClosed = false, bool fold = true, bool everyones = false)
    {
        var grouped = fold ? groups?.Groups() ?? [] : [];
        var records = picture.RecordsFromOthers(RecordKinds.Loop, owners.Self).Where(r => !r.Deleted).ToDictionary(r => r.Id.ToString(), StringComparer.Ordinal);
        // One the user shared as a copy is one to-do: the house's, with what only the user knows of it.
        var originals = (shares?.Copies() ?? []).Where(c => records.ContainsKey(c.Key) && records.ContainsKey(c.Value)).ToDictionary(c => c.Key, c => records[c.Value], StringComparer.Ordinal);
        var hidden = originals.Values.Select(r => r.Id.ToString()).ToHashSet(StringComparer.Ordinal);
        var groupsSeen = new HashSet<string>(StringComparer.Ordinal);
        var list = new List<(Loop, ItemId, bool)>();
        // A snooze is a day or a day and time: a day is back at its start.
        var now = WallTime.Of(DateTime.Now);
        // The same email in two workspaces (sent to two of the user's addresses) made a loop in each: shown once, Delta's own
        // first. Closing one closes its twin (CrossRules.Twins).
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var l in loops.List(direction, includeClosed))
        {
            if (l.Source is LoopSource.Email or LoopSource.EmailSent)
            {
                seen.UnionWith(Keys(tokens?.MessageId(l.SourceRef), l.SourceRef));
            }
            if (grouped.TryGetValue(Gid(l).ToString(), out var group))
            {
                groupsSeen.Add(group);
            }
        }
        foreach (var r in records.Values.Where(r => !hidden.Contains(r.Id.ToString())).OrderBy(r => r.Id.ToString(), StringComparer.Ordinal))
        {
            var s = r.Structure;
            var status = EnumText.Parse<LoopStatus>((string?)s["status"]) ?? LoopStatus.Open;
            var snoozed = WallTime.Parse((string?)s["snoozed"]);
            if ((string?)s["mergedInto"] is not null
                || direction is not null && EnumText.Parse<LoopDirection>((string?)s["direction"]) != direction
                || !includeClosed && (status != LoopStatus.Open || snoozed is { } until && until.CompareTo(now) > 0))
            {
                continue;
            }
            var shaped = Shape(r);
            var original = originals.GetValueOrDefault(r.Id.ToString());
            if (original is not null)
            {
                var own = Shape(original).Loop;
                shaped.Loop = shaped.Loop with
                {
                    Source = own.Source, Account = own.Account, Person = own.Person, Context = own.Context, SourceRef = own.SourceRef, ThreadId = own.ThreadId, Quote = own.Quote,
                };
            }
            if (!everyones && !shaped.Loop.IsFor(_me))
            {
                continue;
            }
            var from = original ?? r;
            var keys = Keys((string?)from.Structure["message"], (string?)from.Content?["sourceRef"]).ToList();
            if (keys.Any(seen.Contains))
            {
                continue;
            }
            if (grouped.TryGetValue(from.Id.ToString(), out var inGroup) && !groupsSeen.Add(inGroup))
            {
                continue;
            }
            seen.UnionWith(keys);
            list.Add(shaped);
        }
        return list;
    }

    /// <summary>What names the email a loop came from: its message token, and its message id where it's plain.</summary>
    public static IEnumerable<string> Keys(string? token, string? messageId)
    {
        if (token is { Length: > 0 })
        {
            yield return "t:" + token;
        }
        if (messageId?.Trim().Trim('<', '>').ToLowerInvariant() is { Length: > 3 } id && id.Contains('@'))
        {
            yield return "m:" + id;
        }
    }

    /// <summary>The Sealed workspaces' loops' cards (global id → sealed ref), for the rows a device shows.</summary>
    public Dictionary<string, string> Cards() => picture.Cards(RecordKinds.Loop);

    /// <summary>Another workspace's loop record as a loop (Id 0); a Sealed one's says "Something in Work".</summary>
    public static (Loop Loop, ItemId Gid, bool Sealed) Shape(PictureRecord r)
    {
        var s = r.Structure;
        var c = r.Content;
        var since = DateTimeOffset.TryParse((string?)s["since"], out var at) ? at : DateTimeOffset.MinValue;
        DateTimeOffset? resolved = DateTimeOffset.TryParse((string?)s["resolved"], out var done) ? done : null;
        var loop = new Loop(0, EnumText.Parse<LoopDirection>((string?)s["direction"]) ?? Loops.Mine,
            EnumText.Parse<LoopSource>((string?)s["source"]) ?? LoopSource.Unknown, (string?)c?["account"] ?? r.Owner,
            (string?)c?["person"] ?? "", (string?)c?["what"] ?? $"Something in {Picture.Others.Name(r.Owner)}", Days.Parse((string?)s["due"]), since,
            EnumText.Parse<LoopStatus>((string?)s["status"]) ?? LoopStatus.Open, resolved, (string?)c?["context"] ?? "", SourceRef: (string?)c?["sourceRef"],
            ThreadId: (string?)c?["thread"], Quote: (string?)c?["quote"], SnoozedUntil: WallTime.Parse((string?)s["snoozed"]),
            Deadline: Days.Parse((string?)s["deadline"]))
        {
            Doing = EnumText.Parse<LoopDoing>((string?)c?["doing"]) ?? LoopDoing.Either, Doer = (string?)c?["doer"],
            Did = [.. (c?["did"] as JsonArray ?? []).Select(d => (string?)d ?? "")],
        };
        return (loop, r.Id, c is null);
    }
}
