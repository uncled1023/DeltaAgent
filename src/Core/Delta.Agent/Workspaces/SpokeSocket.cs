using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Delta.Workspaces;

/// <summary>
/// The WebSocket a workspace keeps open to Delta (docs/orchestrator.md, "The protocol between them"). The workspace opens
/// it, so its machine needs no open port. It starts with a version handshake; after that each message the workspace
/// sends is answered on the same socket, several at once (a long wait for the next question doesn't hold up the rest).
/// Its pairing is checked again for every message, so a removed workspace is cut off at once.
/// </summary>
/// <remarks>
/// The workspace sends <c>{"type":"hello","version":2,"seq":n,"boot":"…"}</c> (n: the last batch of records Delta took
/// from it; boot: a random word for the run of its process, so Delta knows the questions it handed an earlier run won't be
/// answered) and gets <c>{"type":"welcome","version":2,"have":m,"resend":bool}</c>, or
/// <c>{"type":"error","error":"…","code":"version"}</c> and the socket closes (the code only when the versions differ).
/// Then <c>{"type":"call","id":1,"op":"next","args":{…}}</c> is answered with
/// <c>{"type":"result","id":1,"status":200,"body":{…}}</c>; the statuses are HTTP's. A note's file comes in pieces:
/// <c>inboundFile</c> with an offset gives <c>{"data":base64,"size":total}</c>.
/// </remarks>
public static class SpokeSocket
{
    /// <summary>The largest message either side sends (a batch of records, a sealed card).</summary>
    public const int MaxMessage = 16 * 1024 * 1024;

    /// <summary>The most bytes of a note's file one message carries.</summary>
    public const int FileChunk = 1024 * 1024;

    /// <summary>How long a workspace that was refused has to read why and answer the close, before its socket is dropped.</summary>
    private static readonly TimeSpan CloseWait = TimeSpan.FromSeconds(5);

    /// <summary>The most messages one workspace has answered at a time.</summary>
    private const int InFlight = 16;

    /// <summary>
    /// The oldest version of the WebSocket protocol Delta still takes. What changed since is only added (a field an older
    /// side ignores), so a workspace a version behind or ahead within this range keeps working; outside it, the workspace is
    /// told why with <see cref="VersionCode"/> (it goes over HTTP meanwhile) and the user is shown which to update.
    /// </summary>
    public const int MinVersion = 2;

    /// <summary>The code of the refusal that says the versions differ.</summary>
    public const string VersionCode = "version";

    public static async Task RunAsync(WebSocket ws, string token, SpokeApi api, WorkspaceHub hub, ILogger log, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var send = new SemaphoreSlim(1, 1);
        var slots = new SemaphoreSlim(InFlight, InFlight);
        string? name = null;
        string? connected = null;
        var running = new List<Task>();
        try
        {
            using var helloWait = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
            helloWait.CancelAfter(TimeSpan.FromSeconds(15));
            var hello = await ReadAsync(ws, helloWait.Token);
            if ((string?)hello?["type"] != "hello")
            {
                await CloseAsync(ws, send, "Say hello first.", cts.Token);
                return;
            }
            if (api.Device(token) is not { } device)
            {
                await CloseAsync(ws, send, "Not paired.", cts.Token);
                return;
            }
            // Who it is first, so a workspace turned away for its version is shown to the user, saying which to update.
            name = hub.NameOf(device.Id);
            var version = hello["version"] is JsonValue v && v.TryGetValue<int>(out var n) ? n : (int?)null;
            if (version is not { } speaks || speaks < MinVersion || speaks > SpokeApi.Version)
            {
                if (name is not null)
                {
                    var (title, note) = WorkspaceHub.VersionProblem(name, version);
                    hub.Problem(name, VersionCode, title, note);
                    log.LogWarning("Workspace {Name} speaks version {Version} of the protocol: turned away (it goes over HTTP meanwhile).", name, version);
                }
                await SendAsync(ws, send, new JsonObject
                {
                    ["type"] = "error",
                    ["code"] = VersionCode,
                    ["error"] = $"Delta speaks version {SpokeApi.Version} of the workspace protocol; this workspace speaks {version}. "
                        + (version > SpokeApi.Version ? "Update Delta." : "Update the workspace (Settings → Overview → Delta Host → Update them)."),
                }, cts.Token);
                await CloseAsync(ws, send, "Another version.", cts.Token);
                return;
            }
            var have = name is null ? 0 : api.Have(name);
            await SendAsync(ws, send, new JsonObject
            {
                ["type"] = "welcome",
                ["version"] = SpokeApi.Version,
                ["have"] = have,
                ["resend"] = name is not null && (long?)hello["seq"] is { } seq && api.WantsAgain(name, seq),
            }, cts.Token);
            var boot = (string?)hello["boot"];
            void Known(string named)
            {
                // Known by name now (at once, or once it registered over this socket): Delta follows this socket for it.
                if (Interlocked.CompareExchange(ref connected, named, null) is null)
                {
                    hub.Clear(named, VersionCode);
                    hub.Connected(named, boot);
                }
            }
            if (name is not null)
            {
                Known(name);
            }
            log.LogInformation("Workspace {Name} connected over its WebSocket.", name ?? device.Name);

            while (!cts.IsCancellationRequested)
            {
                var message = await ReadAsync(ws, cts.Token);
                if (message is null)
                {
                    break;  // closed
                }
                if ((string?)message["type"] != "call" || (long?)message["id"] is not { } id)
                {
                    continue;
                }
                await slots.WaitAsync(cts.Token);
                running.RemoveAll(t => t.IsCompleted);
                running.Add(Task.Run(async () =>
                {
                    try
                    {
                        await AnswerAsync(ws, send, token, api, id, (string?)message["op"] ?? "", message["args"] as JsonObject ?? [], () =>
                        {
                            // Before it hears it's registered: done after, it could have come back on another socket by then, and
                            // what that one's was found to be wrong would be cleared here.
                            if (Volatile.Read(ref connected) is null && hub.NameOf(device.Id) is { } registered)
                            {
                                Known(registered);
                            }
                        }, cts);
                    }
                    finally
                    {
                        slots.Release();
                    }
                }, CancellationToken.None));
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or JsonException or InvalidDataException)
        {
            log.LogDebug("Workspace {Name}'s WebSocket ended: {Why}", name, ex.Message);
        }
        finally
        {
            // However it ended, what it was still doing stops: a long poll left waiting would take the next question to a
            // socket nobody reads, and that question would be lost.
            await cts.CancelAsync();
            await Task.WhenAll(running).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (connected is not null)
            {
                // Delta knows it's gone: offline now, and what it was asked fails if it isn't back soon.
                hub.Disconnected(connected);
            }
            if (ws.State == WebSocketState.Open)
            {
                await CloseAsync(ws, send, "Bye.", CancellationToken.None).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
    }

    private static async Task AnswerAsync(WebSocket ws, SemaphoreSlim send, string token, SpokeApi api, long id, string op, JsonObject args,
        Action answering, CancellationTokenSource cts)
    {
        SpokeReply reply;
        var cut = false;
        if (api.Device(token) is not { } device)
        {
            reply = SpokeReply.Error(401, "Delta didn't accept this workspace's pairing (removed, or never paired).");
            cut = true;
        }
        else
        {
            try
            {
                reply = await api.CallAsync(device, op, args, cts.Token);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                reply = SpokeReply.Error(500, $"Delta couldn't do {op}: {ex.Message}");
            }
        }
        var body = reply.Body;
        if (reply.File is { } path)
        {
            body = await ChunkAsync(path, (long?)args["offset"] ?? 0, cts.Token);
        }
        answering();
        await SendAsync(ws, send, new JsonObject { ["type"] = "result", ["id"] = id, ["status"] = reply.Status, ["body"] = body }, cts.Token);
        if (cut)
        {
            // Closed politely: the workspace reads the refusal, then answers the close, which ends the loop. Cancelling the
            // read now would abort the socket, and an abort can throw away the refusal before the workspace has read it.
            await CloseAsync(ws, send, "Not paired.", cts.Token);
            cts.CancelAfter(CloseWait);
        }
    }

    private static async Task<JsonObject> ChunkAsync(string path, long offset, CancellationToken ct)
    {
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        var size = file.Length;
        var buffer = new byte[(int)Math.Clamp(size - offset, 0, FileChunk)];
        file.Seek(Math.Min(offset, size), SeekOrigin.Begin);
        var read = 0;
        while (read < buffer.Length)
        {
            var n = await file.ReadAsync(buffer.AsMemory(read), ct);
            if (n == 0)
            {
                break;
            }
            read += n;
        }
        return new JsonObject { ["data"] = Convert.ToBase64String(buffer, 0, read), ["size"] = size };
    }

    /// <summary>One whole text message as JSON; null when the other side closed.</summary>
    public static async Task<JsonObject?> ReadAsync(WebSocket ws, CancellationToken ct)
    {
        var buffer = new byte[64 * 1024];
        using var message = new MemoryStream();
        while (true)
        {
            var result = await ws.ReceiveAsync(buffer, ct);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                return null;
            }
            message.Write(buffer, 0, result.Count);
            if (message.Length > MaxMessage)
            {
                throw new InvalidDataException("A message was too large.");
            }
            if (result.EndOfMessage)
            {
                break;
            }
        }
        return JsonNode.Parse(message.ToArray()) as JsonObject ?? throw new InvalidDataException("A message wasn't a JSON object.");
    }

    public static async Task SendAsync(WebSocket ws, SemaphoreSlim gate, JsonObject message, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(message.ToJsonString(SpokeApi.Json));
        await gate.WaitAsync(ct);
        try
        {
            await ws.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, ct);
        }
        finally
        {
            gate.Release();
        }
    }

    private static async Task CloseAsync(WebSocket ws, SemaphoreSlim gate, string why, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            if (ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, why, ct);
            }
        }
        finally
        {
            gate.Release();
        }
    }
}
