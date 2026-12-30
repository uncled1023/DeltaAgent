using Delta.Agent.Picture;
using Delta.Sealing;

namespace Delta.Workspaces.Spoke;

/// <summary>
/// A workspace's link to Delta (docs/orchestrator.md, "The protocol between them"): every message it sends, whatever
/// carries it. <see cref="HubSocket"/> keeps one WebSocket open (protocol v2); <see cref="HubClient"/> is the same over
/// HTTP calls, for a Delta (or a proxy in front of it) without WebSockets. Either way the workspace only calls out, so its
/// machine needs no open port.
/// </summary>
public interface IWorkspaceLink : IDisposable
{
    /// <param name="matchKeyId">The id of the match key it has (<see cref="MatchTokens.IdOf"/>), if any.</param>
    Task RegisterAsync(string name, WorkspaceIdentity identity, CancellationToken ct, string? matchKeyId = null);

    /// <summary>What's waiting: questions and jobs, notes the user sent (sealed for this workspace), commands on its items.</summary>
    Task<(IReadOnlyList<PendingAsk> Asks, IReadOnlyList<SpokeInbound> Inbound, IReadOnlyList<ItemCommand> Commands)> NextAsync(CancellationToken ct);

    /// <summary>
    /// When the user last signed this workspace's settings, as the last <see cref="NextAsync"/> said: when it changes, the
    /// workspace takes them at once rather than at its next refresh.
    /// </summary>
    string? SettingsAt => null;

    /// <summary>
    /// How a command from the user went: Delta stops sending it, or (<see cref="CommandResult.Retry"/>) sends it again later.
    /// <paramref name="seq"/>: the batch of records that carries the change, once Delta has it (the item shows as pending
    /// on Delta until then).
    /// </summary>
    Task CommandDoneAsync(string id, CommandResult result, CancellationToken ct, long? seq = null);

    /// <summary>A note's encrypted file.</summary>
    Task<byte[]> InboundFileAsync(string id, CancellationToken ct);

    /// <summary>Something sealed for the user's devices outside an answer (a card, the audit log, a setup's answer).</summary>
    Task PutSealedAsync(SealedEnvelope envelope, CancellationToken ct);

    /// <summary>One numbered batch of records; <paramref name="reset"/> when it's the first of everything sent again.</summary>
    Task<RecordsReply> PutRecordsAsync(long seq, IEnumerable<PictureRecord> records, bool reset, CancellationToken ct);

    /// <summary>The workspace has the note: Delta deletes its copy.</summary>
    Task InboundDoneAsync(string id, CancellationToken ct);

    Task AnswerAsync(SpokeAnswer answer, CancellationToken ct);

    /// <summary>A connector needs the user (its sign-in stopped working), or is fine again (<see cref="SignInNeeds"/>).</summary>
    Task NeedsAsync(System.Text.Json.Nodes.JsonObject needs, CancellationToken ct) => Task.CompletedTask;

    Task<HubDirectory> DirectoryAsync(CancellationToken ct);

    /// <summary>What Delta sends about the others; with the version this workspace has, only <c>same</c> when it hasn't changed.</summary>
    Task<System.Text.Json.Nodes.JsonObject> ContextAsync(string? have, CancellationToken ct);

    Task<(string Json, KeySignature? Signature)> SettingsAsync(CancellationToken ct);
}

/// <summary>What Delta said to a batch of records: the last number it has, and whether it wants everything again.</summary>
public sealed record RecordsReply(long Have, bool Resend);

/// <summary>
/// What the link knows of the records this workspace publishes: the last batch Delta took (sent with each wait for news,
/// so Delta can tell when it has less), who to tell when Delta asks for everything again, and how to publish now (after
/// commands changed items, so Delta has the change before it hears they're done). The engine's publisher fills it in
/// (<see cref="WorkspaceEngine.Wire"/>); a workspace without an engine sends none.
/// </summary>
public sealed class PublishedFeed
{
    public Func<long>? Sent { get; set; }

    /// <summary>Publishes what changed now: true when Delta has everything (it took every batch); null without an engine.</summary>
    public Func<CancellationToken, Task<bool>>? Publish { get; set; }

    public event Action? ResendAsked;

    public long? Last => Sent?.Invoke();

    /// <summary>Tells the publisher Delta wants everything again. Never waits: the link asks while it may be sending a batch.</summary>
    public void AskResend() => ResendAsked?.Invoke();
}

/// <summary>
/// Which Delta a link is to: the one whose workspace this is, or a member's. Each has its own address, token and pinned
/// owner key, read from the workspace's files each time.
/// </summary>
public sealed class HubPairing(WorkspaceInstance instance, WorkspaceSecrets secrets, string? member = null)
{
    /// <summary>The member whose Delta it is; null: the workspace's own.</summary>
    public string? Member => member;

    private MemberLink? Theirs => instance.Config.Members.FirstOrDefault(m => m.Id == member);

    public string? Hub => member is null ? instance.Config.Hub : Theirs?.Hub;

    public string? Token => secrets.Get(WorkspaceSecrets.HubTokenOf(member));

    public string? OwnerPub => member is null ? instance.Config.OwnerPub : Theirs?.OwnerPub;

    public string? OwnerCheck => member is null ? instance.Config.OwnerCheck : Theirs?.OwnerCheck;

    /// <summary>Trusts this owner key from now on (it matched the owner check).</summary>
    public void Pin(string ownerPub) => instance.Update(c => member is null ? c with { OwnerPub = ownerPub }
        : c with { Members = [.. c.Members.Select(m => m.Id == member ? m with { OwnerPub = ownerPub } : m)] });

    /// <summary>
    /// Paired with a code: the address and the owner check it came with. A key pinned before stays only if it's the one the
    /// code was made from.
    /// </summary>
    public void Paired(string hub, string token, string check, string name)
    {
        secrets.Set(WorkspaceSecrets.HubTokenOf(member), token);
        var pinned = OwnerPub is { } had && SealFormat.OwnerCheck(had, instance.Name) == check ? had : null;
        hub = hub.TrimEnd('/');
        instance.Update(c => member is null ? c with { Hub = hub, OwnerCheck = check, OwnerPub = pinned }
            : c with { Members = [.. c.Members.Where(m => m.Id != member), new MemberLink(member, name, hub) { OwnerCheck = check, OwnerPub = pinned }] });
    }
}

/// <summary>
/// The workspace's one link to Delta, shared by everything in it (the agent's link and the engine's records), opened once
/// it's paired: a WebSocket (<see cref="HubSocket"/>), unless told otherwise. A shared workspace has one more for each
/// member's Delta (<see cref="MemberLinks"/>).
/// </summary>
public sealed class HubConnection : IDisposable
{
    private readonly Lock _gate = new();
    private readonly Func<string, string, PublishedFeed, IWorkspaceLink> _open;
    private IWorkspaceLink? _link;

    /// <param name="open">Opens the link from Delta's address and the pairing's token; a WebSocket when not given.</param>
    /// <param name="member">The member whose Delta it's to; null: the workspace's own.</param>
    public HubConnection(WorkspaceInstance instance, WorkspaceSecrets secrets, Func<string, string, PublishedFeed, IWorkspaceLink>? open = null,
        string? member = null)
    {
        Pairing = new HubPairing(instance, secrets, member);
        Takes = member is null;
        _open = open ?? ((url, token, feed) => new HubSocket(url, token, feed));
    }

    /// <summary>Over HTTP through <paramref name="handler"/> (Delta's endpoints in memory, in tests).</summary>
    public HubConnection(WorkspaceInstance instance, WorkspaceSecrets secrets, HttpMessageHandler handler)
        : this(instance, secrets, (url, token, feed) => new HubClient(url, token, handler) { Feed = feed })
    {
    }

    public PublishedFeed Feed { get; } = new();

    public HubPairing Pairing { get; }

    /// <summary>
    /// Whether records may go now. A member's Delta drops what comes from a workspace they haven't opened to it (and wouldn't
    /// ask for it again), so nothing goes until they have, on a device of theirs (<see cref="HubLink"/> says).
    /// </summary>
    public bool Takes { get; set; }

    /// <summary>The link, or null when the workspace isn't paired yet.</summary>
    public IWorkspaceLink? Get()
    {
        lock (_gate)
        {
            if (_link is null && Pairing.Hub is { } url && Pairing.Token is { } token)
            {
                _link = _open(url, token, Feed);
            }
            return _link;
        }
    }

    /// <summary>Delta stopped accepting the pairing: the next <see cref="Get"/> opens a new link (after pairing again).</summary>
    public void Drop()
    {
        lock (_gate)
        {
            _link?.Dispose();
            _link = null;
        }
    }

    public void Dispose() => Drop();
}
