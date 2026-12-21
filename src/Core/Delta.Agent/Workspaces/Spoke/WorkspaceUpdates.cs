using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Delta.Updates;

namespace Delta.Workspaces.Spoke;

/// <summary>How the program a workspace runs from is replaced, where it can be (the workspace for another computer).</summary>
public interface IWorkspaceInstaller
{
    /// <summary>The version running ("1.0.5").</summary>
    string Running { get; }

    /// <summary>Where a new build is downloaded to.</summary>
    string Staging { get; }

    /// <summary>
    /// Whether putting a build in place needs an administrator (the program installed in Program Files, say): then Windows asks,
    /// at that computer, so it never goes in by itself.
    /// </summary>
    bool NeedsAdmin { get; }

    /// <summary>
    /// Puts the build in place: started from where it was downloaded, it stops what runs, replaces the program, starts the
    /// workspaces again, and puts the one before back if they don't reach Delta within 3 minutes (<see cref="Confirm"/>).
    /// </summary>
    void Apply(string file, string version);

    /// <summary>This version reached Delta: it stays.</summary>
    void Confirm(string version);

    /// <summary>Whether this version was put back (it's not tried again; a newer one is).</summary>
    bool Failed(string version);
}

/// <summary>
/// Keeps the workspace for another computer up to date from Delta (docs/updates.md): a newer build, signed with the update key
/// remembered when it paired, is downloaded and checked; then Delta asks the user, and any of their devices can say go
/// (<c>update-apply</c>), or it goes in by itself if they chose that (<c>update-mode</c>).
/// </summary>
public sealed class WorkspaceUpdates(WorkspaceInstance instance, WorkspaceSecrets secrets, IWorkspaceInstaller installer, ILogger log,
    HttpMessageHandler? handler = null)
{
    public const string Component = "workspace";
    public const string KeySecret = "update-key";
    public const string ModeSecret = "update-mode";

    /// <summary>How the program is replaced here: set by the workspace for another computer (src/Core/Delta.Workspace).</summary>
    public static IWorkspaceInstaller? InstalledBy { get; set; }

    /// <summary>A newer build downloaded and checked.</summary>
    public (UpdateManifest Manifest, string File)? Ready { get; private set; }

    public string? Problem { get; private set; }

    public string Running => installer.Running;

    /// <summary>Whether Windows has to ask (at that computer) before a build goes in: then it never goes in by itself.</summary>
    public bool NeedsAdmin => installer.NeedsAdmin;

    /// <summary>This version reached Delta: it stays.</summary>
    public void Confirm() => installer.Confirm(installer.Running);

    /// <summary>"ask" (the default: any of your devices says go) or "auto".</summary>
    public string Mode => secrets.Get(ModeSecret) is "auto" ? "auto" : "ask";

    public void SetMode(string mode) => secrets.Set(ModeSecret, mode == "auto" ? "auto" : "ask");

    /// <summary>Checks now; true when it reached Delta (so a build just put in place stays).</summary>
    public async Task<bool> CheckAsync(CancellationToken ct)
    {
        if (instance.Config.Hub is not { } hub || secrets.Get(WorkspaceSecrets.HubToken) is not { } token)
        {
            return false;
        }
        using var http = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        http.BaseAddress = new Uri(hub.TrimEnd('/') + "/");
        http.Timeout = TimeSpan.FromMinutes(10);
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        try
        {
            Problem = null;
            var key = secrets.Get(KeySecret);
            if (key is null)
            {
                key = (string?)(await GetAsync(http, "api/spoke/updates/key", ct))?["key"] ?? throw new InvalidOperationException("Delta has no update key.");
                secrets.Set(KeySecret, key);  // remembered: what's signed with another isn't taken
            }
            JsonNode? latest;
            try
            {
                latest = await GetAsync(http, $"api/spoke/updates/{Component}", ct);
            }
            catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                return true;  // nothing published
            }
            var manifest = UpdateManifest.Verify((string?)latest?["manifest"] ?? "", (string?)latest?["signature"] ?? "", key, Component, out var why)
                ?? throw new InvalidOperationException($"Delta's update was refused: {why}");
            if (!manifest.NewerThan(installer.Running) || installer.Failed(manifest.Version) || Ready?.Manifest.Version == manifest.Version)
            {
                return true;
            }
            Directory.CreateDirectory(installer.Staging);
            var file = Path.Combine(installer.Staging, $"DeltaWorkspace-{manifest.Version}.exe");
            if (!File.Exists(file) || !manifest.Matches(file))
            {
                using var response = await http.GetAsync($"api/spoke/updates/{Component}/file", HttpCompletionOption.ResponseHeadersRead, ct);
                response.EnsureSuccessStatusCode();
                await using (var to = File.Create(file + ".part"))
                {
                    await response.Content.CopyToAsync(to, ct);
                }
                File.Move(file + ".part", file, overwrite: true);
                if (!manifest.Matches(file))
                {
                    File.Delete(file);
                    throw new InvalidOperationException("The file Delta sent isn't the one its update names.");
                }
            }
            Ready = (manifest, file);
            log.LogInformation("Version {Version} of the workspace is ready.", manifest.Version);
            return true;
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or IOException or System.Text.Json.JsonException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            Problem = ex.Message;
            log.LogInformation("Update check: {Why}", ex.Message);
            return ex is not (HttpRequestException { StatusCode: null } or TaskCanceledException);
        }
    }

    /// <summary>Puts the ready build in place (this process ends with the others). False when none is ready.</summary>
    public bool Apply()
    {
        if (Ready is not { } ready)
        {
            return false;
        }
        installer.Apply(ready.File, ready.Manifest.Version);
        return true;
    }

    /// <summary>What its Connectors page shows.</summary>
    public JsonObject Describe() => new()
    {
        ["running"] = installer.Running, ["ready"] = Ready?.Manifest.Version, ["mode"] = Mode, ["problem"] = Problem,
    };

    private static async Task<JsonNode?> GetAsync(HttpClient http, string path, CancellationToken ct)
    {
        using var response = await http.GetAsync(path, ct);
        var text = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
        {
            var said = text.Length > 0 && text.TrimStart().StartsWith('{') ? (string?)JsonNode.Parse(text)?["error"] : null;
            throw new HttpRequestException(said ?? $"HTTP {(int)response.StatusCode}", null, response.StatusCode);
        }
        return JsonNode.Parse(text);
    }
}
