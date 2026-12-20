using System.Net;
using System.Text;
using Xunit;
using Delta.Agent;
using Delta.Agent.Data;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Delta.Agent.Tests;

/// <summary>Addresses and routes are each looked up once (<see cref="Geo"/>): whatever the answer, it's kept.</summary>
public sealed class GeoTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "delta-geo-" + Guid.NewGuid().ToString("N"));
    private readonly DeltaOptions _options;
    private readonly Maps _maps = new();
    private readonly Geo _geo;

    public GeoTests()
    {
        Directory.CreateDirectory(_dir);
        _options = new DeltaOptions { DataDirectory = _dir };
        var ha = new HomeAssistant(new HttpClient(new Maps()) { BaseAddress = new Uri("http://ha.local:8123/") }, _options, new Secrets(_options));
        var home = new Home(_options, ha, new ServiceCollection().BuildServiceProvider(), NullLogger<Home>.Instance);
        _geo = new Geo(_options, _maps, home, NullLogger<Geo>.Instance);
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

    [Fact]
    public async Task APlaceIsLookedUpOnceFoundOrNot()
    {
        _maps.Answer = """[{"lat": "39.5", "lon": "-105.25"}]""";
        Assert.Equal(new GeoPoint(39.5, -105.25), await _geo.FindAsync("410 Maple Dr, Ridgeview, CO", default));
        _maps.Answer = "[]";
        Assert.Null(await _geo.FindAsync("Nowhere At All", default));
        var asked = _maps.Asked;

        Assert.Equal(new GeoPoint(39.5, -105.25), await _geo.FindAsync("410 maple dr, ridgeview, co", default));
        Assert.Null(await _geo.FindAsync("nowhere at all", default));
        Assert.Equal(asked, _maps.Asked);
    }

    [Fact]
    public async Task AFailedLookupIsTriedAgainLater()
    {
        _maps.Answer = null;
        Assert.Null(await _geo.FindAsync("Hillside Garden Club", default));
        _maps.Answer = """[{"lat": "39.6", "lon": "-105.2"}]""";
        Assert.Equal(new GeoPoint(39.6, -105.2), await _geo.FindAsync("Hillside Garden Club", default));
    }

    [Fact]
    public async Task ARouteIsKeptAMonth()
    {
        var (from, to) = (new GeoPoint(39.5, -105.25), new GeoPoint(39.6, -105.2));
        _maps.Answer = """{"routes": [{"duration": 830, "distance": 9310}]}""";
        Assert.Equal(new Route(14, 9.3), await _geo.RouteAsync(from, to, walk: false, default));
        _maps.Answer = """{"routes": [{"duration": 1500, "distance": 12000}]}""";
        Assert.Equal(new Route(14, 9.3), await _geo.RouteAsync(from, to, walk: false, default));

        using (var db = LocalDb.Open(_options))
        {
            db.CachedRoutes.Single().Fetched = DateTimeOffset.Now.AddDays(-31);
            db.SaveChanges();
        }
        Assert.Equal(new Route(25, 12), await _geo.RouteAsync(from, to, walk: false, default));
    }

    /// <summary>Nominatim and OSRM: <see cref="Answer"/> as the body, or a failure when null.</summary>
    private sealed class Maps : HttpMessageHandler, IHttpClientFactory
    {
        public string? Answer { get; set; }

        public int Asked { get; private set; }

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false) { BaseAddress = new Uri("http://maps.local/") };

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Asked++;
            return Answer is null
                ? throw new HttpRequestException("no network in tests")
                : Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Answer, Encoding.UTF8, "application/json") });
        }
    }
}
