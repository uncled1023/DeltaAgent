using System.Text.Json.Nodes;

namespace Delta.Phone.Assistant;

/// <summary>
/// Sharing one to-do or note with everyone at home, and taking it back (Delta's Shares). Only while Delta can be reached. Each
/// answers where it is now (a global id), or null while it's still on its way (a long recording).
/// </summary>
public sealed partial class DeltaClient
{
    /// <param name="without">Who at home shouldn't see it, by id.</param>
    public Task<string?> ShareAsync(string gid, DoingChoice? who = null, IReadOnlyCollection<string>? without = null, CancellationToken ct = default) =>
        NowAsync(HttpMethod.Post, "/api/shares", new JsonObject { ["gid"] = gid, ["doing"] = who?.Doing, ["doer"] = who?.Person,
            ["without"] = without is { Count: > 0 } ? new JsonArray([.. without.Select(w => (JsonNode)w)]) : null }, ct);

    public Task<string?> StopSharingAsync(string gid, CancellationToken ct = default) =>
        NowAsync(HttpMethod.Delete, $"/api/shares/{Uri.EscapeDataString(gid)}", null, ct);

    /// <summary>Whether something at home is hidden from someone, and from whom it could be (<c>mine</c>, <c>text</c>, <c>others</c>, <c>from</c>, <c>until</c>).</summary>
    public async Task<JsonObject?> HiddenAsync(string gid, CancellationToken ct = default) =>
        await SendLiveAsync(HttpMethod.Get, $"/api/hidden/{Uri.EscapeDataString(gid)}", null, ct) as JsonObject;

    /// <summary>Hides it from them (no one named: everyone else at home), until a day or until it's shown again; or shows it again. Answers where it is now.</summary>
    public Task<string?> HideAsync(string gid, IReadOnlyList<string>? from, DateTime? until, bool show, CancellationToken ct = default) =>
        NowAsync(HttpMethod.Post, $"/api/hidden/{Uri.EscapeDataString(gid)}", new JsonObject
        {
            ["from"] = from is null ? null : new JsonArray([.. from.Select(f => (JsonNode)f)]),
            ["until"] = until?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), ["show"] = show,
        }, ct);

    /// <summary>What's only the user's until a day: "Hidden from … until …", by global id.</summary>
    public async Task<Dictionary<string, string>> HiddenUntilAsync(CancellationToken ct = default)
    {
        try
        {
            return (await SendLiveAsync(HttpMethod.Get, "/api/hidden", null, ct) as JsonArray ?? []).OfType<JsonObject>()
                .ToDictionary(h => (string?)h["gid"] ?? "", h => (string?)h["text"] ?? "");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return [];  // offline, or an older Delta
        }
    }

    private async Task<string?> NowAsync(HttpMethod method, string path, JsonObject? body, CancellationToken ct) =>
        (string?)(await SendLiveAsync(method, path, body, ct))?["now"];

    /// <summary>Where an item is now (sharing moves some), and whether the user shared it. As given when Delta can't say.</summary>
    public async Task<(string Now, bool ByMe)> WhereAsync(string gid, CancellationToken ct = default)
    {
        try
        {
            var now = (string?)(await SendLiveAsync(HttpMethod.Get, $"/api/shares/where/{Uri.EscapeDataString(gid)}", null, ct))?["now"] ?? gid;
            var shares = await SendLiveAsync(HttpMethod.Get, "/api/shares", null, ct) as JsonArray ?? [];
            return (now, shares.Any(s => (string?)s?["to"] == now && (bool?)s?["moving"] != true));
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return (gid, false);  // offline, or an older Delta
        }
    }

    /// <summary>
    /// The chosen workspace's notes, and with the user's own chosen, the house's too: each says its <c>workspace</c>. The house's
    /// are left out when it can't be reached.
    /// </summary>
    private async Task<JsonArray> WithHouseNotesAsync(Func<string?, Task<JsonArray>> get, CancellationToken ct)
    {
        await GetPagePlacesAsync(false, ct);
        var own = ChosenWorkspace;
        var all = new JsonArray();
        await AddAsync(own);
        if (Places is { House: { } house } places && house != places.Default && (own ?? places.Default) == places.Default)
        {
            try
            {
                await AddAsync(house);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                // out of touch: the user's own are still shown
            }
        }
        return all;

        async Task AddAsync(string? workspace)
        {
            foreach (var note in (await get(workspace)).OfType<JsonObject>())
            {
                var copy = (JsonObject)note.DeepClone();
                copy["workspace"] = workspace;
                all.Add(copy);
            }
        }
    }
}
