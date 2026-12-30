using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace Delta.Agent;

/// <summary>Who's calling: a paired device, or Delta's own message bridge (a local service, a few endpoints only).</summary>
public sealed record Caller(PairedDevice? Device, string Name)
{
    public bool IsBridge => Device is null;

    /// <summary>Signed in to the website with the admin account: may pair, see and remove devices.</summary>
    public bool IsAdmin => Device?.Kind == Devices.SessionKind;
}

/// <summary>
/// Checks every API call. Paired devices send their own token (<c>Authorization: Bearer dlt_…</c>, from
/// <see cref="Devices"/>). The message bridge (DeltaBridge, on this machine) sends the key it already shares
/// with Delta (<c>X-Bridge-Key</c>, bridge\bridge_key.txt) and may only hand over messages. Nothing else
/// gets in: in particular a Home Assistant token means nothing here. Delta is reachable from the internet
/// (IIS at delta.example.com), so repeated failures from one address lock it out for 15 minutes, pairing
/// attempts included.
/// </summary>
/// <remarks>
/// A browser signs in to the website (served by Delta itself) with the admin account and gets a session
/// token of its own (<see cref="Devices.CreateSession"/>), kept in an HttpOnly cookie that the page's
/// scripts never see. Cookie requests must also carry
/// <c>X-Delta-Web: 1</c>, which another site can't add without a CORS preflight, and Delta allows none.
/// That stops cross-site request forgery.
/// </remarks>
public sealed class DeviceAuth(Devices devices, DeltaOptions options, ILogger<DeviceAuth> log)
{
    public const string CallerKey = "delta.caller";
    public const string SessionCookie = "delta-session";

    /// <summary>The session cookie as it was named before: still read, and moved to its name now, so no one is signed out.</summary>
    public const string OldSessionCookie = "delta_session";
    public const string WebHeader = "X-Delta-Web";

    /// <summary>What the bridge may call: it only passes messages on.</summary>
    private static readonly (string Method, string Path)[] BridgeEndpoints = [("POST", "/api/texts")];

    /// <summary>
    /// What a shared device (Home Assistant) may call: asking, and who it is. Its token is held by something other people
    /// use, so it's no way to your conversation, your mail or anything else here, whoever asks.
    /// </summary>
    private static readonly (string Method, string Path)[] SharedEndpoints = [("POST", "/api/ask"), ("GET", "/api/me")];

    /// <summary>What a room device (the app in room mode) may call besides: the "hey Delta" model it listens with.</summary>
    private static readonly (string Method, string Path)[] RoomEndpoints = [("GET", "/api/wakeword/status"), ("GET", "/api/wakeword/model")];

    private const int MaxFailures = 10;
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(15);

    private readonly ConcurrentDictionary<string, (int Count, DateTime Since)> _failures = new();

    /// <summary>The caller, or null when it isn't allowed in (and the failure counts toward a lockout).</summary>
    public Caller? Authorize(HttpContext http)
    {
        if (IsLockedOut(http))
        {
            return null;
        }
        var header = http.Request.Headers.Authorization.ToString();
        var web = http.Request.Headers[WebHeader] == "1";
        var oldCookie = web && !http.Request.Cookies.ContainsKey(SessionCookie) ? http.Request.Cookies[OldSessionCookie] : null;
        var token = header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? header["Bearer ".Length..].Trim()
            : web && http.Request.Cookies.TryGetValue(SessionCookie, out var cookie) ? cookie
            : oldCookie ?? "";
        if (token.Length > 0 && devices.Authenticate(token) is { } device)
        {
            if (oldCookie is not null && token == oldCookie)
            {
                SetSession(http, token);
                http.Response.Cookies.Delete(OldSessionCookie, new CookieOptions { Path = "/", Secure = IsHttps(http), SameSite = SameSiteMode.Strict });
            }
            _failures.TryRemove(ClientAddress(http), out _);
            // A workspace reaches only its own endpoints, and only a workspace reaches them: its token is no way into the rest.
            if ((device.Kind == Devices.WorkspaceKind) != IsSpokePath(http.Request.Path.Value))
            {
                return null;
            }
            if (device.Kind != Devices.WorkspaceKind && device.Who != Who.Owner && !IsOneOf(SharedEndpoints, http) && !IsRooms(device, http)
                && !IsUpdates(http))
            {
                return null;
            }
            return new Caller(device, device.Name);
        }
        if (http.Request.Headers["X-Bridge-Key"].ToString() is { Length: > 0 } key && IsBridgeKey(key)
            && IsOneOf(BridgeEndpoints, http))
        {
            return new Caller(null, "DeltaBridge");
        }
        Failed(http);
        return null;
    }

    /// <summary>
    /// The answer to a call <see cref="Authorize"/> turned down. A locked-out address says so (429): a 401 tells a device it
    /// isn't paired any more, and the phone forgets its pairing on hearing it.
    /// </summary>
    public IResult Refusal(HttpContext http) => IsLockedOut(http) ? TooManyTries() : Results.Unauthorized();

    public static IResult TooManyTries() =>
        Results.Json(new { error = "Too many tries from here. Wait 15 minutes, then try again." }, statusCode: StatusCodes.Status429TooManyRequests);

    private static bool IsOneOf((string Method, string Path)[] endpoints, HttpContext http) =>
        endpoints.Any(e => e.Method == http.Request.Method && string.Equals(e.Path, http.Request.Path.Value, StringComparison.OrdinalIgnoreCase));

    /// <summary>Getting Delta's signed builds (every device, whoever's it is: docs/updates.md).</summary>
    private static bool IsUpdates(HttpContext http) =>
        http.Request.Method == "GET" && http.Request.Path.StartsWithSegments("/api/updates", StringComparison.OrdinalIgnoreCase);

    /// <summary>A room device's own: its listening model, and unpairing itself (nobody else).</summary>
    private static bool IsRooms(PairedDevice device, HttpContext http) =>
        device.Kind == Devices.RoomKind && (IsOneOf(RoomEndpoints, http)
            || http.Request.Method == "DELETE" && string.Equals(http.Request.Path.Value, $"/api/devices/{device.Id}", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The call came straight from the home network: not through the proxy the internet comes in by, and from a private
    /// address. A room device says it's in a room; only this shows it's in the house.
    /// </summary>
    public static bool IsFromHome(HttpContext http)
    {
        if (http.Request.Headers["X-Forwarded-For"].Count > 0 || http.Request.Headers["X-Original-URL"].Count > 0
            || http.Connection.RemoteIpAddress is not { } peer)
        {
            return false;
        }
        if (System.Net.IPAddress.IsLoopback(peer))
        {
            return true;
        }
        var ip = peer.IsIPv4MappedToIPv6 ? peer.MapToIPv4() : peer;
        if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
        {
            return ip.IsIPv6LinkLocal || ip.IsIPv6UniqueLocal;
        }
        var b = ip.GetAddressBytes();
        return b[0] == 10 || b[0] == 192 && b[1] == 168 || b[0] == 172 && b[1] is >= 16 and <= 31;
    }

    public static bool IsSpokePath(string? path) => path is not null && path.StartsWith("/api/spoke/", StringComparison.OrdinalIgnoreCase);

    /// <summary>Keeps a browser's token in its session cookie (HttpOnly, SameSite=Strict, Secure over HTTPS).</summary>
    public static void SetSession(HttpContext http, string token) =>
        http.Response.Cookies.Append(SessionCookie, token, new CookieOptions
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Strict,
            Secure = IsHttps(http),
            Path = "/",
            MaxAge = Devices.SessionIdle,  // signing out or removing the session ends it sooner
        });

    public static void EndSession(HttpContext http) =>
        http.Response.Cookies.Delete(SessionCookie, new CookieOptions { Path = "/", Secure = IsHttps(http), SameSite = SameSiteMode.Strict });

    /// <summary>HTTPS to the browser: directly, or through IIS (which serves delta.example.com over HTTPS only).</summary>
    private static bool IsHttps(HttpContext http) =>
        http.Request.IsHttps || http.Request.Headers["X-Forwarded-Proto"] == "https"
        || http.Request.Headers["X-Forwarded-For"].Count > 0 || http.Request.Headers["X-Original-URL"].Count > 0;

    public bool IsLockedOut(HttpContext http) =>
        _failures.TryGetValue(ClientAddress(http), out var f) && f.Count >= MaxFailures && DateTime.UtcNow - f.Since < Window;

    /// <summary>Counts a failed login or pairing attempt from the caller's address.</summary>
    public void Failed(HttpContext http)
    {
        var client = ClientAddress(http);
        var count = _failures.AddOrUpdate(client, _ => (1, DateTime.UtcNow),
            (_, old) => DateTime.UtcNow - old.Since > Window ? (1, DateTime.UtcNow) : (old.Count + 1, old.Since)).Count;
        if (count == MaxFailures)
        {
            log.LogWarning("Locked out {Client} for {Minutes} minutes after {Count} failed attempts.", client, Window.TotalMinutes, count);
        }
    }

    /// <summary>The key the bridge made (read each time: the bridge may make a new one when it restarts).</summary>
    private bool IsBridgeKey(string key)
    {
        var file = options.BridgeKeyPath;
        if (!File.Exists(file))
        {
            return false;
        }
        var expected = Encoding.UTF8.GetBytes(File.ReadAllText(file).Trim());
        return expected.Length > 0 && CryptographicOperations.FixedTimeEquals(expected, Encoding.UTF8.GetBytes(key.Trim()));
    }

    /// <summary>The caller's address: X-Forwarded-For's first hop when proxied by IIS on this machine, else the socket peer.</summary>
    private static string ClientAddress(HttpContext http)
    {
        var peer = http.Connection.RemoteIpAddress;
        if (peer is not null && System.Net.IPAddress.IsLoopback(peer)
            && http.Request.Headers["X-Forwarded-For"].ToString() is { Length: > 0 } forwarded)
        {
            return forwarded.Split(',')[0].Trim();
        }
        return peer?.ToString() ?? "unknown";
    }
}
