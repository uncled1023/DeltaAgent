using System.Net;
using System.Text;
using Delta.Phone.Assistant;
using Xunit;

namespace Delta.Phone.Tests;

public sealed class HealthConnectSyncTests
{
    [Fact]
    public async Task UploadsHealthConnectPayloadToIngestEndpointWithBearerToken()
    {
        string? url = null;
        string? auth = null;
        string? body = null;
        using var http = new HttpClient(new StubHandler(async req =>
        {
            url = req.RequestUri!.ToString();
            auth = req.Headers.Authorization?.ToString();
            body = await req.Content!.ReadAsStringAsync();
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"ok":true,"ingested":2}""", Encoding.UTF8, "application/json") };
        }));

        var payload = HealthConnectSync.BuildPayload(
            days: [new HealthConnectDay("2026-12-20", SleepMinutes: 430, Steps: 9400)],
            samples: [new HealthConnectSample("weightKg", 76.2, "kg", "2026-12-20T07:30:00Z")]);

        Assert.True(await HealthConnectSync.UploadAsync(http, "https://delta.local", "dev-tok", payload, CancellationToken.None));
        Assert.Equal("https://delta.local/api/health/ingest", url);
        Assert.Equal("Bearer dev-tok", auth);
        Assert.Contains("\"source\":\"healthConnect\"", body);
        Assert.Contains("\"sleepMinutes\":430", body);
        Assert.Contains("\"weightKg\"", body);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handle) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => handle(request);
    }
}
