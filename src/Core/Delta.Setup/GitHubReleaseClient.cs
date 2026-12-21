using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Delta.Setup;

internal sealed record ReleaseAsset(string Name, string DownloadUrl, long Size);

internal sealed record GitHubReleaseInfo(
    string Version,
    string TagName,
    string? PublishedAt,
    string? Notes,
    Dictionary<string, ReleaseAsset> Assets,
    string? LocalDirectory = null);

internal sealed record ChecksumEntry(string Sha256, long Size);

internal sealed record ChecksumManifest(string Version, Dictionary<string, ChecksumEntry> Assets);

/// <summary>
/// Fetches release metadata and assets from any GitHub repository (public or private with PAT) or from a local
/// release folder, verifying SHA-256 checksums against <c>checksums.json</c> before any file is installed.
/// </summary>
internal sealed class GitHubReleaseClient(HttpMessageHandler? handler = null)
{
    public const string ServerAsset = "Delta-server-win-x64.zip";
    public const string DesktopAsset = "Delta.exe";
    public const string WorkspaceAsset = "DeltaWorkspace.exe";
    public const string PhoneAsset = "Delta.apk";
    public const string SetupAsset = "DeltaSetup.exe";
    public const string ChecksumsAsset = "checksums.json";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<GitHubReleaseInfo> FetchLatestAsync(string repo, string? token, CancellationToken ct)
    {
        if (!SetupOptions.IsValidRepo(repo))
        {
            throw new InvalidOperationException("Repository must be in owner/repo format (e.g. uncled1023/DeltaAgent).");
        }
        using var http = CreateClient(token, binary: false);
        using var resp = await http.GetAsync($"https://api.github.com/repos/{repo.Trim()}/releases/latest", ct);
        if (resp.StatusCode == HttpStatusCode.NotFound)
        {
            throw new InvalidOperationException($"No releases found at github.com/{repo}. Publish one with scripts/release.ps1 first (or pick a local release folder).");
        }
        if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            throw new InvalidOperationException($"GitHub refused access ({(int)resp.StatusCode}). For private repositories, enter a fine-grained GitHub token (Contents: Read).");
        }
        resp.EnsureSuccessStatusCode();
        var root = JsonNode.Parse(await resp.Content.ReadAsStringAsync(ct)) as JsonObject
            ?? throw new InvalidOperationException("Unexpected response from GitHub Releases.");
        var tag = (string?)root["tag_name"] ?? throw new InvalidOperationException("Release has no tag_name.");
        var version = NormalizeVersion(tag);
        var assets = new Dictionary<string, ReleaseAsset>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in root["assets"] as JsonArray ?? [])
        {
            if (item is JsonObject a && (string?)a["name"] is { Length: > 0 } name)
            {
                var url = !string.IsNullOrWhiteSpace(token) && (string?)a["url"] is { Length: > 0 } apiUrl
                    ? apiUrl
                    : (string?)a["browser_download_url"];
                if (!string.IsNullOrEmpty(url))
                {
                    assets[name] = new ReleaseAsset(name, url, (long?)a["size"] ?? 0);
                }
            }
        }
        return new GitHubReleaseInfo(version, tag, (string?)root["published_at"], (string?)root["body"], assets);
    }

    public static GitHubReleaseInfo FromLocalFolder(string folder)
    {
        if (!Directory.Exists(folder))
        {
            throw new DirectoryNotFoundException($"Local release folder not found: {folder}");
        }
        var version = "1.0.0";
        var checksumsPath = Path.Combine(folder, ChecksumsAsset);
        if (File.Exists(checksumsPath))
        {
            version = ParseChecksums(File.ReadAllText(checksumsPath)).Version;
        }
        var assets = new Dictionary<string, ReleaseAsset>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in Directory.EnumerateFiles(folder))
        {
            var info = new FileInfo(file);
            assets[info.Name] = new ReleaseAsset(info.Name, info.FullName, info.Length);
        }
        return new GitHubReleaseInfo(version, "v" + version, null, "Local release folder", assets, LocalDirectory: folder);
    }

    public async Task<ChecksumManifest?> FetchChecksumsAsync(GitHubReleaseInfo release, string? token, string tempDir, CancellationToken ct)
    {
        if (!release.Assets.TryGetValue(ChecksumsAsset, out var asset))
        {
            return null;
        }
        var dest = Path.Combine(tempDir, ChecksumsAsset);
        await ObtainAssetAsync(release, asset, token, dest, null, ct);
        return ParseChecksums(await File.ReadAllTextAsync(dest, ct));
    }

    public async Task<string> DownloadVerifiedAsync(GitHubReleaseInfo release, string assetName, ChecksumManifest? checksums,
        string? token, string destDir, Action<long, long>? progress, CancellationToken ct)
    {
        if (!release.Assets.TryGetValue(assetName, out var asset))
        {
            throw new InvalidOperationException($"Release v{release.Version} does not include {assetName}.");
        }
        Directory.CreateDirectory(destDir);
        var destPath = Path.Combine(destDir, assetName);
        await ObtainAssetAsync(release, asset, token, destPath, progress, ct);
        if (checksums is not null)
        {
            VerifyChecksum(destPath, checksums, assetName);
        }
        return destPath;
    }

    private async Task ObtainAssetAsync(GitHubReleaseInfo release, ReleaseAsset asset, string? token, string destPath,
        Action<long, long>? progress, CancellationToken ct)
    {
        if (release.LocalDirectory is not null)
        {
            File.Copy(asset.DownloadUrl, destPath, overwrite: true);
            var len = new FileInfo(destPath).Length;
            progress?.Invoke(len, len);
            return;
        }
        using var http = CreateClient(token, binary: true);
        http.Timeout = TimeSpan.FromMinutes(15);
        using var resp = await http.GetAsync(asset.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct);
        resp.EnsureSuccessStatusCode();
        var total = resp.Content.Headers.ContentLength ?? asset.Size;
        await using var input = await resp.Content.ReadAsStreamAsync(ct);
        await using var output = File.Create(destPath);
        var buffer = new byte[65536];
        long readTotal = 0;
        int n;
        while ((n = await input.ReadAsync(buffer, ct)) > 0)
        {
            await output.WriteAsync(buffer.AsMemory(0, n), ct);
            readTotal += n;
            progress?.Invoke(readTotal, total);
        }
    }

    public static ChecksumManifest ParseChecksums(string json)
    {
        var manifest = JsonSerializer.Deserialize<ChecksumManifest>(json, Json)
            ?? throw new InvalidOperationException("checksums.json is empty or invalid.");
        if (string.IsNullOrWhiteSpace(manifest.Version) || manifest.Assets is null || manifest.Assets.Count == 0)
        {
            throw new InvalidOperationException("checksums.json is missing version or assets.");
        }
        return manifest;
    }

    public static void VerifyChecksum(string filePath, ChecksumManifest checksums, string assetName)
    {
        if (!checksums.Assets.TryGetValue(assetName, out var expected))
        {
            throw new InvalidOperationException($"checksums.json has no entry for {assetName}.");
        }
        var size = new FileInfo(filePath).Length;
        if (expected.Size > 0 && size != expected.Size)
        {
            throw new InvalidOperationException($"{assetName} size mismatch (expected {expected.Size}, got {size}).");
        }
        using var stream = File.OpenRead(filePath);
        var actual = Convert.ToHexStringLower(SHA256.HashData(stream));
        if (!string.Equals(actual, expected.Sha256.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"{assetName} SHA-256 verification failed.");
        }
    }

    public static string NormalizeVersion(string raw)
    {
        var trimmed = raw.Trim().TrimStart('v', 'V');
        var dash = trimmed.IndexOf('-');
        if (dash > 0) trimmed = trimmed[..dash];
        return Version.TryParse(trimmed, out var v) ? $"{v.Major}.{Math.Max(0, v.Minor)}.{Math.Max(0, v.Build)}" : trimmed;
    }

    private HttpClient CreateClient(string? token, bool binary)
    {
        var http = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        http.Timeout = TimeSpan.FromSeconds(30);
        http.DefaultRequestHeaders.UserAgent.ParseAdd("DeltaSetup/1.0");
        http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue(binary ? "application/octet-stream" : "application/vnd.github+json"));
        if (!string.IsNullOrWhiteSpace(token))
        {
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.Trim());
        }
        return http;
    }
}
