using System.Globalization;
using System.Text.Json;
using Delta.Agent.Data;
using Microsoft.EntityFrameworkCore;

namespace Delta.Agent;

public sealed record Place(long Id, string Name, PlaceKind Kind, double Lat, double Lon, int Radius);

/// <summary>
/// Stores near the user, for location nudges ("you're at Target and the shopping list has…").
/// Store locations come from OpenStreetMap (public Overpass API). Only coarse map squares are
/// sent: the phone's exact position stays on Delta. The squares are cached for 30 days, so
/// traveling somewhere new loads that area once.
/// The phone registers geofences for the nearest stores (Android allows 100 per app) plus one
/// "refresh" fence around itself; leaving that fence asks for a new set.
/// </summary>
public sealed class Places(DeltaOptions options, IHttpClientFactory httpFactory, ILogger<Places> log)
{
    /// <summary>The kinds of store: what the errand classifier can use; a store has exactly one.</summary>
    public static readonly PlaceKind[] StoreKinds =
    [
        PlaceKind.Grocery, PlaceKind.General, PlaceKind.Hardware, PlaceKind.Pharmacy, PlaceKind.Pet, PlaceKind.Electronics,
        PlaceKind.Sports, PlaceKind.Toys, PlaceKind.Books, PlaceKind.Garden, PlaceKind.Craft, PlaceKind.Office,
    ];

    /// <summary>
    /// The home place's id: where Home Assistant says home is (its home zone, <see cref="SetHome"/>), fenced like a store so
    /// "when we get home" reminders (<see cref="PlaceReminders"/>) fire when the phone has been there a couple of minutes.
    /// </summary>
    public const string HomeId = "home";

    /// <summary>The smallest home fence: the phone's location is rarely closer than this, so a smaller zone would be missed.</summary>
    public const int MinHomeRadius = 100;

    private const double CellSize = 0.2;  // degrees, about 22 km north-south
    private static readonly TimeSpan CellMaxAge = TimeSpan.FromDays(30);

    // Big-box stores OSM often tags as supermarkets; they sell nearly everything (gifts included).
    private static readonly string[] GeneralBrands =
        ["Target", "Walmart", "Costco", "Sam's Club", "Fred Meyer", "Meijer", "Kmart", "BJ's Wholesale Club", "WinCo"];

    private readonly SemaphoreSlim _fetchGate = new(1, 1);

    private DeltaDb Db() => DeltaDb.Open(options);

    public Place? Get(long id)
    {
        using var db = Db();
        return db.Places.AsNoTracking().FirstOrDefault(p => p.Id == id)?.ToPlace();
    }

    /// <summary>
    /// Keeps the home place where Home Assistant says home is (its home zone), at least <see cref="MinHomeRadius"/> across.
    /// It's one place (<see cref="HomeId"/>) that the store loading never touches, so it's among the fences whenever the phone
    /// is near.
    /// </summary>
    public void SetHome(double lat, double lon, double radius)
    {
        using var db = Db();
        var home = db.Places.FirstOrDefault(p => p.OsmId == HomeId)
            ?? db.Places.Add(new StoredPlace { OsmId = HomeId, Name = "Home", Kind = PlaceKind.Home }).Entity;
        (home.Lat, home.Lon, home.Radius) = (lat, lon, Math.Max(MinHomeRadius, (int)Math.Round(radius)));
        db.SaveChanges();
    }

    /// <summary>
    /// The nearest <paramref name="max"/> stores to (lat, lon), loading the surrounding area from
    /// OpenStreetMap first if needed, and how far the phone can move before it should ask again.
    /// </summary>
    public (List<Place> Places, double RefreshMeters, bool Loading) Nearest(double lat, double lon, int max)
    {
        // The public Overpass server is often busy (502s, long queues), so a missing area loads in
        // the background with retries; meanwhile the phone gets what's cached and asks again later.
        var loading = !AreaCached(lat, lon);
        if (loading)
        {
            StartLoading(lat, lon);
        }
        var nearest = Around(lat, lon, 0.5)
            .Select(p => (Place: p, Meters: Distance(lat, lon, p.Lat, p.Lon)))
            .OrderBy(x => x.Meters)
            .Take(max)
            .ToList();
        // Refresh once the phone gets about as far as the farthest fence, but at least every 10 km
        // so the next area loads before the phone leaves the cached squares.
        var refresh = nearest.Count == max ? Math.Clamp(nearest[^1].Meters, 1500, 10000) : 10000;
        return ([.. nearest.Select(x => x.Place)], refresh, loading);
    }

    // ---- OpenStreetMap -------------------------------------------------------------

    private static List<(int Row, int Col)> CellsAround(double lat, double lon)
    {
        var row = (int)Math.Floor(lat / CellSize);
        var col = (int)Math.Floor(lon / CellSize);
        return [.. from dr in new[] { -1, 0, 1 } from dc in new[] { -1, 0, 1 } select (row + dr, col + dc)];
    }

    private bool AreaCached(double lat, double lon) => CellsAround(lat, lon).All(c => IsFresh(c.Row, c.Col));

    private void StartLoading(double lat, double lon)
    {
        if (_fetchGate.CurrentCount == 0)
        {
            return;  // already loading (the phone will ask again)
        }
        _ = Task.Run(async () =>
        {
            var delay = TimeSpan.FromSeconds(20);
            for (var attempt = 1; attempt <= 8; attempt++)
            {
                try
                {
                    await EnsureAreaAsync(lat, lon, CancellationToken.None);
                    return;
                }
                catch (Exception ex)
                {
                    log.LogInformation("Loading stores from OpenStreetMap failed (attempt {Attempt}): {Message}", attempt, ex.Message);
                }
                await Task.Delay(delay);
                delay = TimeSpan.FromSeconds(Math.Min(600, delay.TotalSeconds * 2));
            }
            log.LogWarning("Gave up loading stores from OpenStreetMap for now; the next request from the phone tries again.");
        });
    }

    /// <summary>Loads the 3×3 squares around the point that aren't cached (one Overpass query).</summary>
    private async Task EnsureAreaAsync(double lat, double lon, CancellationToken ct)
    {
        var cells = CellsAround(lat, lon);

        await _fetchGate.WaitAsync(ct);
        try
        {
            var missing = cells.Where(c => !IsFresh(c.Row, c.Col)).ToList();
            if (missing.Count == 0)
            {
                return;
            }
            var south = missing.Min(c => c.Row) * CellSize;
            var north = (missing.Max(c => c.Row) + 1) * CellSize;
            var west = missing.Min(c => c.Col) * CellSize;
            var east = (missing.Max(c => c.Col) + 1) * CellSize;
            var found = await QueryOverpassAsync(south, west, north, east, ct);
            using var db = Db();
            var ids = found.Select(p => p.OsmId).ToList();
            var known = db.Places.Where(p => ids.Contains(p.OsmId)).ToDictionary(p => p.OsmId);
            foreach (var p in found)
            {
                var place = known.GetValueOrDefault(p.OsmId) ?? db.Places.Add(new StoredPlace { OsmId = p.OsmId }).Entity;
                (place.Name, place.Kind, place.Lat, place.Lon, place.Radius) = (p.Name, p.Kind, p.Lat, p.Lon, p.Radius);
                known[p.OsmId] = place;
            }
            var now = DateTimeOffset.UtcNow;
            foreach (var c in missing)
            {
                var square = db.MapSquares.Find(c.Row, c.Col) ?? db.MapSquares.Add(new MapSquare { Row = c.Row, Col = c.Col }).Entity;
                square.Fetched = now;
            }
            db.SaveChanges();
            log.LogInformation("Loaded {Count} stores from OpenStreetMap for {Cells} map squares.", found.Count, missing.Count);
        }
        finally
        {
            _fetchGate.Release();
        }
    }

    private async Task<List<(string OsmId, string Name, PlaceKind Kind, double Lat, double Lon, int Radius)>> QueryOverpassAsync(
        double south, double west, double north, double east, CancellationToken ct)
    {
        var box = string.Create(CultureInfo.InvariantCulture, $"({south:0.####},{west:0.####},{north:0.####},{east:0.####})");
        var query = $"""
            [out:json][timeout:180];
            (
              nwr["shop"~"^(supermarket|department_store|wholesale|general|mall|hardware|doityourself|chemist|pet|electronics|sports|toys|books|garden_centre|craft|stationery)$"]{box};
              nwr["amenity"="pharmacy"]{box};
              nwr["amenity"="post_office"]{box};
            );
            out center tags;
            """;
        var http = httpFactory.CreateClient("overpass");
        using var response = await http.PostAsync("interpreter", new FormUrlEncodedContent([new("data", query)]), ct);
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(ct));

        var list = new List<(string, string, PlaceKind, double, double, int)>();
        foreach (var e in doc.RootElement.GetProperty("elements").EnumerateArray())
        {
            if (!e.TryGetProperty("tags", out var tags))
            {
                continue;
            }
            string? Tag(string name) => tags.TryGetProperty(name, out var v) ? v.GetString() : null;
            var (lat, lon) = e.TryGetProperty("center", out var center)
                ? (center.GetProperty("lat").GetDouble(), center.GetProperty("lon").GetDouble())
                : e.TryGetProperty("lat", out var la) ? (la.GetDouble(), e.GetProperty("lon").GetDouble()) : (double.NaN, double.NaN);
            if (double.IsNaN(lat))
            {
                continue;
            }
            var name = Tag("name") ?? Tag("brand");
            var kind = KindOf(Tag("shop"), Tag("amenity"), name, Tag("brand"));
            if (kind is null || string.IsNullOrWhiteSpace(name))
            {
                continue;  // unnamed shops are usually tiny or mis-mapped
            }
            var radius = Tag("shop") == "mall" ? 250 : kind == PlaceKind.General ? 150 : 100;  // Android geofences are unreliable under 100 m
            list.Add(($"{e.GetProperty("type").GetString()}/{e.GetProperty("id").GetInt64()}", name, kind.Value, lat, lon, radius));
        }
        return list;
    }

    private static PlaceKind? KindOf(string? shop, string? amenity, string? name, string? brand)
    {
        if (GeneralBrands.Any(b => (brand ?? name ?? "").StartsWith(b, StringComparison.OrdinalIgnoreCase)))
        {
            return PlaceKind.General;
        }
        if (amenity == "pharmacy")
        {
            return PlaceKind.Pharmacy;
        }
        if (amenity == "post_office")
        {
            return PlaceKind.PostOffice;  // for packages waiting to be picked up, not errands
        }
        return shop switch
        {
            "supermarket" => PlaceKind.Grocery,
            "department_store" or "wholesale" or "general" or "mall" => PlaceKind.General,
            "hardware" or "doityourself" => PlaceKind.Hardware,
            "chemist" => PlaceKind.Pharmacy,
            "pet" => PlaceKind.Pet,
            "electronics" => PlaceKind.Electronics,
            "sports" => PlaceKind.Sports,
            "toys" => PlaceKind.Toys,
            "books" => PlaceKind.Books,
            "garden_centre" => PlaceKind.Garden,
            "craft" => PlaceKind.Craft,
            "stationery" => PlaceKind.Office,
            _ => null,
        };
    }

    // ---- storage ---------------------------------------------------------------------

    private List<Place> Around(double lat, double lon, double degrees)
    {
        var (south, north, west, east) = (lat - degrees, lat + degrees, lon - degrees * 1.5, lon + degrees * 1.5);
        using var db = Db();
        return [.. db.Places.AsNoTracking().Where(p => p.Lat >= south && p.Lat <= north && p.Lon >= west && p.Lon <= east)
            .AsEnumerable().Select(p => p.ToPlace())];
    }

    private bool IsFresh(int row, int col)
    {
        using var db = Db();
        return db.MapSquares.Find(row, col) is { } square && DateTimeOffset.UtcNow - square.Fetched < CellMaxAge;
    }

    /// <summary>Great-circle distance in meters.</summary>
    public static double Distance(double lat1, double lon1, double lat2, double lon2)
    {
        const double R = 6371000;
        static double Rad(double d) => d * Math.PI / 180;
        var dLat = Rad(lat2 - lat1);
        var dLon = Rad(lon2 - lon1);
        var a = Math.Sin(dLat / 2) * Math.Sin(dLat / 2) + Math.Cos(Rad(lat1)) * Math.Cos(Rad(lat2)) * Math.Sin(dLon / 2) * Math.Sin(dLon / 2);
        return 2 * R * Math.Asin(Math.Sqrt(a));
    }
}
