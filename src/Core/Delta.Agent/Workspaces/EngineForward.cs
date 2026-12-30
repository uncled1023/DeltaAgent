using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Delta.Agent;

namespace Delta.Workspaces;

/// <summary>Marks the engine's own pages (<see cref="EngineApi"/>): what Delta forwards to the workspace they're for.</summary>
public sealed class EngineRoute
{
    public static readonly EngineRoute Instance = new();
}

/// <summary>
/// The engine's pages, from Delta (docs/orchestrator.md, "Every workspace is the same program"): a device asks Delta, and
/// Delta asks the workspace they're for (<c>?in=hgc</c>, else where such things go: <see cref="WhereThingsGo.ForPage"/>), which serves them
/// for its own data (<c>page</c>; <see cref="Spoke.EnginePages"/>). Only an Open workspace serves them: a Sealed one's stay on
/// its machine.
/// </summary>
public sealed class EngineForward(DeltaOptions options, WorkspaceHub hub, DeviceAuth auth, Delta.Agent.Picture.SharingView sharing, ILogger<EngineForward> log,
    Delta.Agent.Picture.ShareStore? shares = null)
{
    public const string InParameter = "in";

    /// <summary>How long a page waits for its workspace.</summary>
    public static readonly TimeSpan Wait = TimeSpan.FromSeconds(90);

    /// <summary>The most a device may send in one request (an upload's piece is split up on the way).</summary>
    public const int MaxBody = 32 * 1024 * 1024;

    private Dictionary<string, IReadOnlyList<PageDoer>> Doers() => sharing.Doers().Where(w => w.Value.Count > 1 && w.Value.Any(p => p.Id == options.Person))
        .ToDictionary(w => w.Key, w => (IReadOnlyList<PageDoer>)[.. w.Value.Select(p => new PageDoer(p.Id, p.Said, p.Id == options.Person))], StringComparer.Ordinal);

    /// <summary>
    /// Where the engine's pages can be read (a device's choice, <c>?in=</c>): each Open workspace (a Sealed one's stay on its
    /// machine); and the one a page without a choice is for, and shopping without one.
    /// </summary>
    public PagePlaces Places() => new(options.DefaultWorkspace,
        [.. hub.Linked().Where(w => w.Open).OrderBy(w => w.Name, StringComparer.Ordinal).Select(w => new PagePlace(w.Name, hub.Online(w.Name)))], options.House) { Shared = sharing.All(), People = sharing.People(), Doers = Doers() };

    /// <summary>Whether <paramref name="workspace"/> is one paired with Delta.</summary>
    public bool Has(string workspace) => hub.Link(workspace) is not null;

    /// <summary>The workspace a page goes to: the one it names, else the house's for shopping and the default for the rest.</summary>
    public string Target(HttpContext http) =>
        http.Request.Query[InParameter].ToString().Trim().ToLowerInvariant() is { Length: > 0 } named ? named : WhereThingsGo.ForPage(options, http.Request.Path.Value);

    /// <summary>Forwards the engine's pages to their workspace (after routing: the matched page says it's one).</summary>
    public static Task Middleware(HttpContext http, Func<Task> next)
    {
        if (http.GetEndpoint()?.Metadata.GetMetadata<EngineRoute>() is null)
        {
            return next();
        }
        var forward = http.RequestServices.GetRequiredService<EngineForward>();
        if (FansOut(http))
        {
            return forward.PresenceAsync(http);
        }
        return forward.ForwardAsync(http, forward.Target(http));
    }

    /// <summary>The page every workspace answers at once: a call the phone reports (without <c>?in=</c>).</summary>
    public const string PresencePath = "/api/presence";

    private static bool FansOut(HttpContext http) =>
        HttpMethods.IsPost(http.Request.Method) && string.Equals(http.Request.Path.Value, PresencePath, StringComparison.OrdinalIgnoreCase)
        && http.Request.Query[InParameter].ToString().Trim().Length == 0;

    /// <summary>
    /// A call the phone reports: every engine's "next time I talk to…" reminders for that person, not only the default
    /// workspace's (a reminder about a colleague is in the work workspace). Delta names the person from its directory (every
    /// workspace's people), so a workspace that hasn't their number still knows them by name; each Open, connected workspace
    /// answers for its own (and Delta's own engine while it has one), the call kept by only one of them (Delta's engine, else
    /// the default workspace). The answers come back as one: the person as the first names them, their reminders together.
    /// </summary>
    public async Task PresenceAsync(HttpContext http)
    {
        var ct = http.RequestAborted;
        if (auth.Authorize(http) is not { } caller)
        {
            await auth.Refusal(http).ExecuteAsync(http);
            return;
        }
        using var changing = ChangeScope.For(caller);
        PresenceRequest? request;
        try
        {
            request = await http.Request.ReadFromJsonAsync<PresenceRequest>(ct);
        }
        catch (System.Text.Json.JsonException)
        {
            request = null;
        }
        if (request is null)
        {
            await Problem(http, StatusCodes.Status400BadRequest, "That isn't a call.");
            return;
        }
        var services = http.RequestServices;
        if (request.Number is { Length: > 0 } number && services.GetService<Contacts>()?.ByPhone(number) is { } card)
        {
            request = request with { Name = card.Name };
        }
        var answers = new List<JsonNode?>();
        var workspaces = hub.Linked().Where(w => w.Open && hub.Online(w.Name)).Select(w => w.Name)
            .OrderBy(n => n == options.DefaultWorkspace ? 0 : 1).ThenBy(n => n, StringComparer.Ordinal).ToList();
        var asked = await Task.WhenAll(workspaces.Select(async w =>
        {
            var body = System.Text.Json.JsonSerializer.SerializeToNode(request with
            {
                RemindersOnly = w != options.DefaultWorkspace ? true : null,
            }, System.Text.Json.JsonSerializerOptions.Web);
            var (status, answer, problem) = await SendAsync(w, "POST", PresencePath, body, ct);
            if (problem is not null || status is < 200 or >= 300)
            {
                log.LogInformation("The {Workspace} workspace gave no reminders for the call: {Why}", w, problem ?? $"HTTP {status}");
                return null;
            }
            return answer;
        }));
        answers.AddRange(asked);
        await http.Response.WriteAsJsonAsync(Merge(answers), ct);
    }

    /// <summary>Engines' answers about one call, as one: the first that knew the person names them; their reminders, each once.</summary>
    public static JsonObject Merge(IEnumerable<JsonNode?> answers)
    {
        string? person = null;
        var reminders = new JsonArray();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var answer in answers.OfType<JsonObject>())
        {
            if ((string?)answer["person"] is not { Length: > 0 } who)
            {
                continue;
            }
            person ??= who;
            foreach (var r in (answer["reminders"] as JsonArray ?? []).OfType<JsonObject>())
            {
                if ((string?)r["what"] is { Length: > 0 } what && seen.Add(what))
                {
                    reminders.Add(r.DeepClone());
                }
            }
        }
        return new JsonObject { ["person"] = person, ["reminders"] = reminders };
    }

    public async Task ForwardAsync(HttpContext http, string workspace)
    {
        var ct = http.RequestAborted;
        if (auth.Authorize(http) is not { } caller)
        {
            await auth.Refusal(http).ExecuteAsync(http);
            return;
        }
        using var changing = ChangeScope.For(caller);
        var method = http.Request.Method.ToUpperInvariant();
        (workspace, var path) = Moved(workspace, http.Request.Path.Value ?? "");
        var query = QueryString.Create(http.Request.Query.Where(q => q.Key != InParameter)).ToUriComponent();
        var input = new JsonObject { ["method"] = method, ["path"] = path, ["query"] = query };

        // What the device sent: JSON as it is; anything else (an upload's piece) in parts the link carries.
        byte[]? data = null;
        if (http.Request.ContentLength is > 0 || http.Request.Headers.TransferEncoding.Count > 0)
        {
            using var buffer = new MemoryStream();
            await http.Request.Body.CopyToAsync(buffer, ct);
            if (buffer.Length > MaxBody)
            {
                await Problem(http, StatusCodes.Status413PayloadTooLarge, "That's too large to send.");
                return;
            }
            var contentType = http.Request.ContentType ?? "";
            if (contentType.StartsWith("application/json", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    input["body"] = buffer.Length == 0 ? null : JsonNode.Parse(buffer.ToArray());
                }
                catch (System.Text.Json.JsonException)
                {
                    await Problem(http, StatusCodes.Status400BadRequest, "That isn't JSON.");
                    return;
                }
            }
            else
            {
                data = buffer.ToArray();
                input["contentType"] = contentType.Length > 0 ? contentType : "application/octet-stream";
            }
        }

        if (data is not null && data.Length > Spoke.EnginePages.MaxChunk)
        {
            await UploadInPartsAsync(http, workspace, input, data, ct);
            return;
        }
        if (data is not null)
        {
            input["data"] = Convert.ToBase64String(data);
        }
        var range = http.Request.Headers.Range.ToString();
        if (method == "GET" && range.Length > 0)
        {
            input["range"] = range;
        }
        if (await CallAsync(http, workspace, input, ct) is not { } page)
        {
            return;
        }
        if (page["data"] is not null)
        {
            await SendFileAsync(http, workspace, input, page, range, ct);
            return;
        }
        await Respond(http, page);
    }

    /// <summary>An old address of a note or to-do that has moved to another workspace (<see cref="Delta.Agent.Picture.Shares"/>): where it is now.</summary>
    public (string Workspace, string Path) Moved(string workspace, string path)
    {
        var parts = path.Split('/');  // "", api, captures, 12, file
        if (shares is null || parts.Length < 4 || parts[1] != "api" || parts[2] is not ("captures" or "loops") || !long.TryParse(parts[3], CultureInfo.InvariantCulture, out var id))
        {
            return (workspace, path);
        }
        var now = shares.Now(Delta.Agent.Picture.ItemId.Of(workspace, parts[2] == "loops" ? Delta.Agent.Picture.RecordKinds.Loop : Delta.Agent.Picture.RecordKinds.Note, id));
        parts[3] = now.Local;
        return (now.Owner, string.Join('/', parts));
    }

    /// <summary>One page as the workspace answers it (a file's part as <c>data</c>), or why there's none.</summary>
    public async Task<(JsonObject? Page, string? Problem)> PageAsync(string workspace, JsonObject input, CancellationToken ct)
    {
        var answer = await hub.CallAsync(workspace, "page", input, ct, Wait);
        return answer.Result is JsonObject page ? (page, null)
            : (null, answer.Problem ?? (answer.ForDelta.Length > 0 ? answer.ForDelta : "It didn't answer."));
    }

    /// <summary>
    /// One of a workspace's pages asked by Delta itself (a device's offline changes, sent on): its status and JSON body, or
    /// why there's none (not connected, Sealed, no answer in time).
    /// </summary>
    public async Task<(int Status, JsonNode? Body, string? Problem)> SendAsync(string workspace, string method, string path, JsonNode? body,
        CancellationToken ct)
    {
        var input = new JsonObject { ["method"] = method, ["path"] = path, ["query"] = "", ["body"] = body?.DeepClone() };
        var answer = await hub.CallAsync(workspace, "page", input, ct, Wait);
        if (answer.Result is JsonObject page)
        {
            return ((int?)page["status"] ?? StatusCodes.Status502BadGateway, page["body"], null);
        }
        return (0, null, answer.Problem ?? (answer.ForDelta.Length > 0 ? answer.ForDelta : "It didn't answer."));
    }

    /// <summary>The workspace's answer to one page request, or null once the device was told why there isn't one.</summary>
    private async Task<JsonObject?> CallAsync(HttpContext http, string workspace, JsonObject input, CancellationToken ct)
    {
        var answer = await hub.CallAsync(workspace, "page", input, ct, Wait);
        if (answer.Result is JsonObject page)
        {
            return page;
        }
        // Delta's own problem (no such workspace, not connected, no answer in time), or the workspace's refusal.
        var why = answer.Problem ?? (answer.ForDelta.Length > 0 ? answer.ForDelta : "It didn't answer.");
        var status = hub.Link(workspace) is null ? StatusCodes.Status404NotFound
            : answer.Problem is not null ? StatusCodes.Status503ServiceUnavailable
            : why.Contains("Sealed", StringComparison.Ordinal) ? StatusCodes.Status403Forbidden
            : StatusCodes.Status502BadGateway;
        log.LogInformation("A page for {Workspace} ({Path}) wasn't served: {Why}", workspace, (string?)input["path"], why);
        await Problem(http, status, why);
        return null;
    }

    private static async Task Respond(HttpContext http, JsonObject page)
    {
        http.Response.StatusCode = (int?)page["status"] ?? StatusCodes.Status502BadGateway;
        if (page["body"] is { } body)
        {
            http.Response.ContentType = "application/json; charset=utf-8";
            await http.Response.WriteAsync(body.ToJsonString(), http.RequestAborted);
        }
        else if ((string?)page["text"] is { } text)
        {
            http.Response.ContentType = "text/plain; charset=utf-8";
            await http.Response.WriteAsync(text, http.RequestAborted);
        }
    }

    /// <summary>
    /// A file (a note's recording, a picture): read from the workspace a part at a time and sent on as it comes, the whole of
    /// it or the range the device asked for.
    /// </summary>
    private async Task SendFileAsync(HttpContext http, string workspace, JsonObject input, JsonObject first, string range, CancellationToken ct)
    {
        var length = (long?)first["length"] ?? 0;
        var (from, to) = Span((string?)first["contentRange"], length);
        var askedTo = range.Length > 0 && RangeHeaderValue.TryParse(range, out var asked) && asked.Ranges.FirstOrDefault() is { } r
            ? Math.Min(length - 1, r.To ?? length - 1) : length - 1;
        http.Response.StatusCode = range.Length > 0 && (int?)first["status"] == StatusCodes.Status206PartialContent
            ? StatusCodes.Status206PartialContent : StatusCodes.Status200OK;
        http.Response.ContentType = (string?)first["contentType"] ?? "application/octet-stream";
        http.Response.Headers.AcceptRanges = "bytes";
        http.Response.ContentLength = askedTo - from + 1;
        if (http.Response.StatusCode == StatusCodes.Status206PartialContent)
        {
            http.Response.Headers.ContentRange = $"bytes {from}-{askedTo}/{length}";
        }
        if ((string?)first["fileName"] is { Length: > 0 } name)
        {
            http.Response.Headers.ContentDisposition = new ContentDispositionHeaderValue("inline") { FileNameStar = name }.ToString();
        }
        var bytes = Convert.FromBase64String((string?)first["data"] ?? "");
        await http.Response.Body.WriteAsync(bytes.AsMemory(0, (int)Math.Min(bytes.Length, askedTo - from + 1)), ct);
        var at = to + 1;
        while (at <= askedTo)
        {
            var part = (JsonObject)input.DeepClone();
            part["range"] = $"bytes={at}-{Math.Min(askedTo, at + Spoke.EnginePages.MaxChunk - 1)}";
            var answer = await hub.CallAsync(workspace, "page", part, ct, Wait);
            if (answer.Result is not JsonObject page || (string?)page["data"] is not { Length: > 0 } data)
            {
                log.LogWarning("A file from {Workspace} stopped at {At} of {Length}: {Why}", workspace, at, length, answer.Problem);
                http.Abort();  // the device sees it cut short, not a whole file
                return;
            }
            var chunk = Convert.FromBase64String(data);
            await http.Response.Body.WriteAsync(chunk, ct);
            at += chunk.Length;
        }
    }

    private static (long From, long To) Span(string? contentRange, long length)
    {
        // "bytes a-b/n"
        var parts = (contentRange ?? "").Replace("bytes ", "", StringComparison.Ordinal).Split('/')[0].Split('-');
        return parts.Length == 2 && long.TryParse(parts[0], CultureInfo.InvariantCulture, out var a) && long.TryParse(parts[1], CultureInfo.InvariantCulture, out var b)
            ? (a, b) : (0, length - 1);
    }

    /// <summary>
    /// A piece of an upload larger than the link carries at once: sent as smaller pieces at their offsets (the upload pages
    /// take <c>?offset=</c>), the last one's answer given back.
    /// </summary>
    private async Task UploadInPartsAsync(HttpContext http, string workspace, JsonObject input, byte[] data, CancellationToken ct)
    {
        var query = QueryHelpers(http);
        if (!query.TryGetValue("offset", out var offsetText) || !long.TryParse(offsetText, CultureInfo.InvariantCulture, out var offset))
        {
            await Problem(http, StatusCodes.Status413PayloadTooLarge, "That's more than one request may carry to a workspace.");
            return;
        }
        JsonObject? last = null;
        for (var at = 0; at < data.Length; at += Spoke.EnginePages.MaxChunk)
        {
            var part = (JsonObject)input.DeepClone();
            query["offset"] = (offset + at).ToString(CultureInfo.InvariantCulture);
            part["query"] = QueryString.Create(query).ToUriComponent();
            part["data"] = Convert.ToBase64String(data, at, Math.Min(Spoke.EnginePages.MaxChunk, data.Length - at));
            if (await CallAsync(http, workspace, part, ct) is not { } page)
            {
                return;
            }
            if ((int?)page["status"] is not (>= 200 and < 300))
            {
                await Respond(http, page);
                return;
            }
            last = page;
        }
        await Respond(http, last!);
    }

    private static Dictionary<string, string?> QueryHelpers(HttpContext http) =>
        http.Request.Query.Where(q => q.Key != InParameter).ToDictionary(q => q.Key, q => (string?)q.Value.ToString());

    private static async Task Problem(HttpContext http, int status, string error)
    {
        http.Response.StatusCode = status;
        await http.Response.WriteAsJsonAsync(new { error }, http.RequestAborted);
    }
}

/// <summary>Where the engine's pages can be read (<see cref="EngineForward.Places"/>).</summary>
/// <param name="Default">The workspace a page without a choice is for.</param>
/// <param name="House">The one shopping without a choice is for.</param>
public sealed record PagePlaces(string Default, IReadOnlyList<PagePlace> List, string House)
{
    /// <summary>Who else sees what's in each, by area (<see cref="Delta.Agent.Picture.SharingView.All"/>): said on their items.</summary>
    public IReadOnlyDictionary<string, IReadOnlyDictionary<string, IReadOnlyList<string>>> Shared { get; init; } =
        new Dictionary<string, IReadOnlyDictionary<string, IReadOnlyList<string>>>();

    /// <summary>The same by id and name: an item that's hidden from some of them names those by id.</summary>
    public IReadOnlyDictionary<string, IReadOnlyDictionary<string, IReadOnlyList<Delta.Agent.HousePerson>>> People { get; init; } =
        new Dictionary<string, IReadOnlyDictionary<string, IReadOnlyList<Delta.Agent.HousePerson>>>();

    /// <summary>Who may do the to-dos of each shared workspace, the user among them; one they may only look at isn't here.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<PageDoer>> Doers { get; init; } = new Dictionary<string, IReadOnlyList<PageDoer>>();
}

public sealed record PageDoer(string Id, string Name, bool Me);

/// <param name="Online">Whether it's in touch now (its pages answer).</param>
public sealed record PagePlace(string Name, bool Online);
