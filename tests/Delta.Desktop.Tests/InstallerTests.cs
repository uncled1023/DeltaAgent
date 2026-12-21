using System.Net;
using System.Text;
using Delta.Desktop;
using Xunit;

namespace Delta.Desktop.Tests;

public sealed class InstallerTests
{
    [Fact]
    public void ShouldOfferInstallMatchesDownloadsAndSkipsInstalledOrDevBuilds()
    {
        var installExe = @"C:\Users\alice\AppData\Local\Delta\Delta.exe";

        // Launched from Downloads: offer 1-click install!
        Assert.True(Installer.ShouldOfferInstall(@"C:\Users\alice\Downloads\Delta.exe", installExe, []));

        // Already installed: don't prompt.
        Assert.False(Installer.ShouldOfferInstall(installExe, installExe, []));

        // Dev build / portable / updater / autostart flags / DELTA_DESKTOP_HOME: don't prompt.
        Assert.False(Installer.ShouldOfferInstall(@"C:\repo\src\Interfaces\Desktop\Delta.Desktop\bin\Debug\net10.0-windows\Delta.exe", installExe, []));
        Assert.False(Installer.ShouldOfferInstall(@"C:\Users\alice\Downloads\Delta.exe", installExe, ["--portable"]));
        Assert.False(Installer.ShouldOfferInstall(@"C:\Users\alice\Downloads\Delta.exe", installExe, ["--start"]));
        Assert.False(Installer.ShouldOfferInstall(@"C:\Users\alice\Downloads\Delta.exe", installExe, ["--apply-update", installExe]));
        Assert.False(Installer.ShouldOfferInstall(@"C:\Users\alice\Downloads\Delta.exe", installExe, [], devHome: @"C:\temp\delta"));
    }

    [Fact]
    public async Task DeltaLinkReadsDesktopVersionForInstantUpdateNudge()
    {
        var dir = Path.Combine(Path.GetTempPath(), "delta-nudge-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var settings = new SettingsStore(dir);
            settings.Change(s => s with
            {
                Address = "http://localhost:5180",
                ProtectedToken = SettingsStore.Protect("tok-123"),
            });
            var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"device":{"id":1,"name":"PC","kind":"pc"},"desktopVersion":"1.2.3"}""", Encoding.UTF8, "application/json"),
            });
            using var link = new DeltaLink(settings, handler);

            await link.CheckAsync(CancellationToken.None);
            Assert.Equal(LinkState.Online, link.State);
            Assert.Equal("1.2.3", link.LatestDesktopVersion);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(respond(request));
    }
}
