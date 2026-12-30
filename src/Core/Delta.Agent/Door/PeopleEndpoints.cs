using System.Net.Http.Json;
using System.Text.Json;
using Delta.Agent;
using Delta.Host;

namespace Delta.Door;

/// <summary>What a person's Delta tells whoever runs the install: how much it used, never for what.</summary>
/// <param name="Joined">They've opened their invitation and made their account.</param>
public sealed record PersonToday(bool Joined, long UsedToday);

/// <summary>
/// The people on this install, for the People page of whoever runs it. Adding, removing and limits are signed requests to
/// Delta Host (<see cref="HostEndpoints"/>); this only shows how things are.
/// </summary>
public static class PeopleEndpoints
{
    public const string Client = "people";

    public static void MapPeople(this RouteGroupBuilder api) =>
        api.MapGet("/install/people", async (DeltaOptions options, IHttpClientFactory http, HouseholdShare share, HttpContext context, CancellationToken ct) =>
        {
            if (!options.RunsInstall || context.Items[DeviceAuth.CallerKey] is not Caller { Device: { } d } || d.Kind == Devices.WorkspaceKind)
            {
                return Results.Json(new { error = "Only whoever runs this server can see who's on it." }, statusCode: 403);
            }
            var plan = DoorPlan.Load(options.InstallDirectory);
            var host = HostEndpoints.Queue(options).Status(DateTimeOffset.UtcNow);
            var people = await Task.WhenAll((plan?.People ?? []).Select(async p =>
            {
                var today = await AskAsync(http.CreateClient(Client), p, DoorPlan.Key(options.InstallDirectory), ct);
                return new
                {
                    p.Id, p.Name, p.DailyTokens,
                    state = host?.People?.FirstOrDefault(x => x.Id == p.Id)?.State,
                    answers = today is not null,
                    today?.Joined, today?.UsedToday,
                    // Whether their Delta has the house's workspace, and why it didn't connect the last time they tried.
                    household = share.Of(p.Id),
                };
            }));
            return Results.Ok(new { hostRunning = host is not null, people, house = options.HasHouse ? options.House : null });
        });

    /// <summary>Null when their Delta doesn't answer.</summary>
    private static async Task<PersonToday?> AskAsync(HttpClient http, DoorPerson person, string key, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, person.Url + FromDoor.OwnPaths + "/today");
        request.Headers.Add(FromDoor.KeyHeader, key);
        request.Headers.Add(FromDoor.PeerHeader, "127.0.0.1");
        try
        {
            using var answer = await http.SendAsync(request, ct);
            return answer.IsSuccessStatusCode ? await answer.Content.ReadFromJsonAsync<PersonToday>(ct) : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return null;
        }
    }
}
