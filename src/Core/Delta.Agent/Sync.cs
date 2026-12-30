using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Delta.Agent.Data;
using Microsoft.EntityFrameworkCore;

namespace Delta.Agent;

/// <summary>A batch of changes the phone made (most often while it couldn't reach Delta), oldest first.</summary>
/// <param name="SentAt">The phone's clock when it sent the batch, to correct for clock drift.</param>
public sealed record SyncBatch(string? Device, DateTimeOffset? SentAt, List<SyncOp>? Ops);

/// <summary>
/// One change, as an action rather than a copy of the record, so it can be merged with what changed
/// on the server meanwhile. Id: made by the phone, so a batch sent twice is applied once.
/// At: when the user made it (phone clock). Data: the action's fields, plus "base", what the
/// phone showed before the change (for the merge).
/// </summary>
public sealed record SyncOp(string Id, DateTimeOffset At, string Kind, JsonObject? Data);

/// <summary>How one change went (<see cref="SyncStatus"/>). ServerId: the id a new item got.</summary>
public sealed record SyncResult(string Id, SyncStatus Status, string? Note = null, long? ServerId = null);

/// <summary>
/// Applies the phone's changes and merges them with the server's.
/// <list type="bullet">
/// <item>Every field the phone can change (fact text and pin; memory title, summary, facts and open
/// items; loop status, due and snooze) gets a change time from SQLite triggers, whichever code path
/// changed it (the app, a tool, email triage, packaging), plus a record of deletes.</item>
/// <item>For each field the phone changed: if the server still has what the phone saw ("base"), the
/// phone's value is applied. If both changed it, lists merge (additions and removals from both
/// sides), and for single values the later change wins.</item>
/// <item>Ids made offline ("local:...") map to the server's ids once created, also across batches.</item>
/// </list>
/// </summary>
public sealed class Sync
{
    private readonly DeltaOptions _options;
    private readonly ThreadStore _thread;
    private readonly ThreadLock _threadLock;
    private readonly TopicManager _topics;
    private readonly Loops _loops;
    private readonly Corrections _corrections;
    private readonly Feedback _feedback;
    private readonly Insights _insights;
    private readonly Suggestions _suggestions;
    private readonly Contacts _contacts;
    private readonly HomeAssistant _ha;
    private readonly Store _store;
    private readonly Shopping _shopping;
    private readonly ILogger<Sync> _log;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public Sync(DeltaOptions options, ThreadStore thread, ThreadLock threadLock, TopicManager topics, Loops loops, Contacts contacts,
        HomeAssistant ha, Store store, Corrections corrections, Feedback feedback, Insights insights, Suggestions suggestions, Shopping shopping,
        ILogger<Sync> log, Delta.Agent.Compartments.Owners? owners = null, Delta.Agent.Picture.IItemCommands? commands = null,
        Delta.Workspaces.EngineForward? forward = null, MailTriage? mail = null, ListPlaces? places = null)
    {
        _mail = mail;
        _places = places;
        _owners = owners;
        _forward = forward;
        _commands = commands;
        _shopping = shopping;
        _suggestions = suggestions;
        _insights = insights;
        _corrections = corrections;
        _feedback = feedback;
        _options = options;
        _thread = thread;
        _threadLock = threadLock;
        _topics = topics;
        _loops = loops;
        _contacts = contacts;
        _ha = ha;
        _store = store;
        _log = log;
    }

    /// <summary>Applies a batch in order. A replayed op gets its first result back.</summary>
    public async Task<List<SyncResult>> ApplyAsync(SyncBatch batch, CancellationToken ct)
    {
        var device = string.IsNullOrWhiteSpace(batch.Device) ? "phone" : batch.Device.Trim();
        // Phone clock → server clock. Op times are only compared with server change times, so a
        // phone a few minutes off would otherwise win or lose merges it shouldn't.
        var skew = batch.SentAt is { } sent ? DateTimeOffset.UtcNow - sent : TimeSpan.Zero;
        var results = new List<SyncResult>();
        await _gate.WaitAsync(ct);
        try
        {
            foreach (var op in batch.Ops ?? [])
            {
                if (string.IsNullOrWhiteSpace(op.Id) || string.IsNullOrWhiteSpace(op.Kind))
                {
                    results.Add(new SyncResult(op.Id ?? "", SyncStatus.Invalid, "id and kind are required"));
                    continue;
                }
                if (Done(op.Id) is { } earlier)
                {
                    results.Add(earlier);
                    continue;
                }
                var at = op.At + skew;
                if (at > DateTimeOffset.UtcNow)
                {
                    at = DateTimeOffset.UtcNow;
                }
                SyncResult result;
                try
                {
                    result = await ApplyOneAsync(op, at, op.Data ?? [], ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _log.LogWarning(ex, "Sync op {Kind} {Id} failed; the phone will send it again.", op.Kind, op.Id);
                    result = new SyncResult(op.Id, SyncStatus.Failed, ex.Message);
                }
                if (result.Status != SyncStatus.Failed)
                {
                    Record(device, op, result);
                }
                _log.LogInformation("Sync {Kind} from {Device}: {Status}{Note}", op.Kind, device, result.Status,
                    result.Note is null ? "" : " (" + result.Note + ")");
                results.Add(result);
            }
        }
        finally
        {
            _gate.Release();
        }
        return results;
    }

    private readonly Delta.Agent.Compartments.Owners? _owners;
    private readonly Delta.Agent.Picture.IItemCommands? _commands;

    /// <summary>The verbs of ops that may name another workspace's item by global id (owner:kind:id).</summary>
    private static readonly Dictionary<string, (string Verb, Func<JsonObject, JsonObject> Args)> ToCommand = new()
    {
        ["loop.status"] = ("status", d => new() { ["status"] = Str(d, "status"), ["reason"] = Str(d, "reason"), ["via"] = "sync" }),
        ["loop.due"] = ("due", d => new() { ["due"] = Str(d, "due") }),
        ["loop.deadline"] = ("deadline", d => new() { ["deadline"] = Str(d, "deadline") }),
        ["loop.snooze"] = ("snooze", d => new() { ["until"] = Str(d, "until") }),
        ["insight.react"] = ("react", d => new() { ["action"] = Str(d, "action"), ["via"] = "phone" }),
    };

    private readonly Delta.Workspaces.EngineForward? _forward;
    private readonly MailTriage? _mail;
    private readonly ListPlaces? _places;

    /// <summary>
    /// The ops on the engine's own items (its loops, shopping list, to-do lists and reminders), which go to the workspace that
    /// has them once Delta runs no engine; the rest (facts, memories, the conversation, feedback) are Delta's.
    /// </summary>
    public static readonly HashSet<string> EngineKinds =
    [
        "loop.add", "loop.status", "loop.due", "loop.deadline", "loop.snooze", "todo.add",
        "shopping.add", "shopping.status", "shopping.edit", "shopping.got", "shopping.dismiss", "reminder.add",
    ];

    /// <summary>
    /// The workspace an op on the engine's items goes to, and its data as that workspace names things; null: this engine's
    /// own. The one the phone names (<c>in</c>, a newer phone), else for a list the one whose it is in the phone's snapshot
    /// (<see cref="ListPlaces"/>: "errands" is HGC's, "notes (hgc)" HGC's notes), else where such things go
    /// (<see cref="WhereThingsGo"/>): the shopping list is the house's, everything else the default workspace's (Personal).
    /// </summary>
    public (string Workspace, JsonObject Data)? Place(SyncOp op, JsonObject d)
    {
        var self = _owners?.Self ?? Delta.Agent.Compartments.Owners.For(_options).Self;
        string? workspace = null;
        if (Str(d, "in")?.Trim().ToLowerInvariant() is { Length: > 0 } named)
        {
            d = (JsonObject)d.DeepClone();
            d.Remove("in");
            workspace = named;
        }
        else if (op.Kind == "todo.add" && Str(d, "list") is { Length: > 0 } list && !(_options.HasHouse && WhereThingsGo.IsShopping(list)) && _places?.Of(list, w => _forward?.Has(w) == true) is { } place)
        {
            if (place.Workspace is null)
            {
                return _options.Engine ? null : (_options.DefaultWorkspace, d);
            }
            d = (JsonObject)d.DeepClone();
            d["list"] = place.List;
            workspace = place.Workspace;
        }
        workspace ??= _options.Engine ? self : WhereThingsGo.ForChange(_options, op.Kind, Str(d, "list"));
        return _options.Engine && workspace == self ? null : (workspace, d);
    }

    /// <summary>
    /// An op on the engine's items, sent on to the workspace that has them (<see cref="Place"/>), which applies and merges it as
    /// Delta did: an item by its number or the phone's ref is that workspace's. Failed (sent again by the phone) while it can't
    /// be reached.
    /// </summary>
    private async Task<SyncResult> ForwardAsync(SyncOp op, DateTimeOffset at, JsonObject d, string workspace, CancellationToken ct)
    {
        // It may have moved since the phone last looked (the home, to the house's workspace): on to where it says, a few times at most.
        for (var hop = 0; hop < 3; hop++)
        {
            var result = await ForwardOnceAsync(op, at, d, workspace, ct);
            if (result is not { Status: SyncStatus.Moved, Note: { } to })
            {
                return result;
            }
            if (result.ServerId is { } there)
            {
                d = (JsonObject)d.DeepClone();
                d["id"] = there;
            }
            workspace = to;
        }
        return new SyncResult(op.Id, SyncStatus.Failed, "it keeps moving");
    }

    private async Task<SyncResult> ForwardOnceAsync(SyncOp op, DateTimeOffset at, JsonObject d, string workspace, CancellationToken ct)
    {
        var batch = new SyncBatch("delta", null, [op with { At = at, Data = d }]);
        var (status, body, problem) = await _forward!.SendAsync(workspace, "POST", "/api/sync/engine", JsonSerializer.SerializeToNode(batch, Web), ct);
        if (problem is not null || status != 200 || body?["results"] is not JsonArray { Count: 1 } results)
        {
            return new SyncResult(op.Id, SyncStatus.Failed, $"{workspace} didn't take it: {problem ?? $"status {status}"}");
        }
        // What the phone's refs are there, so Delta's answer to the phone carries them as before.
        foreach (var (reference, id) in body["refs"] as JsonObject ?? [])
        {
            if ((long?)id is { } serverId)
            {
                if (EnumText.Parse<SyncEntity>(op.Kind[..op.Kind.IndexOf('.')]) is { } entity)
                {
                    MapRef(reference, entity, serverId);
                }
            }
        }
        return results[0].Deserialize<SyncResult>(Web) ?? new SyncResult(op.Id, SyncStatus.Failed, $"{workspace}'s answer wasn't one");
    }

    /// <summary>The phone's refs in a batch (for <see cref="RefMap"/>).</summary>
    public static IEnumerable<string> Refs(SyncBatch batch) => (batch.Ops ?? []).Select(o => o.Data?["ref"]).OfType<JsonValue>()
        .Select(v => v.TryGetValue<string>(out var s) ? s : null).OfType<string>();

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private async Task<SyncResult> ApplyOneAsync(SyncOp op, DateTimeOffset at, JsonObject d, CancellationToken ct)
    {
        // An item by its global id: Delta's own engine's is its local id (merged as always); another workspace's goes to it.
        if (ToCommand.TryGetValue(op.Kind, out var command) && (string?)(d["id"] as JsonValue)?.ToString() is { } text
            && Delta.Agent.Picture.ItemId.TryParse(text, out var gid))
        {
            if (_owners?.Held.Contains(gid.Owner) == true && long.TryParse(gid.Local, NumberStyles.Integer, CultureInfo.InvariantCulture, out var local))
            {
                d = (JsonObject)d.DeepClone();
                d["id"] = local;
            }
            else
            {
                if (_commands is null)
                {
                    return new SyncResult(op.Id, SyncStatus.Invalid, $"{gid.Owner}'s items can't be changed from here");
                }
                // The op's own id names the command: the phone sending it again sends the same command.
                var (result, _) = _commands.Send(new Delta.Agent.Picture.ItemCommand(op.Id, gid.ToString(), command.Verb, command.Args(d), at.ToString("o")));
                return result.Ok ? new SyncResult(op.Id, SyncStatus.Applied) : new SyncResult(op.Id, result.Missing ? SyncStatus.Gone : SyncStatus.Invalid, result.Error);
            }
        }
        if (EngineKinds.Contains(op.Kind) && Place(op, d) is { } place)
        {
            return _forward is null ? new SyncResult(op.Id, SyncStatus.Invalid, "Delta has no workspace to send it to")
                : await ForwardAsync(op, at, place.Data, place.Workspace, ct);
        }
        return await ApplyLocalAsync(op, at, d, ct);
    }

    private async Task<SyncResult> ApplyLocalAsync(SyncOp op, DateTimeOffset at, JsonObject d, CancellationToken ct)
    {
        if (op.Kind.StartsWith("loop.", StringComparison.Ordinal))
        {
            _mail?.EnsureReady();  // loops read the mail tables (a workspace may have no mailbox)
            if (d["id"] is JsonValue v && v.TryGetValue<long>(out var loop) && !HiddenSet.Of(_options).Sees(loop))
            {
                return new SyncResult(op.Id, SyncStatus.Gone);
            }
        }
        return WentTo(op, d) ?? await ApplyKindAsync(op, at, d, ct);
    }

    /// <summary>Where a change to a list goes that moved from this workspace (<see cref="Delta.Workspaces.Spoke.HomeMove"/>); null: it's here.</summary>
    private SyncResult? WentTo(SyncOp op, JsonObject d)
    {
        var list = op.Kind.StartsWith("shopping.", StringComparison.Ordinal) ? Delta.Workspaces.Spoke.HomeMove.ShoppingList
            : op.Kind == "todo.add" ? Str(d, "list") : null;
        // An item the phone made that never came here went the way of the list.
        var id = list is not null && d["id"] is { } item ? Resolve(item, SyncEntity.Shopping) : null;
        return Delta.Workspaces.Spoke.HomeMove.WentTo(_options, list, id) is { } went ? new SyncResult(op.Id, SyncStatus.Moved, went.Workspace, went.Id) : null;
    }

    private async Task<SyncResult> ApplyKindAsync(SyncOp op, DateTimeOffset at, JsonObject d, CancellationToken ct) => op.Kind switch
    {
        "fact.add" => FactAdd(op, d),
        "fact.edit" => FactEdit(op, at, d),
        "fact.pin" => FactPin(op, at, d),
        "fact.delete" => Delete(op, at, d, SyncEntity.Fact, id => _thread.ProfileFacts().Any(f => f.Id == id), DeleteFact),
        "memory.edit" => MemoryEdit(op, at, d),
        "memory.delete" => Delete(op, at, d, SyncEntity.Memory, id => _thread.TopicsByIds([id]) is [{ Ended: not null }], _thread.DeleteTopic),
        "loop.add" => LoopAdd(op, d),
        "loop.status" => LoopStatus(op, at, d),
        "feedback" => FeedbackOp(op, at, d),
        "insight.react" => InsightReact(op, d),
        "loop.due" => LoopField(op, at, d, "due", nameof(StoredLoop.Due), v => Loops.Day(v).Iso(), l => l.Due.Iso(), (id, v) => _loops.SetDue(id, Loops.Day(v))),
        "loop.deadline" => LoopField(op, at, d, "deadline", nameof(StoredLoop.Deadline), v => Loops.Day(v).Iso(), l => l.Deadline.Iso(),
            (id, v) => _loops.SetDeadline(id, Loops.Day(v))),
        "loop.snooze" => LoopField(op, at, d, "until", nameof(StoredLoop.SnoozedUntil), v => WallTime.Parse(v)?.ToString(), l => l.SnoozedUntil?.ToString(),
            (id, v) => _loops.Snooze(id, WallTime.Parse(v))),
        "todo.add" when WhereThingsGo.IsShopping(Str(d, "list")) =>
            ShoppingAdd(op, at, new JsonObject { ["name"] = Str(d, "item"), ["note"] = Str(d, "description"), ["ref"] = Str(d, "ref") }),
        "todo.add" => await TodoAddAsync(op, d, ct),
        "shopping.add" => ShoppingAdd(op, at, d),
        "shopping.status" => ShoppingChange(op, d, id => EnumText.Parse<ShoppingStatus>(Str(d, "status")) is { } s ? _shopping.SetStatus(id, s, at) : null),
        "shopping.edit" => ShoppingChange(op, d, id => _shopping.Edit(id, Str(d, "name"), Str(d, "quantity"), Str(d, "note"), Str(d, "store"))),
        // Checked off by name (the phone's offline assistant: "got the milk"), not by id.
        "shopping.got" => Str(d, "name") is { Length: > 0 } got
            ? _shopping.Find(got) is { } item
                ? new SyncResult(op.Id, _shopping.SetStatus(item.Id, ShoppingStatus.Bought, at) ? SyncStatus.Applied : SyncStatus.Gone, null, item.Id)
                : new SyncResult(op.Id, SyncStatus.Gone, "not on the list")
            : new SyncResult(op.Id, SyncStatus.Invalid, "name is required"),
        "shopping.dismiss" => Str(d, "key") is { Length: > 0 } key
            ? Applied(op, () => _shopping.Dismiss(key, (int)Long(d, "days"), at))
            : new SyncResult(op.Id, SyncStatus.Invalid, "key is required"),
        "reminder.add" => await ReminderAddAsync(op, d, ct),
        "exchange" => await ExchangeAsync(op, at, d, ct),
        "topic.new" => await TopicNewAsync(op, at, ct),
        "usage" => Usage(op, at, d),
        _ => new SyncResult(op.Id, SyncStatus.Invalid, $"unknown kind '{op.Kind}'"),
    };

    /// <summary>Deletes a fact; one Delta suggested and the user kept counts as turned down from now on.</summary>
    private bool DeleteFact(long id)
    {
        var kept = _thread.ProfileFacts().FirstOrDefault(f => f.Id == id)?.SuggestionId;
        if (!_thread.DeleteProfileFact(id))
        {
            return false;
        }
        if (kept is { } suggestion)
        {
            _suggestions.Removed(suggestion, "sync");
        }
        return true;
    }

    // ---- facts ("About you") ----------------------------------------------------------

    private SyncResult FactAdd(SyncOp op, JsonObject d)
    {
        var text = Str(d, "text")?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            return new SyncResult(op.Id, SyncStatus.Invalid, "text is required");
        }
        // "Remember that..." said on the phone and again on the server: one fact.
        if (_thread.ProfileFacts().FirstOrDefault(f => Same(f.Text, text)) is { } existing)
        {
            MapRef(Str(d, "ref"), SyncEntity.Fact, existing.Id);
            return new SyncResult(op.Id, SyncStatus.Duplicate, null, existing.Id);
        }
        var fact = _thread.AddProfileFact(text, topicId: Long(d, "topicId") is > 0 and var topic ? topic : null);
        if (Bool(d, "pinned") == true)
        {
            _thread.SetFactPinned(fact.Id, true);
        }
        MapRef(Str(d, "ref"), SyncEntity.Fact, fact.Id);
        return new SyncResult(op.Id, SyncStatus.Applied, null, fact.Id);
    }

    private SyncResult FactEdit(SyncOp op, DateTimeOffset at, JsonObject d)
    {
        var text = Str(d, "text")?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            return new SyncResult(op.Id, SyncStatus.Invalid, "text is required");
        }
        if (Resolve(d["id"], SyncEntity.Fact) is not { } id)
        {
            return Unresolved(op, d);
        }
        if (_thread.ProfileFacts().FirstOrDefault(f => f.Id == id) is not { } fact)
        {
            return new SyncResult(op.Id, SyncStatus.Gone, "deleted on the server", id);
        }
        return Decide(SyncEntity.Fact, id, nameof(StoredProfileFact.Text), fact.Text, BaseStr(d, "text"), text, at) switch
        {
            Choice.Same => new SyncResult(op.Id, SyncStatus.Duplicate, null, id),
            Choice.KeepServer => new SyncResult(op.Id, SyncStatus.KeptServer, "changed later on the server", id),
            _ => Stamped(_thread.UpdateProfileFact(id, text), SyncEntity.Fact, id, at, [nameof(StoredProfileFact.Text)], op, id),
        };
    }

    private SyncResult FactPin(SyncOp op, DateTimeOffset at, JsonObject d)
    {
        if (Bool(d, "pinned") is not { } pinned)
        {
            return new SyncResult(op.Id, SyncStatus.Invalid, "pinned is required");
        }
        if (Resolve(d["id"], SyncEntity.Fact) is not { } id)
        {
            return Unresolved(op, d);
        }
        if (_thread.ProfileFacts().FirstOrDefault(f => f.Id == id) is not { } fact)
        {
            return new SyncResult(op.Id, SyncStatus.Gone, "deleted on the server", id);
        }
        var baseValue = d["base"]?["pinned"] is { } b ? (bool?)b == true ? "1" : "0" : null;
        return Decide(SyncEntity.Fact, id, nameof(StoredProfileFact.Pinned), fact.Pinned ? "1" : "0", baseValue, pinned ? "1" : "0", at) switch
        {
            Choice.Same => new SyncResult(op.Id, SyncStatus.Duplicate, null, id),
            Choice.KeepServer => new SyncResult(op.Id, SyncStatus.KeptServer, "changed later on the server", id),
            _ => Stamped(_thread.SetFactPinned(id, pinned), SyncEntity.Fact, id, at, [nameof(StoredProfileFact.Pinned)], op, id),
        };
    }

    // ---- memories (packaged topics) ----------------------------------------------------

    private SyncResult MemoryEdit(SyncOp op, DateTimeOffset at, JsonObject d)
    {
        if (Resolve(d["id"], SyncEntity.Memory) is not { } id)
        {
            return Unresolved(op, d);
        }
        if (_thread.TopicsByIds([id]) is not [{ Summary: not null } topic])
        {
            return new SyncResult(op.Id, SyncStatus.Gone, "deleted on the server", id);
        }
        var title = topic.Title ?? "";
        var summary = topic.Summary ?? "";
        var facts = topic.Facts.ToList();
        var open = topic.OpenItems.ToList();
        var changed = new List<string>();
        var kept = new List<string>();
        var merged = false;

        if (Str(d, "title")?.Trim() is { } newTitle)
        {
            Pick("title", nameof(StoredTopic.Title), ref title, newTitle);
        }
        if (Str(d, "summary")?.Trim() is { } newSummary)
        {
            Pick("summary", nameof(StoredTopic.Summary), ref summary, newSummary);
        }
        if (StrList(d, "facts") is { } newFacts)
        {
            facts = MergeList(nameof(StoredTopic.Facts), facts, BaseList(d, "facts"), newFacts);
        }
        if (StrList(d, "openItems") is { } newOpen)
        {
            open = MergeList(nameof(StoredTopic.OpenItems), open, BaseList(d, "openItems"), newOpen);
        }
        if (changed.Count == 0)
        {
            return kept.Count > 0
                ? new SyncResult(op.Id, SyncStatus.KeptServer, "changed later on the server: " + string.Join(", ", kept.Select(Words)), id)
                : new SyncResult(op.Id, SyncStatus.Duplicate, null, id);
        }
        _thread.UpdateTopic(id, title, summary, facts, open);
        Stamp(SyncEntity.Memory, id, at, changed);
        return new SyncResult(op.Id, merged || kept.Count > 0 ? SyncStatus.Merged : SyncStatus.Applied,
            kept.Count > 0 ? "kept the server's " + string.Join(", ", kept.Select(Words)) : null, id);

        void Pick(string key, string field, ref string current, string mine)
        {
            switch (Decide(SyncEntity.Memory, id, field, current, BaseStr(d, key), mine, at))
            {
                case Choice.Apply:
                    current = mine;
                    changed.Add(field);
                    break;
                case Choice.KeepServer:
                    kept.Add(field);
                    break;
            }
        }

        List<string> MergeList(string field, List<string> server, List<string>? baseList, List<string> mine)
        {
            mine = mine.Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
            if (SameList(server, mine))
            {
                return server;
            }
            if (baseList is null)
            {
                // An older phone that didn't say what it saw: the later change wins.
                if (Decide(SyncEntity.Memory, id, field, null, "?", "", at) == Choice.KeepServer)
                {
                    kept.Add(field);
                    return server;
                }
                changed.Add(field);
                return mine;
            }
            // Three-way merge: what the phone added and removed, applied to the server's current list
            // (which may have its own additions and removals since).
            var added = mine.Where(m => !baseList.Any(b => Same(b, m))).ToList();
            var removed = baseList.Where(b => !mine.Any(m => Same(b, m))).ToList();
            var result = server.Where(s => !removed.Any(r => Same(r, s))).ToList();
            result.AddRange(added.Where(a => !result.Any(r => Same(r, a))));
            if (SameList(result, server))
            {
                return server;
            }
            if (!SameList(server, baseList))
            {
                merged = true;
            }
            changed.Add(field);
            return result;
        }
    }

    // ---- loops ------------------------------------------------------------------------

    private SyncResult LoopAdd(SyncOp op, JsonObject d)
    {
        var what = Str(d, "what")?.Trim();
        if (string.IsNullOrEmpty(what) || EnumText.Parse<LoopDirection>(Str(d, "direction")) is not { } direction)
        {
            return new SyncResult(op.Id, SyncStatus.Invalid, "direction (mine/theirs) and what are required");
        }
        var named = Str(d, "person")?.Trim();
        var person = string.IsNullOrEmpty(named) ? "someone" : _contacts.NameFor(named);
        var created = op.At.ToLocalTime();
        var id = _loops.Add(direction, LoopSource.Manual, "", person, null, what, Loops.Day(Str(d, "due")), created, null,
            deadline: Loops.Day(Str(d, "deadline")));
        if (id is null)
        {
            // Loops skips a near-identical item for the same person from the same day: map to that one.
            var existing = _loops.Like(direction, person, what);
            if (existing is { } e)
            {
                MapRef(Str(d, "ref"), SyncEntity.Loop, e);
            }
            return new SyncResult(op.Id, SyncStatus.Duplicate, null, existing);
        }
        MapRef(Str(d, "ref"), SyncEntity.Loop, id.Value);
        return new SyncResult(op.Id, SyncStatus.Applied, null, id);
    }

    /// <summary>
    /// Done / won't do / not for me (reason) / reopen, merged like any field, and learned from (Corrections). Agreeing
    /// with a closure Delta made (not mine + confirm) doesn't change the status, so it's applied as is. Either spelling of a
    /// status or reason is read (the phone's older snake_case too).
    /// </summary>
    private SyncResult LoopStatus(SyncOp op, DateTimeOffset at, JsonObject d)
    {
        if (Corrections.Parse(Str(d, "status"), Str(d, "reason")) is not { } change || !Corrections.ValidStatus(change.Status, change.Reason))
        {
            return new SyncResult(op.Id, SyncStatus.Invalid, "bad status");
        }
        if (change is { Status: Agent.LoopStatus.NotMine, Reason: LoopReason.Confirm })
        {
            return Resolve(d["id"], SyncEntity.Loop) is not { } id ? Unresolved(op, d)
                : _corrections.ApplyUserStatus(id, change.Status, change.Reason, "sync") ? new SyncResult(op.Id, SyncStatus.Applied, null, id)
                : new SyncResult(op.Id, SyncStatus.Gone, "deleted on the server", id);
        }
        // One that everyone does: done is this person's part, and leaves the status as it was. There's nothing to merge.
        if (change.Status is Agent.LoopStatus.Done or Agent.LoopStatus.Open && Resolve(d["id"], SyncEntity.Loop) is { } shared
            && _loops.Source(shared)?.Loop is { Doing: LoopDoing.Both, Status: not Agent.LoopStatus.Deleted })
        {
            return new SyncResult(op.Id, _corrections.ApplyUserStatus(shared, change.Status, change.Reason, "sync") ? SyncStatus.Applied : SyncStatus.Gone, null, shared);
        }
        return LoopField(op, at, d, "status", nameof(StoredLoop.Status), v => EnumText.Parse<LoopStatus>(v)?.Name(), l => l.Status.Name(),
            (id, _) => _corrections.ApplyUserStatus(id, change.Status, change.Reason, "sync"));
    }

    /// <summary>A reaction the phone saw (a notification opened, dismissed or replied to). Never merged: a log entry.</summary>
    private SyncResult FeedbackOp(SyncOp op, DateTimeOffset at, JsonObject d)
    {
        var subject = Str(d, "subject");
        if (EnumText.Parse<FeedbackKind>(Str(d, "kind")) is not { } kind || !Feedback.ClientKinds.Contains(kind) || string.IsNullOrWhiteSpace(subject)
            || EnumText.Parse<FeedbackSignal>(Str(d, "signal")) is not { } signal || !Feedback.ClientSignals.Contains(signal))
        {
            return new SyncResult(op.Id, SyncStatus.Invalid, "kind, subject and signal are required");
        }
        _feedback.Record(kind, subject.Trim(), signal, Str(d, "detail"), "phone", at);
        return new SyncResult(op.Id, SyncStatus.Applied);
    }

    /// <summary>A reaction to something the watchtower noticed (an <see cref="InsightAction"/>). Not merged: the latest wins.</summary>
    private SyncResult InsightReact(SyncOp op, JsonObject d)
    {
        if (d["id"] is not JsonValue v || !v.TryGetValue<long>(out var id) || EnumText.Parse<InsightAction>(Str(d, "action")) is not { } action)
        {
            return new SyncResult(op.Id, SyncStatus.Invalid, "id and action (useful, notUseful, dismiss, done, mute) are required");
        }
        return _insights.React(id, action, "phone") ? new SyncResult(op.Id, SyncStatus.Applied, null, id) : new SyncResult(op.Id, SyncStatus.Gone, "no longer there", id);
    }

    /// <param name="canonical">
    /// A value as the server keeps it, from however it was written (the base the phone saw, or the new value): null for none,
    /// and for words that name nothing.
    /// </param>
    /// <param name="current">The loop's value now, the same way.</param>
    private SyncResult LoopField(SyncOp op, DateTimeOffset at, JsonObject d, string key, string field, Func<string?, string?> canonical,
        Func<Loop, string?> current, Func<long, string?, bool> apply)
    {
        var value = Str(d, key);
        if (value is { Length: 0 })
        {
            value = null;
        }
        if (value is not null && canonical(value) is null)
        {
            return new SyncResult(op.Id, SyncStatus.Invalid, $"bad {key}");
        }
        if (Resolve(d["id"], SyncEntity.Loop) is not { } id)
        {
            return Unresolved(op, d);
        }
        if (_loops.Source(id)?.Loop is not { Status: not Agent.LoopStatus.Deleted } loop)
        {
            return new SyncResult(op.Id, SyncStatus.Gone, "deleted on the server", id);
        }
        var baseValue = d["base"] is JsonObject b && b.ContainsKey(key) ? Norm(canonical((string?)b[key])) : "?";
        return Decide(SyncEntity.Loop, id, field, Norm(current(loop)), baseValue, Norm(value is null ? null : canonical(value)), at) switch
        {
            Choice.Same => new SyncResult(op.Id, SyncStatus.Duplicate, null, id),
            Choice.KeepServer => new SyncResult(op.Id, SyncStatus.KeptServer, "changed later on the server", id),
            _ => Stamped(apply(id, value), SyncEntity.Loop, id, at, [field], op, id),
        };

        static string Norm(string? s) => string.IsNullOrEmpty(s) ? "" : s;
    }

    // ---- the shopping list ---------------------------------------------------------------

    /// <summary>Something put on the list on the phone (offline or not). One already on it is updated instead.</summary>
    private SyncResult ShoppingAdd(SyncOp op, DateTimeOffset at, JsonObject d)
    {
        if (Str(d, "name")?.Trim() is not { Length: > 0 } name)
        {
            return new SyncResult(op.Id, SyncStatus.Invalid, "name is required");
        }
        var reference = Str(d, "ref");
        var (item, merged) = _shopping.Add(name, Str(d, "quantity"), Str(d, "note"), Str(d, "store"), ShoppingSource.Phone, at, reference);
        MapRef(reference, SyncEntity.Shopping, item.Id);
        return new SyncResult(op.Id, merged ? SyncStatus.Merged : SyncStatus.Applied, null, item.Id);
    }

    /// <summary>
    /// Bought, taken off, back on, or edited on the phone. Not merged field by field: the list is small and the latest change is
    /// what the user meant (checking something off in the store wins over nothing). Null from apply: the change was invalid.
    /// </summary>
    private SyncResult ShoppingChange(SyncOp op, JsonObject d, Func<long, bool?> apply)
    {
        if (Resolve(d["id"], SyncEntity.Shopping) is not { } id)
        {
            return Unresolved(op, d);
        }
        return apply(id) switch
        {
            null => new SyncResult(op.Id, SyncStatus.Invalid, "status must be open, bought or removed"),
            true => new SyncResult(op.Id, SyncStatus.Applied, null, id),
            false => new SyncResult(op.Id, SyncStatus.Gone, "not on the list any more", id),
        };
    }

    private static SyncResult Applied(SyncOp op, Action apply)
    {
        apply();
        return new SyncResult(op.Id, SyncStatus.Applied);
    }

    // ---- lists and reminders (Home Assistant) -----------------------------------------

    private async Task<SyncResult> TodoAddAsync(SyncOp op, JsonObject d, CancellationToken ct)
    {
        var item = Str(d, "item")?.Trim();
        var list = Str(d, "list")?.Trim().ToLowerInvariant() ?? "";
        if (string.IsNullOrEmpty(item) || !_options.TodoLists.TryGetValue(list, out var entity))
        {
            return new SyncResult(op.Id, SyncStatus.Invalid, $"item and a known list ({string.Join(", ", _options.TodoLists.Keys)}) are required");
        }
        var data = new JsonObject { ["entity_id"] = entity, ["item"] = item };
        if (Str(d, "description") is { Length: > 0 } description)
        {
            data["description"] = description;
        }
        if (Str(d, "due") is { Length: > 0 } due && DateTime.TryParse(due, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
        {
            if (due.Length > 10)
            {
                data["due_datetime"] = dt.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
            }
            else
            {
                data["due_date"] = dt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            }
        }
        await _ha.CallServiceAsync("todo", "add_item", data, ct: ct);  // throws → failed, sent again later
        return new SyncResult(op.Id, SyncStatus.Applied);
    }

    /// <summary>
    /// A reminder set offline. The phone already scheduled its own alarm or notification for it, so
    /// this only adds it to the Reminders list (not the phone_remind script, which would set a second alarm).
    /// </summary>
    private async Task<SyncResult> ReminderAddAsync(SyncOp op, JsonObject d, CancellationToken ct)
    {
        var task = Str(d, "task")?.Trim();
        var when = Str(d, "when");
        if (string.IsNullOrEmpty(task) || when is null
            || !DateTime.TryParse(when, CultureInfo.InvariantCulture, DateTimeStyles.None, out var due))
        {
            return new SyncResult(op.Id, SyncStatus.Invalid, "task and when (YYYY-MM-DD HH:MM) are required");
        }
        if (!_options.TodoLists.TryGetValue("reminders", out var entity))
        {
            return new SyncResult(op.Id, SyncStatus.Applied, "no reminders list configured");
        }
        await _ha.CallServiceAsync("todo", "add_item", new JsonObject
        {
            ["entity_id"] = entity, ["item"] = task,
            ["due_datetime"] = due.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
        }, ct: ct);
        return new SyncResult(op.Id, SyncStatus.Applied);
    }

    // ---- the conversation -------------------------------------------------------------

    /// <summary>
    /// An exchange the phone answered itself (on-device model, or Claude directly). It joins the one
    /// conversation at the time it happened; questions the phone couldn't answer aren't sent.
    /// </summary>
    private async Task<SyncResult> ExchangeAsync(SyncOp op, DateTimeOffset at, JsonObject d, CancellationToken ct)
    {
        var question = Str(d, "question")?.Trim();
        var answer = Str(d, "answer")?.Trim();
        if (string.IsNullOrEmpty(question) || string.IsNullOrEmpty(answer))
        {
            return new SyncResult(op.Id, SyncStatus.Invalid, "question and answer are required");
        }
        var source = Str(d, "source") is { Length: > 0 } s ? s : "offline";
        var tools = StrList(d, "tools") ?? [];
        await _threadLock.Gate.WaitAsync(ct);
        try
        {
            // The same rule as asking: a long quiet gap before it starts a new topic.
            if (_thread.LastMessageTime() is { } last && at - last > TimeSpan.FromHours(_options.TopicIdleHours)
                && _thread.CloseOpenTopic() is long idle)
            {
                _topics.QueuePackage(idle);
            }
            var topic = _thread.OpenTopicId();
            var id = _thread.AddExchange(topic, question, answer, tools, source, at);
            return new SyncResult(op.Id, SyncStatus.Applied, null, id);
        }
        finally
        {
            _threadLock.Gate.Release();
        }
    }

    /// <summary>
    /// "New topic" tapped on the phone (also before the first question of a fresh chat screen):
    /// closes the open topic, unless something was said after the tap (on the watch, or a brief),
    /// which then belongs to the new subject anyway.
    /// </summary>
    private async Task<SyncResult> TopicNewAsync(SyncOp op, DateTimeOffset at, CancellationToken ct)
    {
        await _threadLock.Gate.WaitAsync(ct);
        try
        {
            if (_thread.LastMessageTime() is { } last && last > at)
            {
                return new SyncResult(op.Id, SyncStatus.KeptServer, "the conversation went on after the tap");
            }
            if (_thread.CloseOpenTopic() is long closed)
            {
                _topics.QueuePackage(closed);
                return new SyncResult(op.Id, SyncStatus.Applied, null, closed);
            }
            return new SyncResult(op.Id, SyncStatus.Duplicate, "no open topic with messages");
        }
        finally
        {
            _threadLock.Gate.Release();
        }
    }

    /// <summary>Claude calls the phone made itself, so they count toward the day's budget.</summary>
    private SyncResult Usage(SyncOp op, DateTimeOffset at, JsonObject d)
    {
        var model = Str(d, "model") ?? "unknown";
        var tz = TimeZoneInfo.FindSystemTimeZoneById(_options.You.TimeZone);
        // An app from before efforts were kept says none: that's not knowing, not the default.
        var effort = d.ContainsKey("effort") ? ModelCall.EffortOf(Str(d, "effort")) : CallEffort.Unknown;
        _store.AddUsage(TimeZoneInfo.ConvertTime(at, tz).DateTime, new ModelCall(Store.Jobs.Phone, ModelEngine.Claude, model, effort,
            Long(d, "input"), Long(d, "output"), Long(d, "cacheRead"), Long(d, "cacheWrite"), Long(d, "searches"), Long(d, "elapsedMs")), UsageKind.Chat);
        return new SyncResult(op.Id, SyncStatus.Applied);
    }

    // ---- merge rules ------------------------------------------------------------------

    [System.Text.Json.Serialization.JsonConverter(typeof(CamelCaseEnum<Choice>))]

    private enum Choice { Same, Apply, KeepServer }

    /// <summary>
    /// One field: the phone's value goes in if the server still has what the phone saw, or if the
    /// phone's change is later than the server's last change to that field.
    /// </summary>
    private Choice Decide(SyncEntity entity, long id, string field, string? server, string? baseValue, string mine, DateTimeOffset at)
    {
        if (server is not null && server == mine)
        {
            return Choice.Same;
        }
        if (server is not null && baseValue is not null && server == baseValue)
        {
            return Choice.Apply;
        }
        // Both sides changed it (or the phone didn't say what it saw): the later change wins.
        return Clock(entity, id, field) is { } modified && modified > at ? Choice.KeepServer : Choice.Apply;
    }

    /// <summary>Deleting: unless the server changed the item after the phone deleted it.</summary>
    private SyncResult Delete(SyncOp op, DateTimeOffset at, JsonObject d, SyncEntity entity, Func<long, bool> exists, Func<long, bool> delete)
    {
        if (Resolve(d["id"], entity) is not { } id)
        {
            return Unresolved(op, d);
        }
        if (!exists(id))
        {
            return new SyncResult(op.Id, SyncStatus.Duplicate, "already deleted", id);
        }
        if (LastChange(entity, id) is { } modified && modified > at)
        {
            return new SyncResult(op.Id, SyncStatus.KeptServer, "changed on the server after it was deleted on the phone", id);
        }
        return delete(id) ? new SyncResult(op.Id, SyncStatus.Applied, null, id) : new SyncResult(op.Id, SyncStatus.Gone, null, id);
    }

    private SyncResult Stamped(bool ok, SyncEntity entity, long id, DateTimeOffset at, string[] fields, SyncOp op, long serverId)
    {
        if (!ok)
        {
            return new SyncResult(op.Id, SyncStatus.Gone, null, serverId);
        }
        Stamp(entity, id, at, fields);
        return new SyncResult(op.Id, SyncStatus.Applied, null, serverId);
    }

    /// <summary>The trigger stamped the change with the time it was applied; it happened when the user made it.</summary>
    private void Stamp(SyncEntity entity, long id, DateTimeOffset at, IEnumerable<string> fields)
    {
        using var db = Db();
        foreach (var field in fields)
        {
            SyncsAttribute.Check(entity, field);
            if (db.FieldChanges.Find(entity, id, field) is { } change)
            {
                change.Modified = at;
            }
            else
            {
                db.FieldChanges.Add(new FieldChange { Entity = entity, ItemId = id, Field = field, Modified = at });
            }
        }
        db.SaveChanges();
    }

    private DateTimeOffset? Clock(SyncEntity entity, long id, string field)
    {
        SyncsAttribute.Check(entity, field);
        using var db = Db();
        return db.FieldChanges.Find(entity, id, field)?.Modified;
    }

    private DateTimeOffset? LastChange(SyncEntity entity, long id)
    {
        using var db = Db();
        return db.FieldChanges.Where(c => c.Entity == entity && c.ItemId == id).AsEnumerable().Select(c => (DateTimeOffset?)c.Modified).Max();
    }

    // ---- ids made offline -------------------------------------------------------------

    /// <summary>A server id (number), or a "local:..." ref the phone made, once its item exists here.</summary>
    private long? Resolve(JsonNode? node, SyncEntity entity)
    {
        if (node is not JsonValue value)
        {
            return null;
        }
        if (value.TryGetValue<long>(out var n))
        {
            return n;
        }
        if (!value.TryGetValue<string>(out var s) || string.IsNullOrWhiteSpace(s))
        {
            return null;
        }
        if (long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out n))
        {
            return n;
        }
        using var db = Db();
        return db.SyncRefs.Where(r => r.Ref == s && r.Entity == entity).Select(r => (long?)r.ServerId).FirstOrDefault();
    }

    /// <summary>A change to an item made offline whose creation hasn't arrived (or failed): keep it for later.</summary>
    private static SyncResult Unresolved(SyncOp op, JsonObject d) =>
        d["id"] is JsonValue v && v.TryGetValue<string>(out var s) && s.StartsWith("local:", StringComparison.Ordinal)
            ? new SyncResult(op.Id, SyncStatus.Failed, "its item hasn't been created yet")
            : new SyncResult(op.Id, SyncStatus.Invalid, "id is required");

    private void MapRef(string? reference, SyncEntity entity, long id)
    {
        if (string.IsNullOrWhiteSpace(reference))
        {
            return;
        }
        using var db = Db();
        if (db.SyncRefs.Find(reference) is { } known)
        {
            (known.Entity, known.ServerId) = (entity, id);
        }
        else
        {
            db.SyncRefs.Add(new SyncRef { Ref = reference, Entity = entity, ServerId = id });
        }
        db.SaveChanges();
    }

    /// <summary>Every ref made offline and the server id it became (the phone uses this to update what it shows).</summary>
    public Dictionary<string, long> RefMap(IEnumerable<string> refs)
    {
        var wanted = refs.Distinct().ToList();
        using var db = Db();
        return db.SyncRefs.Where(r => wanted.Contains(r.Ref)).ToDictionary(r => r.Ref, r => r.ServerId);
    }

    // ---- replay -----------------------------------------------------------------------

    private SyncResult? Done(string opId)
    {
        using var db = Db();
        return db.SyncedOps.AsNoTracking().FirstOrDefault(o => o.OpId == opId)?.ToResult();
    }

    private void Record(string device, SyncOp op, SyncResult result)
    {
        using var db = Db();
        var done = db.SyncedOps.Find(op.Id) ?? db.SyncedOps.Add(new SyncedOp { OpId = op.Id }).Entity;
        (done.Device, done.Kind, done.At, done.Applied, done.Status, done.Note, done.ServerId) =
            (device, op.Kind, op.At, DateTimeOffset.UtcNow, result.Status, result.Note, result.ServerId);
        db.SaveChanges();
    }

    // ---- helpers ----------------------------------------------------------------------

    private LocalDb Db() => LocalDb.Open(_options);

    /// <summary>A field as words, for a note the user reads ("open items").</summary>
    private static string Words(string field) => string.Concat(field.Select((c, i) => char.IsUpper(c) && i > 0 ? " " + char.ToLowerInvariant(c) : char.ToLowerInvariant(c).ToString()));

    private static bool Same(string a, string b) => string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);

    private static bool SameList(IReadOnlyList<string> a, IReadOnlyList<string> b) => a.Count == b.Count && a.Zip(b).All(p => Same(p.First, p.Second));

    private static string? Str(JsonObject d, string key) => d[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static bool? Bool(JsonObject d, string key) => d[key] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : null;

    private static long Long(JsonObject d, string key) => d[key] is JsonValue v && v.TryGetValue<long>(out var n) ? n : 0;

    private static List<string>? StrList(JsonObject d, string key) =>
        d[key] is JsonArray a ? a.Select(x => x is JsonValue v && v.TryGetValue<string>(out var s) ? s : null).OfType<string>().ToList() : null;

    private static string? BaseStr(JsonObject d, string key) => d["base"] is JsonObject b ? Str(b, key) : null;

    private static List<string>? BaseList(JsonObject d, string key) => d["base"] is JsonObject b ? StrList(b, key) : null;
}
