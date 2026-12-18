using System.Text.Json;
using System.Text.Json.Nodes;
using Delta.Agent;
using Delta.Agent.Picture;
using Delta.Sealing;

namespace Delta.Workspaces;

/// <summary>What Delta answers a workspace's message: a status as HTTP has them, a JSON body, or a file (a note's).</summary>
public sealed record SpokeReply(int Status, JsonNode? Body, string? File = null)
{
    public static SpokeReply Ok(JsonNode? body = null) => new(200, body ?? new JsonObject { ["ok"] = true });

    public static SpokeReply Error(int status, string error) => new(status, new JsonObject { ["error"] = error });

    public static SpokeReply Of(object body) => new(200, JsonSerializer.SerializeToNode(body, SpokeApi.Json));
}

/// <summary>
/// Delta's side of the protocol with a workspace (docs/orchestrator.md, "The protocol between them"): every message a
/// workspace sends, whichever way it came (the WebSocket it keeps open, or the HTTP endpoints an older one calls). The
/// workspace is who its pairing says, checked on each message, and speaks only for itself.
/// </summary>
public sealed class SpokeApi(WorkspaceHub hub, Devices devices, WorkspaceCommands commands, PictureStore picture, KeyDirectory keys,
    SealedStore sealedStore, WorkspaceContext context, Outbox outbox)
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>The protocol's version over the WebSocket (the HTTP endpoints are the first).</summary>
    public const int Version = 2;

    /// <summary>The messages a workspace sends.</summary>
    public static readonly string[] Ops =
        ["register", "next", "commandDone", "sealed", "records", "inboundFile", "inboundDone", "answer", "directory", "context", "settings"];

    /// <summary>The paired device a token stands for, while it's still paired (looked up again for each message on a socket).</summary>
    public PairedDevice? Device(string token) => devices.Authenticate(token) is { Kind: Devices.WorkspaceKind } device ? device : null;

    /// <summary>The workspace's last numbered batch Delta has (it confirms up to there).</summary>
    public long Have(string name) => picture.Feed(name).LastSeq;

    /// <summary>
    /// Whether Delta wants everything from the workspace again: it has less than the workspace sent (<paramref name="sent"/>),
    /// or it skipped records it could take now (<see cref="PictureStore.WantsAgain"/>).
    /// </summary>
    public bool WantsAgain(string name, long? sent) => picture.WantsAgain(name, sent);

    public async Task<SpokeReply> CallAsync(PairedDevice device, string op, JsonObject args, CancellationToken ct)
    {
        if (device.Kind != Devices.WorkspaceKind)
        {
            return SpokeReply.Error(403, "Only a registered workspace can do that.");
        }
        if (op == "register")
        {
            return Register(device, args);
        }
        if (hub.NameOf(device.Id) is not { } name)
        {
            return SpokeReply.Error(403, "Only a registered workspace can do that.");
        }
        try
        {
            return op switch
            {
                "next" => await NextAsync(name, args, ct),
                "commandDone" => CommandDone(name, args),
                "sealed" => Sealed(name, args),
                "records" => Records(name, args),
                "inboundFile" => hub.InboundFile(name, Text(args, "id")) is { } path ? new SpokeReply(200, null, path) : SpokeReply.Error(404, "No such note."),
                "inboundDone" => hub.InboundDone(name, Text(args, "id")) ? SpokeReply.Ok() : SpokeReply.Error(404, "No such note."),
                "answer" => Answer(name, args),
                "directory" => SpokeReply.Of(new { ownerPub = keys.OwnerPub, keys = keys.All().Select(k => k.Key), workspace = sealedStore.Workspace(name) }),
                "context" => await ContextAsync(name, (string?)args["have"], ct),
                "settings" => Settings(name),
                "needs" => Needs(name, args),
                _ => SpokeReply.Error(400, $"Delta doesn't know the message {op}."),
            };
        }
        catch (JsonException ex)
        {
            return SpokeReply.Error(400, $"Couldn't read the {op} message: {ex.Message}");
        }
    }

    // The workspace's identity (name and signing key), signed with that key. A new key waits for approval on a device. A
    // pairing is for the workspace its code was made for (Delta named it from the code); a new one replaces an old one.
    private SpokeReply Register(PairedDevice me, JsonObject args)
    {
        var request = args.Deserialize<SpokeRegisterRequest>(Json)!;
        var name = request.Name ?? "";
        if (me.Name != Devices.WorkspaceDeviceName(name))
        {
            return SpokeReply.Error(400, $"This pairing is for another workspace ({me.Name}).");
        }
        var old = hub.Link(name) is { } link && link.DeviceId != me.Id ? link.DeviceId : (long?)null;
        var error = hub.Register(me.Id, name, request.SignPub ?? "", request.At ?? "", request.Sig ?? "", request.AgreePub, request.AgreeSig, takeOver: true,
            matchKeyId: request.MatchKeyId);
        if (error is null && old is { } replaced)
        {
            devices.Revoke(replaced);
        }
        return error is null ? SpokeReply.Ok() : SpokeReply.Error(400, error);
    }

    // What's waiting for the workspace (it waits up to 25 seconds for something): questions and jobs, notes the user sent,
    // commands on its items. With the last batch it sent (seq), Delta says when it has less (it lost them): send it all again.
    private async Task<SpokeReply> NextAsync(string name, JsonObject args, CancellationToken ct)
    {
        if (commands.AnyWaiting(name))
        {
            hub.Wake(name);  // answer at once
        }
        var asks = await hub.NextAsync(name, ct);
        var have = Have(name);
        return SpokeReply.Of(new
        {
            asks,
            inbound = hub.Inbound(name).Select(i => new { i.Id, i.Envelope, i.Size }),
            commands = commands.Waiting(name).Select(c => c.ToJson()),
            have,
            resend = (long?)args["seq"] is { } seq && WantsAgain(name, seq),
            // When the user last signed its settings: a change and it takes them at once.
            settingsAt = hub.Settings(name).Signature?.At,
        });
    }

    private SpokeReply CommandDone(string name, JsonObject args)
    {
        var request = args.Deserialize<SpokeCommandDone>(Json)!;
        commands.Done(name, Text(args, "id"), new CommandResult(request.Ok, request.Error, request.Missing, request.Retry), request.Seq);
        return SpokeReply.Ok();
    }

    // Something the workspace sealed for the user's devices outside an answer: a card, the audit log, a setup's answer.
    private SpokeReply Sealed(string name, JsonObject args)
    {
        var request = args.Deserialize<SpokeSealedRequest>(Json)!;
        var error = request.Envelope is { } envelope ? hub.PutSealed(name, envelope) : "Nothing sealed was sent.";
        return error is null ? SpokeReply.Ok() : SpokeReply.Error(400, error);
    }

    // A numbered batch of the workspace's records: only its own, content only if Delta may see it, and from a Sealed one
    // nothing that could carry text; a record that doesn't pass is skipped (the settings check shows it), the rest taken.
    // Delta confirms up to the number it has, and asks for everything again when batches are missing, or when a batch
    // under a number it took isn't the one it took.
    private SpokeReply Records(string name, JsonObject args)
    {
        var result = picture.Receive(name, args, DateTimeOffset.Now);
        return result.Error is { } error ? SpokeReply.Error(400, error)
            : SpokeReply.Ok(new JsonObject { ["ok"] = !result.Resend, ["have"] = result.Have, ["resend"] = result.Resend, ["skipped"] = result.Skipped });
    }

    // An answer: the cleaned part for Delta's model and the sealed part, signed by the workspace.
    /// <summary>
    /// A connector of the workspace needs the user (its sign-in stopped working), or is fine again. Shown until it's fine
    /// (the settings check, Today), and the first time it's said, an alert on the user's devices that says where to fix it.
    /// It names the connector and says what the service said, never what's in it.
    /// </summary>
    private SpokeReply Needs(string name, JsonObject args)
    {
        var kind = Text(args, "kind");
        if (!System.Text.RegularExpressions.Regex.IsMatch(kind, "^(signin|update):[a-z0-9-]{1,30}$"))
        {
            return SpokeReply.Error(400, "Which: signin:<connector> or update:<what>.");
        }
        if (args["ok"]?.GetValue<bool>() == true)
        {
            hub.Clear(name, kind);
            return SpokeReply.Ok();
        }
        var title = Clip(Text(args, "title"), 120);
        var note = Clip((string?)args["note"] ?? "", 400);
        if (title.Length == 0)
        {
            return SpokeReply.Error(400, "Say what needs doing.");
        }
        if (hub.Problem(name, kind, title, note.Length == 0 ? null : note))
        {
            outbox.Add(NotificationKind.Alert, title, note, $"ws-{name}-{kind.Replace(':', '-')}");
        }
        return SpokeReply.Ok();
    }

    private static string Clip(string text, int most) => text.Length <= most ? text.Trim() : text[..most].Trim() + "…";

    private SpokeReply Answer(string name, JsonObject args)
    {
        var error = hub.Answer(name, args.Deserialize<SpokeAnswer>(Json)!);
        return error is null ? SpokeReply.Ok() : SpokeReply.Error(400, error);
    }

    // What Delta sends a workspace about the others, as far as its settings let it receive. With the version it has, only
    // "same" when nothing changed; when Delta can't put it together, the workspace keeps what it has.
    private async Task<SpokeReply> ContextAsync(string name, string? have, CancellationToken ct)
    {
        JsonObject sent;
        try
        {
            sent = await context.ForAsync(name, hub.SettingsOf(name), ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException && !ct.IsCancellationRequested)
        {
            return SpokeReply.Error(503, $"Couldn't put the context together: {ex.Message}");
        }
        return (string?)sent["version"] == have ? SpokeReply.Ok(new JsonObject { ["version"] = have, ["same"] = true }) : SpokeReply.Ok(sent);
    }

    // The workspace's settings as the user signed them (the workspace checks the signature before loosening anything).
    private SpokeReply Settings(string name)
    {
        var (json, signature) = hub.Settings(name);
        return SpokeReply.Of(new { json, signature });
    }

    private static string Text(JsonObject args, string key) => (string?)args[key] ?? "";
}
