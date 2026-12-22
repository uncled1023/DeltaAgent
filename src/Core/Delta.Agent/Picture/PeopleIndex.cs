using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Delta.Agent.Data;
using Microsoft.EntityFrameworkCore;

namespace Delta.Agent.Picture;

/// <summary>Someone the workspaces have learned something about (<see cref="PeopleIndex.Learned"/>), added up across them.</summary>
public sealed record LearnedPerson(IndexedPerson Of, string Person, int Facts, int Pending, int Now, DateTimeOffset? Last, IReadOnlyList<string> Workspaces);

/// <summary>One person across every workspace: the person records the index joined, under one person id.</summary>
public sealed record IndexedPerson(string Id, IReadOnlyList<PictureRecord> Records)
{
    /// <summary>Their name: from a contact card before a name read in messages, Delta's own first.</summary>
    public string? Name => Named.Select(r => (string?)r.Content!["name"]).FirstOrDefault();

    /// <summary>The records that carry a name (Open workspaces', and Delta's own), contact cards first.</summary>
    public IEnumerable<PictureRecord> Named => Records
        .Where(r => r.Content is { } c && (string?)c["name"] is { Length: > 0 })
        .OrderBy(r => (string?)r.Structure["source"] == "contacts" ? 0 : 1).ThenBy(r => r.Owner, StringComparer.Ordinal);

    public bool Me => Records.Any(r => (bool?)r.Structure["me"] == true);

    public IReadOnlyList<string> Workspaces => [.. Records.Select(r => r.Owner).Distinct().Order(StringComparer.Ordinal)];

    public IReadOnlyList<string> Names => Values("name", single: true);

    public IReadOnlyList<string> Nicknames => Values("nicknames");

    public IReadOnlyList<string> Emails => Values("emails");

    public IReadOnlyList<string> Phones => Values("phones");

    public string? Birthday => Named.Select(r => (string?)r.Content!["birthday"]).FirstOrDefault(b => b is { Length: > 0 });

    /// <summary>Whether <paramref name="name"/> is one of theirs: a name or nickname any workspace knows them by.</summary>
    public bool Called(string name) =>
        Names.Concat(Nicknames).Any(n => n.Equals(name.Trim(), StringComparison.OrdinalIgnoreCase));

    private List<string> Values(string field, bool single = false) => [.. Named
        .SelectMany(r => single ? [(string?)r.Content![field]] : (r.Content![field] as JsonArray ?? []).Select(n => (string?)n))
        .OfType<string>().Where(v => v.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)];
}

/// <summary>Two people who may be one: the same name in two workspaces, with nothing else to join them. The user decides.</summary>
public sealed record PersonMatch(string A, string B, string NameA, string NameB, string WorkspaceA, string WorkspaceB);

/// <summary>
/// The people index (docs/orchestrator.md, "Identity: one person across every workspace"): every workspace's person records,
/// joined into people. Two records are one person when they share a match token (the same address or number, as their
/// workspace saw it), or a plain address or number (from workspaces whose content Delta sees), or both are the user's own
/// card, or the user said so. A name alone never joins anyone: two records with the same name and nothing else in common are
/// offered as a <see cref="PersonMatch"/> to confirm on the Notebook.
///
/// <para>Each person keeps a person id across changes: a group takes the oldest id any of its records had, so a person
/// joined to another keeps one of their ids, and a record that comes back gets its old one.</para>
///
/// <para>Tokens join across workspaces only when they share the match key (stage B4: made on the phone and sealed to every
/// workspace). Until then, Open workspaces join by their plain addresses and numbers, and Sealed ones by the user's say.</para>
/// </summary>
public sealed class PeopleIndex : IPeopleElsewhere
{
    private readonly PictureStore _picture;
    private readonly DeltaOptions _options;
    private readonly string _self;
    private readonly Lock _gate = new();

    public PeopleIndex(PictureStore picture, DeltaOptions options)
    {
        _picture = picture;
        _self = Compartments.Owners.For(options).Self;
        _options = options;
    }

    /// <summary>Everyone, each with their person id; the user first, then by name.</summary>
    public IReadOnlyList<IndexedPerson> Everyone()
    {
        lock (_gate)
        {
            return Build().People;
        }
    }

    /// <summary>The person a record belongs to.</summary>
    /// <summary>
    /// The notes other workspaces made about people and wait for the user's OK on, newest first: each with its person's
    /// record (the gid a keep-note or drop-note command goes to) and its workspace.
    /// </summary>
    public List<JsonObject> PendingNotes()
    {
        var list = new List<(DateTimeOffset At, JsonObject Note)>();
        foreach (var p in Everyone().Where(p => !p.Me))
        {
            foreach (var r in p.Records.Where(r => r.Owner != _self && r.Content?["pending"] is JsonArray))
            {
                foreach (var n in ((JsonArray)r.Content!["pending"]!).OfType<JsonObject>())
                {
                    var at = DateTimeOffset.TryParse((string?)n["created"], out var created) ? created : DateTimeOffset.MinValue;
                    list.Add((at, new JsonObject
                    {
                        ["id"] = (long?)n["id"], ["person"] = (string?)r.Content["name"] ?? p.Name, ["kind"] = (string?)n["kind"], ["topic"] = (string?)n["topic"],
                        ["text"] = (string?)n["text"], ["why"] = (string?)n["why"], ["created"] = (string?)n["created"],
                        ["gid"] = r.Id.ToString(), ["workspace"] = r.Owner,
                    }));
                }
            }
        }
        return [.. list.OrderByDescending(x => x.At).Select(x => x.Note)];
    }

    /// <summary>
    /// The people the workspaces have learned something about, in facts, what's going on, relations or how they communicate.
    /// Their workspaces: the ones waiting for an answer first, so that's where their page opens.
    /// </summary>
    public List<LearnedPerson> Learned()
    {
        static int Count(PictureRecord r, string field) => (int?)r.Structure[field] ?? 0;
        static int Waiting(PictureRecord r) => Count(r, "pending") + RelationsWaiting(r);
        return [.. Everyone()
            .Where(p => !p.Me && p.Name is not null
                && p.Records.Any(r => Count(r, "facts") + Count(r, "now") + Count(r, "relations") + Count(r, "style") + Waiting(r) > 0))
            .Select(p => new LearnedPerson(p, p.Name!, p.Records.Sum(r => Count(r, "facts")), p.Records.Sum(Waiting), p.Records.Sum(r => Count(r, "now")),
                p.Records.Select(r => DateTimeOffset.TryParse((string?)r.Structure["last"], out var at) ? at : (DateTimeOffset?)null).Max(),
                [.. p.Records.GroupBy(r => r.Owner).OrderBy(g => g.Sum(Waiting) > 0 ? 0 : 1).ThenBy(g => g.Key, StringComparer.Ordinal).Select(g => g.Key)]))];
    }

    /// <summary>Relations a workspace waits for an answer on: counted where its pages can give one (an Open one's).</summary>
    public static int RelationsWaiting(PictureRecord r) => (int?)r.Content?["relationsWaiting"] ?? 0;

    public IndexedPerson? Of(string gid) => Everyone().FirstOrDefault(p => p.Records.Any(r => r.Id.ToString() == gid));

    /// <summary>The person with this person id.</summary>
    public IndexedPerson? Get(string id) => Everyone().FirstOrDefault(p => p.Id == id);

    /// <summary>The person called <paramref name="name"/> (name or nickname, in any workspace); null when none or more than one.</summary>
    public IndexedPerson? Named(string name)
    {
        var found = Everyone().Where(p => p.Called(name)).Take(2).ToList();
        return found.Count == 1 ? found[0] : null;
    }

    /// <summary>
    /// The profile put together across workspaces: for the person called <paramref name="name"/>, each other workspace's
    /// side. Its kept facts and what's going on come from its person records' content (so only where that reaches Delta: a
    /// Sealed workspace's go to the devices); how much it knows and how often they write there are structure, matched by
    /// token within that workspace, so they come from every workspace.
    /// </summary>
    public IReadOnlyList<PersonElsewhere> Elsewhere(string name) => Named(name) is { } person ? Elsewhere(person, DateTimeOffset.Now) : [];

    public IReadOnlyList<PersonElsewhere> Elsewhere(IndexedPerson person, DateTimeOffset now)
    {
        var since = now.AddDays(-90);
        var list = new List<PersonElsewhere>();
        foreach (var owned in person.Records.Where(r => r.Owner != _self).GroupBy(r => r.Owner).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var tokens = owned.SelectMany(r => (r.Structure["tokens"] as JsonArray ?? []).Select(n => (string?)n)).OfType<string>().ToHashSet(StringComparer.Ordinal);
            var emails = tokens.Count == 0 ? [] : _picture.Records(RecordKinds.Message, owned.Key)
                .Where(m => (string?)m.Structure["from"] is { } from && tokens.Contains(from))
                .Select(m => DateTimeOffset.TryParse((string?)m.Structure["at"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var at) ? at : (DateTimeOffset?)null)
                .OfType<DateTimeOffset>().Where(at => at >= since).ToList();
            static IEnumerable<JsonObject> Items(PictureRecord r, string field) => (r.Content?[field] as JsonArray ?? []).OfType<JsonObject>();
            var known = owned.SelectMany(r => Items(r, "facts")).Select(f => (string?)f["text"]).OfType<string>().Distinct().ToList();
            var goingOn = owned.SelectMany(r => Items(r, "now")).Select(f => (string?)f["text"]).OfType<string>().Distinct().ToList();
            var facts = owned.Sum(r => (int?)r.Structure["facts"] ?? 0);
            var lately = owned.Sum(r => (int?)r.Structure["now"] ?? 0);
            if (facts + lately + emails.Count == 0 && owned.All(r => r.Content is null))
            {
                continue;  // a Sealed workspace that has them in its contacts and nothing more: nothing to say
            }
            list.Add(new PersonElsewhere(owned.Key, owned.All(r => r.Content is null), facts, lately, emails.Count,
                emails.Count > 0 ? emails.Max() : null, known, goingOn,
                owned.Where(r => r.Content is null).Select(r => r.Card).FirstOrDefault(c => c is not null)));
        }
        return list;
    }

    /// <summary>People who may be one (the same name in different workspaces, nothing else in common), not yet decided.</summary>
    public IReadOnlyList<PersonMatch> Suggestions()
    {
        lock (_gate)
        {
            var (people, _) = Build();
            var decided = Decisions();
            var list = new List<PersonMatch>();
            for (var i = 0; i < people.Count; i++)
            {
                for (var j = i + 1; j < people.Count; j++)
                {
                    var (p, q) = (people[i], people[j]);
                    if (p.Me || q.Me || p.Name is null || q.Name is null || !Alike(p, q)
                        || !p.Workspaces.Except(q.Workspaces).Any() && !q.Workspaces.Except(p.Workspaces).Any()
                        || p.Records.Any(a => q.Records.Any(b => decided.ContainsKey(Pair(a.Id.ToString(), b.Id.ToString())))))
                    {
                        continue;
                    }
                    var (a, b) = (p.Named.First(), q.Named.First());
                    list.Add(new PersonMatch(a.Id.ToString(), b.Id.ToString(), p.Name, q.Name, a.Owner, b.Owner));
                }
            }
            return list;
        }
    }

    /// <summary>The user's answer: the two records are one person (joined from now on) or two (never offered again).</summary>
    public bool Decide(string a, string b, bool same)
    {
        if (a == b || !ItemId.TryParse(a, out var x1) || x1.Kind != RecordKinds.Person || !ItemId.TryParse(b, out var y1) || y1.Kind != RecordKinds.Person)
        {
            return false;
        }
        var (x, y) = Pair(a, b);
        using var db = PictureDb.Open(_options);
        if (db.PersonDecisions.Find(x, y) is not { } match)
        {
            match = db.PersonDecisions.Add(new PersonDecision { A = x, B = y }).Entity;
        }
        (match.Same, match.At) = (same, DateTimeOffset.Now);
        db.SaveChanges();
        return true;
    }

    /// <summary>Two names that may be one person: the same, or the same first name with one's last initial the other's last name ("Hazel E.").</summary>
    public static bool Alike(string a, string b)
    {
        static string[] Words(string s) => s.Replace(".", " ").Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var (x, y) = (Words(a), Words(b));
        if (x.Length == 0 || y.Length == 0)
        {
            return false;
        }
        if (x.SequenceEqual(y, StringComparer.OrdinalIgnoreCase))
        {
            return true;
        }
        if (x.Length != 2 || y.Length != 2 || !x[0].Equals(y[0], StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        var (shorter, longer) = x[1].Length <= y[1].Length ? (x[1], y[1]) : (y[1], x[1]);
        return shorter.Length == 1 && longer.StartsWith(shorter, StringComparison.OrdinalIgnoreCase);
    }

    private static bool Alike(IndexedPerson p, IndexedPerson q) =>
        p.Names.Any(a => q.Names.Any(b => Alike(a, b))) || p.Names.Any(q.Called) || q.Names.Any(p.Called);

    private (List<IndexedPerson> People, Dictionary<string, string> Ids) Build()
    {
        var records = _picture.Records(RecordKinds.Person).Where(r => !r.Deleted).ToList();
        var index = records.Select((r, i) => (r.Id.ToString(), i)).ToDictionary(x => x.Item1, x => x.i);
        var parent = Enumerable.Range(0, records.Count).ToArray();
        int Find(int i) => parent[i] == i ? i : parent[i] = Find(parent[i]);
        void Join(int i, int j) => parent[Find(i)] = Find(j);

        var byKey = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < records.Count; i++)
        {
            foreach (var key in Keys(records[i]))
            {
                if (byKey.TryGetValue(key, out var other))
                {
                    Join(i, other);
                }
                else
                {
                    byKey[key] = i;
                }
            }
        }
        foreach (var ((a, b), same) in Decisions())
        {
            if (same && index.TryGetValue(a, out var i) && index.TryGetValue(b, out var j))
            {
                Join(i, j);
            }
        }

        var ids = StoredIds();
        var people = new List<IndexedPerson>();
        var fresh = new List<(string Gid, string Person)>();
        foreach (var group in Enumerable.Range(0, records.Count).GroupBy(Find))
        {
            var members = group.Select(i => records[i]).OrderBy(r => r.Id.ToString(), StringComparer.Ordinal).ToList();
            var had = members.Where(r => ids.ContainsKey(r.Id.ToString())).Select(r => ids[r.Id.ToString()]).ToList();
            var id = had.Count > 0 ? had.OrderBy(h => h.Since).ThenBy(h => h.Person, StringComparer.Ordinal).First().Person
                : "p" + Convert.ToHexString(RandomNumberGenerator.GetBytes(6)).ToLowerInvariant();
            fresh.AddRange(members.Where(r => ids.GetValueOrDefault(r.Id.ToString()).Person != id).Select(r => (r.Id.ToString(), id)));
            people.Add(new IndexedPerson(id, members));
        }
        Save(fresh, ids);
        people = [.. people.OrderBy(p => p.Me ? 0 : 1).ThenBy(p => p.Name ?? "￿", StringComparer.OrdinalIgnoreCase).ThenBy(p => p.Id, StringComparer.Ordinal)];
        return (people, ids.ToDictionary(x => x.Key, x => x.Value.Person));
    }

    /// <summary>What joins a record to others: its tokens (namespaced by nothing: equal tokens are equal values under one key), its plain addresses and numbers, being the user.</summary>
    private static IEnumerable<string> Keys(PictureRecord r)
    {
        foreach (var t in (r.Structure["tokens"] as JsonArray ?? []).Select(n => (string?)n).OfType<string>())
        {
            yield return "t:" + t;
        }
        if ((bool?)r.Structure["me"] == true)
        {
            yield return "me";
        }
        if (r.Content is not { } c)
        {
            yield break;
        }
        foreach (var e in (c["emails"] as JsonArray ?? []).Select(n => (string?)n).OfType<string>())
        {
            if (e.Trim().Trim('<', '>').ToLowerInvariant() is { Length: > 3 } a && a.Contains('@'))
            {
                yield return "m:" + a;
            }
        }
        foreach (var p in (c["phones"] as JsonArray ?? []).Select(n => (string?)n).OfType<string>())
        {
            var digits = new string([.. p.Where(char.IsDigit)]);
            if (digits.Length >= 7)
            {
                yield return "p:" + (digits.Length > 10 ? digits[^10..] : digits);
            }
        }
    }

    private static (string, string) Pair(string a, string b) => string.CompareOrdinal(a, b) <= 0 ? (a, b) : (b, a);

    private Dictionary<(string A, string B), bool> Decisions()
    {
        using var db = PictureDb.Open(_options);
        return db.PersonDecisions.AsNoTracking().AsEnumerable().ToDictionary(m => (m.A, m.B), m => m.Same);
    }

    private Dictionary<string, (string Person, DateTimeOffset Since)> StoredIds()
    {
        using var db = PictureDb.Open(_options);
        return db.PersonIds.AsNoTracking().AsEnumerable().ToDictionary(p => p.Gid, p => (p.Person, p.Since), StringComparer.Ordinal);
    }

    /// <summary>Records under a new person id. A record keeps the time its id was first given, so the oldest id wins a join.</summary>
    private void Save(List<(string Gid, string Person)> fresh, Dictionary<string, (string Person, DateTimeOffset Since)> ids)
    {
        if (fresh.Count == 0)
        {
            return;
        }
        var now = DateTimeOffset.UtcNow;
        var since = ids.Values.GroupBy(v => v.Person).ToDictionary(g => g.Key, g => g.Min(v => v.Since));
        using var db = PictureDb.Open(_options);
        var gids = fresh.Select(f => f.Gid).ToList();
        var had = db.PersonIds.Where(p => gids.Contains(p.Gid)).ToDictionary(p => p.Gid, StringComparer.Ordinal);
        foreach (var (gid, person) in fresh)
        {
            var at = since.TryGetValue(person, out var first) ? first : now;
            if (!had.TryGetValue(gid, out var row))
            {
                row = had[gid] = db.PersonIds.Add(new PersonIdentity { Gid = gid }).Entity;
            }
            (row.Person, row.Since) = (person, at);
            ids[gid] = (person, at);
        }
        db.SaveChanges();
    }

}
