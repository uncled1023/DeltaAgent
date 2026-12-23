using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json.Nodes;

namespace Delta.Agent;

/// <summary>A drive right now: minutes, km, and whether live traffic is counted.</summary>
public sealed record LiveDrive(int Minutes, double Km, bool Traffic);

/// <summary>A bus, train or tram trip: when to leave, when it gets there, and how ("Metro E Line from 7th St at 7:44").</summary>
public sealed record TransitTrip(DateTimeOffset Leave, DateTimeOffset Arrive, string Summary, int Transfers)
{
    public int Minutes => (int)Math.Ceiling((Arrive - Leave).TotalMinutes);
}

/// <summary>
/// Live routes for "time to leave": with a Google Maps key (google-maps-key.txt in the data directory, or a workspace's own
/// secret), Google's Routes API for drives with live traffic and for transit with real-time departures. Delta without an
/// engine holds no key (docs/orchestrator.md, "Connectors"): it asks an Open workspace that has one (the <c>route</c> call,
/// <see cref="AnswerAsync"/>). Without any, the free services: OSRM for drives (no traffic) and Transitous (community-run,
/// worldwide transit timetables). Results keep a few minutes, so checking often costs little.
/// </summary>
public sealed partial class LiveRoutes(DeltaOptions options, Geo geo, IHttpClientFactory httpFactory, ILogger<LiveRoutes> log,
    Delta.Workspaces.WorkspaceHub? hub = null)
{
    private readonly string? _googleKey = ReadKey(options);
    private readonly Lock _gate = new();
    private readonly Dictionary<string, (DateTimeOffset At, object? Value)> _cache = [];
    private static readonly TimeSpan Fresh = TimeSpan.FromMinutes(4);

    /// <summary>How long a workspace may take to give a route, and how long one that gave none isn't asked again.</summary>
    public static readonly TimeSpan Wait = TimeSpan.FromSeconds(10), NotAgainFor = TimeSpan.FromMinutes(30);

    /// <summary>
    /// The workspaces that didn't answer a call lately (no key, an older version, not answering), by call and name: not asked
    /// until then. By call, so an older one that doesn't know <c>directions</c> is still asked for a <c>route</c>.
    /// </summary>
    private readonly Dictionary<string, DateTimeOffset> _noRoute = new(StringComparer.Ordinal);

    /// <summary>The workspace whose key gave the last route, if one did.</summary>
    private string? _via;

    /// <summary>Whether drives include live traffic: a Google key here, or a workspace's that has answered with one.</summary>
    public bool HasTraffic => _googleKey is not null || _via is not null;

    private static string? ReadKey(DeltaOptions options)
    {
        try
        {
            return options.ReadSecret(options.GoogleMapsKeyFile);
        }
        catch (IOException)
        {
            return null;
        }
    }

    /// <summary>Driving from <paramref name="from"/> to <paramref name="to"/>, leaving at <paramref name="leave"/> (traffic then).</summary>
    public async Task<LiveDrive?> DriveAsync(GeoPoint from, GeoPoint to, DateTimeOffset leave, CancellationToken ct)
    {
        var key = $"drive:{Point(from)}>{Point(to)}@{leave.ToUnixTimeSeconds() / 600}";
        if (_googleKey is not null || hub is not null)
        {
            if (Cached<LiveDrive>(key, out var hit))
            {
                return hit;
            }
        }
        if (_googleKey is not null)
        {
            try
            {
                if (await GoogleDriveAsync(from, to, leave, ct) is { } drive)
                {
                    Remember(key, drive);
                    return drive;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogInformation("Google drive time failed ({Message}); using the free route.", ex.Message);
            }
        }
        else if (await ViaWorkspaceAsync(Ask("drive", from, to, leave), ct) is JsonObject r && Number(r["minutes"]) is { } minutes)
        {
            var drive = new LiveDrive((int)Math.Ceiling(minutes), Number(r["km"]) ?? 0, true);
            Remember(key, drive);
            return drive;
        }
        return await geo.RouteAsync(from, to, false, ct) is { } free ? new LiveDrive(free.Minutes, free.Km, false) : null;
    }

    /// <summary>The latest-leaving bus, train or tram trip that arrives by <paramref name="arriveBy"/>; null if there's none.</summary>
    public async Task<TransitTrip?> TransitAsync(GeoPoint from, GeoPoint to, DateTimeOffset arriveBy, CancellationToken ct)
    {
        var key = $"transit:{Point(from)}>{Point(to)}@{arriveBy.ToUnixTimeSeconds() / 300}";
        if (Cached<TransitTrip>(key, out var hit))
        {
            return hit;
        }
        TransitTrip? trip = null;
        try
        {
            trip = _googleKey is not null ? await GoogleTransitAsync(from, to, arriveBy, ct)
                : await ViaWorkspaceAsync(Ask("transit", from, to, arriveBy), ct) is JsonObject r ? Trip(r["trip"] as JsonObject)
                : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogInformation("Google transit failed ({Message}); trying Transitous.", ex.Message);
        }
        try
        {
            trip ??= await TransitousAsync(from, to, arriveBy, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogInformation("Transit lookup failed: {Message}", ex.Message);
            return null;  // not cached: try again next check
        }
        Remember(key, trip);
        return trip;
    }

    // ---- the route call (a workspace's key, for Delta) ----------------------------------------------

    /// <summary>
    /// The <c>route</c> call, answered by an engine with its own Google key: a drive with live traffic ({minutes, km}) or the
    /// transit trip arriving by then ({trip}, null when Google has none). Only Google's answers: Delta has the free services itself.
    /// </summary>
    public async Task<(JsonNode? Result, string Problem)> AnswerAsync(JsonObject input, CancellationToken ct)
    {
        if (_googleKey is null)
        {
            return (null, "It has no Google Maps key.");
        }
        if (Place(input["from"]) is not { } from || Place(input["to"]) is not { } to
            || !DateTimeOffset.TryParse((string?)input["at"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var at))
        {
            return (null, "A route needs from and to (lat, lon) and at (a time).");
        }
        switch ((string?)input["mode"])
        {
            case "drive":
                return await GoogleDriveAsync(from, to, at, ct) is { } drive
                    ? (new JsonObject { ["minutes"] = drive.Minutes, ["km"] = drive.Km }, "")
                    : (null, "Google has no drive between them.");
            case "transit":
                var trip = await GoogleTransitAsync(from, to, at, ct);
                return (new JsonObject
                {
                    ["trip"] = trip is null ? null : Json(trip),
                }, "");
            default:
                return (null, $"It doesn't know the route mode \"{(string?)input["mode"]}\".");
        }
    }

    /// <summary>A <c>route</c> call's input.</summary>
    private static JsonObject Ask(string mode, GeoPoint from, GeoPoint to, DateTimeOffset at) => new()
    {
        ["mode"] = mode,
        ["from"] = new JsonObject { ["lat"] = from.Lat, ["lon"] = from.Lon },
        ["to"] = new JsonObject { ["lat"] = to.Lat, ["lon"] = to.Lon },
        ["at"] = at.ToString("o"),
    };

    private static GeoPoint? Place(JsonNode? node) =>
        Number(node?["lat"]) is { } lat && Number(node?["lon"]) is { } lon && Math.Abs(lat) <= 90 && Math.Abs(lon) <= 180 ? new GeoPoint(lat, lon) : null;

    /// <summary>A number however the JSON has it (an integer, a decimal); null when it isn't one.</summary>
    private static double? Number(JsonNode? node) =>
        node is JsonValue v && double.TryParse(v.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null;

    private static TransitTrip? Trip(JsonObject? t) =>
        t is not null && DateTimeOffset.TryParse((string?)t["leave"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var leave)
            && DateTimeOffset.TryParse((string?)t["arrive"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var arrive)
            ? new TransitTrip(leave, arrive, (string?)t["summary"] ?? "Transit", (int?)t["transfers"] ?? 0)
            : null;

    /// <summary>
    /// A route from an Open, connected workspace with a Google key (the one that last gave one first, then the default): its
    /// result, or null when none gives one. One that gave none isn't asked again for a while, so a check doesn't wait on every
    /// workspace every time.
    /// </summary>
    private async Task<JsonNode?> ViaWorkspaceAsync(JsonObject input, CancellationToken ct, string op = "route")
    {
        if (hub is null)
        {
            return null;
        }
        var now = DateTimeOffset.UtcNow;
        List<string> names;
        lock (_gate)
        {
            names = [.. hub.Linked().Where(l => l.Open && hub.Online(l.Name) && !(_noRoute.TryGetValue($"{op}:{l.Name}", out var until) && until > now))
                .Select(l => l.Name).OrderBy(n => n == _via ? 0 : n == options.DefaultWorkspace ? 1 : 2).ThenBy(n => n, StringComparer.Ordinal)];
        }
        foreach (var name in names)
        {
            var answer = await hub.CallAsync(name, op, (JsonObject)input.DeepClone(), ct, Wait);
            lock (_gate)
            {
                if (answer.Result is not null)
                {
                    _via = name;
                    return answer.Result;
                }
                _noRoute[$"{op}:{name}"] = DateTimeOffset.UtcNow + NotAgainFor;
                if (_via == name && op == "route")
                {
                    _via = null;
                }
            }
            log.LogDebug("The {Workspace} workspace gave no {Op}: {Problem}", name, op, answer.Problem ?? answer.ForDelta);
        }
        return null;
    }

    // ---- Google Routes API ----------------------------------------------------------------------

    /// <summary>A drive with live traffic from Google's Routes API; null when it has none. Throws when it can't be asked.</summary>
    private async Task<LiveDrive?> GoogleDriveAsync(GeoPoint from, GeoPoint to, DateTimeOffset leave, CancellationToken ct)
    {
        var body = new JsonObject
        {
            ["origin"] = Waypoint(from),
            ["destination"] = Waypoint(to),
            ["travelMode"] = "DRIVE",
            ["routingPreference"] = "TRAFFIC_AWARE",
        };
        if (leave > DateTimeOffset.UtcNow.AddMinutes(1))
        {
            body["departureTime"] = leave.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        }
        return await GoogleAsync(body, "routes.duration,routes.distanceMeters", ct) is [JsonObject route, ..]
            ? new LiveDrive((int)Math.Ceiling(Seconds(route["duration"]) / 60), Math.Round(((double?)route["distanceMeters"] ?? 0) / 1000, 1), true)
            : null;
    }

    private async Task<JsonArray?> GoogleAsync(JsonObject body, string fields, CancellationToken ct) =>
        (await GoogleResultAsync(body, fields, ct))?["routes"] as JsonArray;

    private async Task<JsonObject?> GoogleResultAsync(JsonObject body, string fields, CancellationToken ct)
    {
        var http = httpFactory.CreateClient("google-routes");
        using var request = new HttpRequestMessage(HttpMethod.Post, "directions/v2:computeRoutes") { Content = JsonContent.Create(body) };
        request.Headers.Add("X-Goog-Api-Key", _googleKey);
        request.Headers.Add("X-Goog-FieldMask", fields);
        using var response = await http.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"HTTP {(int)response.StatusCode}");
        }
        return await response.Content.ReadFromJsonAsync<JsonObject>(ct);
    }

    /// <param name="when">When to arrive by, or with <paramref name="arriveBy"/> false, when to leave.</param>
    private async Task<TransitTrip?> GoogleTransitAsync(GeoPoint from, GeoPoint to, DateTimeOffset when, CancellationToken ct, bool arriveBy = true)
    {
        var body = new JsonObject
        {
            ["origin"] = Waypoint(from),
            ["destination"] = Waypoint(to),
            ["travelMode"] = "TRANSIT",
            [arriveBy ? "arrivalTime" : "departureTime"] = when.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
        };
        if (await GoogleAsync(body, "routes.duration,routes.legs.steps.travelMode,routes.legs.steps.staticDuration,routes.legs.steps.transitDetails", ct)
            is not [JsonObject route, ..])
        {
            return null;
        }
        var steps = (route["legs"] as JsonArray ?? []).OfType<JsonObject>().SelectMany(l => (l["steps"] as JsonArray ?? []).OfType<JsonObject>()).ToList();
        var rides = steps.Where(s => s["transitDetails"] is JsonObject).ToList();
        if (rides.Count == 0)
        {
            return null;  // walking only
        }
        var first = (JsonObject)rides[0]["transitDetails"]!;
        var last = (JsonObject)rides[^1]["transitDetails"]!;
        if (!DateTimeOffset.TryParse((string?)first["stopDetails"]?["departureTime"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var board)
            || !DateTimeOffset.TryParse((string?)last["stopDetails"]?["arrivalTime"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var alight))
        {
            return null;
        }
        var walkBefore = steps.TakeWhile(s => s != rides[0]).Sum(s => Seconds(s["staticDuration"]));
        var walkAfter = steps.SkipWhile(s => s != rides[^1]).Skip(1).Sum(s => Seconds(s["staticDuration"]));
        var line = (JsonObject?)first["transitLine"];
        var name = (string?)line?["nameShort"] is { Length: > 0 } shortName
            ? $"{Vehicle((string?)line?["vehicle"]?["type"])} {shortName}".Trim()
            : (string?)line?["name"] ?? "Transit";
        var stop = (string?)first["stopDetails"]?["departureStop"]?["name"] ?? "";
        return new TransitTrip(board.AddSeconds(-walkBefore), alight.AddSeconds(walkAfter), Describe(name, stop, board), rides.Count - 1);
    }

    private static string Vehicle(string? type) => type switch
    {
        "BUS" or "INTERCITY_BUS" or "TROLLEYBUS" => "Bus",
        "SUBWAY" or "METRO_RAIL" => "Metro",
        "TRAM" or "LIGHT_RAIL" => "Light rail",
        "RAIL" or "COMMUTER_TRAIN" or "HEAVY_RAIL" or "HIGH_SPEED_TRAIN" or "LONG_DISTANCE_TRAIN" => "Train",
        "FERRY" => "Ferry",
        _ => "",
    };

    // ---- Transitous (MOTIS) -----------------------------------------------------------------------

    /// <param name="when">When to arrive by, or with <paramref name="arriveBy"/> false, when to leave.</param>
    private async Task<TransitTrip?> TransitousAsync(GeoPoint from, GeoPoint to, DateTimeOffset when, CancellationToken ct, bool arriveBy = true)
    {
        var http = httpFactory.CreateClient("transitous");
        var url = string.Create(CultureInfo.InvariantCulture,
            $"api/v5/plan?fromPlace={from.Lat:0.#####},{from.Lon:0.#####}&toPlace={to.Lat:0.#####},{to.Lon:0.#####}" +
            $"&time={when.UtcDateTime:yyyy-MM-ddTHH:mm:ssZ}&arriveBy={(arriveBy ? "true" : "false")}&numItineraries=3");
        var plan = await http.GetFromJsonAsync<JsonObject>(url, ct);
        TransitTrip? best = null;
        foreach (var it in (plan?["itineraries"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var legs = (it["legs"] as JsonArray ?? []).OfType<JsonObject>().ToList();
            var rides = legs.Where(l => (string?)l["mode"] is not ("WALK" or "BIKE" or "CAR")).ToList();
            if (rides.Count == 0
                || !DateTimeOffset.TryParse((string?)it["startTime"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var leave)
                || !DateTimeOffset.TryParse((string?)it["endTime"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var arrive)
                || arriveBy && arrive > when.AddMinutes(1))
            {
                continue;
            }
            DateTimeOffset.TryParse((string?)rides[0]["startTime"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var board);
            // "Metro E Line" as is; a bare number ("562", "801") says what it is: "Train 562", "Bus 801".
            var mode = Mode((string?)rides[0]["mode"]);
            var name = ((string?)rides[0]["displayName"] is { Length: > 0 } dn ? dn : (string?)rides[0]["routeShortName"] ?? "").Trim() is var n
                && n.Any(char.IsLetter) ? n : $"{mode} {n}".Trim();
            var trip = new TransitTrip(leave, arrive, Describe(name, (string?)rides[0]["from"]?["name"] ?? "", board), rides.Count - 1);
            if (best is null || (arriveBy ? trip.Leave > best.Leave : trip.Arrive < best.Arrive))
            {
                best = trip;  // the latest you can leave and still be on time; leaving at a time, the first one there
            }
        }
        return best;
    }

    private static string Mode(string? mode) => mode switch
    {
        "BUS" or "COACH" => "Bus",
        "SUBWAY" or "METRO" => "Metro",
        "TRAM" => "Light rail",
        "RAIL" or "REGIONAL_RAIL" or "REGIONAL_FAST_RAIL" or "SUBURBAN" or "LONG_DISTANCE" or "HIGHSPEED_RAIL" or "NIGHT_RAIL" => "Train",
        "FERRY" => "Ferry",
        _ => "Transit",
    };

    // ---- helpers ----------------------------------------------------------------------------------

    private string Describe(string line, string stop, DateTimeOffset board)
    {
        var at = TimeZoneInfo.ConvertTime(board, TimeZoneInfo.FindSystemTimeZoneById(options.You.TimeZone)).ToString("h:mm tt", CultureInfo.InvariantCulture);
        return stop.Length > 0 && stop != "START" ? $"{line} from {stop} at {at}" : $"{line} at {at}";
    }

    private static JsonObject Waypoint(GeoPoint p) =>
        new() { ["location"] = new JsonObject { ["latLng"] = new JsonObject { ["latitude"] = p.Lat, ["longitude"] = p.Lon } } };

    private static double Seconds(JsonNode? duration) =>
        (string?)duration is { } s && double.TryParse(s.TrimEnd('s'), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : 0;

    private static string Point(GeoPoint p) => string.Create(CultureInfo.InvariantCulture, $"{Math.Round(p.Lat, 4)},{Math.Round(p.Lon, 4)}");

    private bool Cached<T>(string key, out T? value) where T : class
    {
        lock (_gate)
        {
            if (_cache.TryGetValue(key, out var hit) && DateTimeOffset.Now - hit.At < Fresh)
            {
                value = hit.Value as T;
                return true;
            }
        }
        value = null;
        return false;
    }

    private void Remember(string key, object? value)
    {
        lock (_gate)
        {
            foreach (var old in _cache.Where(kv => DateTimeOffset.Now - kv.Value.At >= Fresh).Select(kv => kv.Key).ToList())
            {
                _cache.Remove(old);
            }
            _cache[key] = (DateTimeOffset.Now, value);
        }
    }
}
