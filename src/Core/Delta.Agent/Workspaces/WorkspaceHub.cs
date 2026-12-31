using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Delta.Agent;
using Delta.Agent.Data;
using Delta.Sealing;
using Microsoft.EntityFrameworkCore;

namespace Delta.Workspaces;

/// <summary>A question waiting for a workspace to pick it up; a job (<see cref="WorkspaceJob"/>) when Delta's code asked it.</summary>
public sealed record PendingAsk(string Id, string Question, string At, WorkspaceJob? Job = null, WorkspaceCall? Call = null);

/// <summary>
/// A call (docs/orchestrator.md, the protocol): <c>tool</c> (chat runs one of an Open workspace's tools), <c>tools</c> (which
/// it has), <c>gather</c> (search its own text: scores, and passages, plain from an Open one and sealed from a Sealed one),
/// <c>fetch</c> (raw content for one item, Open only). Answered with a result (<see cref="SpokeAnswer.Result"/>), not a model.
/// </summary>
public sealed record WorkspaceCall(string Op, System.Text.Json.Nodes.JsonObject Input)
{
    public static readonly string[] Ops = ["tool", "tools", "gather", "fetch", "labels", "judge", "page"];
}

/// <summary>
/// A job (docs/orchestrator.md, the protocol's <c>job</c>): "work this out with what you have": a conflict's detail, its part
/// of a brief, its side of a trip. Delta's code writes the question (never a model); <see cref="Given"/> is what it sends for
/// the job, each part one the workspace may receive (an "in" part: busy, titles…), checked on both sides. Answered like an
/// ask: cleaned for Delta and sealed for the user's devices.
/// </summary>
public sealed record WorkspaceJob(string Kind, System.Text.Json.Nodes.JsonObject Given)
{
    /// <summary>Only the parts <paramref name="settings"/> let in (an "in" part each); the rest are dropped.</summary>
    public WorkspaceJob For(WorkspaceSettings settings)
    {
        var kept = new System.Text.Json.Nodes.JsonObject();
        foreach (var (part, value) in Given)
        {
            if (WorkspaceSettings.InParts.Contains(part) && settings.Receives(part))
            {
                kept[part] = value?.DeepClone();
            }
        }
        return this with { Given = kept };
    }
}

/// <summary>What came back from a workspace: the cleaned part for Delta's model and the ref of the sealed part (if any).</summary>
public sealed record WorkspaceAnswer(string ForDelta, string? Ref, string? Problem, System.Text.Json.Nodes.JsonNode? Result = null);

/// <summary>A workspace's answer, as the workspace sends it (signed: <see cref="SealFormat.SpokeStatement"/>).</summary>
/// <param name="Result">A call's result (JSON text): anything from an Open workspace, structure only from a Sealed one.</param>
public sealed record SpokeAnswer(string Id, string At, string ForDelta, SealedEnvelope? Sealed, string Sig, string? Result = null)
{
    /// <summary>What the workspace signs for an answer.</summary>
    public static string Body(string forDelta, string? @ref, string? result) =>
        result is null ? $"{forDelta}\n{@ref ?? ""}" : $"{forDelta}\n{@ref ?? ""}\n{result}";
}

/// <summary>A workspace's link to Delta: the paired device it connects as, when it was last there, and its settings.</summary>
public sealed record WorkspaceLink(string Name, long DeviceId, DateTimeOffset Registered, DateTimeOffset? LastSeen, string? SettingsJson, KeySignature? SettingsSignature,
    string? AgreePub = null, string? AgreeSig = null, string? MatchKeyId = null);

/// <summary>
/// Delta's side of the workspaces (docs/workspaces.md, "Hub and spoke"). Each workspace pairs like a device, can call only
/// the /api/spoke endpoints, and connects outward: it long-polls for questions (<see cref="NextAsync"/>) and posts its signed
/// answers (<see cref="Answer"/>). Delta passes the cleaned part to its model, keeps the sealed part as ciphertext, and keeps
/// the settings the user signed on a device for the workspace to check.
/// </summary>
public sealed partial class WorkspaceHub : Delta.Agent.Compartments.ICompartmentDirectory, Delta.Agent.Picture.ICommandQueue
{
    /// <summary>How long a chat question waits for a workspace's answer (the workspace runs its own agent and the cleaner).</summary>
    public static readonly TimeSpan AnswerWait = TimeSpan.FromMinutes(2);

    /// <summary>A workspace that hasn't polled for this long counts as offline.</summary>
    public static readonly TimeSpan OnlineWithin = TimeSpan.FromSeconds(75);

    /// <summary>
    /// How long a workspace that has just connected (or reconnected, after either end restarted) gets to say what it's doing:
    /// it publishes its picture about once a minute, so until then Delta can't tell that it's reading.
    /// </summary>
    public static readonly TimeSpan SettleWithin = TimeSpan.FromMinutes(3);

    /// <summary>How long one poll waits for a question before answering "nothing".</summary>
    public static readonly TimeSpan PollWait = TimeSpan.FromSeconds(25);

    public const int MaxForDelta = 2000;

    private readonly DeltaOptions _options;
    private readonly string _inbound;
    private readonly SealedStore _sealed;
    private readonly KeyDirectory _keys;
    private readonly ILogger<WorkspaceHub> _log;
    private readonly ConcurrentDictionary<string, ConcurrentQueue<(PendingAsk Ask, DateTimeOffset Queued)>> _queues = new();
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _signals = new();
    private readonly ConcurrentDictionary<string, (string Workspace, TaskCompletionSource<WorkspaceAnswer> Answer)> _waiting = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset> _polled = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset> _written = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset> _since = new();  // when each came online this time

    /// <summary>When Delta began listening for its workspaces (before then it can't have heard from any).</summary>
    public DateTimeOffset Listening { get; } = DateTimeOffset.UtcNow;

    public WorkspaceHub(DeltaOptions options, SealedStore sealedStore, KeyDirectory keys, ILogger<WorkspaceHub> log)
    {
        _sealed = sealedStore;
        _keys = keys;
        _log = log;
        _options = options;
        _inbound = options.DataPath("workspace-inbound");
        Directory.CreateDirectory(_inbound);
    }

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,31}$")]
    public static partial Regex NamePattern();

    // ---- the link ------------------------------------------------------------------------------------------------------

    public IReadOnlyList<WorkspaceLink> Links()
    {
        using var db = Db();
        return [.. db.WorkspaceLinks.AsNoTracking().OrderBy(l => l.Name).AsEnumerable().Select(l => l.ToLink())];
    }

    public WorkspaceLink? Link(string name) => Links().FirstOrDefault(l => l.Name == name);

    bool Delta.Agent.Picture.ICommandQueue.Has(string workspace) => Link(workspace) is not null;

    /// <summary>Something waits for the workspace (a command): its poll answers now.</summary>
    public void Wake(string workspace) => _signals.GetOrAdd(workspace, _ => new SemaphoreSlim(0)).Release();

    /// <summary>The workspaces paired with Delta, and which are Open (for what Delta's model may see).</summary>
    public IEnumerable<Delta.Agent.Compartments.LinkedCompartment> Linked() =>
        Links().Select(l => new Delta.Agent.Compartments.LinkedCompartment(l.Name, SettingsOf(l.Name).Open));

    /// <summary>The workspace a paired device is (null: it isn't one, or hasn't registered yet).</summary>
    public string? NameOf(long deviceId) => Links().FirstOrDefault(l => l.DeviceId == deviceId)?.Name;

    public bool Online(string name) => _polled.TryGetValue(name, out var at) && DateTimeOffset.UtcNow - at < OnlineWithin;

    /// <summary>Whether it came online less than <see cref="SettleWithin"/> before <paramref name="now"/> (false: offline).</summary>
    public bool Settling(string name, DateTimeOffset now) =>
        _polled.TryGetValue(name, out var polled) && now - polled < OnlineWithin && _since.TryGetValue(name, out var since) && now - since < SettleWithin;

    /// <summary>
    /// A workspace's identity, from the device it paired as, signed with its own key. A new key means it has to be approved
    /// again on a device. A name already taken by another paired device is refused: remove that workspace first.
    /// </summary>
    /// <param name="takeOver">The pairing was made for this workspace by name (a new code after the old pairing was lost): it
    /// replaces the old pairing, which the caller then ends.</param>
    /// <param name="matchKeyId">The id of the match key it has (<see cref="Delta.Agent.Picture.MatchTokens.IdOf"/>), so a device can send it the current one.</param>
    public string? Register(long deviceId, string name, string signPub, string at, string sig, string? agreePub = null, string? agreeSig = null,
        bool takeOver = false, string? matchKeyId = null)
    {
        if (!NamePattern().IsMatch(name))
        {
            return "A workspace's name is lowercase letters, digits and dashes (up to 32).";
        }
        if (name == Delta.Agent.Compartments.Owners.Delta)
        {
            return "\"delta\" is Delta's own: name the workspace something else.";
        }
        if (!DateTimeOffset.TryParse(at, out var when) || (DateTimeOffset.UtcNow - when).Duration() > TimeSpan.FromMinutes(10))
        {
            return "The registration's time is off by more than 10 minutes: check the clock.";
        }
        if (!SealFormat.Verify(signPub, SealFormat.SpokeStatement(name, "register", name, at, signPub), sig))
        {
            return "The registration isn't signed by that key.";
        }
        if (agreePub is not null && (agreeSig is null || !SealFormat.Verify(signPub, SealFormat.WorkspaceAgreeStatement(name, agreePub), agreeSig)))
        {
            return "Its receiving key isn't signed by its identity key.";
        }
        if (Link(name) is { } existing && existing.DeviceId != deviceId && !takeOver)
        {
            return $"\"{name}\" is already another paired workspace. Remove it on Delta's website (Settings → its page → Advanced) first.";
        }
        if (NameOf(deviceId) is { } other && other != name)
        {
            return $"This pairing is already the \"{other}\" workspace.";
        }
        if (_sealed.Workspace(name) is not { } known || known.SignPub != signPub)
        {
            _sealed.AddWorkspace(name, signPub);  // waits for approval on a device
            _log.LogInformation("Workspace {Name} registered a new key; it waits for approval.", name);
        }
        using var db = Db();
        var link = db.WorkspaceLinks.Find(name)
            ?? db.WorkspaceLinks.Add(new StoredWorkspaceLink { Name = name, Registered = DateTimeOffset.UtcNow }).Entity;
        link.DeviceId = deviceId;
        if (agreePub is not null)
        {
            (link.AgreePub, link.AgreeSig) = (agreePub, agreeSig);
        }
        link.MatchKeyId = matchKeyId;
        db.SaveChanges();
        return null;
    }

    /// <summary>Removes a workspace: its link and settings, its identity and everything it sealed. Its pairing is ended by the caller.</summary>
    public long? Remove(string name)
    {
        var link = Link(name);
        using (var db = Db())
        {
            db.WorkspaceLinks.Where(l => l.Name == name).ExecuteDelete();
        }
        _sealed.RemoveWorkspace(name);
        _queues.TryRemove(name, out _);
        foreach (var item in Inbound(name))
        {
            InboundDone(name, item.Id);
        }
        foreach (var (id, w) in _waiting.Where(w => w.Value.Workspace == name).ToList())
        {
            if (_waiting.TryRemove(id, out _))
            {
                w.Answer.TrySetResult(new WorkspaceAnswer("", null, "The workspace was removed."));
            }
        }
        return link?.DeviceId;
    }

    // ---- settings ------------------------------------------------------------------------------------------------------

    /// <summary>The settings the user signed on a device (the exact text the device signed), or the defaults unsigned.</summary>
    public (string Json, KeySignature? Signature) Settings(string name) =>
        Link(name) is { SettingsJson: { } json } link ? (json, link.SettingsSignature) : (WorkspaceSettings.Default.ToJson(), null);

    public WorkspaceSettings SettingsOf(string name) => WorkspaceSettings.Parse(Settings(name).Json) ?? WorkspaceSettings.Default;

    /// <summary>New settings, signed by an approved device; the workspace checks the signature again before taking a loosening.</summary>
    public string? SaveSettings(string name, string json, KeySignature signature)
    {
        if (Link(name) is null)
        {
            return "There's no such workspace.";
        }
        if (WorkspaceSettings.Parse(json) is not { } proposed)
        {
            return "Those settings aren't readable.";
        }
        if (_keys.OwnerPub is not { } owner || !SealFormat.SettingsSigned(name, json, signature, _keys.ValidKeys(), owner))
        {
            return "The settings aren't signed by an approved device.";
        }
        // The workspace takes signed settings only when they're newer than the ones it has (HubLink.Consider): older ones kept
        // here would never reach it, so they're refused now, where the device can say so.
        if (Settings(name).Json is { } kept && WorkspaceSettings.Parse(kept) is { } current && proposed.Version <= current.Version
            && current.Version > 0)
        {
            return "These settings are older than the ones in force (changed on another device since?): open them again and change them there.";
        }
        using (var db = Db())
        {
            var link = db.WorkspaceLinks.Find(name)!;
            (link.Settings, link.SettingsSignature) = (json, signature);
            db.SaveChanges();
        }
        Wake(name);  // its waiting poll answers now, with the new time, and it takes them
        return null;
    }

    // ---- asking ------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Gives a workspace a job and waits for its answer: <paramref name="given"/> keeps only the parts its settings let in.
    /// </summary>
    public Task<WorkspaceAnswer> JobAsync(string name, string kind, string question, System.Text.Json.Nodes.JsonObject given, CancellationToken ct) =>
        AskAsync(name, question, ct, new WorkspaceJob(kind, given).For(SettingsOf(name)));

    /// <summary>A call on a workspace (<see cref="WorkspaceCall"/>): its result, or why there isn't one.</summary>
    public Task<WorkspaceAnswer> CallAsync(string name, string op, System.Text.Json.Nodes.JsonObject input, CancellationToken ct, TimeSpan? wait = null)
    {
        if (op is "page" or "tool" or "guest" && ChangeScope.ToJson() is { } by)
        {
            input["by"] = by;  // who's asking, for the workspace's own change log
        }
        return AskAsync(name, op, ct, call: new WorkspaceCall(op, input), wait: wait);
    }

    /// <summary>How long a gather waits for each workspace (they search at once).</summary>
    public static readonly TimeSpan GatherWait = TimeSpan.FromSeconds(30);

    /// <summary>Searches every connected workspace's own text at once: each one's result, or why there isn't one.</summary>
    public async Task<IReadOnlyList<(string Workspace, WorkspaceAnswer Answer)>> GatherAsync(string query, int max, CancellationToken ct)
    {
        var online = Links().Select(l => l.Name).Where(Online).ToList();
        var answers = await Task.WhenAll(online.Select(name =>
            CallAsync(name, "gather", new System.Text.Json.Nodes.JsonObject { ["query"] = query, ["max"] = max }, ct, GatherWait)));
        return [.. online.Zip(answers)];
    }

    /// <summary>Asks a workspace and waits for its answer (or says why there isn't one).</summary>
    public async Task<WorkspaceAnswer> AskAsync(string name, string question, CancellationToken ct, WorkspaceJob? job = null, WorkspaceCall? call = null,
        TimeSpan? wait = null)
    {
        if (Link(name) is not { } link)
        {
            var known = Links().Select(l => l.Name).ToList();
            return new WorkspaceAnswer("", null, known.Count == 0 ? "No workspaces are set up." : $"There's no workspace \"{name}\" (there's {string.Join(", ", known)}).");
        }
        if (!Online(name))
        {
            return new WorkspaceAnswer("", null, $"The {name} workspace isn't connected right now"
                + (link.LastSeen is { } seen ? $" (last there {seen.ToLocalTime():ddd MMM d, h:mm tt})." : "."));
        }
        var ask = new PendingAsk(Guid.NewGuid().ToString("N")[..16], question.Trim(), SealFormat.Now(), job, call);
        var answer = new TaskCompletionSource<WorkspaceAnswer>(TaskCreationOptions.RunContinuationsAsynchronously);
        _waiting[ask.Id] = (name, answer);
        _queues.GetOrAdd(name, _ => new()).Enqueue((ask, DateTimeOffset.UtcNow));
        _signals.GetOrAdd(name, _ => new SemaphoreSlim(0)).Release();
        try
        {
            return await answer.Task.WaitAsync(wait ?? AnswerWait, ct);
        }
        catch (TimeoutException)
        {
            var waited = wait ?? AnswerWait;
            return new WorkspaceAnswer("", null, $"The {name} workspace didn't answer within "
                + (waited.TotalMinutes >= 1 ? $"{waited.TotalMinutes:0} minutes." : $"{waited.TotalSeconds:0} seconds."));
        }
        finally
        {
            _waiting.TryRemove(ask.Id, out _);
            _handedBoot.TryRemove(ask.Id, out _);
        }
    }

    /// <summary>The questions waiting for a workspace; waits a while for one when there are none (the workspace's long poll).</summary>
    public async Task<IReadOnlyList<PendingAsk>> NextAsync(string name, CancellationToken ct)
    {
        Seen(name);
        var signal = _signals.GetOrAdd(name, _ => new SemaphoreSlim(0));
        var asks = Drain(name);
        if (asks.Count == 0 && !HasInbound(name))
        {
            try
            {
                await signal.WaitAsync(PollWait, ct);
            }
            catch (OperationCanceledException)
            {
                return [];
            }
            if (ct.IsCancellationRequested)
            {
                signal.Release();  // woken for a question, but the poll has gone: the next one takes it
                return [];
            }
            asks = Drain(name);
        }
        Seen(name);
        return asks;
    }

    private List<PendingAsk> Drain(string name)
    {
        var list = new List<PendingAsk>();
        if (_queues.TryGetValue(name, out var queue))
        {
            while (queue.TryDequeue(out var item))
            {
                if (DateTimeOffset.UtcNow - item.Queued < AnswerWait && _waiting.ContainsKey(item.Ask.Id))
                {
                    Handed(name, item.Ask.Id);
                    list.Add(item.Ask);
                }
            }
        }
        return list;
    }

    /// <summary>
    /// Heard from it now. Its LastSeen is written at most once a minute, counted from the last write (counted from the last
    /// poll, a workspace that kept polling was never written again, and looked long gone after a restart).
    /// <paramref name="at"/>: when, if not now (for tests).
    /// </summary>
    public void Seen(string name, DateTimeOffset? at = null)
    {
        var now = at ?? DateTimeOffset.UtcNow;
        if (!_written.TryGetValue(name, out var written) || now - written > TimeSpan.FromMinutes(1))
        {
            using (var db = Db())
            {
                db.WorkspaceLinks.Where(l => l.Name == name).ExecuteUpdate(s => s.SetProperty(l => l.LastSeen, now));
            }
            _written[name] = now;
        }
        // Back after being offline (or heard from for the first time since Delta started): it's only just come online.
        if (!_polled.TryGetValue(name, out var last) || now - last >= OnlineWithin)
        {
            _since[name] = now;
        }
        _polled[name] = now;
    }

    /// <summary>
    /// A workspace's answer: signed by its key, for a question it was asked. The sealed part is kept (ciphertext only); the
    /// cleaned part is checked again for what may never cross. An answer to a question nobody is waiting for any more is still
    /// taken, so a resent one isn't refused.
    /// </summary>
    public string? Answer(string name, SpokeAnswer answer)
    {
        if (_sealed.Workspace(name) is not { } ws)
        {
            return "This workspace isn't registered.";
        }
        var forDelta = (answer.ForDelta ?? "").Trim();
        var body = SpokeAnswer.Body(forDelta, answer.Sealed?.Ref, answer.Result);
        if (!SealFormat.Verify(ws.SignPub, SealFormat.SpokeStatement(name, "answer", answer.Id, answer.At, body), answer.Sig))
        {
            return "The answer isn't signed by the workspace's key.";
        }
        if (forDelta.Length > MaxForDelta)
        {
            return "The answer for Delta is too long.";
        }
        if (WorkspaceGate.Structural(forDelta) is { Count: > 0 } held)
        {
            _log.LogWarning("Workspace {Name} sent an answer with {Held}: refused.", name, string.Join(", ", held));
            return $"The answer for Delta has {string.Join(", ", held)}.";
        }
        System.Text.Json.Nodes.JsonNode? result = null;
        if (answer.Result is { } resultText)
        {
            if (resultText.Length > MaxResult)
            {
                return "The result is too long.";
            }
            try
            {
                result = System.Text.Json.Nodes.JsonNode.Parse(resultText);
            }
            catch (System.Text.Json.JsonException)
            {
                return "The result isn't JSON.";
            }
            // A Sealed workspace's result is structure only (kinds, times, counts, scores): its content goes sealed.
            if (!SettingsOf(name).Open && !StructureOnly(result))
            {
                _log.LogWarning("Workspace {Name} sent a result with content: refused.", name);
                return "A Sealed workspace's result may hold only structure (kinds, times, counts, scores).";
            }
        }
        string? @ref = null;
        if (answer.Sealed is { } envelope)
        {
            if (_sealed.Put(envelope, _keys) is { } problem)
            {
                return problem;
            }
            @ref = envelope.Ref;
        }
        if (_waiting.TryGetValue(answer.Id, out var waiting) && waiting.Workspace == name)
        {
            waiting.Answer.TrySetResult(new WorkspaceAnswer(forDelta, @ref, null, result));
        }
        return null;
    }

    /// <summary>The longest result taken (a tool's output, passages, one item's content, a page or a chunk of its file).</summary>
    public const int MaxResult = 2_000_000;

    /// <summary>
    /// Whether <paramref name="node"/> holds only structure: numbers, true or false, times, and short lowercase kinds
    /// ("note", "message"). No names, addresses or text.
    /// </summary>
    public static bool StructureOnly(System.Text.Json.Nodes.JsonNode? node) => node switch
    {
        null => true,
        System.Text.Json.Nodes.JsonObject o => o.Count <= 200 && o.All(p => KindPattern().IsMatch(p.Key) && StructureOnly(p.Value)),
        System.Text.Json.Nodes.JsonArray a => a.Count <= 200 && a.All(StructureOnly),
        System.Text.Json.Nodes.JsonValue v when v.TryGetValue<string>(out var s) =>
            StructureWords.Contains(s) || (s.Length <= 40 && char.IsAsciiDigit(s.FirstOrDefault()) && DateTimeOffset.TryParse(s, System.Globalization.CultureInfo.InvariantCulture, out _)),
        System.Text.Json.Nodes.JsonValue v => v.GetValueKind() is System.Text.Json.JsonValueKind.Number or System.Text.Json.JsonValueKind.True
            or System.Text.Json.JsonValueKind.False or System.Text.Json.JsonValueKind.Null,
        _ => false,
    };

    /// <summary>The words a structure-only value may be: kinds of item and of passage.</summary>
    public static readonly IReadOnlySet<string> StructureWords = new HashSet<string>(
        [.. Delta.Agent.Picture.RecordKinds.All, "email", "text", "voicemail", "meeting", "conversation", "document", "photo", "sent", "received"],
        StringComparer.Ordinal);

    [GeneratedRegex("^[a-z][a-zA-Z]{0,23}$")]
    private static partial Regex KindPattern();

    private DeltaDb Db() => DeltaDb.Open(_options);
}
