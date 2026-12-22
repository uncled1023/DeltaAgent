using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Delta.Agent;
using Delta.Updates;
using Delta.Workspaces;
using Delta.Workspaces.Spoke;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Delta.Agent.Tests;

/// <summary>Updates from Delta (docs/updates.md): signed with the install's own key, checked on the device, only ever newer.</summary>
public sealed class UpdateTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "delta-updates-" + Guid.NewGuid().ToString("N"));
    private readonly DeltaOptions _delta;
    private readonly UpdateStore _store;

    public UpdateTests()
    {
        Directory.CreateDirectory(_dir);
        _delta = new DeltaOptions { DataDirectory = Path.Combine(_dir, "delta"), Engine = false, You = new You { TimeZone = "America/Denver" } };
        _store = new UpdateStore(_delta.DataDirectory);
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
        }
    }

    private string Build(string name, string content)
    {
        var path = Path.Combine(_dir, "builds", Guid.NewGuid().ToString("N"), name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    // ---- the key and what it signs ---------------------------------------------------------------------------------------

    [Fact]
    public void EachInstallMakesItsOwnKeyOnceAndNoOtherKeyPassesItsBuilds()
    {
        Assert.Null(_store.PublicKey);
        Assert.True(_store.Init());
        var key = _store.PublicKey!;
        Assert.False(_store.Init());  // made once: running the install again keeps it
        Assert.Equal(key, _store.PublicKey);
        var other = new UpdateStore(Path.Combine(_dir, "another"));
        other.Init();
        Assert.NotEqual(key, other.PublicKey);  // each install's own

        _store.Publish("desktop", Build("Delta.exe", "v2"), "1.0.2", DateTimeOffset.Now);
        var (text, signature, _) = _store.Latest("desktop")!.Value;
        var manifest = UpdateManifest.Verify(text, signature, key, "desktop", out var why);
        Assert.NotNull(manifest);
        Assert.Null(why);
        Assert.Equal("1.0.2", manifest.Version);

        // Another install's key, a changed manifest, another component: refused.
        Assert.Null(UpdateManifest.Verify(text, signature, other.PublicKey!, "desktop", out why));
        Assert.NotNull(why);
        Assert.Null(UpdateManifest.Verify(text.Replace("1.0.2", "9.0.0"), signature, key, "desktop", out _));
        Assert.Null(UpdateManifest.Verify(text, signature, key, "phone", out _));
        Assert.Null(UpdateManifest.Verify(text, "not a signature", key, "desktop", out _));
    }

    [Fact]
    public void OnlyANewerVersionIsPublishedAndTheLastThreeAreKept()
    {
        _store.Init();
        _store.Publish("workspace", Build("DeltaWorkspace.exe", "a"), "1.0.4", DateTimeOffset.Now);
        Assert.Throws<InvalidOperationException>(() => _store.Publish("workspace", Build("DeltaWorkspace.exe", "b"), "1.0.4", DateTimeOffset.Now));
        Assert.Throws<InvalidOperationException>(() => _store.Publish("workspace", Build("DeltaWorkspace.exe", "b"), "1.0.3", DateTimeOffset.Now));
        Assert.Throws<ArgumentException>(() => _store.Publish("toaster", Build("x.exe", "b"), "2.0.0", DateTimeOffset.Now));
        foreach (var v in new[] { "1.0.5", "1.0.10", "1.1.0" })
        {
            _store.Publish("workspace", Build("DeltaWorkspace.exe", v), v, DateTimeOffset.Now);
        }
        Assert.Equal("1.1.0", UpdateManifest.Parse(_store.Latest("workspace")!.Value.Manifest)!.Version);
        Assert.Equal(["1.0.10", "1.0.5", "1.1.0"], Directory.GetDirectories(Path.Combine(_store.Folder, "workspace")).Select(Path.GetFileName).Order());
    }

    [Fact]
    public void WithoutTheInstallsKeyNothingIsPublished() =>
        Assert.Throws<InvalidOperationException>(() => _store.Publish("phone", Build("Delta.apk", "x"), "0.1.2", DateTimeOffset.Now));

    [Theory]
    [InlineData("1.0.2", "1.0.1", true)]
    [InlineData("1.0.10", "1.0.9", true)]
    [InlineData("1.0.1", "1.0.1", false)]
    [InlineData("1.0.1", "1.0.1.0", false)]
    [InlineData("1.0.0", "1.0.1", false)]
    public void NewerIsByVersionNumberNotText(string offered, string running, bool newer) =>
        Assert.Equal(newer, new UpdateManifest("desktop", offered, "", 0, "", DateTimeOffset.Now).NewerThan(running));

    // ---- getting them ----------------------------------------------------------------------------------------------------

    [Fact]
    public async Task APairedDeviceGetsTheSignedBuildAndTheWebsitesSignInDoesnt()
    {
        _store.Init();
        var file = Build("Delta.exe", "the new desktop app");
        _store.Publish("desktop", file, "1.0.2", DateTimeOffset.Now);
        await using var server = await SpokeServer.StartAsync(_delta);
        var devices = server.Get<Devices>();
        var computer = devices.Pair(devices.NewCode("test").Code, "Delta on HOME", "desktop").Token!;
        var browser = devices.Pair(devices.NewCode("test").Code, "Firefox", Devices.SessionKind).Token!;

        using var http = new HttpClient { BaseAddress = new Uri(server.Url) };
        var key = (string?)(await GetAsync(http, computer, "/api/updates/key"))!["key"];
        Assert.Equal(_store.PublicKey, key);
        var latest = (await GetAsync(http, computer, "/api/updates/desktop"))!;
        var manifest = UpdateManifest.Verify((string)latest["manifest"]!, (string)latest["signature"]!, key!, "desktop", out _)!;
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/updates/desktop/file") { Headers = { Authorization = new("Bearer", computer) } };
        using var got = await http.SendAsync(request);
        var downloaded = Path.Combine(_dir, "downloaded.exe");
        await File.WriteAllBytesAsync(downloaded, await got.Content.ReadAsByteArrayAsync());
        Assert.True(manifest.Matches(downloaded));

        using var refused = new HttpRequestMessage(HttpMethod.Get, "/api/updates/desktop") { Headers = { Authorization = new("Bearer", browser) } };
        Assert.Contains((await http.SendAsync(refused)).StatusCode, new[] { HttpStatusCode.Forbidden, HttpStatusCode.Unauthorized });
        using var nothing = new HttpRequestMessage(HttpMethod.Get, "/api/updates/phone") { Headers = { Authorization = new("Bearer", computer) } };
        Assert.Equal(HttpStatusCode.NotFound, (await http.SendAsync(nothing)).StatusCode);
    }

    [Fact]
    public async Task AWorkspaceDownloadsAndChecksANewerBuildAndKeepsTheKeyItFirstSaw()
    {
        _store.Init();
        _store.Publish("workspace", Build("DeltaWorkspace.exe", "version 1.0.5"), "1.0.5", DateTimeOffset.Now);
        await using var server = await SpokeServer.StartAsync(_delta);
        var instance = new WorkspaceInstance("work", Path.Combine(_dir, "work"), machineScope: false);
        var secrets = new WorkspaceSecrets(instance);
        server.PairWith(instance, secrets);
        var installer = new Installer(Path.Combine(_dir, "staging")) { Running = "1.0.4" };
        var updates = new WorkspaceUpdates(instance, secrets, installer, NullLogger.Instance);

        Assert.True(await updates.CheckAsync(CancellationToken.None));
        Assert.Null(updates.Problem);
        var (manifest, file) = updates.Ready!.Value;
        Assert.Equal("1.0.5", manifest.Version);
        Assert.Equal("version 1.0.5", File.ReadAllText(file));
        Assert.Equal(_store.PublicKey, secrets.Get(WorkspaceUpdates.KeySecret));
        Assert.Equal("ask", updates.Mode);  // waits for a yes unless told otherwise
        Assert.Equal("1.0.5", (string?)updates.Describe()["ready"]);

        Assert.True(updates.Apply());
        Assert.Equal(("1.0.5", file), installer.Applied);

        // Running it already, or it was put back once: nothing to do.
        var current = new WorkspaceUpdates(instance, secrets, new Installer(Path.Combine(_dir, "staging2")) { Running = "1.0.5" }, NullLogger.Instance);
        await current.CheckAsync(CancellationToken.None);
        Assert.Null(current.Ready);
        var failed = new WorkspaceUpdates(instance, secrets, new Installer(Path.Combine(_dir, "staging3")) { Running = "1.0.4", FailedVersions = { "1.0.5" } },
            NullLogger.Instance);
        await failed.CheckAsync(CancellationToken.None);
        Assert.Null(failed.Ready);
    }

    [Fact]
    public async Task ABuildSignedWithAnotherKeyOrSwappedAfterSigningIsRefused()
    {
        _store.Init();
        var published = _store.Publish("workspace", Build("DeltaWorkspace.exe", "the real one"), "1.0.5", DateTimeOffset.Now);
        await using var server = await SpokeServer.StartAsync(_delta);
        var instance = new WorkspaceInstance("work", Path.Combine(_dir, "work"), machineScope: false);
        var secrets = new WorkspaceSecrets(instance);
        server.PairWith(instance, secrets);

        // Remembered another Delta's key (this one's was replaced since it paired): refused.
        var other = new UpdateStore(Path.Combine(_dir, "another"));
        other.Init();
        secrets.Set(WorkspaceUpdates.KeySecret, other.PublicKey!);
        var updates = new WorkspaceUpdates(instance, secrets, new Installer(Path.Combine(_dir, "staging")) { Running = "1.0.4" }, NullLogger.Instance);
        await updates.CheckAsync(CancellationToken.None);
        Assert.Null(updates.Ready);
        Assert.Contains("refused", updates.Problem);

        // The right key, but the file on Delta was swapped after it was signed: refused, and not kept.
        secrets.Set(WorkspaceUpdates.KeySecret, _store.PublicKey!);
        File.WriteAllText(_store.Latest("workspace")!.Value.File, "something else");
        await updates.CheckAsync(CancellationToken.None);
        Assert.Null(updates.Ready);
        Assert.Contains("isn't the one", updates.Problem);
        Assert.Empty(Directory.GetFiles(Path.Combine(_dir, "staging"), "*.exe"));
        Assert.Equal("1.0.5", published.Version);
    }

    [Fact]
    public async Task AWorkspaceSetupSaysWhatsReadyAndADeviceCanPutItIn()
    {
        _store.Init();
        _store.Publish("workspace", Build("DeltaWorkspace.exe", "1.0.5"), "1.0.5", DateTimeOffset.Now);
        await using var server = await SpokeServer.StartAsync(_delta);
        var instance = new WorkspaceInstance("work", Path.Combine(_dir, "work"), machineScope: false);
        var secrets = new WorkspaceSecrets(instance);
        server.PairWith(instance, secrets);
        var installer = new Installer(Path.Combine(_dir, "staging")) { Running = "1.0.4" };
        var setup = new WorkspaceSetup(instance, secrets, () => "running")
        {
            Updates = new WorkspaceUpdates(instance, secrets, installer, NullLogger.Instance),
        };

        var checkedNow = await setup.RunAsync(new JsonObject { ["op"] = "update-check" }, CancellationToken.None);
        Assert.Equal("1.0.5", (string?)checkedNow.Reply["update"]?["ready"]);
        var mode = await setup.RunAsync(new JsonObject { ["op"] = "update-mode", ["mode"] = "auto" }, CancellationToken.None);
        Assert.Equal("auto", (string?)mode.Reply["update"]?["mode"]);
        var applied = await setup.RunAsync(new JsonObject { ["op"] = "update-apply" }, CancellationToken.None);
        Assert.Equal("1.0.5", (string?)applied.Reply["updating"]);
        for (var i = 0; i < 100 && installer.Applied is null; i++)
        {
            await Task.Delay(100);
        }
        Assert.Equal("1.0.5", installer.Applied?.Version);

        // On Delta's server, a workspace is updated with Delta: no update ops.
        var hosted = new WorkspaceSetup(instance, secrets, () => "running");
        Assert.Null(hosted.Describe()["update"]);
        Assert.NotNull((string?)(await hosted.RunAsync(new JsonObject { ["op"] = "update-apply" }, CancellationToken.None)).Reply["error"]);
    }

    private static async Task<JsonNode?> GetAsync(HttpClient http, string token, string path)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path) { Headers = { Authorization = new AuthenticationHeaderValue("Bearer", token) } };
        using var response = await http.SendAsync(request);
        response.EnsureSuccessStatusCode();
        return JsonNode.Parse(await response.Content.ReadAsStringAsync());
    }

    private sealed class Installer(string staging) : IWorkspaceInstaller
    {
        public string Running { get; init; } = "1.0.0";
        public string Staging => staging;
        public bool NeedsAdmin { get; init; }
        public HashSet<string> FailedVersions { get; } = [];
        public (string Version, string File)? Applied { get; private set; }
        public void Apply(string file, string version) => Applied = (version, file);
        public void Confirm(string version)
        {
        }

        public bool Failed(string version) => FailedVersions.Contains(version);
    }
}
