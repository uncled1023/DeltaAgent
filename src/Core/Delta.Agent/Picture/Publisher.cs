using System.Security.Cryptography;
using System.Text;
using Delta.Agent.Compartments;
using Delta.Agent.Data;
using Microsoft.EntityFrameworkCore;

namespace Delta.Agent.Picture;

/// <summary>Turns one kind of a workspace's items into records (docs/orchestrator.md, "Records").</summary>
public interface IProjector
{
    string Kind { get; }

    /// <summary>What it's called in what was sent: its kind, unless two projectors give the same kind.</summary>
    string Name => Kind;

    /// <summary>Every current record of this kind; null when it can't be read now (the source is down), which is never taken as "all removed".</summary>
    Task<IReadOnlyList<PictureRecord>?> ProjectAsync(CancellationToken ct);

    /// <summary>As <see cref="ProjectAsync"/>, for one person's Delta ("": whoever runs the workspace): the same for everyone, unless it says otherwise.</summary>
    Task<IReadOnlyList<PictureRecord>?> ProjectForAsync(string person, CancellationToken ct) => ProjectAsync(ct);
}

/// <summary>Where a workspace's records go: the picture in the same process for now, the link to Delta later (stage F).</summary>
public interface IPictureSink
{
    /// <summary>
    /// Sends one numbered batch; <paramref name="reset"/> when it's the first of everything sent again (it replaces what was
    /// sent before).
    /// </summary>
    Task<SinkResult> SendAsync(string feed, long seq, IReadOnlyList<PictureRecord> records, bool reset, CancellationToken ct);
}

/// <summary>How a batch went: taken (or taken before), not now (try again next round), or Delta wants everything again.</summary>
[System.Text.Json.Serialization.JsonConverter(typeof(CamelCaseEnum<SinkResult>))]
public enum SinkResult
{
    Taken,
    NotNow,
    Resend,
}

/// <summary>The picture in this process: Delta's own engine feeding Delta, speaking for every compartment it reads itself.</summary>
public sealed class InProcessSink(PictureStore picture, Owners owners) : IPictureSink
{
    public Task<SinkResult> SendAsync(string feed, long seq, IReadOnlyList<PictureRecord> records, bool reset, CancellationToken ct)
    {
        var result = picture.Take(feed, owners.Held, seq, records, DateTimeOffset.Now, reset);
        return Task.FromResult(result.Differs ? SinkResult.Resend : SinkResult.Taken);
    }
}

/// <summary>
/// Match tokens (docs/orchestrator.md): HMAC(match key, an address, number or message id). Two equal tokens are the same
/// thing; Delta, without the key, can't tell what. Values are normalized first so the same address always gives the same token.
/// </summary>
public sealed class MatchTokens
{
    private byte[] _key;

    public MatchTokens(byte[] key) => _key = key.Length >= 32 ? key : throw new ArgumentException("The match key is 32 bytes or more.");

    /// <summary>
    /// The key, from the process's own data folder. A device makes the real one and sends it to every workspace (sealed) and
    /// to Delta's own engine while that's Personal (<see cref="Delta.Agent.MatchKeyShare"/>); until one has, the process
    /// makes a key of its own here, whose tokens match only its own. The orchestrator's side never reads it.
    /// </summary>
    public static MatchTokens From(DeltaOptions options)
    {
        var path = options.DataPath("match_key");
        if (!File.Exists(path))
        {
            File.WriteAllText(path, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        }
        return new MatchTokens(Convert.FromBase64String(File.ReadAllText(path).Trim()));
    }

    /// <summary>The key's id: what a workspace tells Delta, so a device can see who has an older key. Says nothing of the key.</summary>
    public static string IdOf(byte[] key) => Delta.Sealing.SealFormat.MatchKeyId(key);

    /// <summary>The id of the key in a data folder; null when it has none yet.</summary>
    public static string? IdIn(string dataDirectory)
    {
        var path = Path.Combine(dataDirectory, "match_key");
        try
        {
            return File.Exists(path) ? IdOf(Convert.FromBase64String(File.ReadAllText(path).Trim())) : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    public string Id => IdOf(_key);

    /// <summary>Keeps <paramref name="key"/> in <paramref name="dataDirectory"/> (a device sent it).</summary>
    public static void Save(string dataDirectory, byte[] key)
    {
        if (key.Length != 32)
        {
            throw new ArgumentException("The match key is 32 bytes.");
        }
        File.WriteAllText(Path.Combine(dataDirectory, "match_key"), Convert.ToBase64String(key));
    }

    /// <summary>Uses <paramref name="key"/> from now on (Delta's own engine, when a device sends it): every token changes.</summary>
    public void Replace(byte[] key) => _key = key.Length >= 32 ? key : throw new ArgumentException("The match key is 32 bytes or more.");

    public string? Address(string? address) =>
        address?.Trim().Trim('<', '>').ToLowerInvariant() is { Length: > 3 } a && a.Contains('@') ? Token("mail", a) : null;

    public string? Phone(string? number)
    {
        var digits = new string((number ?? "").Where(char.IsDigit).ToArray());
        return digits.Length >= 7 ? Token("tel", digits.Length > 10 ? digits[^10..] : digits) : null;
    }

    /// <summary>An event's title, normalized as the calendar compares them (so the same invite gives the same token).</summary>
    public string? Title(string? title) => MailNotices.Key(title ?? "") is { Length: > 0 } t ? Token("title", t) : null;

    public string? MessageId(string? id) =>
        id?.Trim().Trim('<', '>').ToLowerInvariant() is { Length: > 3 } m ? Token("msg", m) : null;

    private string Token(string kind, string value)
    {
        var mac = HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes($"{kind}:{value}"));
        return Convert.ToBase64String(mac, 0, 16).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }
}

/// <summary>
/// Sends a workspace's records to the picture (docs/orchestrator.md): every so often each projector gives its current
/// records, and only what changed since the last send goes, numbered, so Delta can tell what it already has. A kind whose
/// source can't be read this time is skipped, not taken as empty; the records of a projector that's no longer here (a
/// newer version dropped it) are taken away. A numbered batch is kept until Delta says it has it, and goes again exactly as
/// it was: a later change never goes out under a number Delta already took (its answer was lost), so nothing is marked sent
/// that Delta doesn't have. A Sealed workspace's records leave with opaque ids and structure only (<see cref="SealedShape"/>).
/// </summary>
public sealed class Publisher : Job
{
    public static readonly TimeSpan Every = TimeSpan.FromMinutes(1);
    private const int BatchSize = 400;

    private readonly IReadOnlyList<IProjector> _projectors;
    private readonly IPictureSink _sink;
    private readonly string _feed;
    private readonly DeltaOptions _options;
    private readonly ILogger<Publisher> _log;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Lazy<OpaqueIds> _ids;
    private int _resendAsked;

    private readonly Func<Delta.Workspaces.MemberAccess>? _access;
    private readonly string _folder;
    private readonly string _person;

    public Publisher(DeltaOptions options, Owners owners, IEnumerable<IProjector> projectors, IPictureSink sink, ILogger<Publisher> log)
        : this(options, owners, projectors, sink, log, null, "")
    {
    }

    /// <summary>
    /// To a member's Delta (docs/architecture/household.md): only the records they may see, and how far it got is kept in
    /// their own folder, so each member's Delta catches up by itself.
    /// </summary>
    /// <param name="access">What they may see now, read each round: a record they may no longer see is taken away.</param>
    /// <param name="folder">Their folder in the workspace's.</param>
    /// <param name="person">Who they are: what others hid from them doesn't go (<see cref="HiddenSet"/>). "": whoever runs the workspace.</param>
    public Publisher(DeltaOptions options, Owners owners, IEnumerable<IProjector> projectors, IPictureSink sink, ILogger<Publisher> log,
        Func<Delta.Workspaces.MemberAccess>? access, string folder, string person = "")
    {
        (_access, _folder, _person) = (access, folder, person);
        _projectors = [.. projectors];
        _sink = sink;
        _feed = owners.Self;
        _options = options;
        _log = log;
        _ids = new(() => new OpaqueIds(options));
    }

    /// <summary>The opaque ids a Sealed workspace's items go by on Delta (what its commands name), made with its own key.</summary>
    public OpaqueIds Ids => _ids.Value;

    /// <summary>Whether its records leave Sealed (anything short of everything in full): opaque ids, structure only.</summary>
    private bool Sealed => _options.PictureOut != "full";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await PassAsync(stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                _log.LogWarning(ex, "Publishing to the picture failed; trying again in a minute.");
            }
            await _poked.WaitAsync(Every, stoppingToken);
        }
    }

    private readonly SemaphoreSlim _poked = new(0, 1);

    /// <summary>Something changed here: the members' publishers go now too.</summary>
    public event Action? Poked;

    /// <summary>Something changed now (the user did something): the next round starts in a moment, not at the minute.</summary>
    public void Poke()
    {
        Poked?.Invoke();
        try
        {
            _poked.Release();
        }
        catch (SemaphoreFullException)
        {
            // already poked
        }
    }

    /// <summary>
    /// One round: first a batch Delta hasn't confirmed, as it was numbered; then what changed, in numbered batches. Returns
    /// how many records went.
    /// </summary>
    public async Task<int> PassAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (Interlocked.Exchange(ref _resendAsked, 0) == 1)
            {
                ResetUnlocked();
            }
            Scheme();
            var access = _access?.Invoke();
            var hidden = HiddenSet.Of(_options, _person);
            var marks = Marks();
            StoredInsight? Finding(long id)
            {
                using var db = LocalDb.Open(_options);
                return db.Insights.AsNoTracking().FirstOrDefault(i => i.Id == id);
            }
            bool Theirs(PictureRecord r) => access?.Sees(r) != false && !hidden.Hides(r, Finding);
            // A batch numbered before they lost an area, or before something was hidden from them, would still carry it: everything
            // goes again instead, without it.
            if (Pending() is { } waiting && waiting.Records.Any(r => !r.Deleted && !Theirs(r)))
            {
                ResetUnlocked();
            }
            if (Pending() is { } pending && !await SendAsync(pending.Seq, pending.Records, pending.Reset, pending.From, ct))
            {
                return 0;
            }
            var full = NothingPublished();
            var current = new List<(IProjector Projector, List<PictureRecord> Records)>();
            var everywhere = new HashSet<string>(StringComparer.Ordinal);
            foreach (var projector in _projectors)
            {
                IReadOnlyList<PictureRecord>? records;
                try
                {
                    records = await projector.ProjectForAsync(_person, ct);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    _log.LogWarning(ex, "Couldn't read {Kind} for the picture this time.", projector.Kind);
                    continue;
                }
                if (records is null)
                {
                    continue;
                }
                var own = new HashSet<string>(StringComparer.Ordinal);
                var list = new List<PictureRecord>();
                foreach (var each in records.Where(Theirs))
                {
                    var record = marks.Count > 0 ? Marked(each, marks) : each;
                    var leaving = Sealed ? SealedShape.Seal(record, Ids) : record;
                    if (own.Add(leaving.Id.ToString()))
                    {
                        list.Add(leaving);
                    }
                }
                everywhere.UnionWith(own);
                current.Add((projector, list));
            }
            var changed = new List<PictureRecord>();
            var from = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (projector, records) in current)
            {
                var sent = Published(projector.Name);
                foreach (var record in records)
                {
                    var id = record.Id.ToString();
                    if ((!sent.TryGetValue(id, out var hash) || hash != record.Hash) && from.TryAdd(id, projector.Name))
                    {
                        changed.Add(record);
                    }
                }
                // Gone from its source (and not given by another projector now): taken away.
                changed.AddRange(sent.Keys.Where(id => !everywhere.Contains(id)).Select(Removal).OfType<PictureRecord>());
            }
            // A projector that's no longer here (a newer version dropped it): what it sent is taken away too.
            var here = _projectors.Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
            changed.AddRange(PublishedBy(name => !here.Contains(name)).Where(id => !everywhere.Contains(id)).Select(Removal).OfType<PictureRecord>());

            // A member lost an area whose source can't be read just now: what they had of it goes all the same.
            if (access is not null)
            {
                var going = changed.Where(r => r.Deleted).Select(r => r.Id).ToHashSet();
                changed.AddRange(PublishedBy(_ => true).Select(Removal).OfType<PictureRecord>()
                    .Where(r => !access.SeesKind(r.Kind) && !going.Contains(r.Id)));
            }

            // Everything, after a reset or the first time: its first batch says so, and replaces what Delta had from here
            // (an empty one when there's nothing at all now).
            var reset = full || Progress().ResetPending;
            var batches = changed.Chunk(BatchSize).ToList();
            if (reset && batches.Count == 0 && Progress().ResetPending)
            {
                batches.Add([]);
            }
            foreach (var batch in batches)
            {
                var seq = Progress().Seq + 1;
                Keep(seq, batch, reset, from);
                if (!await SendAsync(seq, batch, reset, from, ct))
                {
                    return 0;
                }
                reset = false;
            }
            return changed.Count;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Publishes what changed now (commands were applied), and says whether Delta has everything: every batch was taken, and
    /// nothing waits to go again. Only then does Delta hear the commands are done, with the batch that carries them.
    /// </summary>
    public async Task<bool> CaughtUpAsync(CancellationToken ct)
    {
        await PassAsync(ct);
        return Volatile.Read(ref _resendAsked) == 0 && !Progress().ResetPending && Pending() is null;
    }

    private List<HiddenThing> Marks()
    {
        if (!_options.Engine)
        {
            return [];
        }
        using var db = EngineDb.Open(_options);
        return [.. Hiding.Now(db).OrderByDescending(h => h.By == _person)];  // what they hid themselves first: they can change it
    }

    /// <summary>What's hidden from someone else says so to those who do see it.</summary>
    private static PictureRecord Marked(PictureRecord r, List<HiddenThing> hidden)
    {
        string Text(string name) => (string?)r.Content?[name] ?? "";
        var mark = r.Kind switch
        {
            RecordKinds.Package when long.TryParse(r.Id.Local, out var id) => hidden.FirstOrDefault(h => h.Is(id, Text("tracking"), Text("store"), Text("order"), Text("items"))),
            RecordKinds.Loop when long.TryParse(r.Id.Local, out var loop) => hidden.FirstOrDefault(h => h.Is(loop, Text("what"), r.Source() != LoopSource.Manual)),
            RecordKinds.Note when long.TryParse(r.Id.Local, out var note) => hidden.FirstOrDefault(h => h.Is(RecordKinds.Note, note)),
            RecordKinds.Event => hidden.FirstOrDefault(h => h.Is(Text("title"), r.Structure["startUtc"] is { } at ? DateTimeOffset.FromUnixTimeMilliseconds((long)at) : null)),
            RecordKinds.Booking => hidden.FirstOrDefault(h => h.Kind == RecordKinds.Booking && h.Local == r.Id.Local
                || h.Is(Text("title"), DateTimeOffset.TryParse((string?)r.Structure["startsAt"], out var at) ? at : null)),
            _ => null,
        };
        if (mark is null)
        {
            return r;
        }
        var structure = (System.Text.Json.Nodes.JsonObject)r.Structure.DeepClone();
        structure["hidden"] = Hiding.Mark(mark);
        return r with { Structure = structure };
    }

    private static PictureRecord? Removal(string id) => ItemId.TryParse(id, out var gone) ? PictureRecord.Removed(gone) : null;

    /// <summary>Sends one numbered batch. False: not taken now (it's kept, and goes again as it is) or Delta wants everything again.</summary>
    private async Task<bool> SendAsync(long seq, IReadOnlyList<PictureRecord> batch, bool reset, IReadOnlyDictionary<string, string> from,
        CancellationToken ct)
    {
        switch (await _sink.SendAsync(_feed, seq, batch, reset, ct))
        {
            case SinkResult.NotNow:
                return false;
            case SinkResult.Resend:
                _log.LogInformation("Delta asked for everything again (it has less than was sent, or not what was sent).");
                ResetUnlocked();
                Poke();
                return false;
        }
        Mark(seq, batch, from, reset);
        return true;
    }

    /// <summary>
    /// Forgets what was sent, so the next round sends everything. It never waits: the link asks for it (Delta said so as
    /// the link opened) and may be in the middle of this publisher's own send, so the round that comes next does it.
    /// </summary>
    public void Reset() => Interlocked.Exchange(ref _resendAsked, 1);

    private void ResetUnlocked()
    {
        using var db = Db();
        using var tx = db.Database.BeginTransaction();
        db.Published.ExecuteDelete();
        db.PendingRecords.ExecuteDelete();
        db.PendingBatches.ExecuteDelete();
        Update(db, p => p.ResetPending = true);
        db.SaveChanges();
        tx.Commit();
    }

    /// <summary>
    /// How its ids are made (Open: as they are; Sealed: opaque). When that changes (the workspace was switched, or it was
    /// Sealed before ids were made opaque), everything goes again under the new ids and replaces what Delta had.
    /// </summary>
    private void Scheme()
    {
        var scheme = Sealed ? IdScheme.Sealed : IdScheme.Open;
        var was = Progress().Scheme;
        if (was == scheme)
        {
            return;
        }
        if (was is not null || Sealed)
        {
            _log.LogInformation("Its records go {How} from now on: everything goes again.", Sealed ? "Sealed (opaque ids, structure only)" : "Open");
            ResetUnlocked();
        }
        Update(p => p.Scheme = scheme);
    }

    /// <summary>The last batch Delta took from here (Delta has less only when it lost some: then everything goes again).</summary>
    public long Sent => Progress().Seq;

    /// <summary>Delta says it has less than was sent: everything goes again, in a moment. Never waits (<see cref="Reset"/>).</summary>
    public void Resend()
    {
        Reset();
        Poke();
    }

    private PublishDb Db() => PublishDb.Open(_options, _folder);

    private Dictionary<string, string> Published(string projector)
    {
        using var db = Db();
        return db.Published.AsNoTracking().Where(p => p.Projector == projector).ToDictionary(p => p.Id, p => p.Hash, StringComparer.Ordinal);
    }

    private List<string> PublishedBy(Func<string, bool> projector)
    {
        using var db = Db();
        return [.. db.Published.AsNoTracking().Select(p => new { p.Id, p.Projector }).AsEnumerable().Where(p => projector(p.Projector)).Select(p => p.Id)];
    }

    private bool NothingPublished()
    {
        using var db = Db();
        return !db.Published.Any();
    }

    /// <summary>Where publishing is (nothing sent yet: a new one).</summary>
    private PublishProgress Progress()
    {
        using var db = Db();
        return db.Progress.AsNoTracking().FirstOrDefault() ?? new PublishProgress();
    }

    private void Update(Action<PublishProgress> change)
    {
        using var db = Db();
        Update(db, change);
        db.SaveChanges();
    }

    private static void Update(PublishDb db, Action<PublishProgress> change)
    {
        if (db.Progress.Find(PublishProgress.Only) is not { } progress)
        {
            progress = db.Progress.Add(new PublishProgress()).Entity;
        }
        change(progress);
    }

    /// <summary>Keeps a numbered batch until Delta has it: what goes again, as it is, if its answer doesn't come.</summary>
    private void Keep(long seq, IReadOnlyList<PictureRecord> batch, bool reset, IReadOnlyDictionary<string, string> from)
    {
        using var db = Db();
        using var tx = db.Database.BeginTransaction();
        db.PendingRecords.ExecuteDelete();
        db.PendingBatches.ExecuteDelete();
        // An empty batch (everything again, when there's nothing) is kept all the same: its number and its reset.
        db.PendingBatches.Add(new PendingBatch { Seq = seq, Reset = reset });
        var ord = 0;
        foreach (var r in batch)
        {
            db.PendingRecords.Add(new PendingRecord
            {
                Ord = ord++, Projector = from.TryGetValue(r.Id.ToString(), out var p) ? p : null, Record = PictureWire.ToJson(r),
            });
        }
        db.SaveChanges();
        tx.Commit();
    }

    /// <summary>The batch sent and not confirmed yet, exactly as it was numbered; null when there's none.</summary>
    private (long Seq, bool Reset, List<PictureRecord> Records, Dictionary<string, string> From)? Pending()
    {
        var records = new List<PictureRecord>();
        var from = new Dictionary<string, string>(StringComparer.Ordinal);
        PendingBatch? batch;
        using (var db = Db())
        {
            batch = db.PendingBatches.AsNoTracking().FirstOrDefault();
            if (batch is null)
            {
                return null;
            }
            foreach (var row in db.PendingRecords.AsNoTracking().OrderBy(r => r.Ord))
            {
                if (PictureWire.FromJson(row.Record) is not { } record)
                {
                    records = null;
                    break;
                }
                records.Add(record);
                if (row.Projector is { } projector)
                {
                    from[record.Id.ToString()] = projector;
                }
            }
        }
        if (records is null)
        {
            // It can't go again as it was (it shouldn't happen): everything goes again instead.
            ResetUnlocked();
            return null;
        }
        return (batch.Seq, batch.Reset, records, from);
    }

    private void Mark(long seq, IEnumerable<PictureRecord> batch, IReadOnlyDictionary<string, string> from, bool reset)
    {
        using var db = Db();
        using var tx = db.Database.BeginTransaction();
        var list = batch.ToList();
        var ids = list.Select(r => r.Id.ToString()).Distinct().ToList();
        var had = db.Published.Where(p => ids.Contains(p.Id)).ToDictionary(p => p.Id, StringComparer.Ordinal);
        foreach (var r in list)
        {
            var id = r.Id.ToString();
            var row = had.GetValueOrDefault(id);
            if (r.Deleted)
            {
                if (row is not null)
                {
                    db.Published.Remove(row);
                    had.Remove(id);
                }
                continue;
            }
            row ??= had[id] = db.Published.Add(new PublishedRecord { Id = id }).Entity;
            (row.Projector, row.Hash) = (from.TryGetValue(id, out var p) ? p : r.Kind, r.Hash);
        }
        Update(db, p =>
        {
            p.Seq = seq;
            if (reset)
            {
                p.ResetPending = false;
            }
        });
        db.PendingRecords.ExecuteDelete();
        db.PendingBatches.ExecuteDelete();
        db.SaveChanges();
        tx.Commit();
    }

}
