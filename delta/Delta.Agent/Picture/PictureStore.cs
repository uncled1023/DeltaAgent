using System.Text.Json.Nodes;
using Delta.Agent.Compartments;
using Delta.Agent.Data;
using Microsoft.EntityFrameworkCore;

namespace Delta.Agent.Picture;

/// <summary>What a workspace's feed has sent so far, and when Delta last heard from it.</summary>
public sealed record FeedState(string Feed, long LastSeq, DateTimeOffset? Heard);

/// <summary>
/// How a workspace's batch went: why it was refused, the last number Delta has, whether to send everything again, and how
/// many of its records Delta couldn't take (the rest were).
/// </summary>
public sealed record ReceiveResult(string? Error, long Have, bool Resend, int Skipped = 0);

/// <summary>
/// How one batch went: taken (false when it was taken before), whether it isn't what Delta took under its number (the
/// workspace's answer was lost and it sent something else: everything again), and how many records Delta couldn't take.
/// </summary>
public sealed record ApplyResult(bool Taken, bool Differs, int Skipped);

/// <summary>Records of a workspace's Delta couldn't take: how many, why (never which, or what was in them), and since when.</summary>
public sealed record SkippedRecords(string Feed, int Count, IReadOnlyList<string> Why, DateTimeOffset Since);

/// <summary>
/// The shared picture on Delta (docs/orchestrator.md): every workspace's records under global ids, kept as each workspace
/// last sent them. It's a copy that can be rebuilt from the workspaces at any time. Content is kept only if Delta's model
/// may see it (the gate) and it's labeled as its owner's; a Sealed workspace's ids and structure must say nothing of what's
/// in them (<see cref="SealedShape"/>). A record that doesn't pass is skipped and remembered (why, never what), and the rest
/// of its batch is taken, so one record a workspace can't send right doesn't stop everything else it knows.
/// </summary>
public sealed class PictureStore
{
    private readonly DeltaOptions _options;
    private readonly ModelGate _gate;
    private readonly ILogger<PictureStore> _log;
    private readonly byte[] _refKey;

    public PictureStore(DeltaOptions options, ModelGate gate, ILogger<PictureStore> log)
    {
        _options = options;
        _gate = gate;
        _log = log;
        _refKey = RefKey();
    }

    private PictureDb Db() => PictureDb.Open(_options);

    /// <summary>A batch Delta won't take at all (it isn't a batch). One record that doesn't pass is skipped instead.</summary>
    public sealed class RefusedException(string message) : InvalidOperationException(message);

    /// <summary>
    /// Takes one numbered batch from a feed. <paramref name="owners"/> are the workspaces this feed may speak for (a workspace
    /// only for itself). A batch already taken (same or lower number) is ignored, so sending again is safe. The first batch of
    /// everything sent again (<paramref name="reset"/>) replaces what the feed sent before, and its number starts the count
    /// again (the workspace may have started over).
    /// </summary>
    /// <returns>False when the batch was already taken.</returns>
    public bool Apply(string feed, IReadOnlySet<string> owners, long seq, IReadOnlyList<PictureRecord> records, DateTimeOffset now,
        bool reset = false) => Take(feed, owners, seq, records, now, reset).Taken;

    /// <summary>
    /// <see cref="Apply"/>, saying how it went. A record that isn't the feed's own, has content Delta may not see or that
    /// isn't labeled as its owner's, a card that isn't its own, or (from a Sealed workspace) an id or structure that could
    /// carry text, is skipped and remembered; the rest is taken. The same number again with other records in it is not the
    /// batch Delta took (the workspace didn't hear Delta's answer, and sent what it has now under the same number): it
    /// isn't taken, and <see cref="ApplyResult.Differs"/> says to send everything again, so nothing is lost between them.
    /// </summary>
    /// <param name="unreadable">Records that couldn't even be read (a kind Delta doesn't know yet): remembered as skipped.</param>
    public ApplyResult Take(string feed, IReadOnlySet<string> owners, long seq, IReadOnlyList<PictureRecord> records, DateTimeOffset now,
        bool reset = false, IReadOnlyList<(string Id, string Kind, string Why)>? unreadable = null)
    {
        var batchHash = BatchHash(seq, records, reset, unreadable);
        var taking = new List<PictureRecord>(records.Count);
        var skipped = new List<(string Id, string Kind, string Why)>(unreadable ?? []);
        foreach (var r in records)
        {
            if (Problem(r, owners) is { } why)
            {
                skipped.Add((r.Id.ToString(), r.Kind, why));
            }
            else
            {
                taking.Add(r);
            }
        }
        using var db = Db();
        using var tx = db.Database.BeginTransaction();
        var state = db.Feeds.Find(feed);
        var (last, lastHash) = state is null ? (0L, null) : (state.LastSeq, state.BatchHash);
        if (reset)
        {
            db.Records.Where(r => r.Feed == feed).ExecuteDelete();
            db.SkippedRecords.Where(r => r.Feed == feed).ExecuteDelete();
        }
        else if (seq <= last)
        {
            // The same number with something else in it: not the batch Delta took, so nothing sent since can be trusted.
            var differs = seq == last && lastHash is not null && lastHash != batchHash;
            Touch(db, feed, last, now, lastHash);
            db.SaveChanges();
            tx.Commit();
            if (differs)
            {
                _log.LogInformation("Picture: {Feed} sent #{Seq} again with something else in it: asked for everything again.", feed, seq);
            }
            return new ApplyResult(false, differs, 0);
        }
        var ids = taking.Select(r => r.Id.ToString()).Distinct().ToList();
        var held = db.Records.Where(r => ids.Contains(r.Id)).ToDictionary(r => r.Id, StringComparer.Ordinal);
        foreach (var r in taking)
        {
            var id = r.Id.ToString();
            var had = held.GetValueOrDefault(id);
            if (r.Deleted)
            {
                // Only the feed that sent a record can take it away.
                if (had is not null && had.Feed == feed)
                {
                    db.Records.Remove(had);
                    held.Remove(id);
                }
            }
            else if (had is null)
            {
                held[id] = db.Records.Add(new StoredRecord
                {
                    Id = id, Owner = r.Owner, Kind = r.Kind, Hash = r.Hash, Structure = r.Structure, Content = r.Content,
                    ContentLabel = r.ContentLabel, Card = r.Card, Feed = feed, Seq = seq, Updated = now,
                }).Entity;
            }
            else if (had.Feed == feed)  // the first feed to send an id keeps it (one mailbox read in two places while it moves)
            {
                (had.Hash, had.Structure, had.Content, had.ContentLabel, had.Card, had.Seq, had.Updated) =
                    (r.Hash, r.Structure, r.Content, r.ContentLabel, r.Card, seq, now);
            }
        }
        // Taken now (or taken away): no longer ones Delta couldn't take.
        var taken = ids.Select(Ref).ToList();
        db.SkippedRecords.Where(k => k.Feed == feed && taken.Contains(k.Ref)).ExecuteDelete();
        Skip(db, feed, skipped, now);
        Touch(db, feed, seq, now, batchHash, exact: reset);
        db.SaveChanges();
        tx.Commit();
        if (skipped.Count > 0)
        {
            // Why, never which: the point of skipping may be that the id or a value carries text.
            _log.LogWarning("Picture: skipped {Count} of {Feed}'s records in #{Seq}: {Why}", skipped.Count, feed, seq,
                string.Join("; ", skipped.Select(s => s.Why).Distinct()));
        }
        _log.LogDebug("Picture: {Feed} #{Seq}{Reset}, {Count} records.", feed, seq, reset ? " (everything again)" : "", taking.Count);
        return new ApplyResult(true, false, skipped.Count);
    }

    /// <summary>Why a record can't be taken from a feed that speaks for <paramref name="owners"/>; null when it can. Never names it.</summary>
    private string? Problem(PictureRecord r, IReadOnlySet<string> owners)
    {
        if (!owners.Contains(r.Owner))
        {
            return "a record that isn't its own";
        }
        if (r.Deleted)
        {
            // Taking one away says nothing but its id; from a Sealed workspace that's opaque (or it was never taken).
            return Sealed(r.Owner) && !SealedShape.SafeId(r.Id) ? $"{SealedShape.A(r.Kind)} whose id isn't opaque" : null;
        }
        if (r.Content is not null)
        {
            // Content is its owner's, as plain as it lets it out, and only what Delta's model may see.
            if (r.ContentLabel.IsNone || r.ContentLabel.Compartments.Any(c => c != r.Owner))
            {
                return $"{SealedShape.A(r.Kind)} whose content isn't labeled as its own";
            }
            if (!_gate.Model.Allows(r.ContentLabel))
            {
                return $"{SealedShape.A(r.Kind)} with content Delta may not see";
            }
        }
        if (!SealedCards.Allowed(r))
        {
            return $"{SealedShape.A(r.Kind)} with a card that isn't its own sealed one";
        }
        return Sealed(r.Owner) ? SealedShape.Problem(r) : null;
    }

    /// <summary>Whether a workspace is Sealed to Delta's model (its records must say nothing of what's in them).</summary>
    private bool Sealed(string owner) => !_gate.Model.Allows(Label.Of(owner));

    /// <summary>
    /// A paired workspace's batch as it comes over the wire (seq, records, reset when it's the first of everything sent
    /// again): it speaks only for itself. Batches missing before this one (Delta lost them, or never had them) aren't
    /// papered over: it's not taken, and the workspace is asked for everything again. A record Delta can't read (a kind a
    /// newer workspace sends) is skipped like one that doesn't pass, and the rest is taken.
    /// </summary>
    public ReceiveResult Receive(string workspace, JsonObject body, DateTimeOffset now)
    {
        var have = Feed(workspace).LastSeq;
        if ((long?)body["seq"] is not { } seq || body["records"] is not JsonArray list)
        {
            return new ReceiveResult("Send seq and records.", have, false);
        }
        var records = new List<PictureRecord>(list.Count);
        var unreadable = new List<(string Id, string Kind, string Why)>();
        foreach (var node in list)
        {
            if (PictureWire.FromJson(node) is { } record)
            {
                records.Add(record);
                continue;
            }
            var id = (node as JsonObject)?["id"] is JsonValue v && v.TryGetValue<string>(out var text) ? text : "";
            var kind = id.Split(':') is [_, var k, _] && SealedShape.Word(k) ? k : "";
            unreadable.Add((id, kind, kind.Length > 0 ? $"{SealedShape.A(kind)}, a kind this Delta doesn't know" : "a record with no valid id"));
        }
        var reset = (bool?)body["reset"] == true;
        if (!reset && seq > have + 1)
        {
            _log.LogInformation("Picture: {Workspace} sent #{Seq} but Delta has up to #{Have}: asked for everything again.", workspace, seq, have);
            return new ReceiveResult(null, have, true);
        }
        var result = Take(workspace, new HashSet<string>(StringComparer.Ordinal) { workspace }, seq, records, now, reset, unreadable);
        var after = Feed(workspace).LastSeq;
        return new ReceiveResult(null, after, result.Differs || result.Taken && WantsAgain(workspace), result.Skipped);
    }

    /// <summary>
    /// Whether Delta wants everything from a workspace again: it has less than the workspace says it sent (<paramref name="sent"/>:
    /// it lost some), or it skipped records it could take now (a kind it didn't know then, or the workspace was switched
    /// between Open and Sealed since).
    /// </summary>
    public bool WantsAgain(string feed, long? sent = null)
    {
        if (sent is { } seq && seq > Feed(feed).LastSeq)
        {
            return true;
        }
        var open = !Sealed(feed);
        using var db = Db();
        // A kind it didn't know then that it knows now, or a workspace switched between Open and Sealed since.
        return db.SkippedRecords.Where(k => k.Feed == feed).Select(k => new { k.Kind, k.KnownKind, k.Open }).Distinct().AsEnumerable()
            .Any(k => !k.KnownKind && RecordKinds.All.Contains(k.Kind) || k.Open != open);
    }

    /// <summary>Records of each workspace Delta couldn't take (for the settings check): how many, and why.</summary>
    public IReadOnlyList<SkippedRecords> Skipped()
    {
        using var db = Db();
        return [.. db.SkippedRecords.AsNoTracking().AsEnumerable()
            .GroupBy(k => k.Feed, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => new SkippedRecords(g.Key, g.Count(), [.. g.OrderBy(k => k.At).Select(k => k.Why).Distinct()], g.Min(k => k.At)))];
    }

    /// <summary>Remembers records Delta couldn't take: why, and by a keyed hash of the id, never the id.</summary>
    private void Skip(PictureDb db, string feed, List<(string Id, string Kind, string Why)> skipped, DateTimeOffset now)
    {
        if (skipped.Count == 0)
        {
            return;
        }
        var refs = skipped.Select(s => Ref(s.Id)).Distinct().ToList();
        var had = db.SkippedRecords.Where(k => k.Feed == feed && refs.Contains(k.Ref)).ToDictionary(k => k.Ref, StringComparer.Ordinal);
        var open = !Sealed(feed);
        foreach (var (id, kind, why) in skipped)
        {
            var key = Ref(id);
            if (!had.TryGetValue(key, out var row))
            {
                row = had[key] = db.SkippedRecords.Add(new SkippedRecord { Feed = feed, Ref = key, At = now }).Entity;
            }
            // A kind it doesn't know yet is marked, so it's asked for again once it does.
            (row.Kind, row.KnownKind, row.Why, row.Open) = (kind, RecordKinds.All.Contains(kind), why, open);
        }
    }

    /// <summary>
    /// What a skipped record is remembered by: a keyed hash of its id, so the same record taken later clears it, and Delta
    /// keeps no id that may carry text.
    /// </summary>
    private string Ref(string id) =>
        Convert.ToHexString(System.Security.Cryptography.HMACSHA256.HashData(_refKey, System.Text.Encoding.UTF8.GetBytes(id)), 0, 16);

    /// <summary>The picture's key for <see cref="Ref"/>, made the first time.</summary>
    private byte[] RefKey()
    {
        using var db = Db();
        if (db.PictureKeys.Find(PictureKey.Only) is { } existing)
        {
            return existing.RefKey;
        }
        var key = new PictureKey { RefKey = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32) };
        db.PictureKeys.Add(key);
        db.SaveChanges();
        return key.RefKey;
    }

    /// <summary>What a batch was, so the same number with something else in it is told apart from the same batch again.</summary>
    private static string BatchHash(long seq, IReadOnlyList<PictureRecord> records, bool reset,
        IReadOnlyList<(string Id, string Kind, string Why)>? unreadable)
    {
        var text = new System.Text.StringBuilder($"{seq}\n{reset}\n");
        foreach (var r in records)
        {
            text.Append(r.Hash).Append('\n');
        }
        foreach (var u in unreadable ?? [])
        {
            text.Append(u.Id).Append('\n');
        }
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text.ToString())), 0, 16);
    }

    /// <summary>Forgets everything a workspace sent (it was removed, or is about to send everything again).</summary>
    public void Forget(string owner)
    {
        using var db = Db();
        db.Records.Where(r => r.Owner == owner).ExecuteDelete();
    }

    public FeedState Feed(string feed)
    {
        using var db = Db();
        return db.Feeds.Find(feed) is { } f ? new FeedState(feed, f.LastSeq, f.Heard) : new FeedState(feed, 0, null);
    }

    public PictureRecord? Get(ItemId id)
    {
        var key = id.ToString();
        return Query(r => r.Id == key).FirstOrDefault();
    }

    /// <summary>Every record of a kind, from every workspace (or one).</summary>
    public IReadOnlyList<PictureRecord> Records(string kind, string? owner = null) =>
        owner is null ? Query(r => r.Kind == kind) : Query(r => r.Kind == kind && r.Owner == owner);

    /// <summary>
    /// The label of what other feeds sent: each owner's released structure, and the label of any content. Content Delta may
    /// no longer see (a workspace's setting was tightened) is dropped first, so nothing built from here is refused later.
    /// </summary>
    public Label LabelOfOthers(string ownFeed)
    {
        var label = Label.None;
        using var db = Db();
        foreach (var o in db.Records.Where(r => r.Feed != ownFeed).Select(r => new { r.Owner, r.ContentLabel }).Distinct().ToList())
        {
            var content = o.ContentLabel;
            if (!_gate.Model.Allows(content))
            {
                db.Records.Where(r => r.ContentLabel == content && r.Feed != ownFeed)
                    .ExecuteUpdate(s => s.SetProperty(r => r.Content, (JsonObject?)null).SetProperty(r => r.ContentLabel, Label.None));
                _log.LogInformation("Picture: dropped content Delta may no longer see ({Label}).", content);
                content = Label.None;
            }
            label = label | Label.Released(o.Owner, Label.Structure) | content;
        }
        return label;
    }

    /// <summary>The sealed cards of a kind's records (global id → ref), for the device to open.</summary>
    public Dictionary<string, string> Cards(string kind) => Records(kind).Where(r => r.Card is not null)
        .ToDictionary(r => r.Id.ToString(), r => r.Card!, StringComparer.Ordinal);

    /// <summary>Records of a kind that other feeds sent (what the workspaces hand Delta, not what Delta's own engine has).</summary>
    public IReadOnlyList<PictureRecord> RecordsFromOthers(string kind, string ownFeed) =>
        Query(r => r.Kind == kind && r.Feed != ownFeed);

    private List<PictureRecord> Query(System.Linq.Expressions.Expression<Func<StoredRecord, bool>> where)
    {
        using var db = Db();
        return [.. db.Records.AsNoTracking().Where(where).OrderBy(r => r.Id).AsEnumerable().Select(r => r.ToRecord()).OfType<PictureRecord>()];
    }

    /// <param name="hash">What the last batch taken was (<see cref="BatchHash"/>), kept with its number.</param>
    private static void Touch(PictureDb db, string feed, long seq, DateTimeOffset now, string? hash, bool exact = false)
    {
        if (db.Feeds.Find(feed) is not { } state)
        {
            db.Feeds.Add(new StoredFeed { Feed = feed, LastSeq = seq, Heard = now, BatchHash = hash });
            return;
        }
        if (exact || seq >= state.LastSeq)
        {
            state.BatchHash = hash;
        }
        state.LastSeq = exact ? seq : Math.Max(state.LastSeq, seq);
        state.Heard = now;
    }
}
