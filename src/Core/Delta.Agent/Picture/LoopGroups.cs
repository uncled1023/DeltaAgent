using System.Text.Json.Nodes;
using Delta.Agent.Compartments;
using Delta.Agent.Data;
using Microsoft.EntityFrameworkCore;

namespace Delta.Agent.Picture;

/// <summary>
/// Loop groups across workspaces (docs/orchestrator.md, "Loop groups"): one task found in two workspaces ("Send the budget to
/// Hazel" from a HGC email, and from a note in Personal) is one group. Each workspace keeps its own loop, so a group isn't a
/// merge: the lists show it once, with every place it came from (<see cref="LoopsView"/>), and closing one closes the rest
/// (<see cref="CrossRules.Twins"/>).
/// <list type="number">
/// <item>Open loops from different workspaces, going the same way, are compared by meaning, as <see cref="LoopMerge"/> does
/// within one; the close ones are candidates. Loops of two workspaces whose mail Delta reads itself are left to LoopMerge,
/// which merges them for real.</item>
/// <item>The quarantined model judges each pair by LoopMerge's rule, with the pair's labels (Open workspaces' content only:
/// a Sealed one's loops have none here, and it links its own, as structure, when its settings let links cross).</item>
/// <item>Every pair judged is remembered, the user's separations for good; the model's again when the rule changes.</item>
/// </list>
/// </summary>
public sealed class LoopGroups : Job
{
    private readonly PictureStore _picture;
    private readonly Owners _owners;
    private readonly DeltaOptions _options;
    private readonly ILogger<LoopGroups> _log;
    private readonly ShareStore? _shares;
    private readonly Dictionary<(string, string), float[]> _vectors = [];

    /// <summary>The texts' vectors for similarity (MemoryIndex, or a test's).</summary>
    public Func<IReadOnlyList<string>, CancellationToken, Task<List<float[]>>> Embed { get; set; }

    /// <summary>Which pairs are the same task, by index (LoopMerge's model check, or a test's).</summary>
    public Func<IReadOnlyList<(Loop A, Loop B)>, Label, CancellationToken, Task<HashSet<int>>> Judge { get; set; }

    public LoopGroups(PictureStore picture, Owners owners, DeltaOptions options, ILogger<LoopGroups> log, MemoryIndex? index = null, LoopMerge? merge = null, ShareStore? shares = null)
    {
        _shares = shares;
        _picture = picture;
        _owners = owners;
        _options = options;
        _log = log;
        Embed = (texts, ct) => index?.EmbedForSimilarityAsync(texts, ct) ?? throw new InvalidOperationException("No embeddings here.");
        Judge = async (pairs, label, ct) => merge is null ? [] : [.. (await merge.JudgeAsync(pairs, label, ct)).Keys];
    }

    /// <summary>Compares the open loops not judged yet; returns how many pairs were found to be one task.</summary>
    public async Task<int> PassAsync(CancellationToken ct)
    {
        TakeLinks();
        var held = _owners.Held;
        var copies = _shares?.Copies() ?? [];  // the user's own stands for both
        var open = _picture.Records(RecordKinds.Loop)
            .Where(r => !r.Deleted && !copies.ContainsKey(r.Id.ToString()) && r.Content is not null && r.IsOpen())
            .Select(r => (Gid: r.Id.ToString(), r.Owner, LoopsView.Shape(r).Loop))
            .ToList();
        var judged = Judged();
        var pairs = new List<(int I, int J)>();
        for (var i = 0; i < open.Count; i++)
        {
            for (var j = i + 1; j < open.Count; j++)
            {
                var (a, b) = (open[i], open[j]);
                if (a.Owner != b.Owner && a.Loop.Direction == b.Loop.Direction && !(held.Contains(a.Owner) && held.Contains(b.Owner))
                    && !judged.Contains(Key(a.Gid, b.Gid)))
                {
                    pairs.Add((i, j));
                }
            }
        }
        if (pairs.Count == 0)
        {
            return 0;
        }

        // 1. Close in meaning.
        var vectors = await VectorsAsync([.. open.Select(o => (o.Gid, Text(o.Loop)))], ct);
        var candidates = pairs.Where(p => MemoryIndex.Similarity(vectors[open[p.I].Gid], vectors[open[p.J].Gid]) >= _options.LoopMergeScore).ToList();

        // 2. The model says which are the same task.
        var found = 0;
        foreach (var batch in candidates.Chunk(15))
        {
            var label = batch.Aggregate(Label.None, (l, p) => l | Label.Of(open[p.I].Owner) | Label.Of(open[p.J].Owner));
            var same = await Judge([.. batch.Select(p => (open[p.I].Loop, open[p.J].Loop))], label, ct);
            for (var k = 0; k < batch.Length; k++)
            {
                var (a, b) = (open[batch[k].I], open[batch[k].J]);
                Remember(a.Gid, b.Gid, same.Contains(k), JudgedBy.Model);
                if (same.Contains(k))
                {
                    found++;
                    _log.LogInformation("One task in two workspaces: {A} \"{AWhat}\" and {B} \"{BWhat}\".", a.Gid, a.Loop.What, b.Gid, b.Loop.What);
                }
            }
        }
        // Pairs that weren't close enough to ask about are remembered too (until the rule changes), so they aren't compared again.
        foreach (var p in pairs.Except(candidates))
        {
            Remember(open[p.I].Gid, open[p.J].Gid, false, JudgedBy.Model);
        }
        return found;
    }

    /// <summary>
    /// A Sealed workspace's own links (<see cref="LoopLinks"/>, "related to your loop 88", where its settings let them
    /// cross): each is a pair it decided. One it no longer links isn't a group any more; the user's separations stand.
    /// </summary>
    public void TakeLinks()
    {
        var now = new HashSet<(string, string)>();
        var owners = new Dictionary<(string, string), string>();
        foreach (var r in _picture.Records(RecordKinds.Loop).Where(r => !r.Deleted && r.Structure["related"] is JsonArray))
        {
            foreach (var gid in r.Structure["related"]!.AsArray().Select(n => (string?)n).OfType<string>().Where(g => ItemId.TryParse(g, out _)))
            {
                var key = Key(r.Id.ToString(), gid);
                now.Add(key);
                owners[key] = r.Owner;
            }
        }
        List<LoopPair> before;
        using (var db = PictureDb.Open(_options))
        {
            before = db.LoopPairs.AsNoTracking().Where(p => p.Same && p.By == JudgedBy.Workspace).ToList();
        }
        foreach (var p in before.Where(p => !now.Contains((p.A, p.B))))
        {
            Remember(p.A, p.B, false, JudgedBy.Workspace, p.Workspace);
        }
        foreach (var key in now.Where(k => !before.Any(p => (p.A, p.B) == k)))
        {
            Remember(key.Item1, key.Item2, true, JudgedBy.Workspace, owners[key]);
        }
    }

    private static string Text(Loop l) => $"{l.What} ({l.Person})";

    private async Task<Dictionary<string, float[]>> VectorsAsync(List<(string Gid, string Text)> items, CancellationToken ct)
    {
        var missing = items.Where(i => !_vectors.ContainsKey(i)).ToList();
        foreach (var batch in missing.Chunk(32))
        {
            var vectors = await Embed([.. batch.Select(b => b.Text)], ct);
            for (var i = 0; i < batch.Length; i++)
            {
                _vectors[batch[i]] = vectors[i];
            }
        }
        return items.ToDictionary(i => i.Gid, i => _vectors[i]);
    }

    private static (string, string) Key(string a, string b) => string.CompareOrdinal(a, b) < 0 ? (a, b) : (b, a);

    /// <summary>The pairs judged under the current rule, and every one the user or a workspace decided.</summary>
    private HashSet<(string, string)> Judged()
    {
        using var db = PictureDb.Open(_options);
        return db.LoopPairs.Where(p => p.By != JudgedBy.Model || p.Version == LoopMerge.RuleVersion).Select(p => new { p.A, p.B })
            .AsEnumerable().Select(p => (p.A, p.B)).ToHashSet();
    }

    /// <summary>Records a judgement; the user's separation isn't overruled by the model or a workspace.</summary>
    /// <param name="workspace">The workspace that linked them (<see cref="JudgedBy.Workspace"/>).</param>
    public void Remember(string a, string b, bool same, JudgedBy by, string? workspace = null)
    {
        var (x, y) = Key(a, b);
        using var db = PictureDb.Open(_options);
        if (db.LoopPairs.Find(x, y) is not { } pair)
        {
            pair = db.LoopPairs.Add(new LoopPair { A = x, B = y }).Entity;
        }
        else if (pair.By == JudgedBy.User && by != JudgedBy.User)
        {
            return;
        }
        (pair.Same, pair.Decided, pair.Version, pair.By, pair.Workspace) =
            (same, DateTimeOffset.Now, LoopMerge.RuleVersion, by, by == JudgedBy.Workspace ? workspace : null);
        db.SaveChanges();
    }

    /// <summary>The pairs that are one task.</summary>
    public List<(string A, string B)> Pairs()
    {
        using var db = PictureDb.Open(_options);
        return [.. db.LoopPairs.Where(p => p.Same).Select(p => new { p.A, p.B }).AsEnumerable().Select(p => (p.A, p.B))];
    }

    /// <summary>Each grouped loop's group: the smallest global id in it (by ordinal).</summary>
    public Dictionary<string, string> Groups()
    {
        var parent = new Dictionary<string, string>(StringComparer.Ordinal);
        string Find(string x)
        {
            while (parent.TryGetValue(x, out var p) && p != x)
            {
                x = p;
            }
            return x;
        }
        foreach (var (a, b) in Pairs())
        {
            parent.TryAdd(a, a);
            parent.TryAdd(b, b);
            var (ra, rb) = (Find(a), Find(b));
            if (ra != rb)
            {
                if (string.CompareOrdinal(ra, rb) < 0)
                {
                    parent[rb] = ra;
                }
                else
                {
                    parent[ra] = rb;
                }
            }
        }
        return parent.Keys.ToDictionary(k => k, Find, StringComparer.Ordinal);
    }

    /// <summary>
    /// The user took <paramref name="gid"/> out of its group: a different task after all. It's never grouped with those
    /// again. False if it wasn't in a group.
    /// </summary>
    public bool Separate(string gid)
    {
        var others = Pairs().Where(p => p.A == gid || p.B == gid).Select(p => p.A == gid ? p.B : p.A).ToList();
        foreach (var other in others)
        {
            Remember(gid, other, false, JudgedBy.User);
        }
        return others.Count > 0;
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        await Task.Delay(TimeSpan.FromMinutes(1), ct);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await PassAsync(ct);
            }
            catch (BackgroundPausedException)
            {
                await Quarantine.UntilResumeAsync(ct);
                continue;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log.LogWarning("Grouping loops across workspaces failed: {Message}", ex.Message);
            }
            await Task.Delay(TimeSpan.FromMinutes(5), ct);
        }
    }
}
