using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;

namespace Delta.Agent;

/// <summary>A place as the map has it: its name, address and where it is; <paramref name="GoogleId"/> when Google found it.</summary>
public sealed record MapPlace(string Name, string Address, GeoPoint At, string? GoogleId = null);

/// <summary>One way to drive there: minutes with traffic, minutes without (null when unknown), km, and its main roads ("I-70 W").</summary>
public sealed record DriveOption(int Minutes, int? Clear, double Km, string Via);

/// <summary>
/// What the chat's travel times (<see cref="Directions"/>) ask Google: a place by name near somewhere, every way to drive
/// with live traffic, and transit leaving at a time. As in the rest of <see cref="LiveRoutes"/>, with this engine's key, or
/// through an Open workspace that has one (the <c>directions</c> call, <see cref="AnswerDirectionsAsync"/>).
/// </summary>
public sealed partial class LiveRoutes
{
    /// <summary>How long Google's most accurate routing may take before its quicker one is asked instead.</summary>
    private static readonly TimeSpan OptimalWait = TimeSpan.FromSeconds(5);

    /// <summary>
    /// A place by its name or address, near <paramref name="near"/> when several fit. <c>Refused</c>: Google's key doesn't
    /// have the Places API on. No place and not refused: there's no key, Google knows none, or it couldn't be asked.
    /// </summary>
    public async Task<(MapPlace? Place, bool Refused)> PlaceAsync(string query, GeoPoint? near, CancellationToken ct)
    {
        var ask = new JsonObject { ["mode"] = "place", ["query"] = query };
        if (near is { } n)
        {
            ask["near"] = Json(n);
        }
        var r = await DirectionsAsync(ask, ct);
        return r?["place"] is JsonObject p && Place(p) is { } at
            ? (new MapPlace((string?)p["name"] ?? query, (string?)p["address"] ?? "", at, (string?)p["id"]), (bool?)r["refused"] == true)
            : (null, (bool?)r?["refused"] == true);
    }

    /// <summary>
    /// Every way Google would drive it leaving at <paramref name="leave"/>, quickest first, with traffic then; empty when
    /// there's no way to drive it; null when Google can't be asked (<see cref="DriveAsync"/> has the free route).
    /// </summary>
    public async Task<IReadOnlyList<DriveOption>?> DrivesAsync(GeoPoint from, GeoPoint to, DateTimeOffset leave, CancellationToken ct)
    {
        var key = $"drives:{Point(from)}>{Point(to)}@{leave.ToUnixTimeSeconds() / 60}";
        if (Cached<List<DriveOption>>(key, out var hit))
        {
            return hit;
        }
        if ((await DirectionsAsync(Ask("drive", from, to, leave), ct))?["drives"] is not JsonArray drives)
        {
            return null;
        }
        var list = drives.OfType<JsonObject>().Where(d => Number(d["minutes"]) is not null)
            .Select(d => new DriveOption((int)Number(d["minutes"])!.Value, (int?)Number(d["clear"]), Number(d["km"]) ?? 0, (string?)d["via"] ?? ""))
            .OrderBy(d => d.Minutes).ToList();
        Remember(key, list);
        return list;
    }

    /// <summary>The bus, train or tram trip that gets there first, leaving at <paramref name="leave"/> or after; null if there's none.</summary>
    public async Task<TransitTrip?> TransitFromAsync(GeoPoint from, GeoPoint to, DateTimeOffset leave, CancellationToken ct)
    {
        if (Trip((await DirectionsAsync(Ask("transit", from, to, leave), ct))?["trip"] as JsonObject) is { } trip)
        {
            return trip;
        }
        try
        {
            return await TransitousAsync(from, to, leave, ct, arriveBy: false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            log.LogInformation("Transit lookup failed: {Message}", ex.Message);
            return null;
        }
    }

    /// <summary>A <c>directions</c> call's answer, from this engine's key or a workspace's; null when none has one.</summary>
    private async Task<JsonObject?> DirectionsAsync(JsonObject ask, CancellationToken ct) =>
        (_googleKey is not null ? (await AnswerDirectionsAsync(ask, ct)).Result : await ViaWorkspaceAsync(ask, ct, "directions")) as JsonObject;

    /// <summary>
    /// The <c>directions</c> call, answered by an engine with its own Google key: a place ({place, refused}), the drives with
    /// live traffic ({drives}), or the transit trip leaving then ({trip}). When Google can't be asked just now the result
    /// says so ({failed}): only having no key is a problem, which Delta remembers for a while.
    /// </summary>
    public async Task<(JsonNode? Result, string Problem)> AnswerDirectionsAsync(JsonObject input, CancellationToken ct)
    {
        if (_googleKey is null)
        {
            return (null, "It has no Google Maps key.");
        }
        try
        {
            var mode = (string?)input["mode"];
            if (mode == "place")
            {
                return (string?)input["query"] is { Length: > 0 } query
                    ? (await GooglePlaceAsync(query, Place(input["near"]), ct), "")
                    : (null, "A place needs a query.");
            }
            if (Place(input["from"]) is not { } from || Place(input["to"]) is not { } to
                || !DateTimeOffset.TryParse((string?)input["at"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var at))
            {
                return (null, "Directions need from and to (lat, lon) and at (a time).");
            }
            switch (mode)
            {
                case "drive":
                    return (new JsonObject { ["drives"] = await GoogleDrivesAsync(from, to, at, ct) }, "");
                case "transit":
                    return (new JsonObject { ["trip"] = await GoogleTransitAsync(from, to, at, ct, arriveBy: false) is { } trip ? Json(trip) : null }, "");
                case "map":
                    return (await GoogleMapAsync(from, to, at, Text(input["way"]) ?? "drive", Text(input["via"]) ?? "", ct), "");
                default:
                    return (null, $"It doesn't know the directions mode \"{mode}\".");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            log.LogInformation("Google directions failed: {Message}", ex.Message);
            return (new JsonObject { ["failed"] = ex.Message }, "");
        }
    }

    /// <summary>
    /// The drives as Google Maps itself gives them (its most accurate routing); its quicker routing when that one takes too
    /// long or fails, which its documentation says it may.
    /// </summary>
    private async Task<JsonArray> GoogleDrivesAsync(GeoPoint from, GeoPoint to, DateTimeOffset leave, CancellationToken ct)
    {
        const string fields = "routes.duration,routes.staticDuration,routes.distanceMeters,routes.description";
        JsonObject Body(string preference)
        {
            var body = new JsonObject
            {
                ["origin"] = Waypoint(from), ["destination"] = Waypoint(to), ["travelMode"] = "DRIVE",
                ["routingPreference"] = preference, ["computeAlternativeRoutes"] = true,
            };
            if (leave > DateTimeOffset.UtcNow.AddMinutes(1))
            {
                body["departureTime"] = leave.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
            }
            return body;
        }
        JsonArray? routes;
        using (var limit = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            limit.CancelAfter(OptimalWait);
            try
            {
                routes = await GoogleAsync(Body("TRAFFIC_AWARE_OPTIMAL"), fields, limit.Token);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                log.LogInformation("Google's most accurate routing failed ({Message}); asking its quicker one.", ex.Message);
                routes = await GoogleAsync(Body("TRAFFIC_AWARE"), fields, ct);
            }
        }
        return new JsonArray([.. (routes ?? []).OfType<JsonObject>().Select(r => (JsonNode)new JsonObject
        {
            ["minutes"] = (int)Math.Ceiling(Seconds(r["duration"]) / 60),
            ["clear"] = r["staticDuration"] is null ? null : (int)Math.Ceiling(Seconds(r["staticDuration"]) / 60),
            ["km"] = Math.Round(((double?)r["distanceMeters"] ?? 0) / 1000, 1),
            ["via"] = (string?)r["description"] ?? "",
        })]);
    }

    /// <summary>
    /// A place from Google's Places API (text search). Of several with the first one's name (a chain), the nearest. A key
    /// without that API can still place a street address, through the Routes API.
    /// </summary>
    private async Task<JsonObject> GooglePlaceAsync(string query, GeoPoint? near, CancellationToken ct)
    {
        var body = new JsonObject { ["textQuery"] = query, ["pageSize"] = 10 };
        if (near is { } n)
        {
            body["locationBias"] = new JsonObject { ["circle"] = new JsonObject { ["center"] = LatLng(n), ["radius"] = 30000.0 } };
        }
        using var request = new HttpRequestMessage(HttpMethod.Post, "v1/places:searchText") { Content = JsonContent.Create(body) };
        request.Headers.Add("X-Goog-Api-Key", _googleKey);
        request.Headers.Add("X-Goog-FieldMask", "places.id,places.displayName,places.formattedAddress,places.location");
        using var response = await httpFactory.CreateClient("google-places").SendAsync(request, ct);
        if (response.StatusCode == HttpStatusCode.Forbidden)
        {
            var address = near is { } start && query.Any(char.IsAsciiDigit) ? await GoogleAddressAsync(query, start, ct) : null;
            return new JsonObject { ["refused"] = true, ["place"] = address };
        }
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"HTTP {(int)response.StatusCode}");
        }
        var places = ((await response.Content.ReadFromJsonAsync<JsonObject>(ct))?["places"] as JsonArray ?? []).OfType<JsonObject>()
            .Select(p => (Json: p, Name: (string?)p["displayName"]?["text"] ?? "", At: FromLatLng(p["location"]))).Where(p => p.At is not null).ToList();
        if (places.Count == 0)
        {
            return new JsonObject { ["place"] = null };
        }
        var best = near is { } o
            ? places.Where(p => p.Name.Equals(places[0].Name, StringComparison.OrdinalIgnoreCase)).MinBy(p => Places.Distance(o.Lat, o.Lon, p.At!.Value.Lat, p.At.Value.Lon))
            : places[0];
        var found = Json(best.At!.Value);
        found["name"] = best.Name.Length > 0 ? best.Name : query;
        found["address"] = (string?)best.Json["formattedAddress"] ?? "";
        found["id"] = (string?)best.Json["id"];
        return new JsonObject { ["place"] = found };
    }

    /// <summary>Where the Routes API puts a street address; null when it only partly matched (it would be somewhere else).</summary>
    private async Task<JsonObject?> GoogleAddressAsync(string address, GeoPoint near, CancellationToken ct)
    {
        var body = new JsonObject { ["origin"] = Waypoint(near), ["destination"] = new JsonObject { ["address"] = address }, ["travelMode"] = "DRIVE" };
        var result = await GoogleResultAsync(body, "routes.legs.endLocation,geocodingResults", ct);
        if (result?["geocodingResults"]?["destination"] is not JsonObject matched || (bool?)matched["partialMatch"] == true
            || result["routes"] is not JsonArray { Count: > 0 } routes || routes[0]?["legs"] is not JsonArray { Count: > 0 } legs
            || FromLatLng(legs[^1]?["endLocation"]?["latLng"]) is not { } at)
        {
            return null;
        }
        var found = Json(at);
        (found["name"], found["address"], found["id"]) = (address, address, (string?)matched["placeId"]);
        return found;
    }

    private static JsonObject Json(GeoPoint p) => new() { ["lat"] = p.Lat, ["lon"] = p.Lon };

    private static JsonObject Json(TransitTrip t) => new()
    {
        ["leave"] = t.Leave.ToString("o"), ["arrive"] = t.Arrive.ToString("o"), ["summary"] = t.Summary, ["transfers"] = t.Transfers,
    };

    private static JsonObject LatLng(GeoPoint p) => new() { ["latitude"] = p.Lat, ["longitude"] = p.Lon };

    private static GeoPoint? FromLatLng(JsonNode? node) =>
        Number(node?["latitude"]) is { } lat && Number(node?["longitude"]) is { } lon ? new GeoPoint(lat, lon) : null;
}
