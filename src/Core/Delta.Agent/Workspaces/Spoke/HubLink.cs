using System.Net;
using Delta.Sealing;

namespace Delta.Workspaces.Spoke;

/// <summary>
/// The workspace's connection to Delta, outward only: registers its identity, keeps the key directory and its settings up to
/// date, long-polls for questions, answers each one (<see cref="WorkspaceAgent"/>) and sends the answers through the outbox
/// until Delta takes them. A shared workspace has one for each member's Delta too (<see cref="Member"/>), which takes nothing
/// from it but what they ask, and what waits for them (<see cref="HandOver"/>): the settings, the context and the setup are the workspace's own Delta's.
/// </summary>
public sealed class HubLink(WorkspaceInstance instance, WorkspaceSecrets secrets, WorkspaceIdentity identity, WorkspaceStore store,
    Func<IWorkspaceModel?> model, IReadOnlyList<IWorkspaceSource> sources, ILogger log, HubConnection connection) : Delta.Agent.Job
{
    private static readonly TimeSpan RefreshEvery = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan DirectoryFreshFor = TimeSpan.FromMinutes(1);

    private readonly SemaphoreSlim _working = new(3);
    private readonly SemaphoreSlim _calling = new(4);  // calls (a tool, a gather) don't wait behind questions for its model
    private bool _registered;
    private DateTimeOffset _refreshed = DateTimeOffset.MinValue;
    private string? _settingsAt;
    private string? _versionSaid;
    private (DateTimeOffset At, SealTrust Trust)? _trust;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var wait = TimeSpan.FromSeconds(5);
        string? said = null;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (Hub() is not { } hub)
                {
                    Say(ref said, "Not paired with Delta yet: run `Delta.Agent.exe workspace --name {Name} pair --hub <Delta's address>`.");
                    await Task.Delay(TimeSpan.FromSeconds(30), ct);
                    continue;
                }
                if (!_registered)
                {
                    await hub.RegisterAsync(instance.Name, identity, ct, Delta.Agent.Picture.MatchTokens.IdIn(instance.DataDirectory));
                    _registered = true;
                    log.LogInformation("Connected to Delta as the {Name} workspace (fingerprint {Fingerprint}).", instance.Name, identity.Fingerprint(instance.Name));
                }
                if (DateTimeOffset.UtcNow - _refreshed > RefreshEvery)
                {
                    await RefreshAsync(hub, ct);
                }
                await FlushAsync(hub, ct);
                await SendAuditAsync(hub, ct);
                var (asks, inbound, commands) = await hub.NextAsync(ct);
                // New settings signed on a device: taken now. The first time too: they may have been signed after the refresh above.
                if (hub.SettingsAt != _settingsAt)
                {
                    var at = hub.SettingsAt;
                    await RefreshAsync(hub, ct);
                    _settingsAt = at;  // only once they're read: a refresh that fails is tried again
                }
                if (hub is HubSocket { VersionRefused: { } refused } && refused != _versionSaid)
                {
                    // It still works (over HTTP), and Delta shows the user which one to update.
                    log.LogWarning("Delta turned the WebSocket away: {Why} This workspace talks to it over HTTP meanwhile.", _versionSaid = refused);
                }
                if (commands.Count > 0)
                {
                    await ApplyAsync(hub, commands, ct);
                }
                foreach (var ask in asks)
                {
                    _ = HandleAsync(hub, ask, ct);
                }
                var waiting = false;
                foreach (var item in inbound)
                {
                    waiting |= !await ReceiveAsync(hub, item, ct);
                }
                if (waiting)
                {
                    await Task.Delay(TimeSpan.FromSeconds(30), ct);  // Delta answers at once while notes wait: don't ask again straight away
                }
                wait = TimeSpan.FromSeconds(5);
                said = null;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (HubRefusedException ex) when (ex.Status == HttpStatusCode.Unauthorized)
            {
                Say(ref said, $"Delta doesn't accept this workspace's pairing any more ({ex.Message}). Pair it again.");
                connection.Drop();
                _registered = false;
                await Task.Delay(TimeSpan.FromMinutes(1), ct);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or HubRefusedException)
            {
                Say(ref said, $"Can't reach Delta: {ex.Message}");
                _registered = ex is not HubRefusedException && _registered;
                await Task.Delay(wait, ct);
                wait = TimeSpan.FromSeconds(Math.Min(wait.TotalSeconds * 2, 120));
            }
        }
    }

    /// <summary>
    /// What the user did to this workspace's items, from any device. The change is published before Delta hears they're
    /// done, so Delta never shows an item as it was after its command is through. No engine (or not now): sent again later.
    /// A Sealed workspace says why one failed only in fixed words (its reason may name what's in the item).
    /// </summary>
    private async Task ApplyAsync(IWorkspaceLink hub, IReadOnlyList<Delta.Agent.Picture.ItemCommand> commands, CancellationToken ct)
    {
        // What's hidden from them isn't there for them to change either.
        using var viewing = Delta.Agent.Viewer.As(Member?.Id ?? "");
        var results = commands.Select(c => (Command: c, Result: Refused(c) ?? Commands?.Apply(Member is { } member ? c with { By = member.Stamp(c.By) } : c)
            ?? Delta.Agent.Picture.CommandResult.NotNow($"The {instance.Name} workspace's engine isn't running."))).ToList();
        long? seq = null;
        if (results.Any(r => r.Result.Ok) && connection.Feed.Publish is { } publish)
        {
            try
            {
                seq = await publish(ct) ? connection.Feed.Last : null;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                log.LogWarning(ex, "Couldn't publish the change before saying the commands were done: Delta has it within a minute.");
            }
        }
        var open = instance.Settings.Open;
        foreach (var (command, result) in results)
        {
            await hub.CommandDoneAsync(command.Id, open ? result : result.Plain(), ct, result.Ok ? seq : null);
        }
    }

    /// <summary>A member's command they may not give, whatever their Delta lets them ask; null: go on.</summary>
    private Delta.Agent.Picture.CommandResult? Refused(Delta.Agent.Picture.ItemCommand command) =>
        Member?.Access().Refuses(command, id => Commands?.KindOf(id)) is { } why ? Delta.Agent.Picture.CommandResult.Refused(why) : null;

    private void Say(ref string? said, string message)
    {
        if (said != message)
        {
            log.LogWarning(message.Replace("{Name}", instance.Name));
            said = message;
        }
    }

    private IWorkspaceLink? Hub() => connection.Get();

    /// <summary>Whose Delta this is a link to, and what they may see and do; null: the workspace's own Delta.</summary>
    public Member? Member { get; init; }

    /// <summary>The settings changed, or a member opened the workspace to their Delta: what goes to the members may have too.</summary>
    public Action? Changed { get; init; }

    /// <summary>Applies the user's commands to this workspace's items (its engine); null when it has no engine yet.</summary>
    public Delta.Agent.Picture.CommandApplier? Commands { get; init; }

    /// <summary>Where what Delta sends about the others goes (kept, and the engine's contacts).</summary>
    public IContextSink? Context { get; init; }

    /// <summary>Seals its records' cards: told who the user's devices are each time the key directory is read.</summary>
    public CardSealer? Cards { get; init; }

    /// <summary>Seals each day's audit log for the user's devices (sent when it changes).</summary>
    public AuditSealer? Audits { get; init; }

    private DateTimeOffset _auditSent;

    /// <summary>What came in from Delta, for the agent's instructions.</summary>
    /// <summary>Its local model, if it has one (<see cref="WorkspaceConfig.LocalModel"/>).</summary>
    public Func<IWorkspaceModel?>? Local { get; init; }

    /// <summary>The embedding model its engine started with; null when its engine isn't running.</summary>
    public Func<string>? EngineEmbedding { get; init; }

    /// <summary>What the user kept from its own reflection, for its agent (<see cref="WorkspaceAgent.Learned"/>).</summary>
    public Func<string>? Learned { get; init; }

    /// <summary>The words of the names its own data holds, for the gate (<see cref="WorkspaceAgent.KnownNames"/>).</summary>
    public Func<IReadOnlySet<string>>? KnownNames { get; init; }

    /// <summary>Answers Delta's calls (a tool, a gather, a fetch) from its engine; null when its engine isn't running.</summary>
    public WorkspaceCalls? Calls { get; init; }

    public ReceivedContext? Received { get; init; }

    private string? _context;

    /// <summary>Where notes the user sends this workspace go (its engine's notes); null when it has no engine yet.</summary>
    public INoteSink? Notes { get; init; }

    /// <summary>Setting it up from the user's devices (its key, its connectors); null: not offered.</summary>
    public WorkspaceSetup? Setup { get; init; }

    /// <summary>Restarts the workspace (after a setup change, so the engine uses it); null: it isn't restarted.</summary>
    public Action? Restart { get; init; }

    /// <summary>How long a setup request stays good: an old one Delta held back and sent later isn't acted on.</summary>
    private static readonly TimeSpan SetupFreshFor = TimeSpan.FromMinutes(30);

    private bool _saidNoNotes;

    /// <summary>
    /// Something the user sent: opened only when one of the user's approved devices (by the owner key this workspace pinned)
    /// signed it. A note is added to this workspace's notes; a setup request (its key, its connectors) is carried out and
    /// answered sealed for the user's devices. Then Delta deletes its copy. One that can't be opened or isn't from an approved
    /// device is dropped (and said in the log); a note that can't be added yet waits on Delta. False: something still waits.
    /// </summary>
    private async Task<bool> ReceiveAsync(IWorkspaceLink hub, SpokeInbound item, CancellationToken ct)
    {
        var envelope = item.Envelope;
        if (store.Received(envelope.Ref))
        {
            await hub.InboundDoneAsync(item.Id, ct);
            return true;
        }
        await TrustAsync(hub, ct, force: _valid.All(k => k.KeyId != envelope.By));
        byte[]? content = null;
        string? problem = null;
        if (_valid.FirstOrDefault(k => k.KeyId == envelope.By) is not { } device)
        {
            problem = "it isn't from one of the user's approved devices";
        }
        else if ((content = SealFormat.OpenInbound(envelope, device.SignPub, identity.Receiving(instance.Name))) is null)
        {
            problem = "it couldn't be opened (not sealed for this workspace, or changed on the way)";
        }
        if (content is not null && SetupRequest(content) is { } request)
        {
            return await SetUpAsync(hub, item, request, ct);
        }
        InboundNote? note = null;
        if (content is not null)
        {
            note = InboundNote.Parse(content);
            problem = note is null ? "its content isn't a note" : null;
        }
        if (note is not null && Member is { } sender && !sender.Access().May(Areas.Lists, change: true))
        {
            problem = "they may not add notes here";
        }
        else if (note is not null && Notes is null)
        {
            if (!_saidNoNotes)
            {
                log.LogWarning("A note is waiting on Delta, but this workspace has nothing to keep notes in yet (connect its sources).");
                _saidNoNotes = true;
            }
            return false;
        }
        byte[]? file = null;
        if (note is not null && problem is null && item.Size > 0)
        {
            var encrypted = await hub.InboundFileAsync(item.Id, ct);
            file = note.FileKey is { } key && note.FileNonce is { } nonce
                ? SealFormat.DecryptInboundFile(envelope.Ref, SealFormat.FromB64u(key), SealFormat.FromB64u(nonce), encrypted) : null;
            problem = file is null ? "its file couldn't be opened" : null;
        }
        if (problem is not null || note is null)
        {
            log.LogWarning("Dropped something sent to this workspace: {Problem}.", problem);
            await hub.InboundDoneAsync(item.Id, ct);
            return true;
        }
        long id;
        try
        {
            id = await Notes!.AddAsync(note.Input(), file, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning(ex, "Couldn't add a note the user sent; it waits on Delta and is tried again.");
            return false;
        }
        store.MarkReceived(envelope.Ref, id);
        store.AuditIn("a note from your device", file is null ? $"note {id}" : $"note {id}, with a file of {file.Length} bytes");
        await hub.InboundDoneAsync(item.Id, ct);
        log.LogInformation("Added a note the user sent ({Size} bytes of file) as note {Id}.", file?.Length ?? 0, id);
        return true;
    }

    private static System.Text.Json.Nodes.JsonObject? SetupRequest(byte[] content)
    {
        try
        {
            return System.Text.Json.Nodes.JsonNode.Parse(content) is System.Text.Json.Nodes.JsonObject o && o["op"] is not null ? o : null;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// A setup request from one of the user's devices: carried out, and the answer sealed under the ref the device gave
    /// (<c>{name}:re-…</c>) for the user's devices only, so what it says (calendar names, addresses) stays off Delta too.
    /// </summary>
    private async Task<bool> SetUpAsync(IWorkspaceLink hub, SpokeInbound item, System.Text.Json.Nodes.JsonObject request, CancellationToken ct)
    {
        var envelope = item.Envelope;
        var reply = (string?)request["reply"];
        var fresh = DateTimeOffset.TryParse(envelope.Created, out var created) && (DateTimeOffset.UtcNow - created).Duration() < SetupFreshFor;
        if (!fresh || reply is null || !reply.StartsWith($"{instance.Name}:re-", StringComparison.Ordinal) || reply.Length > 80)
        {
            log.LogWarning("Dropped a setup request: {Why}.", fresh ? "it names no answer" : "it's too old");
            store.MarkReceived(envelope.Ref, null);
            await hub.InboundDoneAsync(item.Id, ct);
            return true;
        }
        var result = Setup is { } setup ? await setup.RunAsync(request, ct) : SetupResult.Failed("This workspace can't be set up from a device.");
        store.MarkReceived(envelope.Ref, null);
        log.LogInformation("Setup from a device: {Op} ({Outcome}).", (string?)request["op"], (bool?)result.Reply["ok"] == true ? "done" : (string?)result.Reply["error"]);
        var trust = await TrustAsync(hub, ct);
        if (trust.Recipients.Count > 0)
        {
            var now = DateTimeOffset.UtcNow;
            var sealedReply = SealFormat.Seal(reply, instance.Name, now, now.AddHours(1), System.Text.Encoding.UTF8.GetBytes(result.Reply.ToJsonString()),
                trust.Recipients.Select(k => (k.KeyId, k.AgreePub)).ToList(), identity.SignBytes);
            try
            {
                await hub.PutSealedAsync(sealedReply, ct);
            }
            catch (HubRefusedException ex)
            {
                log.LogWarning("Delta didn't take the setup answer: {Message}", ex.Message);
            }
        }
        else
        {
            log.LogWarning("The setup answer isn't sealed: {Problem}", trust.Problem ?? "no approved devices");
        }
        await hub.InboundDoneAsync(item.Id, ct);
        if (result.Restart && Restart is { } restart)
        {
            log.LogInformation("Restarting to use the new setup.");
            restart();
        }
        return true;
    }

    private async Task HandleAsync(IWorkspaceLink hub, PendingAsk ask, CancellationToken ct)
    {
        var gate = ask.Call is null ? _working : _calling;
        await gate.WaitAsync(ct);
        try
        {
            SpokeAnswer answer;
            var (cloud, onHere) = (model(), Local?.Invoke());
            if (ask.Call is not null)
            {
                answer = Calls is { } calls
                    ? await calls.AnswerAsync(ask, ask.Call.Op == "gather" && !instance.Settings.Open ? await TrustAsync(hub, ct) : SealTrust.None("not needed"), ct)
                    : Sign(ask, "Its engine isn't running yet (its Connectors), so it has nothing to look in.");
            }
            else if (Member is not null)
            {
                // Its own model reads everything here to answer: a member's Delta asks for what they may see instead.
                answer = Sign(ask, $"The {instance.Name} workspace answers you through its lists, pages and tools, not with a model of its own.");
            }
            else if (cloud is null && onHere is null)
            {
                answer = Sign(ask, "This workspace has no model yet (its Connectors: a model key, or a local model).");
            }
            else
            {
                try
                {
                    answer = await new WorkspaceAgent(instance, identity, store, cloud, sources, log, Received, onHere) { Learned = Learned?.Invoke() ?? "", KnownNames = KnownNames?.Invoke() }
                        .AnswerAsync(ask, await TrustAsync(hub, ct), ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    log.LogError(ex, "Couldn't answer {Ask}.", ask.Id);
                    answer = Sign(ask, "The workspace couldn't answer that (an error on its side).");
                }
            }
            store.Enqueue(answer);
            await FlushAsync(hub, ct);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            log.LogWarning("Answer to {Ask} waits in the outbox: {Error}", ask.Id, ex.Message);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>A fixed answer (no model involved) signed like any other.</summary>
    private SpokeAnswer Sign(PendingAsk ask, string text)
    {
        var at = SealFormat.Now();
        return new SpokeAnswer(ask.Id, at, text, null, identity.Sign(SealFormat.SpokeStatement(instance.Name, "answer", ask.Id, at, $"{text}\n")));
    }

    private async Task FlushAsync(IWorkspaceLink hub, CancellationToken ct)
    {
        foreach (var answer in store.Outbox())
        {
            try
            {
                await hub.AnswerAsync(answer, ct);
                store.Delivered(answer.Id);
            }
            catch (HubRefusedException ex) when (ex.Status == HttpStatusCode.BadRequest)
            {
                log.LogWarning("Delta refused the answer to {Ask}: {Error}", answer.Id, ex.Message);
                store.Delivered(answer.Id);  // sending it again won't change Delta's mind
            }
            catch (Exception ex) when (ex is HttpRequestException or HubRefusedException)
            {
                store.Failed(answer.Id, ex.Message);
                throw;
            }
        }
    }

    /// <summary>What a context brought, as this workspace took it (only the parts its settings let in): for the audit log.</summary>
    public static string Describe(System.Text.Json.Nodes.JsonObject context, WorkspaceSettings settings)
    {
        var parts = new List<string>();
        foreach (var part in WorkspaceSettings.InParts.Where(settings.Receives))
        {
            if (context[part] is { } value)
            {
                parts.Add(value is System.Text.Json.Nodes.JsonArray a ? $"{part} ({a.Count})" : part);
            }
        }
        return parts.Count == 0 ? "nothing it may take" : string.Join(", ", parts);
    }

    /// <summary>Each day's audit log that changed, sealed for the user's devices (at most once a minute).</summary>
    private async Task SendAuditAsync(IWorkspaceLink hub, CancellationToken ct)
    {
        if (Audits is null || DateTimeOffset.UtcNow - _auditSent < TimeSpan.FromMinutes(1))
        {
            return;
        }
        _auditSent = DateTimeOffset.UtcNow;
        foreach (var (day, hash, envelope) in Audits.Changed(DateTimeOffset.Now))
        {
            try
            {
                await hub.PutSealedAsync(envelope, ct);
                store.MarkAuditSealed(day, hash);
            }
            catch (HubRefusedException ex) when (ex.Status == HttpStatusCode.BadRequest)
            {
                log.LogWarning("Delta didn't keep the audit log of {Day}: {Why}", day, ex.Message);
            }
        }
    }

    /// <summary>
    /// Who the user is, as Delta's setup has it (their name, the names and addresses that are theirs, their time zone): kept in
    /// its config, and its engine restarts to use it.
    /// </summary>
    private void TakeYou(System.Text.Json.Nodes.JsonObject? you)
    {
        if (Delta.Agent.You.From(you) is not { } user || user.Same(instance.Config.You))
        {
            return;
        }
        instance.Update(c => c with { You = user });
        if (EngineEmbedding is not null && Restart is { } restart)
        {
            log.LogInformation("Restarting to use who you are, as Delta's setup says.");
            restart();
        }
    }

    /// <summary>
    /// What Delta sets for every workspace (docs/orchestrator.md, "Machine services"): the embedding model, so search scores
    /// compare across workspaces. A change restarts its engine, which embeds its text again with it.
    /// </summary>
    private void TakeMachine(System.Text.Json.Nodes.JsonObject? machine)
    {
        if ((string?)machine?["embeddingModel"] is not { Length: > 0 and <= 100 } model || model == instance.Config.EmbeddingModel)
        {
            return;
        }
        instance.Update(c => c with { EmbeddingModel = model });
        if (EngineEmbedding?.Invoke() is { } running && running != model && Restart is { } restart)
        {
            log.LogInformation("Restarting to embed with {Model}, as Delta set it.", model);
            restart();
        }
    }

    /// <summary>The settings and the key directory, checked against the pinned owner key.</summary>
    private async Task RefreshAsync(IWorkspaceLink hub, CancellationToken ct)
    {
        await TrustAsync(hub, ct, force: true);
        var (json, signature) = await hub.SettingsAsync(ct);
        if (Member is not null)
        {
            // Theirs say only whether they opened it to their Delta: what they may see and do here isn't theirs to set.
            var takes = connection.Pairing.OwnerPub is { } theirs && SealFormat.SettingsSigned(instance.Name, json, signature, _valid, theirs)
                && WorkspaceSettings.Parse(json)?.Open == true;
            if (takes != connection.Takes)
            {
                connection.Takes = takes;
                log.LogInformation("{Name} {Opened} this workspace to their Delta.", Member.Name, takes ? "opened" : "closed");
                Changed?.Invoke();
            }
            _refreshed = DateTimeOffset.UtcNow;
            return;
        }
        // Kept settings that don't check out any more (changed on this disk, or kept before signatures were) are considered
        // again too: Delta's signed copy puts them right.
        var problem = instance.SettingsProblem;
        if (problem is not null && problem != _saidProblem)
        {
            log.LogWarning("The settings kept here weren't taken as they are ({Why}): tighter ones stand until settings signed on one of "
                + "your devices arrive (Delta sends them when it has them; else change them in Settings).", problem);
        }
        _saidProblem = problem;
        if ((json != instance.Config.Settings || problem is not null) && WorkspaceSettings.Parse(json) is { } proposed)
        {
            var (take, signed) = Consider(instance.Name, instance.Settings, proposed, json, signature, _valid, instance.Config.OwnerPub,
                instance.Config.SettingsVersion);
            if (take)
            {
                var before = instance.Settings;
                // Signed: kept with the signature and the approvals it rests on, so it's checked again whenever it's read.
                // Unsigned (only ever tighter): on top of the signed ones, which stay.
                instance.Update(c => signed
                    ? c with
                    {
                        Settings = json, SettingsBy = signature!.By, SignedSettings = json, SettingsSignature = signature,
                        SettingsChain = SealFormat.ChainOf(signature.By, _valid), SettingsVersion = proposed.Version,
                    }
                    : c with { Settings = json, SettingsBy = WorkspaceInstance.UnsignedBy });
                Changed?.Invoke();
                if (Calls is not null && WorkspaceEngine.EngineChanges(before, proposed) && Restart is { } restartForSettings)
                {
                    log.LogInformation("Restarting so the engine uses the new settings.");
                    restartForSettings();
                }
                log.LogInformation("Settings changed: crossing {Crossing}, {Names} names may cross, actions {Actions}{Signed}.",
                    proposed.Crossing, proposed.Names.Count, proposed.Actions, signed ? $", signed by {signature!.By}" : "");
            }
            else
            {
                log.LogWarning("Delta sent settings that let more through to its model without an approved device's signature, or signed "
                    + "ones that aren't newer than the ones it took last: kept the current ones.");
            }
        }
        if (Context is not null)
        {
            // Taken by this workspace's own settings (as signed), whatever Delta sent. When Delta can't put it together (its
            // calendar is down), what's here stays until the next refresh.
            try
            {
                var context = await hub.ContextAsync(_context, ct);
                if ((bool?)context["same"] != true)
                {
                    Context.Apply(context, instance.Settings);
                    TakeMachine(context["machine"] as System.Text.Json.Nodes.JsonObject);
                    TakeYou(context["you"] as System.Text.Json.Nodes.JsonObject);
                    _context = (string?)context["version"];
                    store.AuditIn("Delta's context", Describe(context, instance.Settings));
                }
            }
            catch (HubRefusedException ex) when (ex.Status != HttpStatusCode.Unauthorized)
            {
                log.LogWarning("Delta didn't send the context: {Why}", ex.Message);
            }
        }
        _refreshed = DateTimeOffset.UtcNow;
    }

    /// <summary>
    /// Whether the workspace takes settings Delta sent: always when an approved device (or the owner) signed them and they're
    /// newer than the signed ones it took last (<paramref name="held"/>, their version; null: it never took any); otherwise
    /// only when they let no more reach Delta's model than the current ones. So old settings the user once signed, sent again
    /// to undo a later change, count as unsigned. Settings signed before versions existed are version 0.
    /// </summary>
    public static (bool Take, bool Signed) Consider(string name, WorkspaceSettings current, WorkspaceSettings proposed, string json,
        KeySignature? signature, IReadOnlyList<DirectoryKey> valid, string? owner, long? held)
    {
        var signed = owner is not null && SealFormat.SettingsSigned(name, json, signature, valid, owner)
            && (held is not { } last || proposed.Version > last);
        return (signed || !proposed.LooserThan(current), signed);
    }

    private string? _saidProblem;
    private string? _saidOwner;

    /// <summary>
    /// Whether the owner key Delta shows is the one the user's device made the pairing code from (its owner check, typed with
    /// the code; <see cref="SealFormat.OwnerCheck"/>). Without a check there's nothing to tell a key Delta made up from the
    /// user's, so none is trusted: make a new code and give its check with <c>owner-check</c> (or pair again).
    /// </summary>
    public static bool OwnerMatchesCheck(string name, string ownerPub, string? check, out string refusal)
    {
        refusal = "";
        if (SealFormat.NormalOwnerCheck(check) is not { } expected)
        {
            refusal = "the pairing code had no owner check to compare it with (make a new code in Settings, then run "
                + "`workspace --name <name> owner-check` and type the letters after the code's numbers)";
            return false;
        }
        if (SealFormat.OwnerCheck(ownerPub, name) != expected)
        {
            refusal = "it doesn't match the owner check in the pairing code: Delta isn't showing the encryption ID your devices use";
            return false;
        }
        return true;
    }

    /// <summary>The devices approved through the pinned owner key, as of the last directory.</summary>
    private IReadOnlyList<DirectoryKey> _valid = [];

    /// <summary>
    /// Who to seal for: the devices approved through the owner key this workspace pinned the first time it saw it. A different
    /// owner key later means something is wrong on Delta's side: nothing is sealed until the user sorts it out.
    /// </summary>
    private async Task<SealTrust> TrustAsync(IWorkspaceLink hub, CancellationToken ct, bool force = false)
    {
        if (!force && _trust is { } recent && DateTimeOffset.UtcNow - recent.At < DirectoryFreshFor)
        {
            return recent.Trust;
        }
        var directory = await hub.DirectoryAsync(ct);
        var trust = Trust(directory);
        _trust = (DateTimeOffset.UtcNow, trust);
        Cards?.Trust(trust);
        return trust;
    }

    private SealTrust Trust(HubDirectory directory)
    {
        var pinned = connection.Pairing.OwnerPub;
        if (directory.OwnerPub is null)
        {
            return SealTrust.None("encryption isn't set up yet");
        }
        if (pinned is null)
        {
            // Pinned only when it's the key the user's own device made the pairing code from: Delta can't put its own in.
            if (!OwnerMatchesCheck(instance.Name, directory.OwnerPub, connection.Pairing.OwnerCheck, out var refusal))
            {
                if (refusal != _saidOwner)
                {
                    log.LogError("Not trusting the encryption ID Delta shows ({Id}): {Why}", SealFormat.OwnerFingerprint(directory.OwnerPub), refusal);
                }
                _saidOwner = refusal;
                return SealTrust.None(refusal);
            }
            connection.Pairing.Pin(directory.OwnerPub);
            pinned = directory.OwnerPub;
            log.LogInformation("Trusting the encryption ID {Id} from now on (it matches the owner check in the pairing code).",
                SealFormat.OwnerFingerprint(pinned));
        }
        else if (pinned != directory.OwnerPub)
        {
            log.LogError("Delta shows a different encryption ID than this workspace trusted: nothing is sealed until that's sorted out.");
            return SealTrust.None("Delta shows a different encryption ID than the workspace trusted");
        }
        _valid = SealFormat.ValidKeys(directory.Keys, pinned);
        var me = directory.Me;
        if (me is null || me.SignPub != identity.SignPub || !SealFormat.WorkspaceApproved(instance.Name, identity.SignPub, me.Approval, _valid, pinned))
        {
            return SealTrust.None("the workspace isn't approved on a device yet");
        }
        return _valid.Count == 0 ? SealTrust.None("no device is approved") : new SealTrust(_valid, null);
    }
}
