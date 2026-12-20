using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Delta.Agent;

/// <summary>
/// Talks to the DeltaBridge service (src/Connectors/MessageBridge: Google Messages + Messenger) over its local
/// control API (127.0.0.1:5190, key in bridge\bridge_key.txt) for the app's Settings → Message
/// bridges: status, re-pairing Google Messages, and new Messenger cookies from the in-app login.
/// Also watches the bridges and notifies the user when one needs them (re-pair / log in again)
/// or the service is down. Cookie values pass straight through; Delta never stores or logs them.
/// </summary>
public sealed class Bridges(DeltaOptions options, IHttpClientFactory httpFactory, Outbox outbox, ILogger<Bridges> log)
    : BackgroundService
{
    private readonly Dictionary<string, string> _lastState = [];  // per bridge, so each change alerts once

    private static readonly Dictionary<string, string> Names = new() { ["gmessages"] = "Google Messages", ["messenger"] = "Messenger" };

    private HttpClient Client()
    {
        var http = httpFactory.CreateClient("bridge");
        var keyFile = options.BridgeKeyPath;
        if (File.Exists(keyFile))
        {
            http.DefaultRequestHeaders.Add("X-Bridge-Key", File.ReadAllText(keyFile).Trim());
        }
        return http;
    }

    /// <summary>Each bridge's status, or null if the bridge service isn't reachable.</summary>
    public async Task<JsonObject?> StatusAsync(CancellationToken ct)
    {
        try
        {
            return await Client().GetFromJsonAsync<JsonObject>("status", ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException { InnerException: TimeoutException })
        {
            return null;
        }
    }

    public async Task<JsonObject?> PairGMessagesAsync(CancellationToken ct)
    {
        using var response = await Client().PostAsync("gmessages/pair", null, ct);
        return await response.Content.ReadFromJsonAsync<JsonObject>(ct);
    }

    public async Task<JsonObject?> ImportGMessagesAsync(int days, CancellationToken ct)
    {
        using var response = await Client().PostAsync($"gmessages/import?days={days}", null, ct);
        return await response.Content.ReadFromJsonAsync<JsonObject>(ct);
    }

    /// <summary>Hands the in-app login's cookies to the bridge. Returns (ok, account name or error).</summary>
    public async Task<(bool Ok, string Message)> MessengerCookiesAsync(JsonObject cookies, CancellationToken ct)
    {
        using var response = await Client().PostAsJsonAsync("messenger/cookies", cookies, ct);
        var body = await response.Content.ReadFromJsonAsync<JsonObject>(ct);
        return response.IsSuccessStatusCode
            ? (true, (string?)body?["account"] ?? "")
            : (false, (string?)body?["error"] ?? $"HTTP {(int)response.StatusCode}");
    }

    // ---- watching -----------------------------------------------------------------------

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Delay(TimeSpan.FromMinutes(2), stoppingToken);
        var downSince = (DateTimeOffset?)null;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var status = await StatusAsync(stoppingToken);
                if (status is null)
                {
                    downSince ??= DateTimeOffset.Now;
                    if (DateTimeOffset.Now - downSince > TimeSpan.FromMinutes(15))
                    {
                        AlertOnce("service", "down", "Message bridge is down",
                            "Delta isn't getting Google Messages or Messenger messages: the DeltaBridge service on the server isn't responding.");
                    }
                }
                else
                {
                    downSince = null;
                    AlertOnce("service", "up", null, null);
                    foreach (var (name, node) in status)
                    {
                        var state = StateOf(node);
                        var label = Names.GetValueOrDefault(name, name);
                        AlertOnce(name, state.Name(), $"{label} needs you",
                            state == BridgeState.NeedsPairing
                                ? $"{label} is no longer paired with Delta. Open Delta → Settings → Message bridges → Re-pair."
                                : $"{label} logged Delta out. Open Delta → Settings → Message bridges → Log in to Messenger.");
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogDebug("Bridge check failed: {Message}", ex.Message);
            }
            await Task.Delay(TimeSpan.FromMinutes(2), stoppingToken);
        }
    }

    /// <summary>What a bridge's status says it is, however it's written (a bridge from before said "needs_pairing").</summary>
    public static BridgeState StateOf(JsonNode? bridge) => EnumText.Parse<BridgeState>((string?)bridge?["state"]) ?? BridgeState.Unknown;

    /// <summary>A state only the user can fix: re-pairing Google Messages, logging in to Messenger again.</summary>
    public static bool NeedsUser(BridgeState state) => state is BridgeState.NeedsPairing or BridgeState.NeedsLogin;

    /// <summary>Notifies when a bridge newly enters a state that needs the user (once per change).</summary>
    private void AlertOnce(string bridge, string state, string? title, string? message)
    {
        _lastState.TryGetValue(bridge, out var previous);
        if (previous == state)
        {
            return;
        }
        _lastState[bridge] = state;
        var needsUser = state == "down" || NeedsUser(EnumText.Parse<BridgeState>(state) ?? BridgeState.Unknown);
        if (needsUser && title is not null && message is not null)
        {
            log.LogWarning("Bridge {Bridge}: {State}", bridge, state);
            outbox.Add(NotificationKind.Alert, title, message, $"delta-bridge-{bridge}");
        }
    }
}

/// <summary>What a message bridge says it is.</summary>
[System.Text.Json.Serialization.JsonConverter(typeof(CamelCaseEnum<BridgeState>))]
public enum BridgeState
{
    /// <summary>It said nothing Delta knows.</summary>
    Unknown,
    NotSetUp,
    Connecting,
    Connected,
    Disconnected,
    NeedsPairing,
    NeedsLogin,
}
