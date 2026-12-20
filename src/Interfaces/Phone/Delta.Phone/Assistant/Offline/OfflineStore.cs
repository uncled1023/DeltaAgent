using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Delta.Phone.Assistant.Offline;

/// <summary>
/// One change the phone made, as an action, waiting to be sent to Delta's /api/sync (see Delta's
/// Sync.cs for the kinds and the merge rules). Data includes "base": what the phone showed before
/// the change, so Delta can merge it with what changed on the server meanwhile.
/// </summary>
public sealed record PendingOp(string Id, DateTimeOffset At, string Kind, JsonObject Data)
{
    public JsonObject ToJson() => new() { ["id"] = Id, ["at"] = At.ToString("o"), ["kind"] = Kind, ["data"] = Data.DeepClone() };

    public static PendingOp? FromJson(JsonNode? n) =>
        n is JsonObject o && (string?)o["id"] is { } id && (string?)o["kind"] is { } kind
            ? new PendingOp(id, DateTimeOffset.TryParse((string?)o["at"], out var at) ? at : DateTimeOffset.UtcNow, kind,
                o["data"]?.DeepClone() as JsonObject ?? [])
            : null;
}

/// <summary>
/// What the phone keeps so Delta's features work without Delta (all under one folder, written
/// atomically so a killed app never leaves half a file):
/// <list type="bullet">
/// <item><b>Responses</b>: the last answer to each GET the app made (Today, Notebook, Loops, Schedule,
/// Trips, the conversation), shown when Delta can't be reached.</item>
/// <item><b>Journal</b>: changes not yet synced, oldest first. They're shown on top of the saved
/// responses (see <see cref="Overlay"/>) and sent as soon as Delta answers.</item>
/// <item><b>Snapshot</b>: the Notebook, loops, schedule, lists and people for answering offline.</item>
/// <item><b>Local ids</b>: something created offline gets a negative id on the phone (the screens use
/// numeric ids) and a "local:..." ref for Delta; once synced, the ref maps to the server's id.</item>
/// </list>
/// </summary>
public sealed class OfflineStore
{
    private readonly string _root;
    private readonly Lock _gate = new();

    public OfflineStore(string root)
    {
        _root = root;
        Directory.CreateDirectory(JournalDir);
        Directory.CreateDirectory(ResponsesDir);
        Prune();
    }

    /// <summary>Saved responses not refreshed in 30 days (a trip page long past, an old search) are dropped.</summary>
    private void Prune()
    {
        try
        {
            foreach (var file in Directory.GetFiles(ResponsesDir, "*.json"))
            {
                if (File.GetLastWriteTimeUtc(file) < DateTime.UtcNow.AddDays(-30))
                {
                    File.Delete(file);
                }
            }
        }
        catch (IOException)
        {
        }
    }

    private string JournalDir => Path.Combine(_root, "journal");
    private string ResponsesDir => Path.Combine(_root, "responses");
    private string SnapshotFile => Path.Combine(_root, "snapshot.json");
    private string IdsFile => Path.Combine(_root, "local-ids.json");

    /// <summary>Raised after the journal changes (added, synced).</summary>
    public event Action? JournalChanged;

    // ---- saved responses ------------------------------------------------------------

    public void SaveResponse(string path, JsonNode? body)
    {
        if (body is null)
        {
            return;
        }
        var doc = new JsonObject { ["path"] = path, ["saved"] = DateTimeOffset.Now.ToString("o"), ["body"] = body.DeepClone() };
        WriteAtomic(ResponseFile(path), doc.ToJsonString());
    }

    /// <summary>The last response saved for this path, and when; null if there's none.</summary>
    public (JsonNode Body, DateTimeOffset Saved)? LoadResponse(string path)
    {
        if (Read(ResponseFile(path)) is not JsonObject doc || doc["body"] is not { } body)
        {
            return null;
        }
        return (body.DeepClone(), DateTimeOffset.TryParse((string?)doc["saved"], out var saved) ? saved : DateTimeOffset.MinValue);
    }

    private string ResponseFile(string path) =>
        Path.Combine(ResponsesDir, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path)))[..32] + ".json");

    // ---- the snapshot -------------------------------------------------------------------

    public void SaveSnapshot(JsonObject snapshot) => WriteAtomic(SnapshotFile, snapshot.ToJsonString());

    public JsonObject? LoadSnapshot() => Read(SnapshotFile) as JsonObject;

    public DateTimeOffset? SnapshotTime =>
        LoadSnapshot() is { } s && DateTimeOffset.TryParse((string?)s["generated"], out var t) ? t : null;

    // ---- the journal ----------------------------------------------------------------------

    public PendingOp Enqueue(string kind, JsonObject data)
    {
        var op = new PendingOp(Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow, kind, data);
        lock (_gate)
        {
            // Ticks first so the files sort oldest first; the id keeps two in one tick apart.
            WriteAtomic(Path.Combine(JournalDir, $"{DateTime.UtcNow.Ticks:D20}-{op.Id}.json"), op.ToJson().ToJsonString());
        }
        JournalChanged?.Invoke();
        return op;
    }

    /// <summary>Changes not yet synced, oldest first.</summary>
    public List<PendingOp> Pending()
    {
        lock (_gate)
        {
            return Directory.GetFiles(JournalDir, "*.json").Order(StringComparer.Ordinal)
                .Select(f => PendingOp.FromJson(Read(f))).OfType<PendingOp>().ToList();
        }
    }

    public int PendingCount => Directory.Exists(JournalDir) ? Directory.GetFiles(JournalDir, "*.json").Length : 0;

    /// <summary>Removes synced ops (Delta took them, or they can never apply).</summary>
    public void Remove(IEnumerable<string> opIds)
    {
        var ids = opIds.ToHashSet();
        if (ids.Count == 0)
        {
            return;
        }
        lock (_gate)
        {
            foreach (var file in Directory.GetFiles(JournalDir, "*.json"))
            {
                var name = Path.GetFileNameWithoutExtension(file);
                if (ids.Contains(name[(name.IndexOf('-') + 1)..]))
                {
                    File.Delete(file);
                }
            }
        }
        JournalChanged?.Invoke();
    }

    // ---- local ids ------------------------------------------------------------------------

    /// <summary>A new item made offline: its id on the phone (negative) and its ref for Delta.</summary>
    public (long Id, string Ref) NewLocalId()
    {
        lock (_gate)
        {
            var ids = Read(IdsFile) as JsonObject ?? [];
            var next = ((long?)ids["next"] ?? 0) - 1;
            var reference = "local:" + Guid.NewGuid().ToString("N");
            ids["next"] = next;
            (ids["refs"] as JsonObject ?? (JsonObject)(ids["refs"] = new JsonObject()))[next.ToString(System.Globalization.CultureInfo.InvariantCulture)] = reference;
            WriteAtomic(IdsFile, ids.ToJsonString());
            return (next, reference);
        }
    }

    /// <summary>
    /// What to send Delta as an item's id: the server id, or for an item made offline its server
    /// id once synced, else its "local:..." ref (Delta maps it once the item arrives).
    /// </summary>
    public JsonNode IdForSync(long id)
    {
        if (id >= 0)
        {
            return id;
        }
        lock (_gate)
        {
            var ids = Read(IdsFile) as JsonObject;
            var key = id.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if ((long?)ids?["server"]?[key] is { } server)
            {
                return server;
            }
            return (string?)ids?["refs"]?[key] ?? key;
        }
    }

    /// <summary>The server ids items made offline got (from /api/sync's refs).</summary>
    public void MapRefs(IReadOnlyDictionary<string, long> refs)
    {
        if (refs.Count == 0)
        {
            return;
        }
        lock (_gate)
        {
            var ids = Read(IdsFile) as JsonObject ?? [];
            var server = ids["server"] as JsonObject ?? (JsonObject)(ids["server"] = new JsonObject());
            foreach (var (key, value) in (ids["refs"] as JsonObject ?? []).ToList())
            {
                if ((string?)value is { } r && refs.TryGetValue(r, out var serverId))
                {
                    server[key] = serverId;
                }
            }
            WriteAtomic(IdsFile, ids.ToJsonString());
        }
    }

    /// <summary>The phone id of an item made offline, from its ref (for the overlay).</summary>
    public long? LocalIdOf(string reference)
    {
        lock (_gate)
        {
            foreach (var (key, value) in (Read(IdsFile)?["refs"] as JsonObject ?? []))
            {
                if ((string?)value == reference && long.TryParse(key, System.Globalization.CultureInfo.InvariantCulture, out var id))
                {
                    return id;
                }
            }
            return null;
        }
    }

    /// <summary>The server id an offline item got, once synced.</summary>
    public long? ServerIdOf(long localId) =>
        localId < 0 && IdForSync(localId) is JsonValue v && v.TryGetValue<long>(out var server) ? server : null;

    // ---- files ----------------------------------------------------------------------------

    private static JsonNode? Read(string file)
    {
        try
        {
            return File.Exists(file) ? JsonNode.Parse(File.ReadAllText(file)) : null;
        }
        catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException)
        {
            return null;
        }
    }

    private static void WriteAtomic(string file, string text)
    {
        var tmp = file + ".tmp";
        File.WriteAllText(tmp, text);
        File.Move(tmp, file, overwrite: true);
    }
}
