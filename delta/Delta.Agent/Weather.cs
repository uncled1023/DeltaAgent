using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json.Nodes;

namespace Delta.Agent;

/// <summary>
/// Weather where the phone is, not just at home. The phone reports its location (Today screen,
/// geofence refreshes); Delta asks Open-Meteo (free, no key, accounts for elevation) for current,
/// hourly and daily weather there, at the phone's precise position (~11 m; Open-Meteo corrects for the elevation there,
/// which matters in the mountains), with no name or identity attached. Results are cached 10 minutes per spot. Without a recent phone location, callers
/// fall back to Home Assistant's home weather.
/// </summary>
public sealed class Weather(DeltaOptions options, IHttpClientFactory httpFactory, ILogger<Weather> log)
{
    private readonly Lock _gate = new();
    private (double Lat, double Lon, string? Place, DateTimeOffset At)? _lastPhone = Load(options);

    private sealed record Saved(double Lat, double Lon, string? Place, DateTimeOffset At);

    private static (double, double, string?, DateTimeOffset)? Load(DeltaOptions options)
    {
        try
        {
            var path = options.DataPath("phone-location.json");
            if (File.Exists(path) && System.Text.Json.JsonSerializer.Deserialize<Saved>(File.ReadAllText(path)) is { } s)
            {
                return (s.Lat, s.Lon, s.Place, s.At);
            }
        }
        catch (Exception)
        {
            // unreadable: start without one
        }
        return null;
    }
    private readonly Dictionary<string, (DateTimeOffset At, JsonObject Data)> _cache = [];
    private readonly TimeZoneInfo _zone = TimeZoneInfo.FindSystemTimeZoneById(options.You.TimeZone);

    /// <summary>Remember where the phone is (the brief uses it when you're away).</summary>
    public void PhoneAt(double lat, double lon, string? place)
    {
        lock (_gate)
        {
            // Without a name (geofence refresh), keep the last one if the phone hasn't moved far.
            var name = string.IsNullOrWhiteSpace(place) ? null : place.Trim();
            if (name is null && _lastPhone is { Place: { } previous } last && Places.Distance(lat, lon, last.Lat, last.Lon) < 5000)
            {
                name = previous;
            }
            _lastPhone = (lat, lon, name, DateTimeOffset.Now);
            try
            {
                File.WriteAllText(options.DataPath("phone-location.json"),
                    System.Text.Json.JsonSerializer.Serialize(new Saved(lat, lon, name, DateTimeOffset.Now)));
            }
            catch (IOException)
            {
                // keep it in memory anyway
            }
        }
    }

    /// <summary>The phone's location if it was reported within <paramref name="maxAge"/>.</summary>
    public (double Lat, double Lon, string? Place)? RecentPhone(TimeSpan maxAge)
    {
        lock (_gate)
        {
            return _lastPhone is { } p && DateTimeOffset.Now - p.At <= maxAge ? (p.Lat, p.Lon, p.Place) : null;
        }
    }

    /// <summary>
    /// Weather at a spot, in the same shape the Today screen uses for HA's: condition (HA names),
    /// text, temperature, unit, high, low, hourly (6), place.
    /// </summary>
    public async Task<JsonObject> AtAsync(double lat, double lon, string? place, CancellationToken ct)
    {
        // ~11 m: Open-Meteo corrects temperature with a 90 m elevation map at this exact point, which matters in the mountains.
        var (rlat, rlon) = (Math.Round(lat, 4), Math.Round(lon, 4));
        var key = string.Create(CultureInfo.InvariantCulture, $"{rlat},{rlon}");
        lock (_gate)
        {
            if (_cache.TryGetValue(key, out var hit) && DateTimeOffset.Now - hit.At < TimeSpan.FromMinutes(10))
            {
                var copy = (JsonObject)hit.Data.DeepClone();
                copy["place"] = place;
                return copy;
            }
        }
        var http = httpFactory.CreateClient("weather");
        var url = string.Create(CultureInfo.InvariantCulture,
            $"v1/forecast?latitude={rlat}&longitude={rlon}&current=temperature_2m,weather_code,is_day&hourly=temperature_2m,weather_code,is_day" +
            $"&daily=temperature_2m_max,temperature_2m_min&temperature_unit={(options.Fahrenheit ? "fahrenheit" : "celsius")}&timezone=auto&forecast_days=2");
        var r = await http.GetFromJsonAsync<JsonObject>(url, ct) ?? throw new InvalidOperationException("No weather data");

        var current = r["current"]!;
        var condition = Condition((int?)current["weather_code"] ?? 0, (int?)current["is_day"] == 1);
        var result = new JsonObject
        {
            ["condition"] = condition,
            ["isDay"] = (int?)current["is_day"] == 1,
            ["text"] = Text(condition),
            ["temperature"] = (int)Math.Round((double?)current["temperature_2m"] ?? 0),
            ["unit"] = options.Fahrenheit ? "°F" : "°C",
            ["high"] = (int)Math.Round((double?)r["daily"]?["temperature_2m_max"]?[0] ?? 0),
            ["low"] = (int)Math.Round((double?)r["daily"]?["temperature_2m_min"]?[0] ?? 0),
            ["source"] = "phone",
        };
        // Next 6 hours from now (times are local to the spot).
        var times = r["hourly"]?["time"] as JsonArray ?? [];
        var nowThere = DateTime.Parse((string?)current["time"] ?? DateTime.Now.ToString("s"), CultureInfo.InvariantCulture);
        var hourly = new JsonArray();
        for (var i = 0; i < times.Count && hourly.Count < 6; i++)
        {
            var t = DateTime.Parse((string?)times[i] ?? "", CultureInfo.InvariantCulture);
            if (t <= nowThere)
            {
                continue;
            }
            hourly.Add(new JsonObject
            {
                ["time"] = t.ToString("h tt", CultureInfo.InvariantCulture),
                // The hour as an instant (the spot's offset), so a copy shown later drops the hours already gone.
                ["at"] = new DateTimeOffset(t, TimeSpan.FromSeconds((int?)r["utc_offset_seconds"] ?? 0)).ToString("o", CultureInfo.InvariantCulture),
                ["condition"] = Condition((int?)r["hourly"]?["weather_code"]?[i] ?? 0, (int?)r["hourly"]?["is_day"]?[i] == 1),
                ["isDay"] = (int?)r["hourly"]?["is_day"]?[i] == 1,
                ["temperature"] = (int)Math.Round((double?)r["hourly"]?["temperature_2m"]?[i] ?? 0),
            });
        }
        result["hourly"] = hourly;
        lock (_gate)
        {
            _cache[key] = (DateTimeOffset.Now, (JsonObject)result.DeepClone());
        }
        result["place"] = place;
        log.LogDebug("Weather at {Place}: {Temp} {Condition}", place, result["temperature"], condition);
        return result;
    }

    /// <summary>One day's weather somewhere: the forecast, or typical weather when it's too far ahead to forecast.</summary>
    public sealed record DayWeather(DateOnly Date, string Condition, int High, int Low, bool Typical);

    private readonly Dictionary<string, (DateTimeOffset At, DayWeather Day)> _days = [];

    /// <summary>
    /// Weather at a place for each day of a trip: Open-Meteo's forecast within ~15 days; further out,
    /// typical weather (the same dates over the last three years, from its historical archive).
    /// </summary>
    public async Task<List<DayWeather>> DaysAsync(GeoPoint at, DateOnly from, DateOnly to, CancellationToken ct)
    {
        var (lat, lon) = (Math.Round(at.Lat, 2), Math.Round(at.Lon, 2));
        var today = DateOnly.FromDateTime(DateTime.Today);
        var list = new List<DayWeather>();
        var missing = new List<DateOnly>();
        for (var d = from; d <= to && list.Count + missing.Count < 21; d = d.AddDays(1))
        {
            var key = string.Create(CultureInfo.InvariantCulture, $"{lat},{lon},{d:yyyy-MM-dd}");
            lock (_gate)
            {
                // Forecasts keep for 3 hours; typical weather doesn't change.
                if (_days.TryGetValue(key, out var hit) && (hit.Day.Typical || DateTimeOffset.Now - hit.At < TimeSpan.FromHours(3))
                    && !(hit.Day.Typical && d <= today.AddDays(15)))  // came into forecast range: get the real one
                {
                    list.Add(hit.Day);
                    continue;
                }
            }
            missing.Add(d);
        }
        if (missing.Count == 0)
        {
            return list;
        }
        var unit = options.Fahrenheit ? "fahrenheit" : "celsius";
        var forecastDays = missing.Where(d => d <= today.AddDays(15)).ToList();
        if (forecastDays.Count > 0)
        {
            var http = httpFactory.CreateClient("weather");
            var url = string.Create(CultureInfo.InvariantCulture,
                $"v1/forecast?latitude={lat}&longitude={lon}&daily=weather_code,temperature_2m_max,temperature_2m_min&temperature_unit={unit}" +
                $"&timezone=auto&start_date={forecastDays.Min():yyyy-MM-dd}&end_date={forecastDays.Max():yyyy-MM-dd}");
            var r = await http.GetFromJsonAsync<JsonObject>(url, ct);
            list.AddRange(Read(r, null, typical: false));
        }
        var typicalDays = missing.Where(d => d > today.AddDays(15)).ToList();
        if (typicalDays.Count > 0)
        {
            // The same dates in each of the last three years, averaged; the most common sky.
            var years = new List<List<DayWeather>>();
            var http = httpFactory.CreateClient("weather-archive");
            for (var back = 1; back <= 3; back++)
            {
                var start = typicalDays.Min().AddYears(-back);
                var end = typicalDays.Max().AddYears(-back);
                var url = string.Create(CultureInfo.InvariantCulture,
                    $"v1/archive?latitude={lat}&longitude={lon}&daily=weather_code,temperature_2m_max,temperature_2m_min&temperature_unit={unit}" +
                    $"&timezone=auto&start_date={start:yyyy-MM-dd}&end_date={end:yyyy-MM-dd}");
                var r = await http.GetFromJsonAsync<JsonObject>(url, ct);
                years.Add(Read(r, back, typical: true).ToList());
            }
            foreach (var d in typicalDays)
            {
                var same = years.SelectMany(y => y).Where(w => w.Date == d).ToList();
                if (same.Count == 0)
                {
                    continue;
                }
                var condition = same.GroupBy(w => w.Condition).OrderByDescending(g => g.Count()).First().Key;
                list.Add(new DayWeather(d, condition, (int)Math.Round(same.Average(w => w.High)), (int)Math.Round(same.Average(w => w.Low)), true));
            }
        }
        lock (_gate)
        {
            foreach (var day in list)
            {
                _days[string.Create(CultureInfo.InvariantCulture, $"{lat},{lon},{day.Date:yyyy-MM-dd}")] = (DateTimeOffset.Now, day);
            }
        }
        return list.OrderBy(d => d.Date).ToList();
    }

    /// <summary>Open-Meteo daily rows; <paramref name="yearsBack"/> shifts archive dates forward to this year.</summary>
    private static IEnumerable<DayWeather> Read(JsonObject? r, int? yearsBack, bool typical)
    {
        var times = r?["daily"]?["time"] as JsonArray ?? [];
        for (var i = 0; i < times.Count; i++)
        {
            if (!DateOnly.TryParse((string?)times[i], CultureInfo.InvariantCulture, out var date)
                || (double?)r!["daily"]?["temperature_2m_max"]?[i] is not { } high || (double?)r["daily"]?["temperature_2m_min"]?[i] is not { } low)
            {
                continue;
            }
            yield return new DayWeather(yearsBack is { } back ? date.AddYears(back) : date,
                Condition((int?)r["daily"]?["weather_code"]?[i] ?? 0, true), (int)Math.Round(high), (int)Math.Round(low), typical);
        }
    }

    /// <summary>One line for the brief: "51°F and partly cloudy in Ridgeview (high 57°, low 39°)".</summary>
    public static string Describe(JsonObject w) =>
        $"{w["temperature"]}{w["unit"]} and {((string?)w["text"] ?? "").ToLowerInvariant()}" +
        ((string?)w["place"] is { Length: > 0 } place ? $" in {place}" : "") +
        (w["high"] is not null ? $" (high {w["high"]}°, low {w["low"]}°)" : "");

    /// <summary>WMO weather code → Home Assistant condition names (the app already has icons for those).</summary>
    private static string Condition(int code, bool day) => code switch
    {
        0 => day ? "sunny" : "clear-night",
        1 or 2 => "partlycloudy",
        3 => "cloudy",
        45 or 48 => "fog",
        51 or 53 or 55 or 56 or 57 or 61 or 63 or 66 or 80 or 81 => "rainy",
        65 or 67 or 82 => "pouring",
        71 or 73 or 75 or 77 or 85 or 86 => "snowy",
        95 or 96 or 99 => "lightning-rainy",
        _ => "cloudy",
    };

    public static string Text(string condition) => condition switch
    {
        "clear-night" => "Clear",
        "cloudy" => "Cloudy",
        "fog" => "Foggy",
        "hail" => "Hail",
        "lightning" or "lightning-rainy" => "Thunderstorms",
        "partlycloudy" => "Partly cloudy",
        "pouring" => "Heavy rain",
        "rainy" => "Rain",
        "snowy" => "Snow",
        "snowy-rainy" => "Sleet",
        "sunny" => "Sunny",
        "windy" or "windy-variant" => "Windy",
        _ => condition,
    };
}
