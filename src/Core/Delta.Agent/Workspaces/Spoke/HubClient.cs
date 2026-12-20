using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Delta.Agent;
using Delta.Sealing;

namespace Delta.Workspaces.Spoke;

/// <summary>Delta turned a request down (not a network problem): what it said.</summary>
public sealed class HubRefusedException(HttpStatusCode status, string message) : Exception(message)
{
    public HttpStatusCode Status { get; } = status;
}

/// <summary>Who may get sealed content, as Delta's directory shows it (checked against the pinned owner key before use).</summary>
public sealed record HubDirectory(string? OwnerPub, IReadOnlyList<DirectoryKey> Keys, WorkspaceEntry? Me);

/// <summary>
/// A workspace's calls to Delta over HTTP (the link for a Delta without WebSockets, and for pairing). Only outward: the
/// workspace asks for its questions (a long poll), and Delta never connects in, so the machine it runs on needs no open
/// port. The pairing token reaches only the /api/spoke endpoints.
/// </summary>
public sealed class HubClient : IWorkspaceLink
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>The records this workspace publishes (the last batch is sent with each wait, so Delta can ask for them again).</summary>
    public PublishedFeed? Feed { get; init; }
    private readonly HttpClient _http;

    public HubClient(string hub, string token, HttpMessageHandler? handler = null)
    {
        _http = handler is null ? new HttpClient() : new HttpClient(handler);
        _http.BaseAddress = new Uri(hub.TrimEnd('/') + "/");
        _http.Timeout = TimeSpan.FromSeconds(60);  // a poll waits up to 25 s
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("DeltaWorkspace/1");
    }

    /// <summary>Trades a pairing code (made for this workspace on Delta's website, Settings → Workspaces) for its own token.</summary>
    public static async Task<string> PairAsync(string hub, string code, string name, CancellationToken ct, HttpMessageHandler? handler = null)
    {
        using var http = handler is null ? new HttpClient() : new HttpClient(handler);
        http.BaseAddress = new Uri(hub.TrimEnd('/') + "/");
        using var response = await http.PostAsJsonAsync("api/pair", new { code, name, kind = "workspace" }, Json, ct);
        var body = await ReadAsync(response, ct);
        return (string?)body?["token"] ?? throw new HubRefusedException(response.StatusCode, "Delta sent no token.");
    }

    public async Task RegisterAsync(string name, WorkspaceIdentity identity, CancellationToken ct, string? matchKeyId = null)
    {
        var at = SealFormat.Now();
        var sig = identity.Sign(SealFormat.SpokeStatement(name, "register", name, at, identity.SignPub));
        await PostAsync("api/spoke/register", new { name, signPub = identity.SignPub, at, sig, agreePub = identity.AgreePub, agreeSig = identity.AgreeSig(name), matchKeyId }, ct);
    }

    /// <summary>The questions waiting, and the notes the user sent (sealed for this workspace).</summary>
    public async Task<(IReadOnlyList<PendingAsk> Asks, IReadOnlyList<SpokeInbound> Inbound, IReadOnlyList<Delta.Agent.Picture.ItemCommand> Commands)> NextAsync(CancellationToken ct)
    {
        using var response = await _http.GetAsync(Feed?.Last is { } seq ? $"api/spoke/next?seq={seq}" : "api/spoke/next", ct);
        var body = await ReadAsync(response, ct);
        if ((bool?)body?["resend"] == true)
        {
            Feed?.AskResend();
        }
        SettingsAt = (string?)body?["settingsAt"];
        var commands = body?["commands"] is JsonArray list ? list.Select(Delta.Agent.Picture.ItemCommand.FromJson).OfType<Delta.Agent.Picture.ItemCommand>().ToList() : [];
        return (body?["asks"].Deserialize<List<PendingAsk>>(Json) ?? [], body?["inbound"].Deserialize<List<SpokeInbound>>(Json) ?? [], commands);
    }

    public string? SettingsAt { get; private set; }

    /// <summary>How a command from the user went: Delta stops sending it, or sends it again later (a passing reason).</summary>
    public Task CommandDoneAsync(string id, Delta.Agent.Picture.CommandResult result, CancellationToken ct, long? seq = null)
    {
        var body = CommandDoneBody(id, result, seq);
        body.Remove("id");
        return PostAsync($"api/spoke/commands/{Uri.EscapeDataString(id)}/done", body, ct);
    }

    /// <summary>
    /// How a command went, as sent: retry and seq are new (an older Delta ignores them, and closes a command that couldn't
    /// be done now as it always did).
    /// </summary>
    internal static JsonObject CommandDoneBody(string id, Delta.Agent.Picture.CommandResult result, long? seq) => new()
    {
        ["id"] = id,
        ["ok"] = result.Ok,
        ["error"] = result.Error,
        ["missing"] = result.Missing,
        ["retry"] = result.Retry,
        ["seq"] = seq,
    };

    /// <summary>A note's encrypted file (read as it comes: a long recording takes longer than the client's timeout).</summary>
    public async Task<byte[]> InboundFileAsync(string id, CancellationToken ct)
    {
        using var response = await _http.GetAsync($"api/spoke/inbound/{Uri.EscapeDataString(id)}/file", HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode)
        {
            await ReadAsync(response, ct);
        }
        return await response.Content.ReadAsByteArrayAsync(ct);
    }

    /// <summary>Something sealed for the user's devices outside an answer (a setup request's answer).</summary>
    public Task PutSealedAsync(SealedEnvelope envelope, CancellationToken ct) => PostAsync("api/spoke/sealed", new { envelope }, ct);

    /// <summary>One numbered batch of this workspace's records for Delta's picture (docs/orchestrator.md, "The picture").</summary>
    public async Task<RecordsReply> PutRecordsAsync(long seq, IEnumerable<Delta.Agent.Picture.PictureRecord> records, bool reset, CancellationToken ct)
    {
        using var response = await _http.PostAsJsonAsync("api/spoke/records", RecordsBody(seq, records, reset), Json, ct);
        return Records(await ReadAsync(response, ct), seq);
    }

    internal static JsonObject RecordsBody(long seq, IEnumerable<Delta.Agent.Picture.PictureRecord> records, bool reset) => new()
    {
        ["seq"] = seq,
        ["reset"] = reset,
        ["records"] = new JsonArray(records.Select(r => (JsonNode)Delta.Agent.Picture.PictureWire.ToJson(r)).ToArray()),
    };

    /// <summary>What Delta said to a batch (an older Delta says only ok: then it has the batch).</summary>
    internal static RecordsReply Records(JsonNode? body, long seq) => new((long?)body?["have"] ?? seq, (bool?)body?["resend"] == true);

    /// <summary>The workspace has the note: Delta deletes its copy.</summary>
    public Task InboundDoneAsync(string id, CancellationToken ct) => PostAsync($"api/spoke/inbound/{Uri.EscapeDataString(id)}/done", new { }, ct);

    public Task AnswerAsync(SpokeAnswer answer, CancellationToken ct) => PostAsync("api/spoke/answer", answer, ct);

    public Task NeedsAsync(System.Text.Json.Nodes.JsonObject needs, CancellationToken ct) => PostAsync("api/spoke/needs", needs, ct);

    public async Task<HubDirectory> DirectoryAsync(CancellationToken ct)
    {
        using var response = await _http.GetAsync("api/spoke/directory", ct);
        var body = await ReadAsync(response, ct);
        return new HubDirectory((string?)body?["ownerPub"], body?["keys"].Deserialize<List<DirectoryKey>>(Json) ?? [],
            body?["workspace"].Deserialize<WorkspaceEntry>(Json));
    }

    /// <summary>What Delta sends about the others; with the version this workspace has, only <c>same</c> when it hasn't changed.</summary>
    public async Task<System.Text.Json.Nodes.JsonObject> ContextAsync(string? have, CancellationToken ct)
    {
        using var response = await _http.GetAsync($"api/spoke/context{(have is null ? "" : $"?have={Uri.EscapeDataString(have)}")}", ct);
        return await ReadAsync(response, ct) as System.Text.Json.Nodes.JsonObject ?? [];
    }

    public async Task<(string Json, KeySignature? Signature)> SettingsAsync(CancellationToken ct)
    {
        using var response = await _http.GetAsync("api/spoke/settings", ct);
        var body = await ReadAsync(response, ct);
        return ((string?)body?["json"] ?? WorkspaceSettings.Default.ToJson(), body?["signature"].Deserialize<KeySignature>(Json));
    }

    private async Task PostAsync(string path, object body, CancellationToken ct)
    {
        using var response = await _http.PostAsJsonAsync(path, body, Json, ct);
        await ReadAsync(response, ct);
    }

    private static async Task<JsonNode?> ReadAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var text = await response.Content.ReadAsStringAsync(ct);
        JsonNode? body = null;
        try
        {
            body = text.Length > 0 ? JsonNode.Parse(text) : null;
        }
        catch (JsonException)
        {
        }
        if (!response.IsSuccessStatusCode)
        {
            var error = (body as JsonObject)?["error"]?.GetValue<string>();
            throw new HubRefusedException(response.StatusCode, error ?? response.StatusCode switch
            {
                HttpStatusCode.Unauthorized => "Delta didn't accept this workspace's pairing (removed, or never paired).",
                _ => $"Delta answered {(int)response.StatusCode}.",
            });
        }
        return body;
    }

    public void Dispose() => _http.Dispose();
}

/// <summary>A note sealed for this workspace, waiting on Delta (and the size of its encrypted file; 0: none).</summary>
public sealed record SpokeInbound(string Id, InboundEnvelope Envelope, long Size);
