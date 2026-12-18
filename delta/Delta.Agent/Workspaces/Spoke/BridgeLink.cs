using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;

using Delta.Agent;

namespace Delta.Workspaces.Spoke;

/// <summary>
/// The message bridge on the workspace's machine (DeltaBridge: Google Messages and Messenger) as one of its connectors
/// (docs/orchestrator.md, "Connectors"). The workspace claims it, and from then on fetches the messages itself
/// (<see cref="BridgePuller"/>) instead of the bridge posting them to Delta: they never pass through Delta. Its control API is
/// on this machine only, behind the key in the bridge's folder.
/// </summary>
public sealed class BridgeLink(DeltaOptions options, HttpMessageHandler? handler = null)
{
    private string Owner => options.Compartment;

    private HttpClient Client()
    {
        var http = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        http.BaseAddress = new Uri(options.BridgeUrl);
        http.Timeout = TimeSpan.FromMinutes(3);
        var key = File.Exists(options.BridgeKeyPath) ? File.ReadAllText(options.BridgeKeyPath).Trim() : null;
        if (key is not { Length: > 0 })
        {
            throw new InvalidOperationException("There's no message bridge on this machine (DeltaBridge isn't installed, or this account can't read its key).");
        }
        http.DefaultRequestHeaders.Add("X-Bridge-Key", key);
        return http;
    }

    /// <summary>Each bridge's state (paired, logged in, the pairing emoji while pairing) and who has it.</summary>
    public async Task<JsonObject> StatusAsync(CancellationToken ct)
    {
        using var http = Client();
        var status = await http.GetFromJsonAsync<JsonObject>("status", ct) ?? [];
        var consumer = await GetAsync(http, "consumer", ct);
        return new JsonObject
        {
            ["owner"] = (string?)consumer?["owner"] ?? "",
            ["waiting"] = (int?)consumer?["waiting"] ?? 0,
            ["bridges"] = status,
        };
    }

    public Task ClaimAsync(CancellationToken ct) => PostAsync("claim", new JsonObject { ["owner"] = Owner }, ct);

    public Task ReleaseAsync(CancellationToken ct) => PostAsync("release", new JsonObject { ["owner"] = Owner }, ct);

    /// <summary>Messages waiting for this workspace (seq, batch), oldest first.</summary>
    public async Task<IReadOnlyList<(long Seq, TextBatch Batch)>> PullAsync(CancellationToken ct)
    {
        using var http = Client();
        using var response = await http.GetAsync($"pull?owner={Uri.EscapeDataString(Owner)}&after=0", ct);
        var body = await Read(response, ct);
        return [.. (body["items"] as JsonArray ?? []).OfType<JsonObject>()
            .Select(i => ((long)i["seq"]!, i["batch"].Deserialize<TextBatch>(HubClient.Json)!))];
    }

    public Task AckAsync(long seq, CancellationToken ct) => PostAsync("ack", new JsonObject { ["owner"] = Owner, ["seq"] = seq }, ct);

    /// <summary>Starts re-pairing Google Messages: <see cref="StatusAsync"/> then shows the emoji to tap on the phone.</summary>
    public Task<JsonObject> PairGoogleMessagesAsync(CancellationToken ct) => PostAsync("gmessages/pair", null, ct);

    /// <summary>The cookies from Messenger's login on the phone (sealed to this workspace on the way).</summary>
    public Task<JsonObject> MessengerCookiesAsync(JsonObject cookies, CancellationToken ct) => PostAsync("messenger/cookies", cookies, ct);

    private async Task<JsonObject> PostAsync(string path, JsonObject? body, CancellationToken ct)
    {
        using var http = Client();
        using var response = await http.PostAsync(path, body is null ? null : JsonContent.Create(body), ct);
        return await Read(response, ct);
    }

    private static async Task<JsonObject?> GetAsync(HttpClient http, string path, CancellationToken ct)
    {
        using var response = await http.GetAsync(path, ct);
        return response.IsSuccessStatusCode ? await response.Content.ReadFromJsonAsync<JsonObject>(ct) : null;  // an older bridge: no pull mode
    }

    private static async Task<JsonObject> Read(HttpResponseMessage response, CancellationToken ct)
    {
        var text = await response.Content.ReadAsStringAsync(ct);
        JsonObject? body = null;
        try
        {
            body = JsonNode.Parse(text) as JsonObject;
        }
        catch (JsonException)
        {
        }
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException((string?)body?["error"] ?? (response.StatusCode == System.Net.HttpStatusCode.NotFound
                ? "The message bridge here is too old for workspaces (update DeltaBridge)."
                : $"The message bridge answered {(int)response.StatusCode}."));
        }
        return body ?? [];
    }
}

/// <summary>Fetches the messages waiting at the bridge for this workspace, into its texts (then tells the bridge it has them).</summary>
public sealed class BridgePuller(BridgeLink bridge, Texts texts, MailTriage mail, ILogger<BridgePuller> log) : BackgroundService
{
    private static readonly TimeSpan Every = TimeSpan.FromSeconds(5);

    private bool _claimed;

    /// <summary>
    /// One round: what's waiting, kept, then acknowledged. The number of batches taken. It runs only for a workspace with the
    /// bridge connector, so it claims the bridge first (once; the same owner again is fine): one that came by a move (Delta's
    /// engine had the bridge) or was set up before the bridge could be claimed has it then. If another workspace has it, it
    /// says so rather than taking it.
    /// </summary>
    public async Task<int> PullOnceAsync(CancellationToken ct)
    {
        if (!_claimed)
        {
            await bridge.ClaimAsync(ct);
            _claimed = true;
        }
        var items = await bridge.PullAsync(ct);
        if (items.Count == 0)
        {
            return 0;
        }
        mail.EnsureReady();  // texts make loops, which read the mail tables (a workspace may have no mailbox)
        foreach (var (_, batch) in items)
        {
            texts.Add(batch);  // kept before it's acknowledged; taking one twice is harmless (each message is kept once)
        }
        await bridge.AckAsync(items.Max(i => i.Seq), ct);
        return items.Count;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var failing = false;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (await PullOnceAsync(stoppingToken) is > 0 and var n)
                {
                    log.LogInformation("{Count} message batches from the bridge.", n);
                }
                failing = false;
            }
            catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or TaskCanceledException { InnerException: TimeoutException })
            {
                if (!failing)
                {
                    log.LogWarning("Can't fetch from the message bridge: {Message}", ex.Message);
                }
                failing = true;
            }
            await Task.Delay(failing ? Every * 12 : Every, stoppingToken);
        }
    }
}
