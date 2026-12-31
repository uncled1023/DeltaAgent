using System.Net.Http.Json;
using System.Text.Json;
using Delta.Agent;

namespace Delta.Door;

/// <summary>A shared device, as the Delta it's paired with (whoever runs the install) knows it.</summary>
public sealed record RoomDevice(long Id, string Name, string Kind)
{
    public PairedDevice AsPaired() => new(Id, Name, Kind, default, null, "");
}

/// <summary>The door asking whose device a token is.</summary>
public sealed record RoomToken(string? Token);

/// <summary>Someone is asking something at a shared device: which one, and nothing of what they asked.</summary>
/// <param name="FromHome">The call came from the home network (<see cref="DeviceAuth.IsFromHome"/>).</param>
public sealed record AtBody(RoomDevice Device, string? Body, string? BodyName, string? Area, bool FromHome);

/// <summary>A Delta's answer: why whoever asks there is its person (<see cref="SharedBody.Yours"/>; null: they aren't).</summary>
/// <param name="Claimed">When they said it's them.</param>
/// <param name="Name">What the person is called, for the others when it's always theirs.</param>
public sealed record BodyIs(string? Yours, DateTimeOffset? Claimed, string Name);

/// <summary>It's someone else's now, so not this Delta's person's.</summary>
/// <param name="AlwaysOf">Whose, when it's always theirs. Otherwise it isn't said who it is.</param>
public sealed record BodyTaken(string Key, string? AlwaysOf);

public sealed record BodyKey(string Key);

/// <summary>Whether a person's phone was asked if it's them.</summary>
public sealed record PhoneAsked(bool Asked);

/// <summary>What was asked, for the Delta whose person is asking.</summary>
public sealed record RoomQuestion(AtBody At, AskRequest Ask);

/// <summary>
/// Shared devices when more than one person has a Delta here (docs/architecture/household.md, "Room devices"). They're paired
/// with the Delta of whoever runs the install, which answers guests. When someone asks something, the door asks each Delta
/// whether it's its person (<see cref="Bodies"/>), and passes the question to the one that says so, which checks again: what
/// they say goes through nobody else's Delta. Only the Deltas of those who share the house say anything.
/// </summary>
public static class Rooms
{
    /// <summary>
    /// Whose it is: whoever said last that it's them; else whoever has it as always theirs; else whoever is the only one
    /// home. Null: nobody's, so a guest. A Delta that didn't answer says nothing.
    /// </summary>
    public static string? Pick(IReadOnlyList<(string Person, BodyIs? Is)> said) =>
        said.Where(s => s.Is is { Yours: Bodies.Claimed }).OrderByDescending(s => s.Is!.Claimed).Select(s => s.Person).FirstOrDefault()
        ?? said.Where(s => s.Is is { Yours: Bodies.Mine }).Select(s => s.Person).FirstOrDefault()
        ?? (said.Where(s => s.Is is { Yours: Bodies.Alone }).Select(s => s.Person).ToList() is [var one] ? one : null);  // two can't both be

    /// <summary>A Delta's side of it, for the door and the other Deltas on this machine (<see cref="FromDoor"/>: only with the door's key).</summary>
    public static void Map(WebApplication app)
    {
        app.MapPost(FromDoor.OwnPaths + "/room/device", (RoomToken asked, Devices devices) =>
            devices.Authenticate(asked.Token ?? "") is { } d && d.Who != Who.Owner && d.Kind != Devices.WorkspaceKind
                ? Results.Ok(new RoomDevice(d.Id, d.Name, d.Kind)) : Results.NotFound());

        app.MapPost(FromDoor.OwnPaths + "/room", async (AtBody at, Bodies bodies, DeltaOptions options, HouseholdInvite invite, CancellationToken ct) =>
        {
            if (!SharesHouse(options, invite))
            {
                return Results.Ok(new BodyIs(null, null, ""));
            }
            var body = await bodies.AskedAsync(at.Device.AsPaired(), at.Body, at.BodyName, at.Area, ct, at.FromHome);
            return Results.Ok(new BodyIs(body.Yours, body.Claimed, options.You.Name));
        });

        app.MapPost(FromDoor.OwnPaths + "/room/taken", (BodyTaken taken, Bodies bodies) =>
        {
            bodies.Taken(taken.Key, taken.AlwaysOf);
            return Results.Ok(new { ok = true });
        });

        app.MapPost(FromDoor.OwnPaths + "/room/phone", (BodyKey body, Bodies bodies, DeltaOptions options, HouseholdInvite invite) =>
            Results.Ok(new PhoneAsked(SharesHouse(options, invite) && bodies.Ask(body.Key).Asked)));

        // Checked again here, by whose Delta it is: 409, and nothing done, when it isn't them after all.
        app.MapPost(FromDoor.OwnPaths + "/room/ask", async (RoomQuestion question, Turns turns, Bodies bodies, DeltaOptions options, HouseholdInvite invite,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(question.Ask.Text))
            {
                return Results.BadRequest(new { error = "text is required" });
            }
            var asked = SharesHouse(options, invite) ? await Asking.AtAsync(question.Ask, question.At, bodies, "room:", ct) : null;
            return asked?.Who != Who.Owner ? Results.Conflict(new { error = "It isn't theirs just now." }) : await Asking.AnswerAsync(asked, turns, ct);
        });
    }

    private static bool SharesHouse(DeltaOptions options, HouseholdInvite invite) => options.RunsInstall || invite.Offered().Workspace is not null;
}

/// <summary>Asks, for a guest at a shared device, the phones of everyone who shares the house whether it's them.</summary>
public sealed class RoomPhones(DeltaOptions options, Bodies bodies, IHttpClientFactory http, ILogger<RoomPhones> log)
{
    /// <summary>What the model is told.</summary>
    public async Task<string> AskAsync(string key, CancellationToken ct)
    {
        var (asked, say) = bodies.Ask(key);
        if (!options.RunsInstall || !bodies.Claimable(key))
        {
            return say;
        }
        bool[] others;
        try
        {
            if (DoorPlan.Load(options.InstallDirectory) is not { People.Count: > 0 } plan)
            {
                return say;
            }
            var doorKey = DoorPlan.Key(options.InstallDirectory);
            others = await Task.WhenAll(plan.People.Select(p => AskAsync(p, key, doorKey, ct)));
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
        {
            log.LogWarning("Couldn't read who's on this server just now: {Why}", ex.Message);
            return say;
        }
        return !others.Contains(true) ? say
            : asked ? "The phones of those who live here were asked. Whoever it is taps \"It's me\" on theirs, and asks again."
            : "The phone of someone else who lives here was asked. If it's them, they tap \"It's me\" there and ask again. " + say;
    }

    private async Task<bool> AskAsync(DoorPerson person, string key, string doorKey, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, person.Url + FromDoor.OwnPaths + "/room/phone") { Content = JsonContent.Create(new BodyKey(key)) };
        request.Headers.Add(FromDoor.KeyHeader, doorKey);
        request.Headers.Add(FromDoor.PeerHeader, "127.0.0.1");
        try
        {
            using var answer = await http.CreateClient(PeopleEndpoints.Client).SendAsync(request, ct);
            return answer.IsSuccessStatusCode && await answer.Content.ReadFromJsonAsync<PhoneAsked>(ct) is { Asked: true };
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return false;
        }
    }
}
