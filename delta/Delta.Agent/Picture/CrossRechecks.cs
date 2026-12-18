using System.Globalization;
using System.Text.Json.Nodes;
using Delta.Agent.Compartments;
using Delta.Agent.Data;

namespace Delta.Agent.Picture;

/// <summary>
/// Re-checks across workspaces (docs/orchestrator.md, "Learning"): when the user marks a loop "not for me" in one workspace
/// (or agrees with Delta closing one), the open loops most like it in every other Open workspace are checked again, each
/// by the workspace that holds it (its source is there): Delta sends <c>recheck</c> with the user's judgement, and the
/// workspace's review asks its model with that judgement in front of it, closing what isn't the user's for the user to
/// review. Delta compares by meaning, on Open workspaces' content only: a Sealed workspace re-checks its own.
/// Workspaces whose mail Delta reads itself re-check each other already (LoopReview).
/// </summary>
public sealed class CrossRechecks : BackgroundService
{
    /// <summary>Corrections made this recently are acted on (older ones were before this ran, or acted on already).</summary>
    public static readonly TimeSpan Recent = TimeSpan.FromDays(2);

    private readonly PictureStore _picture;
    private readonly Owners _owners;
    private readonly IItemCommands _commands;
    private readonly DeltaOptions _options;
    private readonly ILogger<CrossRechecks> _log;
    private readonly Dictionary<(string, string), float[]> _vectors = [];

    /// <summary>The texts' vectors for similarity (MemoryIndex, or a test's).</summary>
    public Func<IReadOnlyList<string>, CancellationToken, Task<List<float[]>>> Embed { get; set; }

    /// <summary>
    /// Whether a workspace's own model may be given another workspace's loops (its signed settings' In: "loops"). A re-check
    /// carries the corrected loop's words (what it was about, who, why it wasn't the user's), so a workspace that doesn't take
    /// loops in gets none, Open or not. Delta's own engine's items are its own.
    /// </summary>
    public Func<string, bool> TakesLoops { get; set; }

    public CrossRechecks(PictureStore picture, Owners owners, IItemCommands commands, DeltaOptions options, ILogger<CrossRechecks> log,
        MemoryIndex? index = null, Delta.Workspaces.WorkspaceHub? hub = null)
    {
        _picture = picture;
        _owners = owners;
        _commands = commands;
        _options = options;
        _log = log;
        TakesLoops = workspace => hub is null || hub.SettingsOf(workspace).CloudReceives("loops");
        Embed = (texts, ct) => index?.EmbedForSimilarityAsync(texts, ct) ?? throw new InvalidOperationException("No embeddings here.");
    }

    /// <summary>Acts on the corrections not acted on yet; returns the re-checks sent.</summary>
    public async Task<List<ItemCommand>> PassAsync(CancellationToken ct)
    {
        var sent = new List<ItemCommand>();
        var since = DateTimeOffset.Now - Recent;
        var loops = _picture.Records(RecordKinds.Loop).Where(r => !r.Deleted && r.Content is not null).ToList();
        var done = Done();
        var corrections = loops.Where(r => r.Status() == LoopStatus.NotMine && !done.Contains(r.Id.ToString())
                && (r.ClosedBy() == LoopCloser.User || r.ClosedBy() == LoopCloser.Delta && (bool?)r.Structure["reviewed"] == true)
                && DateTimeOffset.TryParse((string?)r.Structure["resolved"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var at) && at >= since)
            .ToList();
        if (corrections.Count == 0)
        {
            return sent;
        }
        var held = _owners.Held;
        var open = loops.Where(r => r.IsOpen()).ToList();
        var user = _options.You.Name;
        var described = corrections.Concat(open).ToDictionary(r => r.Id.ToString(), r => Corrections.Describe(LoopsView.Shape(r).Loop, user));
        var vectors = await VectorsAsync([.. described.Select(d => (d.Key, $"{d.Value.Evidence} → {d.Value.Item}"))], ct);
        foreach (var c in corrections)
        {
            var gid = c.Id.ToString();
            var (evidence, item) = described[gid];
            var nearest = open.Where(o => o.Owner != c.Owner && !(held.Contains(o.Owner) && held.Contains(c.Owner))
                    && (held.Contains(o.Owner) || TakesLoops(o.Owner)))
                .Select(o => (Record: o, Score: MemoryIndex.Similarity(vectors[gid], vectors[o.Id.ToString()])))
                .Where(o => o.Score >= _options.ReviewMinScore)
                .OrderByDescending(o => o.Score).Take(_options.ReviewNearest);
            foreach (var (o, score) in nearest)
            {
                var command = new ItemCommand($"recheck:{o.Id}:{gid}", o.Id.ToString(), "recheck", new JsonObject
                {
                    ["reason"] = (EnumText.Parse<LoopReason>((string?)c.Structure["closeReason"]) ?? LoopReason.Other).Name(),
                    ["source"] = (EnumText.Parse<LoopSource>((string?)c.Structure["source"]) ?? LoopSource.Unknown).Name(),
                    ["direction"] = (EnumText.Parse<LoopDirection>((string?)c.Structure["direction"]) ?? Loops.Mine).Name(),
                    ["person"] = (string?)c.Content?["person"] ?? "",
                    ["evidence"] = evidence,
                    ["item"] = item,
                    ["via"] = c.Owner,
                }, DateTimeOffset.UtcNow.ToString("o"));
                if (_commands.Has(command.Id))
                {
                    continue;  // sent before: nothing new to say
                }
                var (result, _) = _commands.Send(command);
                if (result.Ok)
                {
                    sent.Add(command);
                    _log.LogInformation("Asked {Owner} to re-check {Loop} after the user's correction of {Correction} (similarity {Score:F2}).",
                        o.Owner, o.Id, gid, score);
                }
            }
            MarkDone(gid);
        }
        return sent;
    }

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

    private HashSet<string> Done()
    {
        using var db = PictureDb.Open(_options);
        return db.CrossRechecks.Select(c => c.Gid).AsEnumerable().ToHashSet(StringComparer.Ordinal);
    }

    private void MarkDone(string gid)
    {
        using var db = PictureDb.Open(_options);
        if (db.CrossRechecks.Find(gid) is null)
        {
            db.CrossRechecks.Add(new CrossRecheck { Gid = gid, Done = DateTimeOffset.Now });
            db.SaveChanges();
        }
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
                _log.LogWarning("Re-checks across workspaces failed: {Message}", ex.Message);
            }
            await Task.Delay(TimeSpan.FromMinutes(3), ct);
        }
    }
}
