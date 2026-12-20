using Delta.Agent.Compartments;
using Delta.Agent.Data;
using Delta.Workspaces.Spoke;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Delta.Agent;

/// <summary>
/// One of this workspace's loops judged against one of yours across the line (<see cref="LoopLinks"/>): the same task or not,
/// under the rule of <see cref="Version"/>.
/// </summary>
[PrimaryKey(nameof(LoopId), nameof(Gid))]
[EntityTypeConfiguration(typeof(LoopLinkConfiguration))]
public sealed class LoopLink
{
    public long LoopId { get; set; }

    /// <summary>Your loop's global id.</summary>
    public required string Gid { get; set; }

    public bool Same { get; set; }

    public DateTimeOffset Decided { get; set; }

    /// <summary>The <see cref="LoopMerge.RuleVersion"/> it was judged under.</summary>
    public int Version { get; set; }
}

internal sealed class LoopLinkConfiguration : IEntityTypeConfiguration<LoopLink>
{
    public void Configure(EntityTypeBuilder<LoopLink> link) =>
        link.HasOne<StoredLoop>().WithMany().HasForeignKey(l => l.LoopId).OnDelete(DeleteBehavior.Cascade);
}

/// <summary>
/// In a Sealed workspace: one task in two places, across the line (docs/orchestrator.md, "Loop groups"). Delta can't read a
/// Sealed workspace's loops, so the workspace checks its own open loops against your open loops it may receive (the "loops"
/// part of what comes in): by meaning, then LoopMerge's model check, here, on its machine. A match is a link, kept here; it
/// goes to Delta as "related to your loop 88" only when the workspace's settings let links cross
/// (<see cref="Delta.Workspaces.WorkspaceSettings.LinksCross"/>), and Delta then groups them. An Open workspace does nothing
/// here: Delta groups its loops itself.
/// </summary>
public sealed class LoopLinks : BackgroundService
{
    private readonly Loops _loops;
    private readonly DeltaOptions _options;
    private readonly ILogger<LoopLinks> _log;
    private readonly ReceivedContext? _received;
    private readonly Dictionary<(string, string), float[]> _vectors = [];

    /// <summary>The texts' vectors for similarity (MemoryIndex, or a test's).</summary>
    public Func<IReadOnlyList<string>, CancellationToken, Task<List<float[]>>> Embed { get; set; }

    /// <summary>Which pairs are the same task, by index (LoopMerge's model check, or a test's).</summary>
    public Func<IReadOnlyList<(Loop A, Loop B)>, Label, CancellationToken, Task<HashSet<int>>> Judge { get; set; }

    public LoopLinks(Loops loops, DeltaOptions options, ILogger<LoopLinks> log, MemoryIndex? index = null, LoopMerge? merge = null,
        ReceivedContext? received = null)
    {
        _loops = loops;
        _options = options;
        _log = log;
        _received = received;
        Embed = (texts, ct) => index?.EmbedForSimilarityAsync(texts, ct) ?? throw new InvalidOperationException("No embeddings here.");
        Judge = async (pairs, label, ct) => merge is null ? [] : [.. (await merge.JudgeAsync(pairs, label, ct)).Keys];
    }

    /// <summary>Compares its open loops with yours not judged yet; returns how many links were found.</summary>
    public async Task<int> PassAsync(CancellationToken ct)
    {
        if (_received is null || _options.PictureOut == "full" || _received.Loops.Count == 0 || !_options.Engine)
        {
            return 0;
        }
        var mine = _loops.List(includeClosed: false, days: 3650);
        var yours = _received.Loops;
        var judged = Judged();
        var pairs = (from m in mine from y in yours
                     where y.Direction == m.Direction && !judged.Contains((m.Id, y.Gid))
                     select (Mine: m, Yours: y)).ToList();
        if (pairs.Count == 0)
        {
            return 0;
        }
        var items = mine.Select(m => ($"own:{m.Id}", $"{m.What} ({m.Person})"))
            .Concat(yours.Select(y => (y.Gid, $"{y.What} ({y.Person})"))).DistinctBy(i => i.Item1).ToList();
        var vectors = await VectorsAsync(items, ct);
        var candidates = pairs.Where(p => MemoryIndex.Similarity(vectors[$"own:{p.Mine.Id}"], vectors[p.Yours.Gid]) >= _options.LoopMergeScore).ToList();

        // Its own loops and what came in from Delta: the prompt claims both.
        var label = Owners.For(_options).All | Label.Of(Delta.Workspaces.WorkspaceSettings.InLabel("loops"));
        var found = 0;
        foreach (var batch in candidates.Chunk(15))
        {
            var same = await Judge([.. batch.Select(p => (p.Mine, AsLoop(p.Yours)))], label, ct);
            for (var i = 0; i < batch.Length; i++)
            {
                Remember(batch[i].Mine.Id, batch[i].Yours.Gid, same.Contains(i));
                if (same.Contains(i))
                {
                    found++;
                    _log.LogInformation("Loop {Id} is one task with {Gid} in another workspace.", batch[i].Mine.Id, batch[i].Yours.Gid);
                }
            }
        }
        foreach (var p in pairs.Except(candidates))
        {
            Remember(p.Mine.Id, p.Yours.Gid, false);
        }
        return found;
    }

    private static Loop AsLoop(ReceivedLoop l) =>
        new(0, l.Direction, LoopSource.Unknown, "", l.Person, l.What, null, DateTimeOffset.Now,
            LoopStatus.Open, null, "");

    private async Task<Dictionary<string, float[]>> VectorsAsync(List<(string Key, string Text)> items, CancellationToken ct)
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
        return items.ToDictionary(i => i.Key, i => _vectors[i]);
    }

    private HashSet<(long, string)> Judged()
    {
        using var db = EngineDb.Open(_options);
        return db.LoopLinks.Where(l => l.Version == LoopMerge.RuleVersion).Select(l => new { l.LoopId, l.Gid }).AsEnumerable()
            .Select(l => (l.LoopId, l.Gid)).ToHashSet();
    }

    private void Remember(long loopId, string gid, bool same)
    {
        using var db = EngineDb.Open(_options);
        if (db.LoopLinks.Find(loopId, gid) is not { } link)
        {
            db.LoopLinks.Add(link = new LoopLink { LoopId = loopId, Gid = gid });
        }
        (link.Same, link.Decided, link.Version) = (same, DateTimeOffset.Now, LoopMerge.RuleVersion);
        db.SaveChanges();
    }

    /// <summary>Each loop's links to yours (global ids).</summary>
    public static Dictionary<long, List<string>> Links(EngineDb db) =>
        db.LoopLinks.Where(l => l.Same).OrderBy(l => l.Gid).Select(l => new { l.LoopId, l.Gid }).AsEnumerable()
            .GroupBy(l => l.LoopId).ToDictionary(g => g.Key, g => g.Select(l => l.Gid).ToList());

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
                _log.LogWarning("Linking loops to yours failed: {Message}", ex.Message);
            }
            await Task.Delay(TimeSpan.FromMinutes(5), ct);
        }
    }
}
