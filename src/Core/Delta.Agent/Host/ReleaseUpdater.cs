using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Delta.Installing;
using Delta.Updates;
using Microsoft.Extensions.Logging;

namespace Delta.Host;

/// <summary>Stored in <c>host-private\release-config.json</c> (readable only by LocalSystem and Administrators).</summary>
public sealed record ReleaseConfig(string Repo = ReleaseUpdater.DefaultRepo, string? Token = null);

/// <summary>Parsed <c>checksums.json</c> published alongside every GitHub Release by <c>scripts/release.ps1</c>.</summary>
public sealed record ReleaseChecksums(string Version, string? PublishedAt, Dictionary<string, ReleaseAssetChecksum> Assets);

public sealed record ReleaseAssetChecksum(string Sha256, long Size);

/// <summary>
/// Checks GitHub Releases for Delta updates, verifies SHA-256 checksums, stages new builds, and runs the detached atomic
/// <c>host-apply</c> swap (Delta + DeltaHost + hosted workspaces + signed Desktop/Workspace/Phone client publishing) with
/// automatic rollback if the updated Delta service doesn't pass <c>/api/health</c>.
/// </summary>
public sealed partial class ReleaseUpdater
{
    public const string DefaultRepo = "uncled1023/DeltaAgent";
    public const string ServerAsset = "Delta-server-win-x64.zip";
    public const string DesktopAsset = "Delta.exe";
    public const string WorkspaceAsset = "DeltaWorkspace.exe";
    public const string PhoneAsset = "Delta.apk";
    public const string SetupAsset = "DeltaSetup.exe";
    public const string ChecksumsAsset = "checksums.json";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private static readonly TimeSpan CheckEvery = TimeSpan.FromHours(6);

    private readonly string _privateFolder;
    private readonly string _dataDirectory;
    private readonly string _appDirectory;
    private readonly string _healthUrl;
    private readonly string _runningVersion;
    private readonly ILogger _log;
    private readonly HttpMessageHandler? _handler;
    private readonly Action<string, string>? _launchApplier;

    private DateTimeOffset _lastChecked = DateTimeOffset.MinValue;
    private ReleaseStatus? _cached;

    public ReleaseUpdater(string privateFolder, string dataDirectory, string appDirectory, string healthUrl, string runningVersion,
        ILogger log, HttpMessageHandler? handler = null, Action<string, string>? launchApplier = null)
    {
        _privateFolder = privateFolder;
        _dataDirectory = dataDirectory;
        _appDirectory = Path.TrimEndingDirectorySeparator(appDirectory);
        _healthUrl = healthUrl;
        _runningVersion = NormalizeVersion(runningVersion);
        _log = log;
        _handler = handler;
        _launchApplier = launchApplier;
    }

    private string ConfigPath => Path.Combine(_privateFolder, "release-config.json");
    public ReleaseStatus? CurrentStatus => _cached;

    [GeneratedRegex(@"^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$")]
    private static partial Regex RepoPattern();

    public static bool IsValidRepo(string repo) => !string.IsNullOrWhiteSpace(repo) && RepoPattern().IsMatch(repo.Trim());

    public static string NormalizeVersion(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "0.0.0";
        }
        var trimmed = raw.Trim().TrimStart('v', 'V');
        var dash = trimmed.IndexOf('-');
        if (dash > 0)
        {
            trimmed = trimmed[..dash];
        }
        if (Version.TryParse(trimmed, out var v))
        {
            return $"{v.Major}.{Math.Max(0, v.Minor)}.{Math.Max(0, v.Build)}";
        }
        return trimmed;
    }

    public static bool IsNewer(string candidate, string running) =>
        Version.TryParse(NormalizeVersion(candidate), out var c)
        && Version.TryParse(NormalizeVersion(running), out var r)
        && c > r;

    public ReleaseConfig LoadConfig()
    {
        try
        {
            if (File.Exists(ConfigPath) && JsonSerializer.Deserialize<ReleaseConfig>(File.ReadAllText(ConfigPath), Json) is { } cfg)
            {
                return cfg with { Repo = string.IsNullOrWhiteSpace(cfg.Repo) ? DefaultRepo : cfg.Repo.Trim() };
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
        }
        return new ReleaseConfig(DefaultRepo, null);
    }

    public ReleaseConfig SaveConfig(string? repo, string? token, bool clearToken)
    {
        var current = LoadConfig();
        var nextRepo = string.IsNullOrWhiteSpace(repo) ? current.Repo : repo.Trim();
        if (!IsValidRepo(nextRepo))
        {
            throw new InvalidOperationException("GitHub repo must be in owner/repo format (e.g. uncled1023/DeltaAgent).");
        }
        var nextToken = clearToken ? null : !string.IsNullOrWhiteSpace(token) ? token.Trim() : current.Token;
        var next = new ReleaseConfig(nextRepo, nextToken);
        Directory.CreateDirectory(_privateFolder);
        var tmp = ConfigPath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(next, Json));
        File.Move(tmp, ConfigPath, overwrite: true);
        return next;
    }

    /// <summary>Checks GitHub Releases if due (every 6 hours) without throwing.</summary>
    public async Task<ReleaseStatus> MaybeCheckAsync(DateTimeOffset now, CancellationToken ct)
    {
        if (_cached is not null && now - _lastChecked < CheckEvery)
        {
            return _cached;
        }
        return await CheckAsync(now, ct);
    }

    /// <summary>Queries the configured GitHub repo's latest release and updates <see cref="CurrentStatus"/>.</summary>
    public async Task<ReleaseStatus> CheckAsync(DateTimeOffset now, CancellationToken ct)
    {
        var cfg = LoadConfig();
        _lastChecked = now;
        try
        {
            var release = await FetchLatestReleaseAsync(cfg, ct);
            if (release is null)
            {
                _cached = new ReleaseStatus(cfg.Repo, !string.IsNullOrEmpty(cfg.Token), null, false, null, null,
                    false, false, false, false, now.ToString("o"), "No GitHub releases published yet.");
                return _cached;
            }
            var version = NormalizeVersion(release.TagName);
            var available = IsNewer(version, _runningVersion);
            var notes = string.IsNullOrWhiteSpace(release.Body) ? null : release.Body.Trim().Length > 400 ? release.Body.Trim()[..400] + "…" : release.Body.Trim();
            _cached = new ReleaseStatus(
                cfg.Repo,
                !string.IsNullOrEmpty(cfg.Token),
                version,
                available,
                release.PublishedAt,
                notes,
                release.Assets.ContainsKey(ServerAsset),
                release.Assets.ContainsKey(DesktopAsset),
                release.Assets.ContainsKey(WorkspaceAsset),
                release.Assets.ContainsKey(PhoneAsset),
                now.ToString("o"),
                null);
            return _cached;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException or JsonException && !ct.IsCancellationRequested)
        {
            _log.LogWarning(ex, "Release check against {Repo} failed.", cfg.Repo);
            _cached = new ReleaseStatus(cfg.Repo, !string.IsNullOrEmpty(cfg.Token), _cached?.LatestVersion, _cached?.UpdateAvailable ?? false,
                _cached?.PublishedAt, _cached?.Notes, _cached?.HasServer ?? false, _cached?.HasDesktop ?? false,
                _cached?.HasWorkspace ?? false, _cached?.HasPhone ?? false, now.ToString("o"), ex.Message);
            return _cached;
        }
    }

    /// <summary>
    /// Downloads the latest GitHub Release, verifies SHA-256 against <c>checksums.json</c>, stages <c>app.new</c> (preserving
    /// <c>appsettings.json</c>), and launches the detached <c>host-apply</c> process so both Delta and DeltaHost can swap cleanly.
    /// Returns true if the detached applier was started (the applier itself writes the final <see cref="HostResult"/>).
    /// </summary>
    public async Task<bool> StageAndLaunchUpdateAsync(string requestId, string requestFile, CancellationToken ct)
    {
        if (Door.DoorPlan.Load(_dataDirectory) is not null)
        {
            // Until the applier stops, checks and puts back everyone's Delta together (docs/architecture/household.md, H1).
            throw new InvalidOperationException("Updating isn't possible yet while someone else has a Delta on this server.");
        }
        var cfg = LoadConfig();
        var release = await FetchLatestReleaseAsync(cfg, ct)
            ?? throw new InvalidOperationException($"No releases found on github.com/{cfg.Repo}.");
        var version = NormalizeVersion(release.TagName);
        if (!release.Assets.TryGetValue(ChecksumsAsset, out var checksumsUrl))
        {
            throw new InvalidOperationException($"Release v{version} is missing {ChecksumsAsset} (publish releases with scripts/release.ps1).");
        }
        if (!release.Assets.TryGetValue(ServerAsset, out var serverUrl))
        {
            throw new InvalidOperationException($"Release v{version} is missing {ServerAsset}.");
        }

        var staging = Path.Combine(_privateFolder, "staging", version);
        if (Directory.Exists(staging))
        {
            Directory.Delete(staging, recursive: true);
        }
        Directory.CreateDirectory(staging);

        // 1) Download and parse checksums.json.
        var checksumsPath = Path.Combine(staging, ChecksumsAsset);
        await DownloadAsync(cfg, checksumsUrl, checksumsPath, ct);
        var checksums = ParseChecksums(await File.ReadAllTextAsync(checksumsPath, ct));

        // 2) Download & verify server zip + any published client installers.
        var serverZip = Path.Combine(staging, ServerAsset);
        await DownloadAndVerifyAsync(cfg, serverUrl, serverZip, checksums, ServerAsset, ct);

        foreach (var clientAsset in new[] { DesktopAsset, WorkspaceAsset, PhoneAsset, SetupAsset })
        {
            if (release.Assets.TryGetValue(clientAsset, out var url))
            {
                await DownloadAndVerifyAsync(cfg, url, Path.Combine(staging, clientAsset), checksums, clientAsset, ct);
            }
        }

        // 3) Extract server build into staging\app and preserve the server's appsettings.json (Delta:DataDirectory).
        var stagedApp = Path.Combine(staging, "app");
        ZipFile.ExtractToDirectory(serverZip, stagedApp, overwriteFiles: true);
        var liveSettings = Path.Combine(_appDirectory, "appsettings.json");
        if (File.Exists(liveSettings))
        {
            File.Copy(liveSettings, Path.Combine(stagedApp, "appsettings.json"), overwrite: true);
        }

        // 4) Copy the current binary to host-private\updater so it runs outside <apps>\app (avoiding Windows exe locks).
        var updaterDir = Path.Combine(_privateFolder, "updater");
        if (Directory.Exists(updaterDir))
        {
            try { Directory.Delete(updaterDir, recursive: true); } catch (IOException) { }
        }
        CopyDirectory(_appDirectory, updaterDir);

        var plan = new ApplyPlan(
            RequestId: requestId,
            RequestFile: requestFile,
            Version: version,
            StagingDir: staging,
            AppDir: _appDirectory,
            DataDir: _dataDirectory,
            HealthUrl: _healthUrl);
        var planPath = Path.Combine(staging, "apply-plan.json");
        await File.WriteAllTextAsync(planPath, JsonSerializer.Serialize(plan, Json), ct);

        var updaterExe = Path.Combine(updaterDir, "Delta.Agent.exe");
        if (_launchApplier is not null)
        {
            _launchApplier(updaterExe, planPath);
            return true;
        }

        var psi = new ProcessStartInfo(updaterExe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = updaterDir,
        };
        psi.ArgumentList.Add("host-apply");
        psi.ArgumentList.Add(planPath);
        Process.Start(psi);
        return true;
    }

    public sealed record ApplyPlan(
        string RequestId,
        string RequestFile,
        string Version,
        string StagingDir,
        string AppDir,
        string DataDir,
        string HealthUrl);

    /// <summary>
    /// Detached applier (<c>Delta.Agent.exe host-apply &lt;plan.json&gt;</c>): stops DeltaHost &amp; Delta, swaps
    /// <c>&lt;apps&gt;\app</c> atomically, verifies <c>/api/health</c> (rolling back to <c>app.old</c> on failure),
    /// updates hosted workspaces, signs &amp; publishes Desktop/Workspace/Phone client updates, and restarts DeltaHost.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static async Task<int> RunApplyAsync(string planPath)
    {
        var plan = JsonSerializer.Deserialize<ApplyPlan>(await File.ReadAllTextAsync(planPath), Json)
            ?? throw new InvalidOperationException("Invalid apply plan.");
        var queue = new HostQueue(Path.Combine(plan.DataDir, "host"));
        var appsParent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(plan.AppDir))!;
        var appOld = Path.Combine(appsParent, "app.old");
        var stagedApp = Path.Combine(plan.StagingDir, "app");
        var workspaceApp = Path.Combine(appsParent, "workspace-app");
        var log = LoggerFactory.Create(b => b.AddConsole()).CreateLogger("DeltaHostApply");

        string? error = null;
        try
        {
            // Give DeltaHost a moment to exit if it just launched us.
            await Task.Delay(TimeSpan.FromSeconds(1));
            StopServiceIfRunning("DeltaHost");
            StopServiceIfRunning("Delta");

            await FolderSwap.SwapAsync(plan.AppDir, stagedApp, appOld);

            ApplyAppPermissions(plan.AppDir);
            StartService("Delta");

            // Health-check rollback gate (60 seconds).
            if (!await WaitForHealthyAsync(plan.HealthUrl, TimeSpan.FromSeconds(60)))
            {
                StopServiceIfRunning("Delta");
                await FolderSwap.DeleteAsync(plan.AppDir);
                await FolderSwap.MoveAsync(appOld, plan.AppDir);
                ApplyAppPermissions(plan.AppDir);
                StartService("Delta");
                throw new InvalidOperationException($"Delta v{plan.Version} didn't answer healthy within 60 seconds; rolled back automatically.");
            }

            // Update server-hosted workspaces to the new build.
            var hostActions = new WindowsHostActions(plan.AppDir, workspaceApp, Path.Combine(plan.DataDir, "workspaces"), log,
                Path.Combine(plan.DataDir, "bridge", "bridge_key.txt"), Path.Combine(plan.DataDir, "machine"));
            await hostActions.UpdateAsync(CancellationToken.None);

            // Auto-sign & publish client installers (Desktop, Laptop Workspace, Phone) into <data>\updates\.
            var store = new UpdateStore(plan.DataDir);
            store.Init();
            PublishIfPresent(store, "desktop", Path.Combine(plan.StagingDir, DesktopAsset), plan.Version, log);
            PublishIfPresent(store, "workspace", Path.Combine(plan.StagingDir, WorkspaceAsset), plan.Version, log);
            PublishIfPresent(store, "phone", Path.Combine(plan.StagingDir, PhoneAsset), plan.Version, log);
            // Delta Setup: what a new computer downloads from Delta's website, to install the desktop app or the workspace.
            PublishIfPresent(store, "setup", Path.Combine(plan.StagingDir, SetupAsset), plan.Version, log);

            // Clean up app.old and staging artifacts on success.
            try { if (Directory.Exists(appOld)) Directory.Delete(appOld, recursive: true); } catch (IOException) { }
            try { if (Directory.Exists(plan.StagingDir)) Directory.Delete(plan.StagingDir, recursive: true); } catch (IOException) { }
        }
        catch (Exception ex)
        {
            error = ex.Message;
            log.LogError(ex, "Applying Delta v{Version} failed.", plan.Version);
        }
        finally
        {
            try
            {
                if (File.Exists(plan.RequestFile))
                {
                    queue.Answer(plan.RequestFile, plan.RequestId, new HostResult(error is null, error, DateTimeOffset.UtcNow.ToString("o")));
                }
            }
            catch (Exception ex)
            {
                log.LogWarning(ex, "Couldn't write host result.");
            }
            // Whatever went wrong, Delta isn't left stopped: it's what the user has to see what happened, and to try again from.
            try { StartService("Delta"); } catch (Exception ex) { log.LogWarning(ex, "Couldn't restart Delta."); }
            try { StartService("DeltaHost"); } catch (Exception ex) { log.LogWarning(ex, "Couldn't restart DeltaHost."); }
        }
        return error is null ? 0 : 1;
    }

    private static void PublishIfPresent(UpdateStore store, string component, string file, string version, ILogger log)
    {
        if (!File.Exists(file))
        {
            return;
        }
        try
        {
            store.Publish(component, file, version, DateTimeOffset.Now);
            log.LogInformation("Published {Component} {Version} to updates store.", component, version);
        }
        catch (InvalidOperationException ex)
        {
            // Already published at same/newer version: keep going cleanly.
            log.LogInformation("Skipped publishing {Component} {Version}: {Reason}", component, version, ex.Message);
        }
    }

    [SupportedOSPlatform("windows")]
    private static void StopServiceIfRunning(string name)
    {
        using var svc = ServiceController.GetServices().FirstOrDefault(s => s.ServiceName.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (svc is null || svc.Status == ServiceControllerStatus.Stopped)
        {
            return;
        }
        if (svc.Status != ServiceControllerStatus.StopPending)
        {
            svc.Stop();
        }
        svc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(45));
    }

    [SupportedOSPlatform("windows")]
    private static void StartService(string name)
    {
        using var svc = ServiceController.GetServices().FirstOrDefault(s => s.ServiceName.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (svc is null || svc.Status == ServiceControllerStatus.Running)
        {
            return;
        }
        if (svc.Status != ServiceControllerStatus.StartPending)
        {
            svc.Start();
        }
        svc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(45));
    }

    [SupportedOSPlatform("windows")]
    private static void ApplyAppPermissions(string dir)
    {
        var acl = new DirectorySecurity();
        acl.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        var admins = new SecurityIdentifier("S-1-5-32-544");
        acl.SetOwner(admins);
        foreach (var (sid, rights) in new[]
        {
            ("S-1-5-18", FileSystemRights.FullControl),
            ("S-1-5-32-544", FileSystemRights.FullControl),
            ("S-1-5-32-545", FileSystemRights.ReadAndExecute),
            ("S-1-5-80-0", FileSystemRights.ReadAndExecute),
        })
        {
            acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(sid), rights,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        }
        new DirectoryInfo(dir).SetAccessControl(acl);
    }

    public static async Task<bool> WaitForHealthyAsync(string healthUrl, TimeSpan timeout, HttpMessageHandler? handler = null)
    {
        using var http = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        http.Timeout = TimeSpan.FromSeconds(5);
        var until = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < until)
        {
            try
            {
                using var resp = await http.GetAsync(healthUrl);
                if (resp.IsSuccessStatusCode)
                {
                    return true;
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
            }
            await Task.Delay(TimeSpan.FromSeconds(2));
        }
        return false;
    }

    public static ReleaseChecksums ParseChecksums(string json)
    {
        var parsed = JsonSerializer.Deserialize<ReleaseChecksums>(json, Json)
            ?? throw new InvalidOperationException("checksums.json is empty or invalid.");
        if (string.IsNullOrWhiteSpace(parsed.Version) || parsed.Assets is null || parsed.Assets.Count == 0)
        {
            throw new InvalidOperationException("checksums.json is missing version or assets.");
        }
        return parsed;
    }

    public static void VerifyFileChecksum(string filePath, ReleaseChecksums checksums, string assetName)
    {
        if (!checksums.Assets.TryGetValue(assetName, out var expected))
        {
            throw new InvalidOperationException($"checksums.json has no entry for {assetName}.");
        }
        var info = new FileInfo(filePath);
        if (expected.Size > 0 && info.Length != expected.Size)
        {
            throw new InvalidOperationException($"{assetName} size mismatch (expected {expected.Size}, got {info.Length}).");
        }
        using var stream = File.OpenRead(filePath);
        var actual = Convert.ToHexStringLower(SHA256.HashData(stream));
        if (!string.Equals(actual, expected.Sha256.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"{assetName} SHA-256 verification failed.");
        }
    }

    private sealed record GitHubRelease(string TagName, string? PublishedAt, string? Body, Dictionary<string, string> Assets);

    private async Task<GitHubRelease?> FetchLatestReleaseAsync(ReleaseConfig cfg, CancellationToken ct)
    {
        using var http = CreateClient(cfg);
        using var resp = await http.GetAsync($"https://api.github.com/repos/{cfg.Repo}/releases/latest", ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }
        if (resp.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
        {
            throw new InvalidOperationException($"GitHub refused access to {cfg.Repo} ({(int)resp.StatusCode}). If this is a private repo, add a GitHub token under Release source.");
        }
        resp.EnsureSuccessStatusCode();
        var root = JsonNode.Parse(await resp.Content.ReadAsStringAsync(ct)) as JsonObject
            ?? throw new InvalidOperationException("Unexpected response from GitHub Releases.");
        var tag = (string?)root["tag_name"] ?? throw new InvalidOperationException("GitHub release has no tag_name.");
        var assets = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in root["assets"] as JsonArray ?? [])
        {
            if (item is JsonObject a && (string?)a["name"] is { Length: > 0 } name)
            {
                // For private repos with a token, the API asset URL with Accept: application/octet-stream works reliably.
                var url = !string.IsNullOrEmpty(cfg.Token) && (string?)a["url"] is { Length: > 0 } apiUrl
                    ? apiUrl
                    : (string?)a["browser_download_url"];
                if (!string.IsNullOrEmpty(url))
                {
                    assets[name] = url;
                }
            }
        }
        return new GitHubRelease(tag, (string?)root["published_at"], (string?)root["body"], assets);
    }

    private async Task DownloadAndVerifyAsync(ReleaseConfig cfg, string url, string destPath, ReleaseChecksums checksums, string assetName, CancellationToken ct)
    {
        await DownloadAsync(cfg, url, destPath, ct);
        VerifyFileChecksum(destPath, checksums, assetName);
    }

    private async Task DownloadAsync(ReleaseConfig cfg, string url, string destPath, CancellationToken ct)
    {
        using var http = CreateClient(cfg, binary: true);
        http.Timeout = TimeSpan.FromMinutes(10);
        using var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        resp.EnsureSuccessStatusCode();
        await using var outStream = File.Create(destPath);
        await resp.Content.CopyToAsync(outStream, ct);
    }

    private HttpClient CreateClient(ReleaseConfig cfg, bool binary = false)
    {
        var http = _handler is null ? new HttpClient() : new HttpClient(_handler, disposeHandler: false);
        http.Timeout = TimeSpan.FromSeconds(30);
        http.DefaultRequestHeaders.UserAgent.ParseAdd("DeltaHost/1.0");
        http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue(binary ? "application/octet-stream" : "application/vnd.github+json"));
        if (!string.IsNullOrEmpty(cfg.Token))
        {
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", cfg.Token);
        }
        return http;
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var dir in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
        {
            Directory.CreateDirectory(Path.Combine(destination, Path.GetRelativePath(source, dir)));
        }
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            File.Copy(file, Path.Combine(destination, Path.GetRelativePath(source, file)), overwrite: true);
        }
    }
}
