using System.Text.Json.Nodes;

namespace Delta.Phone.Assistant;

/// <summary>What each place answered, and those that didn't.</summary>
public sealed record Everywhere(IReadOnlyList<Placed> Found, IReadOnlyList<string> Lost);

/// <summary>
/// The Actions screens (the website's Actions page): the queue, how far Delta may go, playbooks, and sending. Delta itself ("" as
/// the place) and each workspace have their own, read together. Only live: a queue from memory would offer what's been done.
/// </summary>
public sealed partial class DeltaClient
{
    /// <param name="path">"/actions", "/playbooks", "/outbox" or "/calendar/blocks".</param>
    /// <param name="hub">Whether Delta itself has it (it sends nothing, and has no calendar of its own).</param>
    public async Task<Everywhere> GetEverywhereAsync(string path, bool hub = true, CancellationToken ct = default)
    {
        IReadOnlyList<string> places = [.. hub ? [""] : Array.Empty<string>(), .. (await GetPagePlacesAsync(true, ct))?.List.Select(p => p.Name) ?? []];
        var answers = await Task.WhenAll(places.Select(async place =>
        {
            try
            {
                return (Place: place, Data: await ActionAsync(place, HttpMethod.Get, path, null, ct));
            }
            catch (Exception ex) when (ex is (HttpRequestException or TaskCanceledException) && !ct.IsCancellationRequested && place.Length > 0 && !IsUnreachable(ex, ct))
            {
                return (Place: place, Data: (JsonObject?)null);  // that workspace is out of touch: the rest is shown, and it's said
            }
        }));
        return new Everywhere([.. answers.Where(a => a.Data is not null).Select(a => new Placed(a.Place, a.Data!))],
            [.. answers.Where(a => a.Data is null).Select(a => a.Place)]);
    }

    /// <summary>One of the Actions routes, where it is.</summary>
    public async Task<JsonObject> ActionAsync(string place, HttpMethod method, string path, JsonObject? body = null, CancellationToken ct = default) =>
        await SendLiveAsync(method, ChangePath(place, path), body, ct) as JsonObject ?? [];

    /// <summary>{ state, holdingNonUrgent, devices }: whether you're free at your PC. Never a saved answer: it's about now.</summary>
    public async Task<JsonObject> GetPresenceAsync(CancellationToken ct = default) =>
        await SendLiveAsync(HttpMethod.Get, "/api/presence/desktop", null, ct) as JsonObject ?? [];

    /// <summary>How hard Delta thinks about what, and the words it knows tools by (its chat's, so only Delta has it): "", "/rules/{kind}" or "/phrases".</summary>
    public async Task<JsonObject> RoutingAsync(HttpMethod method, string path = "", JsonObject? body = null, CancellationToken ct = default) =>
        await SendLiveAsync(method, $"/api/routing{path}", body, ct) as JsonObject ?? [];
}
