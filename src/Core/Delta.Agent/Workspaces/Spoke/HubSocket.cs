using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using Delta.Agent;
using Delta.Agent.Picture;
using Delta.Sealing;

namespace Delta.Workspaces.Spoke;

/// <summary>
/// The workspace's WebSocket to Delta (protocol v2, <see cref="SpokeSocket"/> on Delta's side): opened by the workspace,
/// kept open, every message answered on it, several at once. It starts with a version handshake that also says whether
/// Delta has every batch of records sent. When it drops, the next message opens it again. When Delta can't take a
/// WebSocket (an older Delta, or a proxy in front of it without them), the same messages go over HTTP for a while
/// (<see cref="HubClient"/>), and the WebSocket is tried again later.
/// </summary>
public sealed class HubSocket : IWorkspaceLink
{
    /// <summary>How long a message waits for its answer (the wait for news takes up to 25 seconds on Delta).</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    /// <summary>How long it uses HTTP after Delta wouldn't take a WebSocket, before trying one again.</summary>
    public static readonly TimeSpan HttpFor = TimeSpan.FromMinutes(10);

    private readonly string _hub;
    private readonly string _token;
    private readonly PublishedFeed? _feed;
    private readonly SemaphoreSlim _connecting = new(1, 1);
    private Connection? _connection;
    private HubClient? _http;
    private DateTimeOffset _httpUntil;
    private long _ids;
    private bool _disposed;

    public HubSocket(string hub, string token, PublishedFeed? feed = null)
    {
        _hub = hub.TrimEnd('/');
        _token = token;
        _feed = feed;
    }

    /// <summary>Whether messages go over HTTP now (Delta wouldn't take a WebSocket).</summary>
    public bool OverHttp => _http is not null && DateTimeOffset.UtcNow < _httpUntil;

    /// <summary>The version of the protocol it speaks over the WebSocket (another, in tests: a workspace newer or older than Delta).</summary>
    public int Version { get; init; } = SpokeApi.Version;

    /// <summary>
    /// This run of the workspace's process: Delta tells a link that dropped and came back (the same run, still working on
    /// what it was asked) from one that restarted (what it was asked is lost, and Delta says so at once).
    /// </summary>
    public string Boot { get; init; } = ProcessBoot;

    private static readonly string ProcessBoot = Guid.NewGuid().ToString("N")[..16];

    /// <summary>Why Delta turned the WebSocket away for its version (it goes over HTTP meanwhile); null when it didn't.</summary>
    public string? VersionRefused { get; private set; }

    public async Task RegisterAsync(string name, WorkspaceIdentity identity, CancellationToken ct, string? matchKeyId = null)
    {
        if (await HttpAsync(ct) is { } http)
        {
            await http.RegisterAsync(name, identity, ct, matchKeyId);
            return;
        }
        var at = SealFormat.Now();
        var sig = identity.Sign(SealFormat.SpokeStatement(name, "register", name, at, identity.SignPub));
        await CallAsync("register", Args(new { name, signPub = identity.SignPub, at, sig, agreePub = identity.AgreePub, agreeSig = identity.AgreeSig(name), matchKeyId }), ct);
    }

    public async Task<(IReadOnlyList<PendingAsk> Asks, IReadOnlyList<SpokeInbound> Inbound, IReadOnlyList<ItemCommand> Commands)> NextAsync(CancellationToken ct)
    {
        if (await HttpAsync(ct) is { } http)
        {
            var next = await http.NextAsync(ct);
            SettingsAt = http.SettingsAt;
            return next;
        }
        var body = await CallAsync("next", new JsonObject { ["seq"] = _feed?.Last }, ct);
        SettingsAt = (string?)body?["settingsAt"];
        if ((bool?)body?["resend"] == true)
        {
            _feed?.AskResend();
        }
        var commands = body?["commands"] is JsonArray list ? list.Select(ItemCommand.FromJson).OfType<ItemCommand>().ToList() : [];
        return (body?["asks"].Deserialize<List<PendingAsk>>(HubClient.Json) ?? [], body?["inbound"].Deserialize<List<SpokeInbound>>(HubClient.Json) ?? [], commands);
    }

    public string? SettingsAt { get; private set; }

    public async Task CommandDoneAsync(string id, CommandResult result, CancellationToken ct, long? seq = null)
    {
        if (await HttpAsync(ct) is { } http)
        {
            await http.CommandDoneAsync(id, result, ct, seq);
            return;
        }
        await CallAsync("commandDone", HubClient.CommandDoneBody(id, result, seq), ct);
    }

    public async Task<byte[]> InboundFileAsync(string id, CancellationToken ct)
    {
        if (await HttpAsync(ct) is { } http)
        {
            return await http.InboundFileAsync(id, ct);
        }
        using var file = new MemoryStream();
        long size;
        do
        {
            var body = await CallAsync("inboundFile", new JsonObject { ["id"] = id, ["offset"] = file.Length }, ct);
            var chunk = Convert.FromBase64String((string?)body?["data"] ?? "");
            size = (long?)body?["size"] ?? 0;
            if (chunk.Length == 0 && file.Length < size)
            {
                throw new HttpRequestException("Delta sent part of a note's file and then nothing.");
            }
            file.Write(chunk);
        }
        while (file.Length < size);
        return file.ToArray();
    }

    public async Task PutSealedAsync(SealedEnvelope envelope, CancellationToken ct)
    {
        if (await HttpAsync(ct) is { } http)
        {
            await http.PutSealedAsync(envelope, ct);
            return;
        }
        await CallAsync("sealed", Args(new { envelope }), ct);
    }

    public async Task<RecordsReply> PutRecordsAsync(long seq, IEnumerable<PictureRecord> records, bool reset, CancellationToken ct)
    {
        if (await HttpAsync(ct) is { } http)
        {
            return await http.PutRecordsAsync(seq, records, reset, ct);
        }
        return HubClient.Records(await CallAsync("records", HubClient.RecordsBody(seq, records, reset), ct), seq);
    }

    public async Task InboundDoneAsync(string id, CancellationToken ct)
    {
        if (await HttpAsync(ct) is { } http)
        {
            await http.InboundDoneAsync(id, ct);
            return;
        }
        await CallAsync("inboundDone", new JsonObject { ["id"] = id }, ct);
    }

    public async Task AnswerAsync(SpokeAnswer answer, CancellationToken ct)
    {
        if (await HttpAsync(ct) is { } http)
        {
            await http.AnswerAsync(answer, ct);
            return;
        }
        await CallAsync("answer", Args(answer), ct);
    }

    public async Task NeedsAsync(JsonObject needs, CancellationToken ct)
    {
        if (await HttpAsync(ct) is { } http)
        {
            await http.NeedsAsync(needs, ct);
            return;
        }
        await CallAsync("needs", (JsonObject)needs.DeepClone(), ct);
    }

    public async Task<HubDirectory> DirectoryAsync(CancellationToken ct)
    {
        if (await HttpAsync(ct) is { } http)
        {
            return await http.DirectoryAsync(ct);
        }
        var body = await CallAsync("directory", [], ct);
        return new HubDirectory((string?)body?["ownerPub"], body?["keys"].Deserialize<List<DirectoryKey>>(HubClient.Json) ?? [],
            body?["workspace"].Deserialize<WorkspaceEntry>(HubClient.Json));
    }

    public async Task<JsonObject> ContextAsync(string? have, CancellationToken ct)
    {
        if (await HttpAsync(ct) is { } http)
        {
            return await http.ContextAsync(have, ct);
        }
        return await CallAsync("context", new JsonObject { ["have"] = have }, ct) as JsonObject ?? [];
    }

    public async Task<(string Json, KeySignature? Signature)> SettingsAsync(CancellationToken ct)
    {
        if (await HttpAsync(ct) is { } http)
        {
            return await http.SettingsAsync(ct);
        }
        var body = await CallAsync("settings", [], ct);
        return ((string?)body?["json"] ?? WorkspaceSettings.Default.ToJson(), body?["signature"].Deserialize<KeySignature>(HubClient.Json));
    }

    private static JsonObject Args(object value) => JsonSerializer.SerializeToNode(value, HubClient.Json) as JsonObject ?? [];

    /// <summary>The HTTP link while Delta won't take a WebSocket; null when the WebSocket is to be used (it's opened if needed).</summary>
    private async Task<HubClient?> HttpAsync(CancellationToken ct)
    {
        if (OverHttp)
        {
            return _http;
        }
        return await ConnectAsync(ct) is null ? _http : null;
    }

    /// <summary>One message and its answer's body; a refusal throws <see cref="HubRefusedException"/>, a dropped link <see cref="HttpRequestException"/>.</summary>
    private async Task<JsonNode?> CallAsync(string op, JsonObject args, CancellationToken ct)
    {
        var connection = await ConnectAsync(ct) ?? throw new HttpRequestException("Delta won't take a WebSocket.");
        var id = Interlocked.Increment(ref _ids);
        var answer = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.Pending[id] = answer;
        try
        {
            if (!connection.IsOpen)
            {
                throw new HttpRequestException("The link to Delta closed.");
            }
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
            wait.CancelAfter(Timeout);
            await connection.SendAsync(new JsonObject { ["type"] = "call", ["id"] = id, ["op"] = op, ["args"] = args }, wait.Token);
            JsonObject result;
            try
            {
                result = await answer.Task.WaitAsync(wait.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                connection.Abort();  // no answer in a minute: the link is taken as dead, and the next message opens a new one
                throw new HttpRequestException($"Delta didn't answer {op} in {Timeout.TotalSeconds:0} seconds.");
            }
            var status = (int?)result["status"] ?? 500;
            if (status is < 200 or > 299)
            {
                var error = (string?)(result["body"] as JsonObject)?["error"];
                if (status == 401)
                {
                    connection.Abort();
                }
                throw new HubRefusedException((HttpStatusCode)status, error ?? $"Delta answered {status}.");
            }
            return result["body"];
        }
        finally
        {
            connection.Pending.TryRemove(id, out _);
        }
    }

    /// <summary>The open WebSocket (opened now if there's none); null when Delta won't take one (then HTTP is used for a while).</summary>
    private async Task<Connection?> ConnectAsync(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_connection is { IsOpen: true } open)
        {
            return open;
        }
        await _connecting.WaitAsync(ct);
        try
        {
            if (_connection is { IsOpen: true } again)
            {
                return again;
            }
            if (OverHttp)
            {
                return null;
            }
            _connection?.Abort();
            _connection = null;
            var ws = new ClientWebSocket();
            ws.Options.SetRequestHeader("Authorization", $"Bearer {_token}");
            ws.Options.SetRequestHeader("User-Agent", "DeltaWorkspace/2");
            ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(30);
            ws.Options.CollectHttpResponseDetails = true;
            var uri = new Uri((_hub.StartsWith("https:", StringComparison.OrdinalIgnoreCase) ? "wss" : "ws") + _hub[_hub.IndexOf(':')..] + "/api/spoke/socket");
            try
            {
                using var connect = CancellationTokenSource.CreateLinkedTokenSource(ct);
                connect.CancelAfter(TimeSpan.FromSeconds(20));
                await ws.ConnectAsync(uri, connect.Token);
            }
            catch (Exception ex) when (ex is WebSocketException or HttpRequestException or OperationCanceledException && !ct.IsCancellationRequested)
            {
                var status = ws.HttpStatusCode;
                ws.Dispose();
                if (status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                {
                    throw new HubRefusedException(HttpStatusCode.Unauthorized, "Delta didn't accept this workspace's pairing (removed, or never paired).");
                }
                if (status is HttpStatusCode.BadRequest or HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed
                    or HttpStatusCode.UpgradeRequired or HttpStatusCode.NotImplemented)
                {
                    // Delta answered, but not as a WebSocket: an older Delta, or a proxy that doesn't pass them on.
                    _http ??= new HubClient(_hub, _token) { Feed = _feed };
                    _httpUntil = DateTimeOffset.UtcNow + HttpFor;
                    return null;
                }
                throw new HttpRequestException($"Couldn't open the link to Delta: {ex.Message}", ex);
            }

            var connection = new Connection(ws);
            try
            {
                using var hello = CancellationTokenSource.CreateLinkedTokenSource(ct);
                hello.CancelAfter(TimeSpan.FromSeconds(15));
                await connection.SendAsync(new JsonObject { ["type"] = "hello", ["version"] = Version, ["seq"] = _feed?.Last, ["boot"] = Boot }, hello.Token);
                var welcome = await SpokeSocket.ReadAsync(ws, hello.Token);
                if ((string?)welcome?["type"] != "welcome")
                {
                    var error = (string?)welcome?["error"] ?? "Delta closed the link before saying welcome.";
                    connection.Abort();
                    if ((string?)welcome?["code"] == SpokeSocket.VersionCode)
                    {
                        // Another version of the WebSocket: the same messages go over HTTP (every Delta takes them) for a while,
                        // and Delta shows the user which to update.
                        VersionRefused = error;
                        _http ??= new HubClient(_hub, _token) { Feed = _feed };
                        _httpUntil = DateTimeOffset.UtcNow + HttpFor;
                        return null;
                    }
                    throw new HubRefusedException(HttpStatusCode.BadRequest, error);
                }
                VersionRefused = null;
                if ((bool?)welcome["resend"] == true)
                {
                    _feed?.AskResend();
                }
            }
            catch (Exception ex) when (ex is WebSocketException or JsonException or InvalidDataException or OperationCanceledException && !ct.IsCancellationRequested)
            {
                connection.Abort();
                throw new HttpRequestException($"The link to Delta failed as it opened: {ex.Message}", ex);
            }
            connection.Start();
            _connection = connection;
            return connection;
        }
        finally
        {
            _connecting.Release();
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _connection?.Abort();
        _http?.Dispose();
    }

    /// <summary>One opened WebSocket: what's waiting for an answer on it, and the loop that reads the answers.</summary>
    private sealed class Connection(ClientWebSocket ws)
    {
        private readonly SemaphoreSlim _send = new(1, 1);
        private readonly CancellationTokenSource _closed = new();
        private int _aborted;

        public ConcurrentDictionary<long, TaskCompletionSource<JsonObject>> Pending { get; } = new();

        public bool IsOpen => !_closed.IsCancellationRequested && ws.State == WebSocketState.Open;

        public Task SendAsync(JsonObject message, CancellationToken ct) => SpokeSocket.SendAsync(ws, _send, message, ct);

        public void Start() => _ = Task.Run(ReadAsync);

        private async Task ReadAsync()
        {
            Exception? why = null;
            try
            {
                while (!_closed.IsCancellationRequested)
                {
                    var message = await SpokeSocket.ReadAsync(ws, _closed.Token);
                    if (message is null)
                    {
                        break;
                    }
                    if ((string?)message["type"] == "result" && (long?)message["id"] is { } id && Pending.TryRemove(id, out var waiting))
                    {
                        waiting.TrySetResult(message);
                    }
                }
            }
            catch (Exception ex)
            {
                why = ex;
            }
            Abort();
            var failed = new HttpRequestException($"The link to Delta closed{(why is null ? "" : $": {why.Message}")}.", why);
            foreach (var id in Pending.Keys)
            {
                if (Pending.TryRemove(id, out var waiting))
                {
                    waiting.TrySetException(failed);
                }
            }
        }

        public void Abort()
        {
            if (Interlocked.Exchange(ref _aborted, 1) == 0)
            {
                _closed.Cancel();
                ws.Abort();
                ws.Dispose();
            }
        }
    }
}
