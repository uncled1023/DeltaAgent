using System.Text.Json.Nodes;
using Delta.Door;

namespace Delta.Agent;

/// <summary>
/// A question as a turn. Who's asking is the device's to say, never the request's: you on a device of your own; at a shared
/// one a guest, unless it's yours just now (<see cref="Bodies"/>), and then the answer is read aloud there.
/// </summary>
public static class Asking
{
    /// <summary>Null when there's nothing in it, or no device asked.</summary>
    public static async Task<TurnRequest?> FromAsync(AskRequest r, HttpContext http, string source)
    {
        if (string.IsNullOrWhiteSpace(r.Text) && r.Attachments is not { Count: > 0 }
            || (http.Items[DeviceAuth.CallerKey] as Caller)?.Device is not { } device)
        {
            return null;
        }
        if (device.Who == Who.Owner)
        {
            return new TurnRequest(Text(r), r.Source ?? source, r.Attachments, r.Area, Who: Who.Owner, Key: Key(r, device.Id, ""));
        }
        return await AtAsync(r, new AtBody(new RoomDevice(device.Id, device.Name, device.Kind), r.Body, r.BodyName, r.Area, DeviceAuth.IsFromHome(http)),
            http.RequestServices.GetRequiredService<Bodies>(), "", http.RequestAborted);
    }

    /// <summary>Asked at a shared device: yours, or a guest's.</summary>
    /// <param name="prefix">Sets its keys apart when it's paired with another person's Delta: its number may be one of this one's devices.</param>
    public static async Task<TurnRequest> AtAsync(AskRequest r, AtBody at, Bodies bodies, string prefix, CancellationToken ct)
    {
        var body = await bodies.AskedAsync(at.Device.AsPaired(), at.Body, at.BodyName, at.Area, ct, at.FromHome);
        var area = at.Device.Kind == Devices.RoomKind ? at.Device.Name : at.Area;
        var once = Key(r, at.Device.Id, prefix);
        return body.Yours is not null
            ? new TurnRequest(Text(r), "assist", null, area, Key: once, Who: Who.Owner, Body: body.Key, Aloud: true)
            : new TurnRequest(Text(r), "guest", null, area, Conversation: $"guest:{body.Key}", Key: once, Who: Who.Guest, Body: body.Key);
    }

    /// <summary>Asks it and waits for the whole answer.</summary>
    public static async Task<IResult> AnswerAsync(TurnRequest asked, Turns turns, CancellationToken ct)
    {
        var turn = turns.Start(asked);
        TurnEvent? last = null;
        await foreach (var e in turns.FollowAsync(turn, 0, ct))
        {
            last = e;
        }
        var data = JsonNode.Parse(last!.Data)!.AsObject();
        data["turn"] = turn;
        data["who"] = asked.Who == Who.Owner ? "owner" : "guest";  // a shared device shows whose answers it's giving
        if (last.Kind == "error")
        {
            return Results.Json(data, statusCode: 500);
        }
        data["conversationId"] = data["topicId"]!.ToString();
        return Results.Ok(data);
    }

    /// <summary>A picture with no words means "what's this?".</summary>
    private static string Text(AskRequest r) => string.IsNullOrWhiteSpace(r.Text) ? "What's this?" : r.Text.Trim();

    /// <summary>The client's key is its own: another device's can't be the same question.</summary>
    private static string? Key(AskRequest r, long device, string prefix) => r.Key is { Length: > 0 and <= 64 } key ? $"{prefix}{device}:{key}" : null;
}
