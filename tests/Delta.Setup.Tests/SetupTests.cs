using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Delta.Setup;
using Xunit;

namespace Delta.Setup.Tests;

public sealed class SetupTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "delta-setup-tests-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void SetupOptionsParsesCliFlagsAndRoundTripsElevatedServerArgs()
    {
        var opts = SetupOptions.Parse([
            "--repo", "myorg/my-delta",
            "--token", "ghp_abc123",
            "--server", "--desktop",
            "--install-dir", @"D:\Delta\app",
            "--data-dir", @"D:\DeltaData",
            "--no-python",
        ]);
        Assert.Equal("myorg/my-delta", opts.Repo);
        Assert.Equal("ghp_abc123", opts.Token);
        Assert.True(opts.InstallServer);
        Assert.True(opts.InstallDesktop);
        Assert.False(opts.InstallWorkspace);
        Assert.False(opts.SetupPython);
        Assert.Equal(@"D:\Delta\app", opts.InstallDir);
        Assert.Equal(@"D:\DeltaData", opts.DataDir);

        // Elevated child args run ONLY the Server step (never re-installing per-user Desktop under Admin profile).
        var elevated = SetupOptions.Parse(opts.ToElevatedServerArgs().ToArray());
        Assert.True(elevated.ElevatedRun);
        Assert.True(elevated.InstallServer);
        Assert.False(elevated.InstallDesktop);
        Assert.Equal("myorg/my-delta", elevated.Repo);
        Assert.Equal("ghp_abc123", elevated.Token);
        Assert.Equal(@"D:\Delta\app", elevated.InstallDir);
        Assert.Equal(@"D:\DeltaData", elevated.DataDir);
        Assert.False(elevated.SetupPython);

        Assert.True(SetupOptions.IsValidRepo("uncled1023/DeltaAgent"));
        Assert.False(SetupOptions.IsValidRepo("https://github.com/uncled1023/DeltaAgent"));
    }

    [Fact]
    public async Task GitHubReleaseClientFetchesVerifiesSha256AndRejectsTamperedFiles()
    {
        var desktopBytes = Encoding.UTF8.GetBytes("signed-desktop-exe-bytes");
        var sha = Convert.ToHexStringLower(SHA256.HashData(desktopBytes));
        var checksumsJson = JsonSerializer.Serialize(new
        {
            version = "1.4.0",
            assets = new Dictionary<string, object>
            {
                [GitHubReleaseClient.DesktopAsset] = new { sha256 = sha, size = desktopBytes.Length },
            },
        });
        var releaseJson = """
            {
              "tag_name": "v1.4.0",
              "published_at": "2026-12-21T15:00:00Z",
              "assets": [
                { "name": "checksums.json", "browser_download_url": "https://dl.example/checksums.json", "size": 120 },
                { "name": "Delta.exe", "browser_download_url": "https://dl.example/Delta.exe", "url": "https://api.github.com/assets/1", "size": 24 }
              ]
            }
            """;

        var tamper = false;
        string? sawAuth = null;
        string? sawAssetUrl = null;
        var handler = new StubHandler(req =>
        {
            sawAuth = req.Headers.Authorization?.ToString();
            var u = req.RequestUri!.ToString();
            if (u.EndsWith("/releases/latest", StringComparison.Ordinal))
                return OkJson(releaseJson);
            if (u.EndsWith("/checksums.json", StringComparison.Ordinal))
                return OkJson(checksumsJson);
            sawAssetUrl = u;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(tamper ? "corrupted-bytes"u8.ToArray() : desktopBytes),
            };
        });

        var client = new GitHubReleaseClient(handler);
        var rel = await client.FetchLatestAsync("myorg/private-delta", "ghp_tok", CancellationToken.None);
        Assert.Equal("1.4.0", rel.Version);
        Assert.Equal("Bearer ghp_tok", sawAuth);
        // Private token selects API asset URL for authenticated downloads.
        Assert.Equal("https://api.github.com/assets/1", rel.Assets[GitHubReleaseClient.DesktopAsset].DownloadUrl);

        Directory.CreateDirectory(_dir);
        var checksums = await client.FetchChecksumsAsync(rel, "ghp_tok", _dir, CancellationToken.None);
        Assert.NotNull(checksums);

        // Clean download passes verification.
        var downloaded = await client.DownloadVerifiedAsync(rel, GitHubReleaseClient.DesktopAsset, checksums, "ghp_tok", _dir, null, CancellationToken.None);
        Assert.True(File.Exists(downloaded));
        Assert.Equal("https://api.github.com/assets/1", sawAssetUrl);

        // Tampered download throws immediately.
        tamper = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.DownloadVerifiedAsync(rel, GitHubReleaseClient.DesktopAsset, checksums, "ghp_tok", _dir, null, CancellationToken.None));
    }

    [Fact]
    public async Task LocalFolderOfflineReleaseVerifiesAndCopiesCleanly()
    {
        var local = Path.Combine(_dir, "local-rel");
        Directory.CreateDirectory(local);
        var payload = "offline-workspace-exe"u8.ToArray();
        File.WriteAllBytes(Path.Combine(local, GitHubReleaseClient.WorkspaceAsset), payload);
        var sha = Convert.ToHexStringLower(SHA256.HashData(payload));
        File.WriteAllText(Path.Combine(local, GitHubReleaseClient.ChecksumsAsset), JsonSerializer.Serialize(new
        {
            version = "2.0.1",
            assets = new Dictionary<string, object>
            {
                [GitHubReleaseClient.WorkspaceAsset] = new { sha256 = sha, size = payload.Length },
            },
        }));

        var rel = GitHubReleaseClient.FromLocalFolder(local);
        Assert.Equal("2.0.1", rel.Version);

        var staging = Path.Combine(_dir, "stage");
        Directory.CreateDirectory(staging);
        var client = new GitHubReleaseClient();
        var checksums = await client.FetchChecksumsAsync(rel, null, staging, CancellationToken.None);
        var copied = await client.DownloadVerifiedAsync(rel, GitHubReleaseClient.WorkspaceAsset, checksums, null, staging, null, CancellationToken.None);
        Assert.Equal(payload, File.ReadAllBytes(copied));
    }

    [Fact]
    public void EachProgramGoesWhereYouChoose()
    {
        var opts = SetupOptions.Parse(["--desktop", "--desktop-dir", @"C:\Program Files\Delta", "--workspace", "--workspace-dir", @"D:\Tools\Delta Workspace"]);
        Assert.Equal(@"C:\Program Files\Delta", opts.DesktopDir);
        Assert.Equal(@"D:\Tools\Delta Workspace", opts.WorkspaceDir);
        // Not said: where each is installed, else its default (Setup decides when it installs).
        Assert.Null(SetupOptions.Parse(["--desktop"]).DesktopDir);
        // Removing one part leaves the others.
        var remove = SetupOptions.Parse(["--uninstall-server"]);
        Assert.True(remove is { Uninstall: true, UninstallServerOnly: true, UninstallDesktopOnly: false, UninstallWorkspaceOnly: false });
    }

    [Fact]
    public void TheServerIsUpdatedWhereItIsAndNeverStartedOnOtherData()
    {
        var here = (true, @"V:\Delta\app", @"V:\DeltaData");
        // No folders given: where it is, not the defaults.
        var kept = ServiceInstaller.KeepFolders(here, SetupOptions.Parse(["--server"]));
        Assert.Equal((@"V:\Delta\app", @"V:\DeltaData"), (kept.InstallDir, kept.DataDir));
        Assert.Equal(@"V:\DeltaData", ServiceInstaller.KeepFolders(here, SetupOptions.Parse(["--server", "--install-dir", @"v:\delta\app\", "--data-dir", @"V:\DeltaData"])).DataDir);

        // Others: refused, with what does move it.
        var moved = Assert.Throws<InvalidOperationException>(() => ServiceInstaller.KeepFolders(here, SetupOptions.Parse(["--server", "--data-dir", @"D:\Elsewhere"])));
        Assert.Contains("move-delta.ps1", moved.Message);

        // Not installed yet: what you chose.
        Assert.Equal(@"D:\Elsewhere", ServiceInstaller.KeepFolders((false, "", ""), SetupOptions.Parse(["--server", "--data-dir", @"D:\Elsewhere"])).DataDir);
    }

    [Fact]
    public void WhatSetupDoesAsAdministratorIsOneCopyOrOneRemoval()
    {
        var from = Path.Combine(_dir, "stage");
        Directory.CreateDirectory(Path.Combine(from, "specialists"));
        File.WriteAllText(Path.Combine(from, "DeltaWorkspace.exe"), "new");
        File.WriteAllText(Path.Combine(from, "specialists", "finance.md"), "desk");
        var to = Path.Combine(_dir, "Program Files", "Delta Workspace");
        Directory.CreateDirectory(to);
        File.WriteAllText(Path.Combine(to, "DeltaWorkspace.exe"), "old");

        Assert.Equal(0, Elevated.Handle(["--elevated-copy", from, to]));
        Assert.Equal("new", File.ReadAllText(Path.Combine(to, "DeltaWorkspace.exe")));
        Assert.Equal("desk", File.ReadAllText(Path.Combine(to, "specialists", "finance.md")));

        // A single file, into a folder not made yet.
        var exe = Path.Combine(_dir, "Program Files", "Delta", "Delta.exe");
        Assert.Equal(0, Elevated.Handle(["--elevated-copy", Path.Combine(from, "DeltaWorkspace.exe"), exe]));
        Assert.Equal("new", File.ReadAllText(exe));

        // Removing takes only what Setup put there: the folder is one you chose, and may hold other things.
        var yours = Path.Combine(to, "yours.txt");
        File.WriteAllText(yours, "keep");
        string[] remove = ["--elevated-delete", to, Path.Combine(to, "DeltaWorkspace.exe"), Path.Combine(to, "specialists"), Path.Combine(to, "never-there")];
        Assert.Equal(0, Elevated.Handle(remove));
        Assert.Equal([yours], Directory.GetFileSystemEntries(to));

        // Empty after that, the folder goes too.
        File.Delete(yours);
        Assert.Equal(0, Elevated.Handle(remove));
        Assert.False(Directory.Exists(to));

        // Anything else isn't the administrator side: Setup goes on as usual.
        Assert.Null(Elevated.Handle(["--desktop"]));
    }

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
