using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Delta.Host;
using Delta.Sealing;
using Delta.Updates;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Delta.Agent.Tests;

public sealed class ReleaseUpdaterTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "delta-rel-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task ReleaseUpdaterChecksGitHubVerifiesSha256AndStagesDetachedApplyPlan()
    {
        var dataDir = Path.Combine(_dir, "data");
        var privateDir = Path.Combine(dataDir, "host-private");
        var appDir = Path.Combine(_dir, "apps", "app");
        Directory.CreateDirectory(privateDir);
        Directory.CreateDirectory(appDir);
        File.WriteAllText(Path.Combine(appDir, "appsettings.json"), """{"Delta":{"DataDirectory":"D:\\DeltaData"}}""");
        File.WriteAllText(Path.Combine(appDir, "Delta.Agent.exe"), "stub-current-exe");

        // Build a real zip payload + desktop exe payload + matching checksums.json.
        var zipBytes = MakeServerZip();
        var desktopBytes = Encoding.UTF8.GetBytes("stub-desktop-v1.1.0");
        var checksumsJson = JsonSerializer.Serialize(new
        {
            version = "1.1.0",
            publishedAt = "2026-12-21T12:00:00Z",
            assets = new Dictionary<string, object>
            {
                [ReleaseUpdater.ServerAsset] = new { sha256 = Sha256(zipBytes), size = zipBytes.Length },
                [ReleaseUpdater.DesktopAsset] = new { sha256 = Sha256(desktopBytes), size = desktopBytes.Length },
            },
        });

        var releaseJson = """
            {
              "tag_name": "v1.1.0",
              "published_at": "2026-12-21T12:00:00Z",
              "body": "Phase 4 intelligence and one-click updater.",
              "assets": [
                { "name": "checksums.json", "browser_download_url": "https://dl.example/checksums.json" },
                { "name": "Delta-server-win-x64.zip", "browser_download_url": "https://dl.example/Delta-server-win-x64.zip" },
                { "name": "Delta.exe", "browser_download_url": "https://dl.example/Delta.exe" }
              ]
            }
            """;

        var tamperZip = false;
        var handler = new StubHandler(req =>
        {
            var url = req.RequestUri!.ToString();
            if (url.EndsWith("/releases/latest", StringComparison.Ordinal))
                return OkJson(releaseJson);
            if (url.EndsWith("/checksums.json", StringComparison.Ordinal))
                return OkJson(checksumsJson);
            if (url.EndsWith("/Delta-server-win-x64.zip", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(tamperZip ? "tampered"u8.ToArray() : zipBytes) };
            if (url.EndsWith("/Delta.exe", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(desktopBytes) };
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        string? launchedExe = null;
        string? launchedPlan = null;
        var updater = new ReleaseUpdater(privateDir, dataDir, appDir, "http://127.0.0.1:5180/api/health", "1.0.0",
            NullLogger.Instance, handler, (exe, plan) => { launchedExe = exe; launchedPlan = plan; });

        // 1) SaveConfig persists repo & optional token in host-private.
        var saved = updater.SaveConfig("uncled1023/DeltaAgent", "ghp_secret", clearToken: false);
        Assert.Equal("uncled1023/DeltaAgent", saved.Repo);
        Assert.Equal("ghp_secret", saved.Token);

        // 2) CheckAsync detects v1.1.0 > v1.0.0 with server + desktop assets.
        var status = await updater.CheckAsync(DateTimeOffset.UtcNow, CancellationToken.None);
        Assert.True(status.UpdateAvailable);
        Assert.Equal("1.1.0", status.LatestVersion);
        Assert.True(status.HasServer);
        Assert.True(status.HasDesktop);
        Assert.False(status.HasPhone);
        Assert.True(status.HasToken);

        // 3) Tampered download fails SHA-256 verification before launching applier.
        tamperZip = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            updater.StageAndLaunchUpdateAsync("req-tamper", Path.Combine(dataDir, "host", "requests", "req-tamper.json"), CancellationToken.None));
        Assert.Null(launchedExe);

        // 4) Valid download verifies SHA-256, preserves appsettings.json, and hands off apply-plan.json to detached updater.
        tamperZip = false;
        Assert.True(await updater.StageAndLaunchUpdateAsync("req-12345678", Path.Combine(dataDir, "host", "requests", "req-12345678.json"), CancellationToken.None));
        Assert.NotNull(launchedExe);
        Assert.NotNull(launchedPlan);
        Assert.True(File.Exists(launchedExe));
        Assert.True(File.Exists(launchedPlan));
        var stagedAppSettings = Path.Combine(privateDir, "staging", "1.1.0", "app", "appsettings.json");
        Assert.Contains("D:\\\\DeltaData", File.ReadAllText(stagedAppSettings));
        Assert.True(File.Exists(Path.Combine(privateDir, "staging", "1.1.0", "app", "Delta.Agent.exe")));
        Assert.True(File.Exists(Path.Combine(privateDir, "staging", "1.1.0", "Delta.exe")));
    }

    [Fact]
    public void HostRequestParsesNewReleaseOpsAndRejectsInvalidRepo()
    {
        var cfg = HostRequest.Parse("""{"id":"req12345678","op":"configure-releases","repo":"uncled1023/DeltaAgent","token":"ghp_abc"}""");
        Assert.NotNull(cfg);
        Assert.Equal("configure-releases", cfg!.Op);
        Assert.Equal("uncled1023/DeltaAgent", cfg.Repo);
        Assert.Equal("ghp_abc", cfg.Token);

        Assert.Null(HostRequest.Parse("""{"id":"req12345678","op":"configure-releases","repo":"https://evil.example/foo"}"""));
        Assert.NotNull(HostRequest.Parse("""{"id":"req12345678","op":"check-updates"}"""));
        Assert.NotNull(HostRequest.Parse("""{"id":"req12345678","op":"update-server"}"""));
    }

    [Fact]
    public void UpdateStoreAvailableAndLatestVersionReportPublishedComponents()
    {
        var dataDir = Path.Combine(_dir, "updates-data");
        var store = new UpdateStore(dataDir);
        Assert.True(store.Init());
        Assert.Null(store.LatestVersion("desktop"));
        Assert.Empty(store.Available());

        var exe = Path.Combine(_dir, "Delta.exe");
        File.WriteAllText(exe, "desktop-binary");
        store.Publish("desktop", exe, "1.1.0", DateTimeOffset.UtcNow);

        Assert.Equal("1.1.0", store.LatestVersion("desktop"));
        var avail = Assert.Single(store.Available());
        Assert.Equal("desktop", avail.Component);
        Assert.Equal("1.1.0", avail.Version);
    }

    private static byte[] MakeServerZip()
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var exe = zip.CreateEntry("Delta.Agent.exe");
            using (var w = new StreamWriter(exe.Open())) w.Write("new-server-binary");
            var cfg = zip.CreateEntry("appsettings.json");
            using (var w = new StreamWriter(cfg.Open())) w.Write("""{"Delta":{"DataDirectory":"C:\\Default"}}""");
        }
        return ms.ToArray();
    }

    private static string Sha256(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));

    private static HttpResponseMessage OkJson(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    public void Dispose()
    {
        try { if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(respond(request));
    }
}
