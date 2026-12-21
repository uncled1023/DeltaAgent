using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Anthropic.Models.Messages;

namespace Delta.Workspaces.Spoke;

/// <summary>
/// A workspace's Google account (a company's Google Workspace: docs/workspaces.md, "Google, through its MCP servers"), signed
/// in with the user's own OAuth client ("personal mode", a Desktop client), read only. Google requires AI tools to reach
/// Workspace data through its own MCP servers (the Workspace AI Tools Addendum, from February 1, 2027), so that's the only
/// way in: nothing is fetched in the background or kept, the workspace's model reads live through Google's read-only tools
/// when it answers.
/// </summary>
public static class GoogleWork
{
    /// <summary>The client (its id and secret, as JSON) and the sign-in that lasts (the refresh token).</summary>
    public const string ClientSecret = "google-client";
    public const string RefreshSecret = "google-refresh";

    /// <summary>Read only: mail, events and calendars, files and documents; and who signed in.</summary>
    public static readonly string[] Scopes =
    [
        "openid", "email",
        "https://www.googleapis.com/auth/gmail.readonly",
        "https://www.googleapis.com/auth/calendar.events.readonly",
        "https://www.googleapis.com/auth/calendar.calendarlist.readonly",
        "https://www.googleapis.com/auth/drive.readonly",
        "https://www.googleapis.com/auth/documents.readonly",
    ];

    /// <summary>
    /// Google's servers it reads, by the prefix of their tools' names here. The "self" endpoints: they leave out the tools
    /// that need the user's approval in the client, which this one never does (it only reads).
    /// </summary>
    public static readonly (string Product, string Title, string Url)[] Servers =
    [
        ("gmail", "Gmail", "https://gmailmcp.googleapis.com/mcp/v1self"),
        ("calendar", "Google Calendar", "https://calendarmcp.googleapis.com/mcp/v1self"),
        ("drive", "Google Drive", "https://drivemcp.googleapis.com/mcp/v1self"),
        ("docs", "Google Docs", "https://docsmcp.googleapis.com/mcp/v1"),
    ];

    public const string AuthorizeUrl = "https://accounts.google.com/o/oauth2/v2/auth";
    public const string TokenUrl = "https://oauth2.googleapis.com/token";
    public const string RevokeUrl = "https://oauth2.googleapis.com/revoke";

    /// <summary>
    /// The client as kept: its id and secret, and its kind. A "web" client (Web application) comes back to Delta's own
    /// address, so the sign-in happens on whichever device started it; a "desktop" one comes back to this machine (127.0.0.1).
    /// </summary>
    public sealed record Client(string Id, string Secret, string Kind = "desktop")
    {
        public bool Web => Kind == "web";

        public string ToJson() => new JsonObject { ["id"] = Id, ["secret"] = Secret, ["kind"] = Kind }.ToJsonString();

        public static Client? From(string? json)
        {
            try
            {
                return json is null || JsonNode.Parse(json) is not JsonObject o || (string?)o["id"] is not { } id || (string?)o["secret"] is not { } secret
                    ? null : new Client(id, secret, (string?)o["kind"] == "web" ? "web" : "desktop");
            }
            catch (JsonException)
            {
                return null;
            }
        }

        /// <summary>The problem with what was typed, or null.</summary>
        public static string? Problem(string id, string secret) =>
            !id.EndsWith(".apps.googleusercontent.com", StringComparison.Ordinal) || id.Length > 200
                ? "The client ID ends in .apps.googleusercontent.com (Google Cloud console → Google Auth Platform → Clients)."
            : secret.Length is < 10 or > 200 || secret.Any(char.IsWhiteSpace) ? "The client secret, as the console shows it (it often starts GOCSPX-)."
            : null;
    }

    /// <summary>Where a Web client's sign-in comes back: Delta's own address (https, Google's rule), which keeps the code for the device.</summary>
    public const string CallbackPath = "/api/google/callback";

    /// <summary>The problem with that return address, or null.</summary>
    public static string? RedirectProblem(string? redirect) =>
        Uri.TryCreate(redirect, UriKind.Absolute, out var uri) && uri.Scheme == "https" && uri.AbsolutePath == CallbackPath && uri.Query.Length == 0
            ? null : $"Google's return address is Delta's https address with {CallbackPath} (open Delta at its https address to sign in from here).";

    /// <summary>What the user is asked when Google turns the workspace's sign-in down.</summary>
    public static string SignInAgainTitle(string workspace) => $"{Delta.Agent.SettingsCheck.Title(workspace)}: sign in to Google again";

    public static string SignInAgainNote(string workspace, string said)
    {
        var name = Delta.Agent.SettingsCheck.Title(workspace);
        return $"Google stopped taking {name}'s sign-in ({said}), so it can't read its Gmail, Calendar, Drive or Docs. From any device: "
            + $"Settings → Workspaces → {name} → Connectors → Google → Sign in again.";
    }

    /// <summary>Who signed in, from the token's id_token (Google's own answer over TLS, so not checked again).</summary>
    public static string? EmailOf(string? idToken)
    {
        var parts = idToken?.Split('.');
        if (parts is not { Length: 3 })
        {
            return null;
        }
        try
        {
            var payload = parts[1].Replace('-', '+').Replace('_', '/');
            payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
            return (string?)JsonNode.Parse(Convert.FromBase64String(payload))?["email"];
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            return null;
        }
    }

    /// <summary>Google's error as it says it ("invalid_grant: Token has been expired or revoked.").</summary>
    public static string ErrorOf(string body, HttpStatusCode status)
    {
        try
        {
            if (JsonNode.Parse(body) is JsonObject o)
            {
                var error = o["error"] is JsonObject e ? (string?)e["message"] : (string?)o["error"];
                var description = (string?)o["error_description"];
                return string.Join(": ", new[] { error, description }.Where(x => !string.IsNullOrEmpty(x))) is { Length: > 0 } said ? said : $"{(int)status}";
            }
        }
        catch (JsonException)
        {
        }
        return $"{(int)status}";
    }
}

/// <summary>
/// Signing a workspace in to Google from a device: the workspace listens on its own machine (127.0.0.1, a Desktop client's
/// way back), opens Google's sign-in in that machine's browser, and trades the code for a sign-in that lasts (PKCE, so only
/// it can). The device asks how it went (<see cref="Status"/>). One at a time per workspace, for 10 minutes.
/// </summary>
public sealed class GoogleSignIn
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    private static readonly ConcurrentDictionary<string, GoogleSignIn> Pending = new(StringComparer.Ordinal);

    private readonly CancellationTokenSource _stop = new(Lifetime);

    /// <summary>"waiting", "connected" or "failed".</summary>
    public string State { get; private set; } = "waiting";

    public string? Error { get; private set; }

    public string? Account { get; private set; }

    public string Url { get; private init; } = "";

    /// <summary>Whether the device has been told it's done (the workspace restarts then).</summary>
    public bool Told { get; set; }

    public static GoogleSignIn? Of(string workspace) => Pending.TryGetValue(workspace, out var s) ? s : null;

    /// <summary>
    /// Starts one: listens on a free port here and gives the address of Google's sign-in, which the caller opens. When the
    /// browser comes back, <paramref name="done"/> keeps the sign-in (with whose it is).
    /// </summary>
    public static GoogleSignIn Start(string workspace, GoogleWork.Client client, Func<string, string?, Task> done, HttpMessageHandler? handler = null,
        Func<int>? port = null, string[]? scopes = null)
    {
        if (Pending.TryRemove(workspace, out var old))
        {
            old._stop.Cancel();
        }
        var at = port?.Invoke() ?? FreePort();
        var redirect = $"http://127.0.0.1:{at}/";
        var verifier = Base64Url(RandomNumberGenerator.GetBytes(48));
        var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var state = Base64Url(RandomNumberGenerator.GetBytes(16));
        _ = challenge;
        var activeScopes = scopes is { Length: > 0 } ? scopes : GoogleWork.Scopes;
        var url = AuthorizeAddress(client, redirect, verifier, state, activeScopes);
        var signIn = new GoogleSignIn { Url = url };
        // A plain socket on the loopback address: Windows' HTTP listener would need admin rights for it.
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, at);
        listener.Start();
        Pending[workspace] = signIn;
        _ = signIn.ListenAsync(listener, client, redirect, verifier, state, done, handler, activeScopes);
        return signIn;
    }

    private async Task ListenAsync(System.Net.Sockets.TcpListener listener, GoogleWork.Client client, string redirect, string verifier, string state,
        Func<string, string?, Task> done, HttpMessageHandler? handler, string[] scopes)
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                using var socket = await listener.AcceptTcpClientAsync(_stop.Token);
                await using var stream = socket.GetStream();
                var target = await RequestTargetAsync(stream, _stop.Token);
                var query = System.Web.HttpUtility.ParseQueryString(target is { } t && t.IndexOf('?') is var q and >= 0 ? t[q..] : "");
                if (query["state"] != state)
                {
                    await ReplyAsync(stream, 400, "This isn't the sign-in Delta started. Start it again from Delta.");
                    continue;  // a stray request (a favicon, a guess): keep waiting for the real one
                }
                if (query["error"] is { } error)
                {
                    Fail(error == "access_denied" ? "The sign-in was cancelled, or your organization doesn't allow it." : $"Google said: {error}");
                    await ReplyAsync(stream, 200, Error!);
                    return;
                }
                try
                {
                    var (refresh, account) = await TradeAsync(client, query["code"] ?? "", redirect, verifier, handler, scopes);
                    await done(refresh, account);
                    Account = account;
                    State = "connected";
                    await ReplyAsync(stream, 200, $"Signed in{(account is null ? "" : $" as {account}")}. Delta's workspace reads it now; you can close this tab.");
                }
                catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or TaskCanceledException)
                {
                    Fail(ex.Message);
                    await ReplyAsync(stream, 200, $"It didn't work: {ex.Message}");
                }
                return;
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or System.Net.Sockets.SocketException or ObjectDisposedException)
        {
            if (State == "waiting")
            {
                Fail(_stop.IsCancellationRequested ? "The sign-in wasn't finished within 10 minutes. Start it again." : ex.Message);
            }
        }
        finally
        {
            listener.Stop();
        }
    }

    /// <summary>The path and query of an HTTP request ("GET /?code=…&amp;state=… HTTP/1.1"), from its first line.</summary>
    private static async Task<string?> RequestTargetAsync(Stream stream, CancellationToken ct)
    {
        var buffer = new byte[8192];
        var read = 0;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(15));
        while (read < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(read), limit.Token);
            if (n == 0)
            {
                break;
            }
            read += n;
            if (Encoding.ASCII.GetString(buffer, 0, read).Contains("\r\n\r\n", StringComparison.Ordinal))
            {
                break;
            }
        }
        var line = Encoding.ASCII.GetString(buffer, 0, read).Split("\r\n")[0].Split(' ');
        return line.Length >= 2 && line[0] == "GET" ? line[1] : null;
    }

    private void Fail(string error)
    {
        Error = error;
        State = "failed";
    }

    /// <summary>The code for the sign-in that lasts, and whose it is.</summary>
    public static async Task<(string Refresh, string? Account)> TradeAsync(GoogleWork.Client client, string code, string redirect, string verifier,
        HttpMessageHandler? handler = null, string[]? scopes = null)
    {
        using var http = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        http.Timeout = TimeSpan.FromSeconds(30);
        using var response = await http.PostAsync(GoogleWork.TokenUrl, new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = client.Id, ["client_secret"] = client.Secret, ["code"] = code, ["code_verifier"] = verifier,
            ["redirect_uri"] = redirect, ["grant_type"] = "authorization_code",
        }));
        var body = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Google didn't take the sign-in ({GoogleWork.ErrorOf(body, response.StatusCode)}).");
        }
        var token = JsonNode.Parse(body);
        var refresh = (string?)token?["refresh_token"] ?? throw new InvalidOperationException("Google gave no lasting sign-in (no refresh token). Remove Delta at myaccount.google.com → Security → Your connections to third-party apps, then sign in again.");
        var expected = scopes is { Length: > 0 } ? scopes : GoogleWork.Scopes;
        var granted = ((string?)token?["scope"] ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var missing = expected.Where(s => s.StartsWith("https://", StringComparison.Ordinal) && !granted.Contains(s)).ToList();
        if (granted.Length > 0 && missing.Count == expected.Count(s => s.StartsWith("https://", StringComparison.Ordinal)))
        {
            throw new InvalidOperationException("Nothing was allowed: tick what Delta may access on Google's sign-in page.");
        }
        return (refresh, GoogleWork.EmailOf((string?)token?["id_token"]));
    }

    private static async Task ReplyAsync(Stream stream, int status, string text)
    {
        var html = $"<!DOCTYPE html><html><head><meta charset=\"utf-8\"><title>Delta</title></head><body style=\"font-family:system-ui;background:#0f1220;color:#e8e9f3;padding:40px\"><p>{WebUtility.HtmlEncode(text)}</p></body></html>";
        var bytes = Encoding.UTF8.GetBytes(html);
        var head = Encoding.ASCII.GetBytes($"HTTP/1.1 {status} {(status == 200 ? "OK" : "Bad Request")}\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(head);
        await stream.WriteAsync(bytes);
        await stream.FlushAsync();
    }

    private static int FreePort()
    {
        var socket = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        socket.Start();
        var port = ((IPEndPoint)socket.LocalEndpoint).Port;
        socket.Stop();
        return port;
    }

    /// <summary>Google's sign-in page: lasting (offline, asked every time so a refresh token comes), with PKCE.</summary>
    public static string AuthorizeAddress(GoogleWork.Client client, string redirect, string verifier, string state, string[]? scopes = null) =>
        GoogleWork.AuthorizeUrl + "?" + string.Join("&", new Dictionary<string, string>
        {
            ["client_id"] = client.Id,
            ["redirect_uri"] = redirect,
            ["response_type"] = "code",
            ["scope"] = string.Join(' ', scopes is { Length: > 0 } ? scopes : GoogleWork.Scopes),
            ["access_type"] = "offline",
            ["prompt"] = "consent",
            ["code_challenge"] = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))),
            ["code_challenge_method"] = "S256",
            ["state"] = state,
        }.Select(p => $"{p.Key}={Uri.EscapeDataString(p.Value)}"));

    internal static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

/// <summary>
/// Signing a workspace in to Google from any device, with a Web client: Google sends the browser back to Delta, which keeps
/// the code until the device that started it collects it and seals it on to the workspace (as Monarch's does). Delta can't
/// use the code: only this workspace has the verifier (PKCE) and the client's secret. One at a time per workspace, 15 minutes.
/// </summary>
public static class GoogleWebSignIn
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(15);

    private sealed record Pending(string Workspace, string Verifier, string Redirect, DateTimeOffset Until, string[]? Scopes);

    private static readonly ConcurrentDictionary<string, Pending> Waiting = new(StringComparer.Ordinal);

    /// <summary>Google's sign-in page for it, and the state the device tells Delta to wait for.</summary>
    public static (string Url, string State) Start(string workspace, GoogleWork.Client client, string redirect, string[]? scopes = null)
    {
        foreach (var old in Waiting.Where(w => w.Value.Workspace == workspace || w.Value.Until < DateTimeOffset.UtcNow).Select(w => w.Key).ToList())
        {
            Waiting.TryRemove(old, out _);
        }
        var verifier = GoogleSignIn.Base64Url(RandomNumberGenerator.GetBytes(48));
        var state = GoogleSignIn.Base64Url(RandomNumberGenerator.GetBytes(24));
        Waiting[state] = new Pending(workspace, verifier, redirect, DateTimeOffset.UtcNow + Lifetime, scopes);
        return (GoogleSignIn.AuthorizeAddress(client, redirect, verifier, state, scopes), state);
    }

    /// <summary>The code the device brought back: traded for the lasting sign-in (and whose it is).</summary>
    public static async Task<(string Refresh, string? Account)> CompleteAsync(string workspace, GoogleWork.Client client, string state, string code,
        HttpMessageHandler? handler = null)
    {
        if (!Waiting.TryRemove(state, out var pending) || pending.Workspace != workspace || pending.Until < DateTimeOffset.UtcNow)
        {
            throw new InvalidOperationException("That sign-in is too old (or this workspace restarted since). Sign in again.");
        }
        return await GoogleSignIn.TradeAsync(client, code, pending.Redirect, pending.Verifier, handler, pending.Scopes);
    }
}

/// <summary>A short-lived Google access token from the lasting sign-in, renewed a minute before it runs out.</summary>
public sealed class GoogleTokens(Func<GoogleWork.Client?> client, Func<string?> refresh, HttpMessageHandler? handler = null)
{
    /// <summary>Google turned the sign-in down (what it said): the user has to sign in again. Null: it took it.</summary>
    public Func<string?, Task>? Refused { get; init; }

    private readonly SemaphoreSlim _gate = new(1, 1);
    private (string Refresh, string Token, DateTimeOffset Until)? _now;

    public async Task<string> GetAsync(CancellationToken ct)
    {
        var lasting = refresh() ?? throw new InvalidOperationException("Not signed in to Google (Connectors → Google).");
        if (_now is { } n && n.Refresh == lasting && n.Until > DateTimeOffset.UtcNow.AddMinutes(1))
        {
            return n.Token;
        }
        await _gate.WaitAsync(ct);
        try
        {
            var c = client() ?? throw new InvalidOperationException("Its Google client isn't set (Connectors → Google).");
            using var http = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
            http.Timeout = TimeSpan.FromSeconds(30);
            using var response = await http.PostAsync(GoogleWork.TokenUrl, new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = c.Id, ["client_secret"] = c.Secret, ["refresh_token"] = lasting, ["grant_type"] = "refresh_token",
            }), ct);
            var body = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode)
            {
                var said = GoogleWork.ErrorOf(body, response.StatusCode);
                // Turned down (expired, revoked, the client deleted), not just unreachable: only the user can fix that.
                if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized && Refused is { } refused)
                {
                    await refused(said);
                }
                throw new InvalidOperationException($"Google's sign-in stopped working ({said}): sign in again (Connectors → Google).");
            }
            var token = JsonNode.Parse(body);
            var access = (string?)token?["access_token"] ?? throw new InvalidOperationException("Google gave no access token.");
            if (Refused is { } fine)
            {
                await fine(null);
            }
            _now = (lasting, access, DateTimeOffset.UtcNow.AddSeconds((int?)token?["expires_in"] ?? 3600));
            return access;
        }
        finally
        {
            _gate.Release();
        }
    }
}

/// <summary>
/// An MCP client over Streamable HTTP (JSON-RPC posts, answered as JSON or as server-sent events), enough for listing a
/// server's tools and calling them: Google's Workspace MCP servers.
/// </summary>
public sealed class McpHttpClient(string url, Func<CancellationToken, Task<string>> token, HttpMessageHandler? handler = null)
{
    public const string ProtocolVersion = "2025-06-18";

    private readonly HttpClient _http = handler is null ? new HttpClient { Timeout = TimeSpan.FromSeconds(60) }
        : new HttpClient(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(60) };
    private string? _session;
    private bool _ready;
    private int _id;

    public string Url => url;

    /// <summary>The server's tools as it lists them (name, description, inputSchema, annotations).</summary>
    public async Task<List<JsonObject>> ListToolsAsync(CancellationToken ct)
    {
        var tools = new List<JsonObject>();
        string? cursor = null;
        do
        {
            var result = await RequestAsync("tools/list", cursor is null ? new JsonObject() : new JsonObject { ["cursor"] = cursor }, ct);
            tools.AddRange((result["tools"] as JsonArray ?? []).OfType<JsonObject>().Select(t => (JsonObject)t.DeepClone()));
            cursor = (string?)result["nextCursor"];
        }
        while (cursor is { Length: > 0 } && tools.Count < 500);
        return tools;
    }

    /// <summary>A tool's result as text (its text parts, else its structured content); a tool's own error comes back as text too.</summary>
    public async Task<string> CallAsync(string tool, JsonObject arguments, CancellationToken ct)
    {
        var result = await RequestAsync("tools/call", new JsonObject { ["name"] = tool, ["arguments"] = arguments }, ct);
        var text = string.Join("\n", (result["content"] as JsonArray ?? []).OfType<JsonObject>()
            .Where(c => (string?)c["type"] == "text").Select(c => (string?)c["text"]).OfType<string>());
        if (text.Length == 0 && result["structuredContent"] is JsonNode structured)
        {
            text = structured.ToJsonString();
        }
        return result["isError"]?.GetValue<bool>() == true ? $"The tool failed: {text}" : text;
    }

    private async Task<JsonObject> RequestAsync(string method, JsonObject parameters, CancellationToken ct)
    {
        if (!_ready)
        {
            var init = await SendAsync("initialize", new JsonObject
            {
                ["protocolVersion"] = ProtocolVersion,
                ["capabilities"] = new JsonObject(),
                ["clientInfo"] = new JsonObject { ["name"] = "Delta", ["version"] = "1.0" },
            }, ct, notify: false);
            _ = init;
            await SendAsync("notifications/initialized", null, ct, notify: true);
            _ready = true;
        }
        try
        {
            return await SendAsync(method, parameters, ct, notify: false);
        }
        catch (McpSessionGoneException)
        {
            // The server forgot the session: start a new one, once.
            _ready = false;
            _session = null;
            return await RequestAsync(method, parameters, ct);
        }
    }

    private async Task<JsonObject> SendAsync(string method, JsonObject? parameters, CancellationToken ct, bool notify)
    {
        var message = new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method };
        var id = Interlocked.Increment(ref _id);
        if (!notify)
        {
            message["id"] = id;
        }
        if (parameters is not null)
        {
            message["params"] = parameters;
        }
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(message.ToJsonString(), Encoding.UTF8, "application/json") };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await token(ct));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        if (_session is not null)
        {
            request.Headers.Add("Mcp-Session-Id", _session);
        }
        if (_ready || method != "initialize")
        {
            request.Headers.Add("MCP-Protocol-Version", ProtocolVersion);
        }
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.Headers.TryGetValues("Mcp-Session-Id", out var sessions))
        {
            _session = sessions.FirstOrDefault() ?? _session;
        }
        if (response.StatusCode == HttpStatusCode.NotFound && _session is not null && method != "initialize")
        {
            throw new McpSessionGoneException();
        }
        var body = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException(response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                ? $"{new Uri(url).Host} refused ({(int)response.StatusCode}: {GoogleWork.ErrorOf(body, response.StatusCode)}). Your organization may not allow it, or the sign-in lacks access."
                : $"{new Uri(url).Host} answered {(int)response.StatusCode}: {GoogleWork.ErrorOf(body, response.StatusCode)}");
        }
        if (notify)
        {
            return new JsonObject();
        }
        var reply = response.Content.Headers.ContentType?.MediaType == "text/event-stream" ? FromEvents(body, id) : JsonNode.Parse(body) as JsonObject;
        if (reply?["error"] is JsonObject error)
        {
            throw new HttpRequestException($"{new Uri(url).Host}: {(string?)error["message"] ?? "error"}");
        }
        return reply?["result"] as JsonObject ?? throw new HttpRequestException($"{new Uri(url).Host} gave no answer to {method}.");
    }

    /// <summary>The answer to request <paramref name="id"/> among server-sent events (data: lines, events split by a blank line).</summary>
    public static JsonObject? FromEvents(string body, int id)
    {
        foreach (var block in body.Replace("\r\n", "\n").Split("\n\n"))
        {
            var data = string.Join("\n", block.Split('\n').Where(l => l.StartsWith("data:", StringComparison.Ordinal)).Select(l => l[5..].TrimStart()));
            if (data.Length == 0)
            {
                continue;
            }
            try
            {
                if (JsonNode.Parse(data) is JsonObject o && (int?)o["id"] == id)
                {
                    return o;
                }
            }
            catch (JsonException)
            {
            }
        }
        return null;
    }

    private sealed class McpSessionGoneException : Exception;
}

/// <summary>
/// The workspace's Google account for its agent: the read-only tools of Google's MCP servers (as each lists them, only those
/// it marks read only), named "gmail_…", "calendar_…", "drive_…", "docs_…". Read live when the workspace answers; what
/// comes back is only in that answer (sealed for the user's devices), never kept.
/// </summary>
public sealed class GoogleSource : IWorkspaceSource
{
    private static readonly TimeSpan ListFor = TimeSpan.FromMinutes(30);

    private readonly Func<bool> _connected;
    private readonly ILogger _log;
    private readonly Dictionary<string, McpHttpClient> _servers;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private (DateTimeOffset Until, List<Tool> Tools, Dictionary<string, (McpHttpClient Server, string Name)> Map)? _listed;

    public GoogleSource(Func<bool> connected, GoogleTokens tokens, ILogger log, HttpMessageHandler? handler = null)
    {
        _connected = connected;
        _log = log;
        _servers = GoogleWork.Servers.ToDictionary(s => s.Product, s => new McpHttpClient(s.Url, tokens.GetAsync, handler));
    }

    public string Name => "the work Google account, read live (Gmail, Calendar, Drive, Docs: tools gmail_*, calendar_*, drive_*, docs_*)";

    public IReadOnlyList<Tool> Tools => _connected() && _listed is { } l ? l.Tools : [];

    /// <summary>What each server answered last when listed (null: fine), for its Connectors page.</summary>
    public IReadOnlyDictionary<string, string?> Problems { get; private set; } = new Dictionary<string, string?>();

    /// <summary>Lists the servers' tools again when it's been a while (or never): before the agent drafts an answer.</summary>
    public async Task PrepareAsync(CancellationToken ct)
    {
        if (!_connected() || _listed is { } l && l.Until > DateTimeOffset.UtcNow)
        {
            return;
        }
        await _gate.WaitAsync(ct);
        try
        {
            if (_listed is { } again && again.Until > DateTimeOffset.UtcNow)
            {
                return;
            }
            var tools = new List<Tool>();
            var map = new Dictionary<string, (McpHttpClient, string)>(StringComparer.Ordinal);
            var problems = new Dictionary<string, string?>();
            foreach (var (product, title, _) in GoogleWork.Servers)
            {
                try
                {
                    foreach (var t in await _servers[product].ListToolsAsync(ct))
                    {
                        // Only what Google marks as only reading: the sign-in is read only too, so the rest would fail anyway.
                        if ((string?)t["name"] is not { Length: > 0 } name || t["annotations"]?["readOnlyHint"]?.GetValue<bool>() != true
                            || t["inputSchema"] is not JsonObject schema)
                        {
                            continue;
                        }
                        var ours = $"{product}_{name}";
                        if (ours.Length > 64 || map.ContainsKey(ours))
                        {
                            continue;
                        }
                        map[ours] = (_servers[product], name);
                        tools.Add(new Tool
                        {
                            Name = ours,
                            Description = $"{title} (the work account, read only): {(string?)t["description"] ?? name}",
                            InputSchema = JsonSerializer.Deserialize<InputSchema>(schema.ToJsonString())!,
                        });
                    }
                    problems[product] = null;
                }
                catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or JsonException or TaskCanceledException && !ct.IsCancellationRequested)
                {
                    problems[product] = ex.Message;
                    _log.LogWarning("Couldn't list {Product}'s tools: {Why}", title, ex.Message);
                }
            }
            Problems = problems;
            // A failed listing is tried again sooner.
            _listed = (DateTimeOffset.UtcNow + (problems.Values.Any(p => p is not null) ? TimeSpan.FromMinutes(2) : ListFor), tools, map);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<string> RunAsync(string tool, IReadOnlyDictionary<string, JsonElement> input, CancellationToken ct)
    {
        if (!_connected() || _listed?.Map.TryGetValue(tool, out var target) != true)
        {
            return $"Unknown tool {tool}.";
        }
        var arguments = new JsonObject();
        foreach (var (key, value) in input)
        {
            arguments[key] = JsonNode.Parse(value.GetRawText());
        }
        try
        {
            var text = await target.Server.CallAsync(target.Name, arguments, ct);
            return text.Length > 40_000 ? text[..40_000] + "\n…(cut: ask for less)" : text;
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or JsonException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return $"Google didn't answer: {ex.Message}";
        }
    }
}

/// <summary>
/// What a workspace's connectors need from the user (a sign-in that stopped working), told to Delta when it changes: Delta
/// shows it until it's fine again, and alerts the user's devices once, saying where to fix it (on any device: what's typed
/// there is sealed for the workspace). Kept until Delta has it; said again when the workspace starts.
/// </summary>
public sealed class SignInNeeds
{
    private static readonly ConcurrentDictionary<string, SignInNeeds> All = new(StringComparer.Ordinal);

    private readonly ConcurrentDictionary<string, (string? Title, string? Note, bool Sent)> _now = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _sending = new(1, 1);

    public static SignInNeeds For(string workspace) => All.GetOrAdd(workspace, _ => new SignInNeeds());

    /// <summary>How it's told to Delta (the workspace's link, once there is one).</summary>
    public Func<JsonObject, CancellationToken, Task>? Send { get; set; }

    /// <summary>What a connector needs now (its title), or null when it's fine.</summary>
    public string? Of(string connector) => _now.TryGetValue($"signin:{connector}", out var n) ? n.Title : null;

    /// <summary>It needs the user: <paramref name="title"/> says what, <paramref name="note"/> where.</summary>
    public Task NeedsAsync(string connector, string title, string note) => SayAsync($"signin:{connector}", title, note);

    /// <summary>It's fine (again).</summary>
    public Task FineAsync(string connector) => SayAsync($"signin:{connector}", null, null);

    /// <summary>Something else waits for the user (kind "update:workspace": a new version waiting for a yes), or is done.</summary>
    public Task AskAsync(string kind, string? title, string? note = null) => SayAsync(kind, title, note);

    private Task SayAsync(string connector, string? title, string? note)
    {
        if (_now.TryGetValue(connector, out var was) && was.Title == title)
        {
            return was.Sent ? Task.CompletedTask : FlushAsync(CancellationToken.None);
        }
        // The first "fine" isn't news unless something was said before (Delta may still show it from an earlier run).
        _now[connector] = (title, note, false);
        return FlushAsync(CancellationToken.None);
    }

    /// <summary>Tells Delta what it doesn't have yet. Quietly, when it can't: tried again with the next change, or next time.</summary>
    public async Task FlushAsync(CancellationToken ct)
    {
        if (Send is not { } send)
        {
            return;
        }
        await _sending.WaitAsync(ct);
        try
        {
            foreach (var (connector, n) in _now.Where(x => !x.Value.Sent).ToList())
            {
                var message = n.Title is null
                    ? new JsonObject { ["kind"] = connector, ["ok"] = true }
                    : new JsonObject { ["kind"] = connector, ["title"] = n.Title, ["note"] = n.Note };
                try
                {
                    await send(message, ct);
                    _now[connector] = n with { Sent = true };
                }
                catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or IOException or TaskCanceledException && !ct.IsCancellationRequested)
                {
                    return;
                }
            }
        }
        finally
        {
            _sending.Release();
        }
    }
}
