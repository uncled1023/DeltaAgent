using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Delta.Agent;

/// <summary>A tool Monarch's MCP server offers.</summary>
public sealed record MonarchTool(string Name, string Description, JsonNode? InputSchema);

/// <summary>
/// Monarch (the user's finances) through its official MCP connector (<see cref="DeltaOptions.MonarchUrl"/>). Delta signs in the
/// way any MCP client does: it registers itself with Monarch (dynamic client registration), the user signs in to Monarch in their
/// browser and approves read-only access (scope <c>mcp:read</c>, with PKCE), and Delta keeps the tokens, renewing them as they
/// expire. Only Delta holds them (<c>monarch.json</c> in the data directory, like the Home Assistant token); nothing in Monarch is
/// ever changed. Calls go over MCP's Streamable HTTP: JSON-RPC posts, answered as JSON or as server-sent events.
/// </summary>
public sealed class Monarch(DeltaOptions options, IHttpClientFactory http, ILogger<Monarch> log)
{
    /// <summary>Read-only: Monarch's other scope (mcp:write) is never asked for.</summary>
    public const string Scope = "mcp:read";

    private const string ProtocolVersion = "2025-06-18";

    private readonly ConcurrentDictionary<string, Pending> _pending = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string? _session;
    private int _nextId;

    private sealed record Pending(string Verifier, string RedirectUri, DateTimeOffset Expires);

    /// <summary>What Delta keeps about the connection (<c>monarch.json</c>).</summary>
    public sealed class State
    {
        public string? ClientId { get; set; }
        public string? RedirectUri { get; set; }
        public string? AccessToken { get; set; }
        public string? RefreshToken { get; set; }
        public DateTimeOffset? ExpiresAt { get; set; }
        public DateTimeOffset? ConnectedAt { get; set; }
        public string? LastError { get; set; }
    }

    private string StatePath => options.DataPath("monarch.json");

    private Uri Mcp => new(options.MonarchUrl);
    private Uri Origin => new(Mcp.GetLeftPart(UriPartial.Authority));

    public bool Connected => Load().RefreshToken is { Length: > 0 } || Load().AccessToken is { Length: > 0 };

    public State Status() => Load();

    // ---- signing in -------------------------------------------------------------------------------------------------

    /// <summary>
    /// The first step of connecting: registers Delta with Monarch for <paramref name="redirectUri"/> (once per redirect address)
    /// and returns the page where the user signs in to Monarch and approves read-only access. Monarch then sends the browser to
    /// <paramref name="redirectUri"/> with a code (<see cref="CompleteAsync"/>).
    /// </summary>
    public async Task<string> StartAsync(string redirectUri, CancellationToken ct)
    {
        var meta = await AuthServerAsync(ct);
        var state = Load();
        if (state.ClientId is null || state.RedirectUri != redirectUri)
        {
            JsonNode registration;
            try
            {
                registration = await PostJsonAsync(new Uri((string)meta["registration_endpoint"]!), new JsonObject
                {
                    ["client_name"] = "Delta (personal assistant)",
                    ["redirect_uris"] = new JsonArray(redirectUri),
                    ["grant_types"] = new JsonArray("authorization_code", "refresh_token"),
                    ["response_types"] = new JsonArray("code"),
                    ["token_endpoint_auth_method"] = "none",
                    ["scope"] = Scope,
                }, ct);
            }
            catch (HttpRequestException ex) when (ex.Message.Contains("invalid_redirect_uri", StringComparison.Ordinal))
            {
                // Monarch takes only return addresses on its approved list, and addresses on this machine (localhost).
                throw new RedirectNotApprovedException(redirectUri);
            }
            state.ClientId = (string?)registration["client_id"] ?? throw new InvalidOperationException("Monarch didn't return a client id.");
            state.RedirectUri = redirectUri;
            Save(state);
        }
        foreach (var old in _pending.Where(p => p.Value.Expires < DateTimeOffset.Now).Select(p => p.Key))
        {
            _pending.TryRemove(old, out _);
        }
        var verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
        var key = Base64Url(RandomNumberGenerator.GetBytes(24));
        _pending[key] = new Pending(verifier, redirectUri, DateTimeOffset.Now.AddMinutes(15));
        var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        return $"{(string)meta["authorization_endpoint"]!}?response_type=code&client_id={Uri.EscapeDataString(state.ClientId)}" +
            $"&redirect_uri={Uri.EscapeDataString(redirectUri)}&scope={Uri.EscapeDataString(Scope)}&state={Uri.EscapeDataString(key)}" +
            $"&code_challenge={challenge}&code_challenge_method=S256&resource={Uri.EscapeDataString(options.MonarchUrl)}";
    }

    /// <summary>Monarch sent the browser back: trades the code for tokens. False if the state is unknown or expired.</summary>
    public async Task<bool> CompleteAsync(string state, string code, CancellationToken ct)
    {
        if (!_pending.TryRemove(state, out var pending) || pending.Expires < DateTimeOffset.Now)
        {
            return false;
        }
        var saved = Load();
        var tokens = await TokenAsync(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["redirect_uri"] = pending.RedirectUri,
            ["client_id"] = saved.ClientId!,
            ["code_verifier"] = pending.Verifier,
            ["resource"] = options.MonarchUrl,
        }, ct);
        Keep(saved, tokens);
        saved.ConnectedAt = DateTimeOffset.Now;
        saved.LastError = null;
        Save(saved);
        _session = null;
        log.LogInformation("Monarch connected");
        return true;
    }

    /// <summary>Forgets the tokens (and tells Monarch to revoke them). The registration is kept for the next connect.</summary>
    public async Task DisconnectAsync(CancellationToken ct)
    {
        var state = Load();
        try
        {
            var meta = await AuthServerAsync(ct);
            if (meta["revocation_endpoint"] is { } revoke && state.RefreshToken is { } refresh && state.ClientId is { } client)
            {
                using var form = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["token"] = refresh, ["token_type_hint"] = "refresh_token", ["client_id"] = client,
                });
                await Client().PostAsync((string)revoke!, form, ct);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning("Monarch revoke failed: {Message}", ex.Message);
        }
        state.AccessToken = state.RefreshToken = null;
        state.ExpiresAt = state.ConnectedAt = null;
        Save(state);
        _session = null;
    }

    // ---- MCP --------------------------------------------------------------------------------------------------------

    /// <summary>The tools Monarch offers this connection.</summary>
    public async Task<List<MonarchTool>> ToolsAsync(CancellationToken ct)
    {
        var result = await RequestAsync("tools/list", new JsonObject(), ct);
        return [.. (result?["tools"]?.AsArray() ?? []).Select(t => new MonarchTool((string?)t?["name"] ?? "", (string?)t?["description"] ?? "",
            t?["inputSchema"]?.DeepClone()))];
    }

    /// <summary>
    /// Whether a Monarch tool only reads. Delta asked for read-only access, and also never calls one that changes anything
    /// (Monarch offers both: Create…, Update…, Delete…, Allocate…, Set…).
    /// </summary>
    public static bool ReadsOnly(string tool) => tool.StartsWith("Get", StringComparison.Ordinal) || tool.StartsWith("List", StringComparison.Ordinal);

    /// <summary>Calls a Monarch tool that only reads (<see cref="ReadsOnly"/>); the JSON (or text) it returns.</summary>
    public async Task<string> CallAsync(string tool, JsonObject arguments, CancellationToken ct)
    {
        if (!ReadsOnly(tool))
        {
            throw new InvalidOperationException($"Delta only reads from Monarch; {tool} would change something.");
        }
        var result = await RequestAsync("tools/call", new JsonObject { ["name"] = tool, ["arguments"] = arguments }, ct);
        if (result?["isError"]?.GetValue<bool>() == true)
        {
            throw new InvalidOperationException($"Monarch's {tool} failed: {Text(result)}");
        }
        // Monarch's structured answer is {"result": "<JSON text>"}: the JSON itself.
        return result?["structuredContent"] is { } structured
            ? structured["result"] is JsonValue v && v.TryGetValue<string>(out var inner) ? inner : structured.ToJsonString()
            : Text(result);

        static string Text(JsonNode? r) => string.Join("\n", (r?["content"]?.AsArray() ?? []).Where(c => (string?)c?["type"] == "text").Select(c => (string?)c?["text"]));
    }

    private async Task<JsonNode?> RequestAsync(string method, JsonObject parameters, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    _session ??= await InitializeAsync(ct);
                    return await RpcAsync(method, parameters, _session, ct);
                }
                catch (SessionExpiredException) when (attempt == 0)
                {
                    _session = null;  // the server forgot the session: start a new one, once
                }
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<string> InitializeAsync(CancellationToken ct)
    {
        var (_, session) = await PostRpcAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = Interlocked.Increment(ref _nextId),
            ["method"] = "initialize",
            ["params"] = new JsonObject
            {
                ["protocolVersion"] = ProtocolVersion,
                ["capabilities"] = new JsonObject(),
                ["clientInfo"] = new JsonObject { ["name"] = "Delta", ["version"] = "1.0" },
            },
        }, null, ct);
        await PostRpcAsync(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/initialized" }, session, ct);
        return session ?? "";
    }

    private async Task<JsonNode?> RpcAsync(string method, JsonObject parameters, string session, CancellationToken ct)
    {
        var (response, _) = await PostRpcAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0", ["id"] = Interlocked.Increment(ref _nextId), ["method"] = method, ["params"] = parameters,
        }, session, ct);
        if (response?["error"] is { } error)
        {
            throw new InvalidOperationException($"Monarch: {(string?)error["message"] ?? error.ToJsonString()}");
        }
        return response?["result"];
    }

    /// <summary>One JSON-RPC message; the response (null for a notification) and the session id the server gave.</summary>
    private async Task<(JsonNode? Response, string? Session)> PostRpcAsync(JsonObject message, string? session, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, Mcp)
            {
                Content = new StringContent(message.ToJsonString(), Encoding.UTF8, "application/json"),
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await AccessTokenAsync(attempt > 0, ct));
            request.Headers.Accept.ParseAdd("application/json");
            request.Headers.Accept.ParseAdd("text/event-stream");
            request.Headers.Add("MCP-Protocol-Version", ProtocolVersion);
            if (session is { Length: > 0 })
            {
                request.Headers.Add("Mcp-Session-Id", session);
            }
            using var response = await Client().SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (response.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
            {
                continue;  // the access token expired early: renew it and try again
            }
            if (response.StatusCode == HttpStatusCode.NotFound && session is { Length: > 0 })
            {
                throw new SessionExpiredException();
            }
            if (!response.IsSuccessStatusCode)
            {
                var body = await response.Content.ReadAsStringAsync(ct);
                throw new HttpRequestException($"Monarch answered {(int)response.StatusCode}: {Quarantine.Clip(body, 300)}", null, response.StatusCode);
            }
            var newSession = response.Headers.TryGetValues("Mcp-Session-Id", out var ids) ? ids.FirstOrDefault() : null;
            if (message["id"] is null)
            {
                return (null, newSession ?? session);
            }
            var id = message["id"]!.ToJsonString();
            if (response.Content.Headers.ContentType?.MediaType == "text/event-stream")
            {
                return (await FromEventsAsync(await response.Content.ReadAsStreamAsync(ct), id, ct), newSession ?? session);
            }
            return (JsonNode.Parse(await response.Content.ReadAsStringAsync(ct)), newSession ?? session);
        }
    }

    /// <summary>The JSON-RPC response with <paramref name="id"/> among the server-sent events (it may send notifications first).</summary>
    public static async Task<JsonNode?> FromEventsAsync(Stream stream, string id, CancellationToken ct)
    {
        using var reader = new StreamReader(stream);
        var data = new StringBuilder();
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                data.Append(line.AsSpan(5).TrimStart()).Append('\n');
            }
            else if (line.Length == 0 && data.Length > 0)
            {
                var message = JsonNode.Parse(data.ToString());
                data.Clear();
                if (message?["id"]?.ToJsonString() == id)
                {
                    return message;
                }
            }
        }
        return data.Length > 0 && JsonNode.Parse(data.ToString()) is { } last && last["id"]?.ToJsonString() == id ? last : null;
    }

    private sealed class SessionExpiredException : Exception;

    /// <summary>Monarch won't send the browser back to this address (not on its approved list).</summary>
    public sealed class RedirectNotApprovedException(string redirectUri) : Exception(
        $"Monarch only returns to addresses it has approved, and {new Uri(redirectUri).GetLeftPart(UriPartial.Authority)} isn't one yet. " +
        $"Either connect from Delta's website opened on the server itself (http://localhost:5180), or ask Monarch to approve " +
        $"{redirectUri} at https://app.monarch.com/settings/integrations.")
    {
        public string RedirectUri { get; } = redirectUri;
    }

    // ---- tokens -----------------------------------------------------------------------------------------------------

    /// <summary>A valid access token, renewed with the refresh token when it's (nearly) expired or <paramref name="force"/>.</summary>
    private async Task<string> AccessTokenAsync(bool force, CancellationToken ct)
    {
        var state = Load();
        if (!force && state.AccessToken is { Length: > 0 } token && (state.ExpiresAt is null || state.ExpiresAt > DateTimeOffset.Now.AddMinutes(1)))
        {
            return token;
        }
        if (state.RefreshToken is not { Length: > 0 } refresh || state.ClientId is null)
        {
            throw new InvalidOperationException("Monarch isn't connected. Connect it in Delta's Settings.");
        }
        try
        {
            var tokens = await TokenAsync(new Dictionary<string, string>
            {
                ["grant_type"] = "refresh_token", ["refresh_token"] = refresh, ["client_id"] = state.ClientId, ["resource"] = options.MonarchUrl,
            }, ct);
            Keep(state, tokens);
            state.LastError = null;
            Save(state);
            return state.AccessToken!;
        }
        catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized)
        {
            // The refresh token was revoked or expired: the user has to connect again.
            state.AccessToken = state.RefreshToken = null;
            state.LastError = "Monarch signed Delta out; connect it again in Settings.";
            Save(state);
            throw new InvalidOperationException(state.LastError);
        }
    }

    private static void Keep(State state, JsonNode tokens)
    {
        state.AccessToken = (string?)tokens["access_token"] ?? throw new InvalidOperationException("Monarch didn't return an access token.");
        state.RefreshToken = (string?)tokens["refresh_token"] ?? state.RefreshToken;
        state.ExpiresAt = tokens["expires_in"] is { } seconds ? DateTimeOffset.Now.AddSeconds(seconds.GetValue<double>()) : null;
    }

    private async Task<JsonNode> TokenAsync(Dictionary<string, string> form, CancellationToken ct)
    {
        var meta = await AuthServerAsync(ct);
        using var content = new FormUrlEncodedContent(form);
        using var response = await Client().PostAsync((string)meta["token_endpoint"]!, content, ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"Monarch's sign-in answered {(int)response.StatusCode}: {Quarantine.Clip(body, 300)}", null, response.StatusCode);
        }
        return JsonNode.Parse(body)!;
    }

    private JsonNode? _meta;

    /// <summary>Monarch's OAuth endpoints, found the standard way (protected-resource metadata, then the server's).</summary>
    private async Task<JsonNode> AuthServerAsync(CancellationToken ct)
    {
        if (_meta is not null)
        {
            return _meta;
        }
        var resource = JsonNode.Parse(await Client().GetStringAsync(new Uri(Origin, "/.well-known/oauth-protected-resource" + Mcp.AbsolutePath.TrimEnd('/')), ct));
        var issuer = ((string?)resource?["authorization_servers"]?[0] ?? Origin.ToString()).TrimEnd('/');
        return _meta = JsonNode.Parse(await Client().GetStringAsync($"{issuer}/.well-known/oauth-authorization-server", ct))!;
    }

    private async Task<JsonNode> PostJsonAsync(Uri url, JsonObject body, CancellationToken ct)
    {
        using var content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        using var response = await Client().PostAsync(url, content, ct);
        var text = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"Monarch answered {(int)response.StatusCode}: {Quarantine.Clip(text, 300)}", null, response.StatusCode);
        }
        return JsonNode.Parse(text)!;
    }

    private HttpClient Client() => http.CreateClient("monarch");

    private State Load()
    {
        if (!options.Engine)
        {
            return new State();  // Delta without an engine holds no service's tokens: Monarch is a workspace's connector
        }
        try
        {
            return File.Exists(StatePath) ? JsonSerializer.Deserialize<State>(File.ReadAllText(StatePath)) ?? new State() : new State();
        }
        catch (JsonException)
        {
            return new State();
        }
    }

    private void Save(State state)
    {
        var temp = StatePath + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(state));
        File.Move(temp, StatePath, overwrite: true);
    }

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
