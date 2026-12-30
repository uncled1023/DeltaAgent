using System.Net;
using System.Text.Json.Nodes;
using Delta.Phone.Voice;

namespace Delta.Phone.Assistant;

/// <summary>
/// Room mode (docs/presence.md): a phone or tablet left in a room. It's paired as the room, not as your phone, and its token
/// can only ask: whoever asks there is a guest until you claim it.
/// </summary>
public sealed partial class DeltaClient
{
    private const string RoomUnpaired = "This device isn't paired with Delta any more.";
    private static readonly TimeSpan LongestRoomAnswer = TimeSpan.FromMinutes(3);

    /// <summary>Pairs this device as a room's, with a one-time code from Delta's website.</summary>
    /// <param name="room">The room, as Home Assistant calls it ("Kitchen"), so "the lights" means the ones there.</param>
    public async Task PairRoomAsync(string code, string room, CancellationToken ct = default)
    {
        var json = await SendLiveAsync(HttpMethod.Post, "/api/pair", new JsonObject { ["code"] = code.Trim(), ["name"] = room.Trim(), ["kind"] = "room" }, ct);
        var token = (string?)json?["token"];
        var id = (long?)json?["device"]?["id"];
        if (string.IsNullOrEmpty(token) || id is null)
        {
            throw new InvalidOperationException("Delta didn't send a device token back.");
        }
        // Anything but a room's pairing would make whoever walks by you: Delta has to know the kind.
        if ((string?)json?["device"]?["kind"] != "room")
        {
            throw new InvalidOperationException("Delta doesn't know room devices yet: update it first.");
        }
        await _settings.SetRoomPairingAsync(token, id.Value, (string?)json["device"]?["name"] ?? room.Trim());
    }

    /// <summary>Asks as whoever is in the room. Never answered by the phone itself, and nothing of it is kept here.</summary>
    public async Task<RoomAnswer> AskInRoomAsync(string text, CancellationToken ct = default)
    {
        // The same key at each address: sent again after a lost connection, it isn't asked (or done) twice.
        var body = new JsonObject { ["text"] = text, ["key"] = Guid.NewGuid().ToString("N") };
        var token = await _settings.GetTokenAsync() ?? throw new SpeechProblem(RoomUnpaired);
        using var longest = CancellationTokenSource.CreateLinkedTokenSource(ct);
        longest.CancelAfter(LongestRoomAnswer);
        HttpRequestException? lost = null;
        foreach (var baseUrl in Bases())
        {
            try
            {
                var answer = await SendToAsync(baseUrl, HttpMethod.Post, "/api/ask", (JsonObject)body.DeepClone(), token, longest.Token, Asking);
                return new RoomAnswer((string?)answer?["reply"] ?? "", (string?)answer?["who"] == "owner");
            }
            catch (NotPairedException)
            {
                throw new SpeechProblem(RoomUnpaired);
            }
            catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.TooManyRequests)
            {
                throw new SpeechProblem(TurnFollower.TooManyTries);
            }
            catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.InternalServerError)
            {
                throw new SpeechProblem("Something went wrong with that. Try again.");
            }
            catch (HttpRequestException ex) when (ex.StatusCode is null or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable)
            {
                lost = ex;
            }
        }
        throw lost ?? new HttpRequestException("Delta has no address.");
    }

    /// <summary>Unpairs this room device on Delta (false if it couldn't be reached) and forgets its token.</summary>
    public async Task<bool> LeaveRoomAsync(CancellationToken ct = default)
    {
        var told = false;
        try
        {
            await SendLiveAsync(HttpMethod.Delete, $"/api/devices/{_settings.RoomDeviceId}", null, ct);
            told = true;
        }
        catch (NotPairedException)
        {
            told = true;  // Delta had already forgotten it
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            // Out of reach: it's still listed on the website, where it can be removed.
        }
        _settings.ClearRoom();
        return told;
    }
}
