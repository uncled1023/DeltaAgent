using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text.Json;
using Delta.Updates;

namespace Delta.Desktop;

/// <summary>
/// Keeps the desktop app up to date from Delta (docs/updates.md). Delta hands out builds signed with its own update key; this
/// computer remembers that key when it pairs and takes nothing signed with another. A newer build is downloaded and checked
/// (its signature, then the file's SHA-256), then put in place while Delta isn't in use (or when you say, set to "Ask me"):
/// the new one is started, and if it doesn't reach Delta within 3 minutes, the old one is put back.
/// </summary>
internal sealed class Updater(SettingsStore settings, Func<HttpClient> http)
{
    public const string Component = "desktop";
    private static readonly TimeSpan Every = TimeSpan.FromHours(6);

    /// <summary>The version running ("1.0.2").</summary>
    public static string Running { get; } = typeof(Updater).Assembly.GetName().Version is { } v ? $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}" : "0.0.0";

    public static string Folder => Path.Combine(AppFolder.Path, "update");

    /// <summary>A newer build downloaded and checked, ready to put in place.</summary>
    public (UpdateManifest Manifest, string File)? Ready { get; private set; }

    /// <summary>What went wrong last (shown in Settings), or null.</summary>
    public string? Problem { get; private set; }

    /// <summary>When Delta last answered a check.</summary>
    public DateTimeOffset? Checked { get; private set; }

    /// <summary>Raised (on a pool thread) when a build is ready, or a problem changed.</summary>
    public event Action? Changed;

    private DateTimeOffset _last = DateTimeOffset.MinValue;

    /// <summary>Checks when it's been a while (called whenever Delta answers).</summary>
    public async Task MaybeCheckAsync(CancellationToken ct, string? serverDesktopVersion = null)
    {
        if (settings.Current.Updates == "off" || settings.Token is null)
        {
            return;
        }
        var nudged = serverDesktopVersion is { Length: > 0 } sv
            && Version.TryParse(sv, out var advertised)
            && Version.TryParse(Running, out var current)
            && advertised > current
            && sv != settings.Current.FailedUpdate
            && Ready?.Manifest.Version != sv;
        if (!nudged && DateTimeOffset.UtcNow - _last < Every)
        {
            return;
        }
        _last = DateTimeOffset.UtcNow;
        await CheckAsync(ct);
    }

    public async Task CheckAsync(CancellationToken ct)
    {
        try
        {
            Problem = null;
            var key = settings.Current.UpdateKey;
            if (key.Length == 0)
            {
                // Remembered once, from the Delta it's paired with (pairing again takes it again).
                using var got = await GetAsync("/api/updates/key", ct);
                key = got.RootElement.GetProperty("key").GetString() ?? "";
                settings.Change(s => s with { UpdateKey = key });
            }
            using var latest = await GetAsync($"/api/updates/{Component}", ct);
            var manifest = UpdateManifest.Verify(latest.RootElement.GetProperty("manifest").GetString() ?? "", latest.RootElement.GetProperty("signature").GetString() ?? "",
                key, Component, out var why) ?? throw new InvalidOperationException($"Delta's update was refused: {why}");
            Checked = DateTimeOffset.Now;
            if (!manifest.NewerThan(Running) || manifest.Version == settings.Current.FailedUpdate || Ready?.Manifest.Version == manifest.Version)
            {
                return;
            }
            Directory.CreateDirectory(Folder);
            var file = Path.Combine(Folder, $"Delta-{manifest.Version}.exe");
            if (!File.Exists(file) || !manifest.Matches(file))
            {
                using var request = Request($"/api/updates/{Component}/file");
                using var response = await http().SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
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
            foreach (var old in Directory.EnumerateFiles(Folder, "Delta-*.exe").Where(f => !string.Equals(f, file, StringComparison.OrdinalIgnoreCase)))
            {
                TryDelete(old);
            }
            Ready = (manifest, file);
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or IOException or JsonException or KeyNotFoundException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            Problem = ex.Message;
            Log.Write($"Update check: {ex.Message}");
        }
        finally
        {
            Changed?.Invoke();  // what Settings shows: ready, up to date, or what went wrong
        }
    }

    /// <summary>
    /// Puts the ready build in place: it's started to do that (this one has to end first, since Windows won't replace a running
    /// program), and this one ends. False (with <see cref="Problem"/>) when it can't be.
    /// </summary>
    public bool Apply()
    {
        if (Ready is not { } ready || Environment.ProcessPath is not { } target)
        {
            return false;
        }
        try
        {
            // Where Delta.exe is must be writable by you (not Program Files without an administrator).
            var probe = Path.Combine(Path.GetDirectoryName(target)!, $".delta-{Guid.NewGuid():N}");
            File.WriteAllText(probe, "");
            File.Delete(probe);
            Process.Start(new ProcessStartInfo(ready.File, ["--apply-update", target, "--after", Environment.ProcessId.ToString(), "--version", ready.Manifest.Version])
            {
                UseShellExecute = false, WorkingDirectory = Folder,
            });
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            Problem = $"Can't update Delta.exe where it is ({Path.GetDirectoryName(target)}): move it to a folder of your own.";
            Changed?.Invoke();
            return false;
        }
    }

    /// <summary>A new build just started by <see cref="Apply"/> reached Delta: the update stays.</summary>
    public static void Confirm(string version)
    {
        try
        {
            Directory.CreateDirectory(Folder);
            File.WriteAllText(Path.Combine(Folder, $"ok-{version}"), DateTimeOffset.Now.ToString("o"));
        }
        catch (IOException)
        {
        }
    }

    /// <summary>
    /// The new build, started by the old one: waits for it to end, puts itself in its place (keeping the old as .old), starts
    /// it, and waits up to 3 minutes for it to reach Delta. If it doesn't, or it ends, the old one goes back.
    /// </summary>
    public static int ApplyUpdate(string target, int after, string version)
    {
        var settings = new SettingsStore(AppFolder.Path);
        var old = target + ".old";
        var ok = Path.Combine(Folder, $"ok-{version}");
        try
        {
            try
            {
                using var previous = Process.GetProcessById(after);
                previous.WaitForExit(30_000);
            }
            catch (ArgumentException)
            {
                // ended already
            }
            TryDelete(ok);
            Retry(() => File.Move(target, old, overwrite: true));
            Retry(() => File.Copy(Environment.ProcessPath!, target, overwrite: true));
            using var started = Process.Start(new ProcessStartInfo(target, ["--updated", version]) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(target)! })!;
            var until = DateTime.UtcNow + TimeSpan.FromMinutes(3);
            while (DateTime.UtcNow < until && !started.HasExited && !File.Exists(ok))
            {
                Thread.Sleep(1000);
            }
            if (File.Exists(ok))
            {
                Log.Write($"Updated to {version}.");
                return 0;
            }
            Log.Write($"Version {version} didn't reach Delta within 3 minutes: put the one before back.");
            if (!started.HasExited)
            {
                started.Kill(entireProcessTree: true);
                started.WaitForExit(10_000);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Log.Write($"Updating to {version} failed: {ex.Message}");
        }
        // Back to the one before, and not this version again (a newer one is tried).
        settings.Change(s => s with { FailedUpdate = version });
        if (File.Exists(old))
        {
            Retry(() => File.Move(old, target, overwrite: true));
        }
        if (File.Exists(target))
        {
            using var _ = Process.Start(new ProcessStartInfo(target) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(target)! });
        }
        return 1;
    }

    /// <summary>The one before an update, once this one has started normally.</summary>
    public static void Tidy()
    {
        if (Environment.ProcessPath is { } self && File.Exists(self + ".old"))
        {
            TryDelete(self + ".old");
        }
    }

    private async Task<JsonDocument> GetAsync(string path, CancellationToken ct)
    {
        using var request = Request(path);
        using var response = await http().SendAsync(request, ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException(JsonDocument.Parse(body).RootElement.TryGetProperty("error", out var e) ? e.GetString() : $"HTTP {(int)response.StatusCode}");
        }
        return JsonDocument.Parse(body);
    }

    private HttpRequestMessage Request(string path)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, settings.Current.Address + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.Token);
        return request;
    }

    private static void TryDelete(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static void Retry(Action action)
    {
        for (var tries = 1; ; tries++)
        {
            try
            {
                action();
                return;
            }
            catch (Exception ex) when (tries < 20 && ex is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(500);
            }
        }
    }
}
