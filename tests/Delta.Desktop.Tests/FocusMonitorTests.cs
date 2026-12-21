using System.Net;
using System.Text;
using Delta.Desktop;
using Xunit;

namespace Delta.Desktop.Tests;

public sealed class FocusMonitorTests
{
    [Fact]
    public void ClassifiesCoarseDesktopFocusStatesWithoutWindowTitles()
    {
        Assert.Equal("presenting", FocusMonitor.Classify(micOrCamInUse: true, presentingOrFullscreen: true, TimeSpan.Zero));
        Assert.Equal("inMeeting", FocusMonitor.Classify(micOrCamInUse: true, presentingOrFullscreen: false, TimeSpan.Zero));
        Assert.Equal("away", FocusMonitor.Classify(micOrCamInUse: false, presentingOrFullscreen: false, TimeSpan.FromMinutes(6)));
        Assert.Equal("available", FocusMonitor.Classify(micOrCamInUse: false, presentingOrFullscreen: false, TimeSpan.FromSeconds(20)));
    }

    [Fact]
    public async Task PostsCoarseStateToDeltaPresenceEndpoint()
    {
        var dir = Path.Combine(Path.GetTempPath(), "delta-focus-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var settings = new SettingsStore(dir);
            settings.Change(s => s with { Address = "http://localhost:5180" });
            string? postedUrl = null;
            string? postedBody = null;
            string? auth = null;
            var handler = new CaptureHandler(async req =>
            {
                postedUrl = req.RequestUri!.ToString();
                auth = req.Headers.Authorization?.ToString();
                postedBody = await req.Content!.ReadAsStringAsync();
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"ok":true}""", Encoding.UTF8, "application/json") };
            });
            using var link = new DeltaLink(settings, handler);
            using var monitor = new FocusMonitor(settings, link);

            Assert.True(await monitor.PostStateAsync("tok-123", "inMeeting", CancellationToken.None));
            Assert.Equal("http://localhost:5180/api/presence/desktop", postedUrl);
            Assert.Equal("Bearer tok-123", auth);
            Assert.Contains("\"state\":\"inMeeting\"", postedBody);
            Assert.Equal("inMeeting", monitor.LastSent);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    private sealed class CaptureHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handle) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => handle(request);
    }
}
