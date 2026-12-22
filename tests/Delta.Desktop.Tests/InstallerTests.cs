using System.Net;
using System.Text;
using Delta.Desktop;
using Xunit;

namespace Delta.Desktop.Tests;

public sealed class InstallerTests
{
    [Fact]
    public void StartingDeltaGoesByWhetherSetupInstalledItNotWhereItIs()
    {
        var programFiles = @"C:\Program Files\Delta\Delta.exe";

        // Not installed: it says so and offers Delta Setup, wherever this copy is (Program Files included).
        Assert.Equal(Installer.Start.NotInstalled, Installer.Decide(programFiles, null, []));
        Assert.Equal(Installer.Start.NotInstalled, Installer.Decide(@"C:\Users\alice\Downloads\Delta.exe", null, []));

        // Installed: that copy just runs, wherever it was installed.
        Assert.Equal(Installer.Start.Run, Installer.Decide(programFiles, programFiles, []));
        Assert.Equal(Installer.Start.Run, Installer.Decide(@"C:\PROGRAM FILES\Delta\Delta.exe", programFiles, []));

        // Installed elsewhere: it offers the installed one (Setup updates or moves it).
        Assert.Equal(Installer.Start.InstalledElsewhere, Installer.Decide(@"C:\Users\alice\Downloads\Delta.exe", programFiles, []));

        // Dev build / portable / updater / autostart flags / DELTA_DESKTOP_HOME: just run.
        Assert.Equal(Installer.Start.Run, Installer.Decide(@"C:\repo\src\Interfaces\Desktop\Delta.Desktop\bin\Debug\net10.0-windows\Delta.exe", null, []));
        foreach (var args in new string[][] { ["--portable"], ["--start"], ["--apply-update", programFiles], ["--put-file", "a", "b"], ["--updated", "1.0.5"] })
        {
            Assert.Equal(Installer.Start.Run, Installer.Decide(@"C:\Users\alice\Downloads\Delta.exe", null, args));
        }
        Assert.Equal(Installer.Start.Run, Installer.Decide(@"C:\Users\alice\Downloads\Delta.exe", null, [], devHome: @"C:\temp\delta"));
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
