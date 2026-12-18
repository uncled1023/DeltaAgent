using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;

namespace Delta.Agent;

/// <summary>
/// Home Assistant REST client: Delta's "hands", and one of the connections it reads from (the home, calendars, where people
/// are). Delta only calls specific services through typed tools (see <see cref="DeltaTools"/>), never arbitrary ones.
/// <para>
/// It's a connection Delta uses when it has it, not something it needs: without a token (<see cref="Connected"/> false), reads
/// of state and history come back empty, so the checks that use them have nothing to say, and actions (and service calls that
/// return data, like a calendar's events) say plainly that Home Assistant isn't connected.
/// </para>
/// </summary>
public sealed class HomeAssistant
{
    public const string BuiltInAgent = "conversation.home_assistant";

    private readonly HttpClient _http;
    private readonly Secrets _secrets;

    public HomeAssistant(HttpClient http, DeltaOptions options, Secrets secrets)
    {
        _http = http;
        _secrets = secrets;
        _http.BaseAddress = new Uri(options.HomeAssistantUrl.TrimEnd('/') + "/");
        _http.Timeout = TimeSpan.FromSeconds(30);
    }

    /// <summary>Whether there's a token to reach Home Assistant with.</summary>
    public bool Connected => _secrets.HomeAssistantToken is not null;

    /// <summary>A request with the token, or the reason there can't be one.</summary>
    private HttpRequestMessage Request(HttpMethod method, string path, HttpContent? content = null)
    {
        var token = _secrets.HomeAssistantToken
            ?? throw new HomeAssistantNotConnectedException($"Home Assistant isn't connected: there's no token in {_secrets.HomeAssistantTokenPath}.");
        var request = new HttpRequestMessage(method, path) { Content = content };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return request;
    }

    /// <summary>Calls a service. With <paramref name="returnResponse"/> returns the service_response object.</summary>
    public async Task<JsonNode?> CallServiceAsync(string domain, string service, JsonObject data, bool returnResponse = false,
        CancellationToken ct = default)
    {
        var path = $"api/services/{domain}/{service}" + (returnResponse ? "?return_response" : "");
        using var request = Request(HttpMethod.Post, path, new StringContent(data.ToJsonString(), Encoding.UTF8, "application/json"));
        using var response = await _http.SendAsync(request, ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"Home Assistant {domain}.{service} failed: HTTP {(int)response.StatusCode} {Truncate(body, 200)}");
        }
        return returnResponse ? JsonNode.Parse(body)?["service_response"] : null;
    }

    /// <summary>One entity's state object (state + attributes), or null if it doesn't exist.</summary>
    public async Task<JsonNode?> GetStateAsync(string entityId, CancellationToken ct = default)
    {
        if (!Connected)
        {
            return null;  // no connection, no state
        }
        using var request = Request(HttpMethod.Get, $"api/states/{Uri.EscapeDataString(entityId)}");
        using var response = await _http.SendAsync(request, ct);
        return response.IsSuccessStatusCode ? JsonNode.Parse(await response.Content.ReadAsStringAsync(ct)) : null;
    }

    /// <summary>Every entity's state (read only), for the watchtower's home checks.</summary>
    public async Task<JsonArray> GetStatesAsync(CancellationToken ct = default)
    {
        if (!Connected)
        {
            return [];
        }
        using var request = Request(HttpMethod.Get, "api/states");
        using var response = await _http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        return JsonNode.Parse(await response.Content.ReadAsStringAsync(ct)) as JsonArray ?? [];
    }

    /// <summary>
    /// The state changes of <paramref name="entities"/> since <paramref name="since"/> (read only): one list per entity,
    /// oldest first, each change with its state and when (the first carries the entity id).
    /// </summary>
    public async Task<List<List<JsonNode?>>> HistoryAsync(IEnumerable<string> entities, DateTimeOffset since, CancellationToken ct = default)
    {
        // end_time: without it HA returns only the first day after `since`.
        var path = $"api/history/period/{Uri.EscapeDataString(since.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ"))}"
            + $"?end_time={Uri.EscapeDataString(DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ"))}"
            + $"&filter_entity_id={Uri.EscapeDataString(string.Join(",", entities))}&minimal_response&no_attributes";
        if (!Connected)
        {
            return [];
        }
        using var request = Request(HttpMethod.Get, path);
        using var response = await _http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        var json = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct)) as JsonArray ?? [];
        return json.Select(series => (series as JsonArray ?? []).ToList()).ToList();
    }

    /// <summary>
    /// Sends a sentence to HA's built-in (non-LLM) intent agent: device control and state questions for entities exposed to
    /// Assist, plus weather. Entities: what it acted on or answered about (its response's targets, successes and failures).
    /// </summary>
    public async Task<(string Speech, bool Ok, IReadOnlyList<string> Entities)> ConverseAsync(string text, CancellationToken ct = default)
    {
        var body = new JsonObject { ["text"] = text, ["agent_id"] = BuiltInAgent, ["language"] = "en" };
        using var request = Request(HttpMethod.Post, "api/conversation/process", new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"));
        using var response = await _http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        var json = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct));
        var r = json?["response"];
        var speech = (string?)r?["speech"]?["plain"]?["speech"] ?? "";
        var entities = new[] { "targets", "success", "failed" }
            .SelectMany(k => r?["data"]?[k] as JsonArray ?? [])
            .Select(t => (string?)t?["id"]).OfType<string>().Distinct().ToList();
        return (speech, (string?)r?["response_type"] != "error", entities);
    }

    /// <summary>
    /// Whether a built-in-agent answer can't be trusted: it touched a thermostat. HA's built-in "set temperature" sends one
    /// temperature, which a thermostat running heat and AC as a range (the Nest, in heat-cool) ignores while HA says
    /// "Temperature set"; Delta's thermostat tools (the house's thermostat scripts) do it right.
    /// </summary>
    public static bool NotForBuiltIn(IReadOnlyList<string> entities) =>
        entities.Any(e => e.StartsWith("climate.", StringComparison.Ordinal));

    /// <summary>
    /// Home Assistant's own tools for language models (its Model Context Protocol server, the <c>mcp_server</c> integration,
    /// set to the Assist API only): live state and device control for what's exposed to Assist. See <see cref="HomeTools"/>.
    /// </summary>
    public async Task<JsonArray> McpToolsAsync(CancellationToken ct = default) =>
        (await McpAsync("tools/list", new JsonObject(), ct))?["tools"] as JsonArray ?? [];

    /// <summary>Runs one of HA's MCP tools: its text reply, and whether HA called it an error.</summary>
    public async Task<(string Text, bool IsError)> McpCallAsync(string tool, JsonObject arguments, CancellationToken ct = default)
    {
        var result = await McpAsync("tools/call", new JsonObject { ["name"] = tool, ["arguments"] = arguments }, ct);
        var text = string.Join("\n", (result?["content"] as JsonArray ?? []).Select(c => (string?)c?["text"]).Where(t => t is { Length: > 0 }));
        return (text, (bool?)result?["isError"] ?? false);
    }

    /// <summary>One JSON-RPC call to HA's MCP endpoint (stateless: no session to open first). The reply is JSON or one SSE event.</summary>
    private async Task<JsonNode?> McpAsync(string method, JsonObject parameters, CancellationToken ct)
    {
        var body = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = method, ["params"] = parameters };
        using var request = Request(HttpMethod.Post, "api/mcp", new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"));
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        using var response = await _http.SendAsync(request, ct);
        var text = await response.Content.ReadAsStringAsync(ct);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            throw new HttpRequestException("Home Assistant's MCP server isn't set up (Settings → Devices & services → Model Context Protocol Server, Assist API).");
        }
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"Home Assistant MCP {method} failed: HTTP {(int)response.StatusCode} {Truncate(text, 200)}");
        }
        if (response.Content.Headers.ContentType?.MediaType == "text/event-stream")
        {
            text = text.Split('\n').Where(l => l.StartsWith("data:", StringComparison.Ordinal)).Select(l => l[5..].Trim()).LastOrDefault() ?? "";
        }
        var json = JsonNode.Parse(text);
        if (json?["error"] is { } error)
        {
            throw new HttpRequestException($"Home Assistant MCP {method}: {(string?)error["message"] ?? error.ToJsonString()}");
        }
        return json?["result"];
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "…";
}

/// <summary>Home Assistant was needed for something (an action, a calendar) and there's no token to reach it with.</summary>
public sealed class HomeAssistantNotConnectedException(string message) : InvalidOperationException(message);
