using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace Delta.Agent;

/// <summary>
/// The map on a travel card: Google's own picture (Maps Static API) of the way there, coloured by the traffic, with the other
/// ways behind it in grey. Google's terms don't allow keeping its maps or routes, so nothing is: a card has only where from,
/// where to and when, and the picture is asked for when the card is shown (and kept in memory a few minutes). The key stays
/// with the engine that has it; Delta gets the picture through the <c>directions</c> call.
/// </summary>
public sealed partial class LiveRoutes
{
    /// <summary>The picture's size in points (it's drawn at twice as many pixels). The clients show it whole: Google's name on it must stay.</summary>
    public const int MapWidth = 640, MapHeight = 280;

    /// <summary>The longest address the Maps Static API takes is 16,384 characters; the key and the rest need a little.</summary>
    private const int MapUrlMost = 16000;

    private const string PlainColor = "0x8F9DFFFF", SlowColor = "0xFFB547FF", JamColor = "0xFF5A5AFF", OtherColor = "0x7A83B3B0";

    /// <summary>The traffic is drawn for a way left about now: earlier it's no longer what the card says, later it isn't known yet.</summary>
    private static readonly TimeSpan TrafficBefore = TimeSpan.FromMinutes(15), TrafficAhead = TimeSpan.FromMinutes(20);

    /// <summary>
    /// A travel card's map (<paramref name="card"/>: its <c>map</c>, {mode, from, to, at, via}) as a PNG in base64, or none and,
    /// when it's the key that needs something, what.
    /// </summary>
    public async Task<(string? Image, string? Note)> MapAsync(JsonObject card, CancellationToken ct)
    {
        if (Place(card["from"] as JsonObject) is not { } from || Place(card["to"] as JsonObject) is not { } to
            || !DateTimeOffset.TryParse(Text(card["at"]), CultureInfo.InvariantCulture, DateTimeStyles.None, out var at))
        {
            return (null, null);
        }
        var way = Text(card["mode"]) is "walk" or "transit" ? Text(card["mode"])! : "drive";
        var ask = Ask("map", from, to, at);
        (ask["way"], ask["via"]) = (way, Text(card["via"]) ?? "");
        var key = $"map:{ask.ToJsonString()}";
        if (Cached<string>(key, out var hit))
        {
            return (hit, null);
        }
        var r = await DirectionsAsync(ask, ct);
        if (Text(r?["image"]) is { } image)
        {
            Remember(key, image);
            return (image, null);
        }
        return (null, (bool?)r?["refused"] == true ? "For a map here, turn on \"Maps Static API\" for your Google Maps key." : null);
    }

    private static string? Text(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    /// <summary>The <c>map</c> answer: {image}, or {refused} when the key doesn't have the Maps Static API on.</summary>
    private async Task<JsonObject> GoogleMapAsync(GeoPoint from, GeoPoint to, DateTimeOffset at, string way, string via, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var traffic = way == "drive" && at > now - TrafficBefore && at < now + TrafficAhead;
        var body = new JsonObject
        {
            ["origin"] = Waypoint(from), ["destination"] = Waypoint(to),
            ["travelMode"] = way switch { "walk" => "WALK", "transit" => "TRANSIT", _ => "DRIVE" },
        };
        if (at > now.AddMinutes(1) || way == "transit" && at > now.AddDays(-6))
        {
            body["departureTime"] = at.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        }
        if (way == "drive")
        {
            body["computeAlternativeRoutes"] = true;
            body["routingPreference"] = traffic || at > now ? "TRAFFIC_AWARE" : "TRAFFIC_UNAWARE";
            if (traffic)
            {
                body["extraComputations"] = new JsonArray("TRAFFIC_ON_POLYLINE");
            }
        }
        var fields = "routes.duration,routes.description,routes.polyline.encodedPolyline" + (traffic ? ",routes.travelAdvisory.speedReadingIntervals" : "");
        var found = (await GoogleAsync(body, fields, ct) ?? []).OfType<JsonObject>()
            .Select(r => (Json: r, Line: Decode(Text(r["polyline"]?["encodedPolyline"]) ?? ""))).Where(r => r.Line.Count > 1).ToList();
        if (found.Count == 0)
        {
            return [];
        }
        // The card's own way: by its roads; else the quickest (transit: Google's first, the one the card has).
        var best = found.FirstOrDefault(r => via.Length > 0 && Text(r.Json["description"]) == via);
        if (best.Json is null)
        {
            best = way == "drive" ? found.MinBy(r => Seconds(r.Json["duration"])) : found[0];
        }
        var lines = found.Where(r => way == "drive" && r.Json != best.Json).Take(2).Select(r => (Color: OtherColor, Weight: 4, r.Line)).ToList();
        lines.AddRange(Stretches(best.Line, best.Json["travelAdvisory"]?["speedReadingIntervals"] as JsonArray).Select(s => (s.Color, Weight: 6, s.Line)));

        using var response = await httpFactory.CreateClient("google-maps-static").GetAsync(MapUrl(from, to, lines) + $"&key={Uri.EscapeDataString(_googleKey!)}", ct);
        if (response.StatusCode == HttpStatusCode.Forbidden)
        {
            return new JsonObject { ["refused"] = true };
        }
        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType?.StartsWith("image/", StringComparison.Ordinal) != true)
        {
            throw new HttpRequestException($"the map: HTTP {(int)response.StatusCode}");
        }
        return new JsonObject { ["image"] = Convert.ToBase64String(await response.Content.ReadAsByteArrayAsync(ct)) };
    }

    /// <summary>The map's address without the key; lines with more points than fit are drawn with fewer.</summary>
    private static string MapUrl(GeoPoint from, GeoPoint to, List<(string Color, int Weight, List<GeoPoint> Line)> lines)
    {
        for (var every = 1; ; every *= 2)
        {
            var sb = new StringBuilder(string.Create(CultureInfo.InvariantCulture, $"maps/api/staticmap?size={MapWidth}x{MapHeight}&scale=2&format=png&colorscheme=dark"));
            foreach (var (color, weight, line) in lines)
            {
                var fewer = line.Where((_, i) => i % every == 0 || i == line.Count - 1);
                sb.Append("&path=").Append(Uri.EscapeDataString($"weight:{weight}|color:{color}|enc:{Encode(fewer)}"));
            }
            sb.Append("&markers=").Append(Uri.EscapeDataString($"size:small|color:0xEEF0FF|{Point(from)}"))
                .Append("&markers=").Append(Uri.EscapeDataString($"size:mid|color:0x5B6CFF|{Point(to)}"));
            if (sb.Length <= MapUrlMost || every > 4096)
            {
                return sb.ToString();
            }
        }
    }

    /// <summary>The way cut where the traffic changes, each stretch in its colour; whole and plain without traffic.</summary>
    private static List<(string Color, List<GeoPoint> Line)> Stretches(List<GeoPoint> line, JsonArray? speeds)
    {
        var list = new List<(string Color, List<GeoPoint> Line)>();
        var drawn = 0;
        void Draw(int end, string color)
        {
            end = Math.Min(end, line.Count - 1);
            if (end <= drawn)
            {
                return;
            }
            var part = line.GetRange(drawn, end - drawn + 1);  // from the last one's end, so they meet
            if (list.Count > 0 && list[^1].Color == color)
            {
                list[^1].Line.AddRange(part.Skip(1));
            }
            else
            {
                list.Add((color, part));
            }
            drawn = end;
        }
        foreach (var s in (speeds ?? []).OfType<JsonObject>())
        {
            Draw((int)(Number(s["startPolylinePointIndex"]) ?? 0), PlainColor);
            Draw((int)(Number(s["endPolylinePointIndex"]) ?? 0), Text(s["speed"]) switch { "SLOW" => SlowColor, "TRAFFIC_JAM" => JamColor, _ => PlainColor });
        }
        Draw(line.Count - 1, PlainColor);
        return list;
    }

    // ---- Google's encoded polylines -----------------------------------------------------------------------------------

    public static List<GeoPoint> Decode(string encoded)
    {
        var points = new List<GeoPoint>();
        int i = 0, lat = 0, lon = 0;
        int? Next()
        {
            int value = 0, shift = 0;
            while (i < encoded.Length)
            {
                var bits = encoded[i++] - 63;
                value |= (bits & 31) << shift;
                shift += 5;
                if (bits < 32)
                {
                    return (value & 1) != 0 ? ~(value >> 1) : value >> 1;
                }
            }
            return null;
        }
        while (Next() is { } dLat && Next() is { } dLon)
        {
            (lat, lon) = (lat + dLat, lon + dLon);
            points.Add(new GeoPoint(lat / 1e5, lon / 1e5));
        }
        return points;
    }

    public static string Encode(IEnumerable<GeoPoint> points)
    {
        var sb = new StringBuilder();
        int lat = 0, lon = 0;
        void Add(int delta)
        {
            var value = delta < 0 ? ~(delta << 1) : delta << 1;
            for (; value >= 32; value >>= 5)
            {
                sb.Append((char)((32 | (value & 31)) + 63));
            }
            sb.Append((char)(value + 63));
        }
        foreach (var p in points)
        {
            var (y, x) = ((int)Math.Round(p.Lat * 1e5), (int)Math.Round(p.Lon * 1e5));
            Add(y - lat);
            Add(x - lon);
            (lat, lon) = (y, x);
        }
        return sb.ToString();
    }
}
