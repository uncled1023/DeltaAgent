using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Delta.Agent;
using Yarp.ReverseProxy.Forwarder;

namespace Delta.Door;

/// <summary>
/// The front door (docs/architecture/household.md): one address for everyone's Delta. It works out whose Delta a call is for
/// and passes it on, WebSockets and streams included. It decides only where to ask: each Delta checks the token, password,
/// code or invitation itself, so a call sent to the wrong one is refused. It has no accounts, chats or items.
/// </summary>
public sealed class FrontDoor(string installData, DoorRoutes routes, IHttpForwarder forwarder, HttpMessageInvoker http, ILogger log)
{
    /// <summary>The most the door reads itself: a sign-in, a code, a state.</summary>
    private const int MostRead = 16 * 1024;

    /// <summary>What an invitation comes in, from the page its link opens.</summary>
    public const string InvitationHeader = "X-Delta-Invitation";

    /// <summary>An answer may be quiet for a long time while Delta thinks, and a workspace's socket stays open.</summary>
    private static readonly ForwarderRequestConfig Forwarding = new()
    {
        ActivityTimeout = TimeSpan.FromHours(1), Version = HttpVersion.Version11, VersionPolicy = HttpVersionPolicy.RequestVersionExact,
    };

    private readonly string _key = DoorPlan.Key(installData);
    private readonly SemaphoreSlim _naming = new(1, 1);
    private readonly Lock _gate = new();
    private DoorPlan? _plan;
    private DateTime _planFrom;

    /// <summary>The plan as it is now: it changes when someone is added or removed.</summary>
    private DoorPlan Plan()
    {
        lock (_gate)
        {
            var written = File.GetLastWriteTimeUtc(DoorPlan.PathIn(installData));
            if (_plan is null || written != _planFrom)
            {
                try
                {
                    _plan = DoorPlan.Load(installData) ?? _plan ?? throw new InvalidDataException("There's no plan for the front door.");
                    _planFrom = written;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
                {
                    if (_plan is null)
                    {
                        throw;
                    }
                    log.LogWarning(ex, "The front door's plan can't be read; going by the one before.");
                }
            }
            return _plan;
        }
    }

    public async Task HandleAsync(HttpContext context)
    {
        var request = context.Request;
        var path = request.Path.Value ?? "/";
        if (request.Path.StartsWithSegments(FromDoor.OwnPaths))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        // Each Delta has its own limits on what's sent to it.
        if (context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size)
        {
            size.MaxRequestBodySize = null;
        }
        var plan = Plan();
        var post = HttpMethods.IsPost(request.Method);
        if (Is(path, "/api/login") && post)
        {
            await PassToOwnerAsync(context, plan, "/username", new UsernameAsked(Text(await ReadAsync(context), "username")));
        }
        else if (Is(path, "/api/login/passkey") && post)
        {
            await PassToOwnerAsync(context, plan, "/passkey", new PasskeyAsked(Text(await ReadAsync(context), "id")));
        }
        else if (Is(path, "/api/setup"))
        {
            await SetUpAsync(context, plan, post);
        }
        else if (Is(path, "/api/pair") && post)
        {
            var code = Text(await ReadAsync(context), "code");
            var ok = await PassAsync(context, plan, routes.CodeOf(code) ?? "");
            if (ok || context.Response.StatusCode == StatusCodes.Status400BadRequest)
            {
                routes.Paired(code, ok);
            }
        }
        else if (Is(path, "/api/monarch/callback") || Is(path, "/api/google/callback"))
        {
            await PassAsync(context, plan, routes.StateOf(request.Query["state"].ToString()) ?? "");
        }
        else if (Is(path, "/api/ask") && post && plan.People.Count > 0 && PersonOf(request).Length == 0 && Bearer(request) is { } token)
        {
            await AskAsync(context, plan, token);
        }
        else
        {
            var person = PersonOf(request);
            Func<JsonObject?, bool>? note = null;
            if (post && (Is(path, "/api/pairing/code") || Is(path, "/api/workspaces/pairing-code")))
            {
                note = answer => Text(answer, "code") is not { } code || routes.AddCode(code, person);
            }
            else if (post && path.StartsWith("/api/workspaces/", StringComparison.OrdinalIgnoreCase)
                && path.EndsWith("/expect", StringComparison.OrdinalIgnoreCase))
            {
                var state = Text(await ReadAsync(context), "state");
                note = _ => state is null || routes.AddState(state, person);
            }
            await PassAsync(context, plan, person, note);
        }
    }

    /// <summary>Whose Delta a call is for, by the token it carries (as DeviceAuth reads it); without one, whoever runs the install.</summary>
    private static string PersonOf(HttpRequest request) =>
        PersonId.Of(Bearer(request) ?? request.Cookies[DeviceAuth.SessionCookie] ?? request.Cookies[DeviceAuth.OldSessionCookie]);

    private static string? Bearer(HttpRequest request)
    {
        var header = request.Headers.Authorization.ToString();
        return header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? header["Bearer ".Length..].Trim() : null;
    }

    /// <summary>
    /// A question that may come from a shared device: it goes to the Delta of whoever is there (<see cref="Rooms"/>). A
    /// guest's, and one from someone's own device, goes to the Delta the device is paired with.
    /// </summary>
    private async Task AskAsync(HttpContext context, DoorPlan plan, string token)
    {
        var ct = context.RequestAborted;
        var asked = await ReadAsync(context);
        if (asked is null || await AskDeltaAsync<RoomDevice>(plan.Primary, "/room/device", new RoomToken(token), ct) is not { } device)
        {
            await PassAsync(context, plan, "");
            return;
        }
        var at = new AtBody(device, Text(asked, "body"), Text(asked, "bodyName"), Text(asked, "area"), DeviceAuth.IsFromHome(context));
        var deltas = plan.People.Select(p => (Person: p.Id, p.Url)).Prepend((Person: "", Url: plan.Primary)).ToList();
        var said = await Task.WhenAll(deltas.Select(async d => (d.Person, Is: await AskDeltaAsync<BodyIs>(d.Url, "/room", at, ct))));
        var whose = Rooms.Pick(said);
        if (whose is not null)
        {
            var always = said.First(s => s.Person == whose).Is is { Yours: Bodies.Mine } its ? its.Name : null;
            var taken = new BodyTaken(Bodies.KeyOf(device.AsPaired(), at.Body, at.Area), always);
            await Task.WhenAll(deltas.Where(d => d.Person != whose).Select(d => AskDeltaAsync<JsonObject>(d.Url, "/room/taken", taken, ct)));
        }
        if (whose is not { Length: > 0 })
        {
            await PassAsync(context, plan, "");
            return;
        }
        using var question = Question(deltas.First(d => d.Person == whose).Url, "/room/ask", new { at, ask = asked });
        try
        {
            using var answer = await http.SendAsync(question, ct);
            if (answer.StatusCode == HttpStatusCode.Conflict)
            {
                await PassAsync(context, plan, "");  // not theirs after all, and nothing was done
                return;
            }
            context.Response.StatusCode = (int)answer.StatusCode;
            context.Response.ContentType = answer.Content.Headers.ContentType?.ToString();
            await answer.Content.CopyToAsync(context.Response.Body, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException && !ct.IsCancellationRequested)
        {
            // Not asked again as a guest: it may have been done.
            log.LogWarning("Couldn't pass on a question from a shared device: {Why}", ex.Message);
            if (!context.Response.HasStarted)
            {
                await SayAsync(context, StatusCodes.Status503ServiceUnavailable, "Delta isn't answering. It may be restarting; try again in a moment.");
            }
        }
    }

    /// <summary>What only the door asks a Delta.</summary>
    private HttpRequestMessage Question(string url, string about, object asked)
    {
        var question = new HttpRequestMessage(HttpMethod.Post, url.TrimEnd('/') + FromDoor.OwnPaths + about) { Content = JsonContent.Create(asked) };
        question.Headers.Add(FromDoor.KeyHeader, _key);
        question.Headers.Add(FromDoor.PeerHeader, IPAddress.Loopback.ToString());
        return question;
    }

    /// <summary>Its answer; null when it doesn't answer, or has none.</summary>
    private async Task<T?> AskDeltaAsync<T>(string url, string about, object asked, CancellationToken ct) where T : class
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        using var question = Question(url, about, asked);
        try
        {
            using var answer = await http.SendAsync(question, limit.Token);
            return answer.IsSuccessStatusCode ? await answer.Content.ReadFromJsonAsync<T>(limit.Token) : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>A sign-in, to the Delta that says the username or passkey is its own.</summary>
    private async Task PassToOwnerAsync(HttpContext context, DoorPlan plan, string about, object asked)
    {
        var (person, sure) = await WhoseAsync(about, asked, plan, context.RequestAborted);
        if (person is null && !sure)
        {
            await SayAsync(context, StatusCodes.Status503ServiceUnavailable, "Part of Delta is starting. Try again in a moment.");
            return;
        }
        await PassAsync(context, plan, person ?? "");  // nobody's: refused there, and counted, as any wrong sign-in
    }

    /// <summary>A new account: by an invitation, on that person's Delta, with a username nobody else has.</summary>
    private async Task SetUpAsync(HttpContext context, DoorPlan plan, bool post)
    {
        var person = PersonId.Of(context.Request.Headers[InvitationHeader].ToString());
        if (!post || person.Length == 0)
        {
            await PassAsync(context, plan, person);
            return;
        }
        var username = Text(await ReadAsync(context), "username") ?? "";
        await _naming.WaitAsync(context.RequestAborted);
        try
        {
            var (whose, sure) = await WhoseAsync("/username", new UsernameAsked(username), plan, context.RequestAborted);
            if (whose is not null && whose != person)
            {
                await SayAsync(context, StatusCodes.Status400BadRequest, "Someone here has that username. Choose another.");
            }
            else if (!sure)
            {
                await SayAsync(context, StatusCodes.Status503ServiceUnavailable, "Part of Delta is starting. Try again in a moment.");
            }
            else
            {
                await PassAsync(context, plan, person);
            }
        }
        finally
        {
            _naming.Release();
        }
    }

    /// <summary>Whose username or passkey it is (null: nobody's), and whether every Delta could be asked.</summary>
    private async Task<(string? Person, bool Sure)> WhoseAsync(string about, object asked, DoorPlan plan, CancellationToken ct)
    {
        var said = await Task.WhenAll(plan.People.Select(p => (p.Id, p.Url)).Prepend((Id: "", Url: plan.Primary))
            .Select(async p => (p.Id, (await AskDeltaAsync<IsHere>(p.Url, about, asked, ct))?.Here)));
        return (said.Where(a => a.Here == true).Select(a => a.Id).FirstOrDefault(), said.All(a => a.Here is not null));
    }

    /// <summary>Passes the call on; true when it was answered with success.</summary>
    /// <param name="note">What to remember from a successful answer; false when it can't be, and the answer isn't given out.</param>
    private async Task<bool> PassAsync(HttpContext context, DoorPlan plan, string person, Func<JsonObject?, bool>? note = null)
    {
        // An id nobody has (someone removed) goes to the primary Delta, which has no such token either.
        var to = plan.Find(person)?.Url ?? plan.Primary;
        var error = await forwarder.SendAsync(context, to, http, Forwarding, new Passing(_key, note));
        if (error != ForwarderError.None && !context.RequestAborted.IsCancellationRequested)
        {
            log.LogWarning("Couldn't pass a call on to {Url}: {Error}", to, error);
            if (!context.Response.HasStarted)
            {
                await SayAsync(context, StatusCodes.Status503ServiceUnavailable, "Delta isn't answering. It may be restarting; try again in a moment.");
            }
        }
        return error == ForwarderError.None && context.Response.StatusCode is >= 200 and < 300;
    }

    /// <summary>The call as it came, with where it came from and the door's key.</summary>
    private sealed class Passing(string key, Func<JsonObject?, bool>? note) : HttpTransformer
    {
        public override async ValueTask TransformRequestAsync(HttpContext context, HttpRequestMessage proxied, string destination, CancellationToken ct)
        {
            await base.TransformRequestAsync(context, proxied, destination, ct);
            proxied.Headers.Host = context.Request.Host.Value;
            // Only the door says these: whatever the caller sent under their names goes.
            proxied.Headers.Remove(FromDoor.KeyHeader);
            proxied.Headers.Remove(FromDoor.PeerHeader);
            proxied.Headers.Add(FromDoor.KeyHeader, key);
            proxied.Headers.Add(FromDoor.PeerHeader, (context.Connection.RemoteIpAddress ?? IPAddress.None).ToString());
            if (context.Request.IsHttps)
            {
                proxied.Headers.Remove("X-Forwarded-Proto");
                proxied.Headers.Add("X-Forwarded-Proto", "https");
            }
        }

        public override async ValueTask<bool> TransformResponseAsync(HttpContext context, HttpResponseMessage? answer, CancellationToken ct)
        {
            if (note is null || answer is not { IsSuccessStatusCode: true })
            {
                return await base.TransformResponseAsync(context, answer, ct);
            }
            var body = await answer.Content.ReadAsByteArrayAsync(ct);
            if (!note(Parse(body)))
            {
                await SayAsync(context, StatusCodes.Status503ServiceUnavailable, "That didn't work this time. Try again.");
                return false;
            }
            await base.TransformResponseAsync(context, answer, ct);
            await context.Response.Body.WriteAsync(body, ct);
            return false;  // written here
        }
    }

    /// <summary>A small JSON body, left as it was for the Delta it goes to; null when it isn't one.</summary>
    private static async Task<JsonObject?> ReadAsync(HttpContext context)
    {
        var request = context.Request;
        if (request.ContentLength is 0 or > MostRead)
        {
            return null;
        }
        request.EnableBuffering();
        var body = new byte[MostRead + 1];
        var read = await request.Body.ReadAtLeastAsync(body, body.Length, throwOnEndOfStream: false, context.RequestAborted);
        request.Body.Position = 0;
        return read > MostRead ? null : Parse(body.AsSpan(0, read));
    }

    private static JsonObject? Parse(ReadOnlySpan<byte> body)
    {
        try
        {
            return JsonNode.Parse(body, new JsonNodeOptions { PropertyNameCaseInsensitive = true }) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Text(JsonObject? from, string name)
    {
        try
        {
            return from?[name] is JsonValue v && v.TryGetValue<string>(out var text) ? text : null;
        }
        catch (ArgumentException)
        {
            return null;  // the same name twice
        }
    }

    private static bool Is(string path, string expected) => string.Equals(path.TrimEnd('/'), expected, StringComparison.OrdinalIgnoreCase);

    private static Task SayAsync(HttpContext context, int status, string error)
    {
        context.Response.Clear();
        context.Response.StatusCode = status;
        return context.Response.WriteAsJsonAsync(new { error });
    }
}

/// <summary><c>Delta.Agent.exe door</c>: the front door, as its own service.</summary>
public static class DoorProgram
{
    public const string Service = "DeltaDoor";

    public static WebApplication Build(string[] args)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = args, ContentRootPath = AppContext.BaseDirectory });
        builder.Host.UseWindowsService(o => o.ServiceName = Service);
        // Not the install's setup: that says who someone is, and the door has no need to know (nor may it read it).
        var data = builder.Configuration["Delta:DataDirectory"] is { Length: > 0 } configured ? configured : DeltaOptions.DefaultDataDirectory;
        var plan = DoorPlan.Load(data) ?? throw new InvalidOperationException("Nobody else has a Delta here, so there's no front door.");
        builder.WebHost.UseUrls(plan.Public);
        builder.Services.AddHttpForwarder();
        builder.Services.AddSingleton(new DoorRoutes(TimeProvider.System));
        builder.Services.AddSingleton(_ => new HttpMessageInvoker(new SocketsHttpHandler
        {
            UseProxy = false, AllowAutoRedirect = false, UseCookies = false, AutomaticDecompression = DecompressionMethods.None,
            ActivityHeadersPropagator = null, ConnectTimeout = TimeSpan.FromSeconds(5),
        }));
        builder.Services.AddSingleton(sp => new FrontDoor(data, sp.GetRequiredService<DoorRoutes>(),
            sp.GetRequiredService<IHttpForwarder>(), sp.GetRequiredService<HttpMessageInvoker>(), sp.GetRequiredService<ILogger<FrontDoor>>()));
        var app = builder.Build();
        var door = app.Services.GetRequiredService<FrontDoor>();
        app.Run(door.HandleAsync);
        return app;
    }
}
