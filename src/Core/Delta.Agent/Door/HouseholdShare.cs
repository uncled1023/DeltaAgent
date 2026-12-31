using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Delta.Agent;
using Delta.Workspaces;

namespace Delta.Door;

/// <summary>What the Delta of whoever runs the install tells someone else's: the house's workspace, if it's shared with them.</summary>
/// <param name="Workspace">Its name; null: nothing is shared with them.</param>
/// <param name="Ready">It's connected now, so a code it's given is used at once.</param>
/// <param name="Guests">Whether guests are over, as last said there.</param>
public sealed record HouseholdOffer(string? Workspace, bool Ready, GuestsSaid? Guests = null);

/// <summary>Whether guests are over, and when that was said: it's the same for everyone who shares the house, and the newest counts.</summary>
public sealed record GuestsSaid(bool Over, DateTimeOffset Said)
{
    public static GuestsSaid? By(DeltaOptions options) => options.GuestsSaid is { } said ? new(options.GuestsOver, said) : null;
}

/// <summary>Their Delta's answer.</summary>
/// <param name="Code">A pairing code made in their approved browser (with its owner check), given out once.</param>
/// <param name="Connected">They have it already.</param>
public sealed record HouseholdReply(string? Code, bool Connected, GuestsSaid? Guests = null);

/// <summary>
/// The side of someone the house is shared with (docs/architecture/household.md, "Inviting someone"): what they were offered,
/// and the code their browser made to take it. In memory: it's offered again every few seconds.
/// </summary>
public sealed class HouseholdInvite(DeltaOptions options, WorkspaceHub hub, Devices devices, DeltaSettings? settings = null)
{
    private readonly Lock _gate = new();
    private string? _offered;
    private (string Workspace, string Code, DateTimeOffset Until)? _waiting;

    /// <summary>The offer from the Delta of whoever runs the install, and the code waiting for it.</summary>
    public HouseholdReply Answer(HouseholdOffer offer)
    {
        var name = offer.Workspace is { } w && WorkspaceHub.NamePattern().IsMatch(w) ? w : null;
        if (name is not null && offer.Guests is { } guests)
        {
            settings?.HeardOfGuests(guests.Over, guests.Said);
        }
        lock (_gate)
        {
            _offered = name;
            string? code = null;
            if (_waiting is { } waiting && (waiting.Until <= DateTimeOffset.UtcNow || offer.Ready && waiting.Workspace == name))
            {
                code = waiting.Until > DateTimeOffset.UtcNow ? waiting.Code : null;
                _waiting = null;
            }
            return new HouseholdReply(code, name is not null && Connected(name), name is null ? null : GuestsSaid.By(options));
        }
    }

    public (string? Workspace, bool Connected) Offered()
    {
        lock (_gate)
        {
            return (_offered, _offered is { } name && Connected(name));
        }
    }

    /// <summary>Takes the offer: a code for that workspace, to be collected by the next one. The problem when there's none.</summary>
    public string? Join(string by, string? ownerCheck)
    {
        lock (_gate)
        {
            if (_offered is not { } name)
            {
                return "Nothing is shared with you on this server now.";
            }
            if (Delta.Sealing.SealFormat.SplitPairingCode($"000000-{ownerCheck}").Check is null)
            {
                return "Your browser's check of your encryption ID is missing.";
            }
            var (code, expires) = devices.NewCode(by, name);
            _waiting = (name, $"{code}-{ownerCheck}", expires);
            return null;
        }
    }

    private bool Connected(string name) => hub.Link(name) is not null && hub.SettingsOf(name).Open && hub.Online(name);

    public static void Map(WebApplication app, RouteGroupBuilder api)
    {
        // Only through the door's key (FromDoor): the Delta of whoever runs the install has it.
        app.MapPost(FromDoor.OwnPaths + "/household", (HouseholdOffer offer, HouseholdInvite invite) => Results.Ok(invite.Answer(offer)));

        api.MapGet("/household", (HouseholdInvite invite, HttpContext http) =>
        {
            if (http.Items[DeviceAuth.CallerKey] is not Caller { Device: { } d } || d.Kind == Devices.WorkspaceKind)
            {
                return Results.Json(new { error = "Only your own devices can see that." }, statusCode: StatusCodes.Status403Forbidden);
            }
            var (workspace, connected) = invite.Offered();
            return Results.Ok(new { workspace, connected });
        });
        api.MapPost("/household/join", (HouseholdJoin join, HouseholdInvite invite, DeltaOptions own, HttpContext http) =>
            http.Items[DeviceAuth.CallerKey] is not Caller { IsAdmin: true } caller || own.RunsInstall
                ? Results.Json(new { error = "Only your own Delta's website, signed in, can do that." }, statusCode: StatusCodes.Status403Forbidden)
                : invite.Join(caller.Device!.PairedBy, join.Check) is { } problem ? Results.BadRequest(new { error = problem }) : Results.Ok(new { ok = true }));
    }
}

/// <param name="Check">The owner check from the encryption ID the browser trusts, which the workspace pins theirs by.</param>
public sealed record HouseholdJoin(string? Check);

/// <summary>
/// Connects the house's workspace to the Deltas of those it's shared with, on the install of whoever runs it. It asks each
/// person's Delta, at the address in Host's plan, for the code their browser made, and hands it to the workspace: nobody
/// types one, and nobody can hand in a code as somebody else. Who may see what isn't decided here: it's in the workspace's
/// signed settings (<see cref="WorkspaceSettings.Members"/>), and the workspace connects only those they name.
/// </summary>
public sealed class HouseholdShare(DeltaOptions options, WorkspaceHub hub, IHttpClientFactory http, ILogger<HouseholdShare> log,
    DeltaSettings? settings = null) : Job
{
    private static readonly TimeSpan Every = TimeSpan.FromSeconds(5);

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, State> _states = new(StringComparer.Ordinal);
    private string? _kept;

    /// <summary>How it is with one person.</summary>
    /// <param name="Problem">Why it didn't connect the last time they tried.</param>
    public sealed record State(bool Connected, string? Problem);

    /// <summary>Someone else's Delta has the house too.</summary>
    public bool Together => _states.Values.Any(s => s.Connected);

    public State? Of(string person) => _states.GetValueOrDefault(person);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.RunsInstall)
        {
            return;
        }
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var plan = DoorPlan.Load(options.InstallDirectory);
                await PassAsync(plan?.People ?? [], plan is null ? "" : DoorPlan.Key(options.InstallDirectory), stoppingToken);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
            {
                log.LogWarning("Couldn't read who's on this server just now: {Why}", ex.Message);
            }
            await Task.Delay(Every, stoppingToken);
        }
    }

    /// <summary>Offers it to each of them once, and connects whoever took it.</summary>
    public async Task PassAsync(IReadOnlyList<DoorPerson> people, string key, CancellationToken ct)
    {
        // Never the workspace of the user's own things, whatever its settings say.
        var house = options.HasHouse ? options.House : null;
        var ready = house is not null && hub.Online(house);
        if (ready)
        {
            await KeepAsync(house!, people, ct);
        }
        await Task.WhenAll(people.Select(async person =>
        {
            var shared = house is not null && hub.SettingsOf(house).AccessOf(person.Id).Any;
            if (await OfferAsync(person, new HouseholdOffer(shared ? house : null, ready, shared ? GuestsSaid.By(options) : null), key, ct) is not { } reply)
            {
                return;
            }
            if (shared && reply.Guests is { } guests)
            {
                settings?.HeardOfGuests(guests.Over, guests.Said);
            }
            var problem = reply.Connected ? null : Of(person.Id)?.Problem;
            if (shared && reply.Code is { } code)
            {
                var answer = await hub.CallAsync(house!, "member-pair", new JsonObject
                {
                    ["id"] = person.Id, ["name"] = person.Name, ["hub"] = person.Url, ["code"] = code,
                }, ct);
                problem = answer.Result is null ? answer.Problem ?? answer.ForDelta : null;
                if (problem is null)
                {
                    log.LogInformation("Connected {House} to {Person}'s Delta.", house, person.Id);
                }
                else
                {
                    log.LogWarning("Couldn't connect {House} to {Person}'s Delta: {Why}", house, person.Id, problem);
                }
            }
            _states[person.Id] = new State(shared && reply.Connected, problem);
        }));
    }

    /// <summary>The workspace stops calling the Delta of someone who's no longer on this server. Once for each change of who is.</summary>
    private async Task KeepAsync(string house, IReadOnlyList<DoorPerson> people, CancellationToken ct)
    {
        var ids = people.Select(p => p.Id).Order(StringComparer.Ordinal).ToList();
        var now = $"{house}: {string.Join(' ', ids)}";
        if (_kept != now && (await hub.CallAsync(house, "member-keep", new JsonObject { ["ids"] = new JsonArray([.. ids.Select(i => (JsonNode)i)]) }, ct)).Result is not null)
        {
            _kept = now;
            foreach (var gone in _states.Keys.Except(ids).ToList())
            {
                _states.TryRemove(gone, out _);
            }
        }
    }

    private async Task<HouseholdReply?> OfferAsync(DoorPerson person, HouseholdOffer offer, string key, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, person.Url + FromDoor.OwnPaths + "/household") { Content = JsonContent.Create(offer) };
        request.Headers.Add(FromDoor.KeyHeader, key);
        request.Headers.Add(FromDoor.PeerHeader, "127.0.0.1");
        try
        {
            using var answer = await http.CreateClient(PeopleEndpoints.Client).SendAsync(request, ct);
            return answer.IsSuccessStatusCode ? await answer.Content.ReadFromJsonAsync<HouseholdReply>(ct) : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return null;  // not running: offered again
        }
    }
}
