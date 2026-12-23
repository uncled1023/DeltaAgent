using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using System.ComponentModel.DataAnnotations;
using Delta.Agent.Data;
using Microsoft.EntityFrameworkCore;

namespace Delta.Agent;

/// <summary>A point on the map.</summary>
public readonly record struct GeoPoint(double Lat, double Lon);

/// <summary>A route between two points.</summary>
public sealed record Route(int Minutes, double Km);

/// <summary>Where an address or place was found (or that it wasn't), kept for good: each is looked up once.</summary>
public sealed class CachedPlace
{
    /// <summary>What was looked up, in lower case.</summary>
    [Key]
    public required string Query { get; set; }

    /// <summary>Where it is; null when it wasn't found.</summary>
    public GeoPoint? Point { get; set; }

    public DateTimeOffset Fetched { get; set; }
}

/// <summary>A drive or walk between two points (or that there's none), kept for a month.</summary>
public sealed class CachedRoute
{
    /// <summary>"car:" or "foot:", then both points to four places.</summary>
    [Key]
    public required string Key { get; set; }

    /// <summary>The route; null when there's none.</summary>
    public Route? Route { get; set; }

    public DateTimeOffset Fetched { get; set; }
}

/// <summary>
/// Where things are and how long it takes to get between them, from free OpenStreetMap services:
/// addresses via Nominatim (at most one request a second, per its usage policy), drive and walk
/// times via the FOSSGIS OSRM servers. No account, a generic client name, and every answer cached
/// (addresses for good, routes for a month), so each is looked up once. Home is Home Assistant's
/// zone.home (<see cref="Home"/>: the default workspace's, for Delta without an engine).
/// </summary>
public sealed class Geo(DeltaOptions options, IHttpClientFactory httpFactory, Home house, ILogger<Geo> log)
{
    /// <summary>How long a route is kept before it's looked up again.</summary>
    private static readonly TimeSpan RouteKept = TimeSpan.FromDays(30);

    private readonly SemaphoreSlim _nominatim = new(1, 1);
    private DateTimeOffset _lastNominatim = DateTimeOffset.MinValue;
    private GeoPoint? _home;

    /// <summary>Home (Home Assistant's zone.home).</summary>
    public async Task<GeoPoint?> HomeAsync(CancellationToken ct)
    {
        if (_home is { } home)
        {
            return home;
        }
        try
        {
            if (await house.ZoneAsync(ct) is { } zone)
            {
                _home = new GeoPoint(zone.Lat, zone.Lon);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogDebug("Couldn't read home's location: {Message}", ex.Message);
        }
        return _home;
    }

    /// <summary>Where an address or place is; tries simpler forms if the full address isn't found.</summary>
    public async Task<GeoPoint?> LocateAsync(string query, CancellationToken ct)
    {
        foreach (var attempt in Simplifications(query))
        {
            if (await LocateOnceAsync(attempt, ct) is { } point)
            {
                return point;
            }
        }
        return null;
    }

    /// <summary>Exactly this place (no simpler forms): for names, where a simpler form would just be the city.</summary>
    public Task<GeoPoint?> FindAsync(string query, CancellationToken ct) =>
        query.Trim() is { Length: > 0 } q ? LocateOnceAsync(q, ct) : Task.FromResult<GeoPoint?>(null);

    /// <summary>
    /// This address or place itself, with or without its unit number and country, never just its city; a name alone near
    /// <paramref name="near"/> first ("Costco": the one there, not one in another state).
    /// </summary>
    public async Task<GeoPoint?> ExactlyAsync(string query, GeoPoint? near, CancellationToken ct)
    {
        var q = query.Trim();
        if (q.Length == 0)
        {
            return null;
        }
        if (near is { } n && !q.Contains(',') && await LocateOnceAsync(q, ct, new GeoPoint(Math.Round(n.Lat, 1), Math.Round(n.Lon, 1))) is { } close)
        {
            return close;
        }
        return await FindAsync(q, ct) ?? (WithoutUnit(q) is { Length: > 0 } simpler && simpler != q ? await FindAsync(simpler, ct) : null);
    }

    private static string WithoutUnit(string query) => string.Join(", ", Parts(query));

    private static List<string> Parts(string query)
    {
        var parts = query.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToList();
        parts.RemoveAll(p => p is "US" or "USA" or "United States" || p.StartsWith('#') || p.StartsWith("Suite", StringComparison.OrdinalIgnoreCase));
        return parts;
    }

    /// <summary>The address, then without unit numbers and country, then just its last parts (city, state).</summary>
    private static IEnumerable<string> Simplifications(string query)
    {
        var q = query.Trim();
        if (q.Length == 0)
        {
            yield break;
        }
        yield return q;
        var parts = Parts(q);
        var simpler = string.Join(", ", parts);
        if (simpler != q && simpler.Length > 0)
        {
            yield return simpler;
        }
        if (parts.Count >= 3)
        {
            yield return string.Join(", ", parts.Skip(1));  // without the first part (a venue or street)
        }
    }

    /// <param name="within">Only within about 60 km of here (kept apart from the same words looked up anywhere).</param>
    private async Task<GeoPoint?> LocateOnceAsync(string query, CancellationToken ct, GeoPoint? within = null)
    {
        var key = query.ToLowerInvariant();
        var box = "";
        if (within is { } w)
        {
            key = string.Create(CultureInfo.InvariantCulture, $"{key} @{w.Lat:0.0},{w.Lon:0.0}");
            box = string.Create(CultureInfo.InvariantCulture, $"&bounded=1&viewbox={w.Lon - 0.7:0.0},{w.Lat + 0.5:0.0},{w.Lon + 0.7:0.0},{w.Lat - 0.5:0.0}");
        }
        using (var db = LocalDb.Open(options))
        {
            if (db.CachedPlaces.AsNoTracking().FirstOrDefault(p => p.Query == key) is { } cached)
            {
                return cached.Point;
            }
        }
        GeoPoint? point = null;
        await _nominatim.WaitAsync(ct);
        try
        {
            var wait = _lastNominatim.AddSeconds(1.1) - DateTimeOffset.Now;
            if (wait > TimeSpan.Zero)
            {
                await Task.Delay(wait, ct);
            }
            var http = httpFactory.CreateClient("nominatim");
            var result = await http.GetFromJsonAsync<JsonArray>($"search?format=jsonv2&limit=1&q={Uri.EscapeDataString(query)}{box}", ct);
            _lastNominatim = DateTimeOffset.Now;
            if (result is [JsonObject first]
                && double.TryParse((string?)first["lat"], NumberStyles.Float, CultureInfo.InvariantCulture, out var lat)
                && double.TryParse((string?)first["lon"], NumberStyles.Float, CultureInfo.InvariantCulture, out var lon))
            {
                point = new GeoPoint(lat, lon);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogDebug("Address lookup failed for {Query}: {Message}", query, ex.Message);
            return null;  // not cached: try again another time
        }
        finally
        {
            _nominatim.Release();
        }
        using (var db = LocalDb.Open(options))
        {
            var place = db.CachedPlaces.Find(key) ?? db.CachedPlaces.Add(new CachedPlace { Query = key }).Entity;
            place.Point = point;
            place.Fetched = DateTimeOffset.Now;
            db.SaveChanges();
        }
        return point;
    }

    /// <summary>Drive (or walk) time between two points; null if no route.</summary>
    public async Task<Route?> RouteAsync(GeoPoint from, GeoPoint to, bool walk, CancellationToken ct)
    {
        var key = string.Create(CultureInfo.InvariantCulture,
            $"{(walk ? "foot" : "car")}:{Math.Round(from.Lat, 4)},{Math.Round(from.Lon, 4)}>{Math.Round(to.Lat, 4)},{Math.Round(to.Lon, 4)}");
        using (var db = LocalDb.Open(options))
        {
            if (db.CachedRoutes.AsNoTracking().FirstOrDefault(r => r.Key == key) is { } cached && DateTimeOffset.Now - cached.Fetched < RouteKept)
            {
                return cached.Route;
            }
        }
        Route? route = null;
        try
        {
            var http = httpFactory.CreateClient("osrm");
            var path = string.Create(CultureInfo.InvariantCulture,
                $"routed-{(walk ? "foot" : "car")}/route/v1/driving/{from.Lon},{from.Lat};{to.Lon},{to.Lat}?overview=false");
            var result = await http.GetFromJsonAsync<JsonObject>(path, ct);
            if (result?["routes"] is JsonArray { Count: > 0 } routes && routes[0] is JsonObject first)
            {
                route = new Route((int)Math.Ceiling(((double?)first["duration"] ?? 0) / 60), Math.Round(((double?)first["distance"] ?? 0) / 1000, 1));
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogDebug("Route lookup failed: {Message}", ex.Message);
            return null;
        }
        using (var db = LocalDb.Open(options))
        {
            var cached = db.CachedRoutes.Find(key) ?? db.CachedRoutes.Add(new CachedRoute { Key = key }).Entity;
            cached.Route = route;
            cached.Fetched = DateTimeOffset.Now;
            db.SaveChanges();
        }
        return route;
    }

    /// <summary>Walk if it's close (under ~25 minutes on foot), else drive.</summary>
    public async Task<(Route Route, bool Walk)?> BestRouteAsync(GeoPoint from, GeoPoint to, CancellationToken ct)
    {
        if (Places.Distance(from.Lat, from.Lon, to.Lat, to.Lon) < 2200 && await RouteAsync(from, to, true, ct) is { Minutes: <= 25 } walk)
        {
            return (walk, true);
        }
        return await RouteAsync(from, to, false, ct) is { } drive ? (drive, false) : null;
    }
}
