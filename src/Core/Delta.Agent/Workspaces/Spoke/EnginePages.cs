using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;

namespace Delta.Workspaces.Spoke;

/// <summary>
/// The engine's own pages (<see cref="Delta.Agent.EngineApi"/>), served by the workspace for its own data: what Delta forwards
/// when a device opens one (the <c>page</c> call; docs/orchestrator.md, "Every workspace is the same program"). They listen
/// on this machine only, on a port of its choosing, and answer only a request with this process's token, so only the
/// workspace itself reaches them.
/// </summary>
public sealed class EnginePages(IServer server)
{
    public const string TokenHeader = "X-Engine-Token";

    /// <summary>Who asked Delta for the page (<see cref="Delta.Agent.ChangeScope.ToJson"/>), for the change log.</summary>
    public const string ByHeader = "X-Engine-By";

    /// <summary>Whom the page is for (<see cref="Delta.Agent.Viewer"/>); without it, the workspace itself.</summary>
    public const string ViewerHeader = "X-Engine-Viewer";

    /// <summary>The most bytes of a file one page call carries; a longer one is read in ranges.</summary>
    public const int MaxChunk = 256 * 1024;

    /// <summary>The most a request may carry (a JSON body, or a chunk of an upload).</summary>
    public const int MaxRequest = 320 * 1024;

    public string Token { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));

    private static readonly HashSet<string> Methods = ["GET", "POST", "PUT", "DELETE"];

    private readonly HttpClient _http = new(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromMinutes(2),
    };

    private Uri? _base;

    /// <summary>Requires the token on every request to the pages.</summary>
    public static void Guard(RouteGroupBuilder pages) => pages.AddEndpointFilter(async (context, next) =>
    {
        var http = context.HttpContext;
        if (!http.RequestServices.GetRequiredService<EnginePages>().Allowed(http))
        {
            return Results.Unauthorized();
        }
        using var changing = Delta.Agent.ChangeScope.From(http.Request.Headers[ByHeader].ToString() is { Length: > 0 } by ? JsonNode.Parse(by) : null);
        using var viewing = Delta.Agent.Viewer.As(http.Request.Headers.TryGetValue(ViewerHeader, out var who) ? who.ToString().TrimStart('@') : null);
        // A to-do by its number, whichever of its pages.
        if (http.Request.RouteValues["id"] is string id && long.TryParse(id, out var loop) && http.Request.Path.StartsWithSegments("/api/loops")
            && !Delta.Agent.HiddenSet.Of(http.RequestServices.GetRequiredService<Delta.Agent.DeltaOptions>()).Sees(loop))
        {
            return Results.NotFound();
        }
        return await next(context);
    });

    public bool Allowed(HttpContext http) =>
        http.Connection.RemoteIpAddress is { } ip && IPAddress.IsLoopback(ip)
        && http.Request.Headers[TokenHeader].ToString() is { Length: > 0 } given
        && CryptographicOperations.FixedTimeEquals(System.Text.Encoding.ASCII.GetBytes(given), System.Text.Encoding.ASCII.GetBytes(Token));

    /// <summary>
    /// One page request: <c>{method, path, query?, body?}</c>, or a binary body as <c>data</c> (base64) with its
    /// <c>contentType</c>, and <c>range</c> for part of a file. Answers <c>{status, body}</c> (JSON) or <c>{status, text}</c>,
    /// or a file's bytes as <c>{status, data, contentType, contentRange, length}</c>.
    /// </summary>
    public async Task<JsonObject> SendAsync(JsonObject input, CancellationToken ct)
    {
        var method = ((string?)input["method"] ?? "GET").ToUpperInvariant();
        var path = (string?)input["path"] ?? "";
        var query = (string?)input["query"] ?? "";
        if (!Methods.Contains(method))
        {
            throw new PageRefusedException($"It doesn't take {method}.");
        }
        // Only the pages under /api, by a plain path: no way out to another address or a different host.
        if (!path.StartsWith("/api/", StringComparison.Ordinal) || path.Contains("..", StringComparison.Ordinal) || path.Contains("//", StringComparison.Ordinal)
            || path.Contains('?') || path.Contains('#') || path.Contains('\\') || (query.Length > 0 && !query.StartsWith('?')) || query.Contains('#'))
        {
            throw new PageRefusedException("That isn't one of its pages.");
        }
        using var request = new HttpRequestMessage(new HttpMethod(method), new Uri(Base(), path + query));
        request.Headers.Add(TokenHeader, Token);
        if (input["by"] is JsonObject by)
        {
            request.Headers.Add(ByHeader, by.ToJsonString());  // its JSON is plain ASCII, whatever a device is called
        }
        if (Delta.Agent.Viewer.Current is { } viewer)
        {
            request.Headers.Add(ViewerHeader, "@" + viewer);  // whoever runs it is "", which a header can't say
        }
        if ((string?)input["range"] is { Length: > 0 and < 100 } range)
        {
            request.Headers.TryAddWithoutValidation("Range", range);
        }
        if ((string?)input["data"] is { } data)
        {
            var bytes = Convert.FromBase64String(data);
            if (bytes.Length > MaxRequest)
            {
                throw new PageRefusedException("That's more than one request may carry.");
            }
            request.Content = new ByteArrayContent(bytes);
            request.Content.Headers.ContentType = MediaTypeHeaderValue.TryParse((string?)input["contentType"], out var type)
                ? type : new MediaTypeHeaderValue("application/octet-stream");
        }
        else if (input["body"] is { } body)
        {
            var json = body.ToJsonString();
            if (json.Length > MaxRequest)
            {
                throw new PageRefusedException("That's more than one request may carry.");
            }
            request.Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json");
        }
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        var answer = new JsonObject { ["status"] = (int)response.StatusCode };
        var contentType = response.Content.Headers.ContentType?.MediaType ?? "";
        // A file by its name (a note's transcript, a .json): its bytes, whatever they are, and not cut short.
        var file = response.Content.Headers.ContentDisposition is not null;
        if (!file && contentType is ("application/json" or "application/problem+json"))
        {
            var text = await response.Content.ReadAsStringAsync(ct);
            answer["body"] = text.Length == 0 ? null : JsonNode.Parse(text);
        }
        else if (!file && contentType.StartsWith("text/", StringComparison.Ordinal))
        {
            answer["text"] = Delta.Agent.Quarantine.Clip(await response.Content.ReadAsStringAsync(ct), MaxChunk);
        }
        else if (response.Content.Headers.ContentLength is not 0)
        {
            // A file: at most a chunk at a time (Delta asks for the rest by range).
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            var buffer = new byte[MaxChunk];
            var read = 0;
            while (read < buffer.Length && await stream.ReadAsync(buffer.AsMemory(read), ct) is var n and > 0)
            {
                read += n;
            }
            var length = response.Content.Headers.ContentRange?.Length ?? response.Content.Headers.ContentLength ?? read;
            var from = response.Content.Headers.ContentRange?.From ?? 0;
            answer["data"] = Convert.ToBase64String(buffer, 0, read);
            answer["contentType"] = contentType.Length > 0 ? contentType : "application/octet-stream";
            answer["contentRange"] = $"bytes {from}-{from + Math.Max(0, read - 1)}/{length}";
            answer["length"] = length;
            answer["fileName"] = response.Content.Headers.ContentDisposition?.FileNameStar ?? response.Content.Headers.ContentDisposition?.FileName;
        }
        return answer;
    }

    private Uri Base() => _base ??= server.Features.Get<IServerAddressesFeature>()?.Addresses
        .Select(a => Uri.TryCreate(a.Replace("://[::1]", "://localhost", StringComparison.Ordinal), UriKind.Absolute, out var u) ? u : null)
        .FirstOrDefault(u => u is not null)
        ?? throw new InvalidOperationException("Its pages aren't listening yet.");
}

/// <summary>A page request the workspace won't send on (not one of its pages, or too large).</summary>
public sealed class PageRefusedException(string message) : Exception(message);
