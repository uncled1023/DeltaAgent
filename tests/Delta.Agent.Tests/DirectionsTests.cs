using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Delta.Agent.Tests;

/// <summary>The chat's travel times (<see cref="Directions"/>): Google's with a key, OpenStreetMap's without, and the card.</summary>
public sealed class DirectionsTests : IDisposable
{
    private const string Dinner = """
        {"places": [
          {"id": "far", "displayName": {"text": "Costco"}, "formattedAddress": "1 Far Rd", "location": {"latitude": 39.9, "longitude": -104.9}},
          {"id": "near", "displayName": {"text": "Costco"}, "formattedAddress": "2 Near Rd", "location": {"latitude": 39.6, "longitude": -105.2}},
          {"id": "other", "displayName": {"text": "Costco Gas"}, "formattedAddress": "3 Next Rd", "location": {"latitude": 39.51, "longitude": -105.25}}]}
        """;

    private const string Drives = """
        {"routes": [
          {"duration": "2700s", "staticDuration": "1800s", "distanceMeters": 40000, "description": "US-6 W"},
          {"duration": "2400s", "staticDuration": "1800s", "distanceMeters": 45000, "description": "I-70 W"}]}
        """;

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "delta-directions-" + Guid.NewGuid().ToString("N"));
    private readonly DeltaOptions _options;
    private readonly Maps _maps = new();
    private readonly DateTimeOffset _now = DateTimeOffset.UtcNow;

    public DirectionsTests()
    {
        Directory.CreateDirectory(_dir);
        _options = new DeltaOptions { DataDirectory = _dir };
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_dir, true);
        }
        catch (IOException)
        {
            // still held by a pooled connection being closed; the temp folder is cleaned later
        }
    }

    private Directions Make(bool key = true, bool phone = true)
    {
        if (key)
        {
            File.WriteAllText(_options.DataPath(_options.GoogleMapsKeyFile), "key");
        }
        var ha = new HomeAssistant(new HttpClient(new Maps()) { BaseAddress = new Uri("http://ha.local:8123/") }, _options, new Secrets(_options));
        var geo = new Geo(_options, _maps, new Home(_options, ha, new ServiceCollection().BuildServiceProvider(), NullLogger<Home>.Instance), NullLogger<Geo>.Instance);
        var weather = new Weather(_options, _maps, NullLogger<Weather>.Instance);
        if (phone)
        {
            weather.PhoneAt(39.5, -105.25, "Ridgeview");
        }
        return new Directions(_options, geo, new LiveRoutes(_options, geo, _maps, NullLogger<LiveRoutes>.Instance), weather);
    }

    private DateTime Local(DateTimeOffset t) => TimeZoneInfo.ConvertTime(t, TimeZoneInfo.FindSystemTimeZoneById(_options.You.TimeZone)).DateTime;

    [Fact]
    public async Task ADriveIsGooglesQuickestWithTheTrafficAndTheOtherWays()
    {
        _maps.Answers["searchText"] = Dinner;
        _maps.Answers["computeRoutes"] = Drives;
        var (text, card) = await Make().AskAsync(new TravelAsk("Costco"), _now, default);

        Assert.NotNull(card);
        Assert.Equal(("40 min", "Heavy traffic, +10 min", "bad"), ((string?)card["duration"], (string?)card["chip"], (string?)card["tone"]));
        Assert.Equal(("Costco", "2 Near Rd"), ((string?)card["title"], (string?)card["address"]));  // the nearest of the chain, not the first
        Assert.Equal("28 mi · via I-70 W", (string?)card["detail"]);
        Assert.Equal("via US-6 W", (string?)Assert.Single(card["others"]!.AsArray())!["text"]);
        Assert.Contains("destination_place_id=near", (string?)card["url"]);
        Assert.DoesNotContain("origin=", (string?)card["url"]);  // from here: Maps knows where that is
        Assert.Contains("Leaving now", text);
        var asked = JsonNode.Parse(_maps.Asked.Single(a => a.Url.Contains("computeRoutes")).Body)!;
        Assert.Equal("TRAFFIC_AWARE_OPTIMAL", (string?)asked["routingPreference"]);
        Assert.Null(asked["departureTime"]);
        Assert.Equal(("drive", "I-70 W", 39.6), ((string?)card["map"]?["mode"], (string?)card["map"]?["via"], (double?)card["map"]?["to"]?["lat"]));
    }

    [Fact]
    public async Task ArrivingByATimeAsksForTheTrafficWhenYoudLeave()
    {
        _maps.Answers["searchText"] = Dinner;
        _maps.Answers["computeRoutes"] = Drives;
        var by = _now.AddHours(5);
        by = by.AddTicks(-(by.Ticks % TimeSpan.TicksPerMinute));
        var (text, card) = await Make().AskAsync(new TravelAsk("Costco", ArriveBy: Local(by)), _now, default);

        Assert.Equal(by.AddMinutes(-40), DateTimeOffset.Parse((string)card!["leave"]!));
        Assert.Contains("Leave by", text);
        Assert.Contains("expected", (string?)card["chip"]);
        var last = JsonNode.Parse(_maps.Asked.Last(a => a.Url.Contains("computeRoutes")).Body)!;
        Assert.Equal(by.AddMinutes(-40), DateTimeOffset.Parse((string)last["departureTime"]!));
    }

    [Fact]
    public async Task TooLateToArriveByThenSaysSo()
    {
        _maps.Answers["searchText"] = Dinner;
        _maps.Answers["computeRoutes"] = Drives;
        var (text, card) = await Make().AskAsync(new TravelAsk("Costco", ArriveBy: Local(_now.AddMinutes(15))), _now, default);
        Assert.True((bool)card!["late"]!);
        Assert.Contains("Too late", text);
        Assert.Null((await Make().AskAsync(new TravelAsk("Costco", ArriveBy: Local(_now.AddHours(-2))), _now, default)).Card);
    }

    [Fact]
    public async Task WithoutAKeyItsOpenStreetMapsAndSaysTrafficIsntCounted()
    {
        _maps.Answers["nominatim"] = """[{"lat": "39.6", "lon": "-105.2"}]""";
        _maps.Answers["osrm"] = """{"routes": [{"duration": 830, "distance": 9310}]}""";
        var (text, card) = await Make(key: false).AskAsync(new TravelAsk("Hillside Garden Club"), _now, default);
        Assert.Equal(("14 min", "Traffic not counted"), ((string?)card!["duration"], (string?)card["chip"]));
        Assert.Contains("no traffic counted", text);
        Assert.StartsWith("OpenStreetMap", (string?)card["asOf"]);
        Assert.Null(card["map"]);
        Assert.Contains("bounded=1", _maps.Asked.First(a => a.Url.Contains("nominatim")).Url);  // near you first
    }

    [Fact]
    public async Task AKeyWithoutPlacesStillHasTrafficAndSaysWhatToTurnOn()
    {
        _maps.Refused.Add("searchText");
        _maps.Answers["nominatim"] = """[{"lat": "39.6", "lon": "-105.2"}]""";
        _maps.Answers["computeRoutes"] = Drives;
        var (text, card) = await Make().AskAsync(new TravelAsk("Hillside Garden Club"), _now, default);
        Assert.Equal("40 min", (string?)card!["duration"]);
        Assert.Contains("Places API (New)", text);
    }

    [Fact]
    public async Task APlaceNobodyKnowsOrNowhereToStartFromHasNoCard()
    {
        _maps.Answers["searchText"] = "{}";
        _maps.Answers["nominatim"] = "[]";
        var (text, card) = await Make().AskAsync(new TravelAsk("Nowhere At All"), _now, default);
        Assert.Null(card);
        Assert.Contains("Couldn't find", text);
        File.Delete(_options.DataPath("phone-location.json"));
        (text, card) = await Make(phone: false).AskAsync(new TravelAsk("Costco"), _now, default);
        Assert.Null(card);
        Assert.Contains("doesn't know where the user is", text);
    }

    [Fact]
    public void LinesAreEncodedAsGoogleDoes()
    {
        // The example in Google's own description of the format.
        const string encoded = "_p~iF~ps|U_ulLnnqC_mqNvxq`@";
        List<GeoPoint> points = [new(38.5, -120.2), new(40.7, -120.95), new(43.252, -126.453)];
        Assert.Equal(encoded, LiveRoutes.Encode(points));
        Assert.Equal(points, LiveRoutes.Decode(encoded));
        Assert.Empty(LiveRoutes.Decode(""));
    }

    private JsonObject MapOf(DateTimeOffset at, string via = "I-70 W") => new()
    {
        ["mode"] = "drive", ["via"] = via, ["at"] = at.ToString("o"),
        ["from"] = new JsonObject { ["lat"] = 39.5, ["lon"] = -105.25 }, ["to"] = new JsonObject { ["lat"] = 39.6, ["lon"] = -105.2 },
    };

    private void Ways(int points = 5)
    {
        var line = LiveRoutes.Encode(Enumerable.Range(0, points).Select(i => new GeoPoint(39.5 + (i * 0.00317), -105.25 + (i % 7 * 0.0123)))).Replace("\\", "\\\\");
        _maps.Answers["computeRoutes"] = $$"""
            {"routes": [
              {"duration": "2000s", "description": "US-6 W", "polyline": {"encodedPolyline": "{{line}}"} },
              {"duration": "2400s", "description": "I-70 W", "polyline": {"encodedPolyline": "{{line}}"}, "travelAdvisory": {"speedReadingIntervals": [
                {"endPolylinePointIndex": 1, "speed": "NORMAL"}, {"startPolylinePointIndex": 1, "endPolylinePointIndex": 3, "speed": "TRAFFIC_JAM"},
                {"startPolylinePointIndex": 3, "endPolylinePointIndex": 4, "speed": "SLOW"}]} }]}
            """;
        _maps.Answers["staticmap"] = "a picture";
    }

    [Fact]
    public async Task TheMapHasTheCardsWayInItsTrafficOverTheOthers()
    {
        Ways();
        Make();
        var routes = new LiveRoutes(_options, null!, _maps, NullLogger<LiveRoutes>.Instance);
        var (image, note) = await routes.MapAsync(MapOf(_now), default);
        Assert.Equal(("a picture", (string?)null), (Encoding.UTF8.GetString(Convert.FromBase64String(image!)), note));
        var paths = Uri.UnescapeDataString(_maps.Asked.Single(a => a.Url.Contains("staticmap")).Url).Split("&path=")[1..].Select(p => p.Split('|')[1]).ToList();
        Assert.Equal(["color:0x7A83B3B0", "color:0x8F9DFFFF", "color:0xFF5A5AFF", "color:0xFFB547FF"], paths);  // the other way under, then the card's
        await routes.MapAsync(MapOf(_now), default);
        Assert.Single(_maps.Asked, a => a.Url.Contains("staticmap"));  // scrolling back a moment later doesn't ask again
    }

    [Fact]
    public async Task AnOldCardsMapHasNoTrafficAndALongWayStillFits()
    {
        Ways(points: 9000);
        Make();
        var routes = new LiveRoutes(_options, null!, _maps, NullLogger<LiveRoutes>.Instance);
        Assert.NotNull((await routes.MapAsync(MapOf(_now.AddDays(-2)), default)).Image);
        var asked = JsonNode.Parse(_maps.Asked.Single(a => a.Url.Contains("computeRoutes")).Body)!;
        Assert.Null(asked["extraComputations"]);
        Assert.Null(asked["departureTime"]);  // Google takes no past time for a drive
        Assert.True(_maps.Asked.Single(a => a.Url.Contains("staticmap")).Url.Length < 16384);
    }

    [Fact]
    public async Task AMapTheKeyMayNotMakeSaysWhatToTurnOnAndANonsenseOneAsksNothing()
    {
        Ways();
        _maps.Refused.Add("staticmap");
        Make();
        var routes = new LiveRoutes(_options, null!, _maps, NullLogger<LiveRoutes>.Instance);
        var (image, note) = await routes.MapAsync(MapOf(_now), default);
        Assert.Null(image);
        Assert.Contains("Maps Static API", note);
        var before = _maps.Asked.Count;
        Assert.Equal(((string?)null, (string?)null), await routes.MapAsync(new JsonObject { ["from"] = 3, ["at"] = 7 }, default));
        Assert.Equal(before, _maps.Asked.Count);
    }

    [Fact]
    public async Task TheDirectionsCallSaysWhenItHasNoKeyAndWhenGoogleFailed()
    {
        var none = new LiveRoutes(_options, null!, _maps, NullLogger<LiveRoutes>.Instance);
        var ask = new JsonObject { ["mode"] = "place", ["query"] = "Costco" };
        Assert.Contains("no Google Maps key", (await none.AnswerDirectionsAsync(ask, default)).Problem);
        File.WriteAllText(_options.DataPath(_options.GoogleMapsKeyFile), "key");
        var keyed = new LiveRoutes(_options, null!, _maps, NullLogger<LiveRoutes>.Instance);
        var (result, problem) = await keyed.AnswerDirectionsAsync(ask, default);  // nothing answers here
        Assert.Equal("", problem);  // so Delta asks it again next time
        Assert.NotNull(result?["failed"]);
    }

    /// <summary>The map services: what each answers (by client name or path), which refuse, and what they were asked.</summary>
    private sealed class Maps : HttpMessageHandler, IHttpClientFactory
    {
        public Dictionary<string, string> Answers { get; } = [];

        public HashSet<string> Refused { get; } = [];

        public List<(string Url, string Body)> Asked { get; } = [];

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false) { BaseAddress = new Uri($"http://{name}.local/") };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.ToString();
            Asked.Add((url, request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken)));
            if (Refused.Any(url.Contains))
            {
                return new HttpResponseMessage(HttpStatusCode.Forbidden);
            }
            return Answers.FirstOrDefault(a => url.Contains(a.Key)).Value is { } answer
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(answer, Encoding.UTF8, url.Contains("staticmap") ? "image/png" : "application/json") }
                : throw new HttpRequestException("no network in tests");
        }
    }
}
