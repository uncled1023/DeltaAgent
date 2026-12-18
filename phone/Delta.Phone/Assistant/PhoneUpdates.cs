using Delta.Updates;

namespace Delta.Phone.Assistant;

/// <summary>
/// Keeps the phone app up to date from Delta (docs/updates.md): a newer build, signed with the update key this phone
/// remembered from the Delta it's paired with, is downloaded and checked (signature, then SHA-256). Android doesn't let an
/// app install itself, so it says so (a notification, and Settings) and Android's installer asks you to confirm.
/// </summary>
public sealed class PhoneUpdates(DeltaClient delta, AppLog log)
{
    public const string Component = "phone";
    private const string KeyPreference = "updateKey";
    private static readonly TimeSpan Every = TimeSpan.FromHours(6);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private DateTimeOffset _last = DateTimeOffset.MinValue;

    public static string Running => AppInfo.VersionString;

    /// <summary>A newer build downloaded and checked.</summary>
    public (UpdateManifest Manifest, string File)? Ready { get; private set; }

    public string? Problem { get; private set; }

    /// <summary>Raised when a build is ready (once per version).</summary>
    public event Action<UpdateManifest>? Found;

    /// <summary>Pairing again: the next check remembers that Delta's key.</summary>
    public static void Forget() => Preferences.Remove(KeyPreference);

    public Task MaybeCheckAsync() => DateTimeOffset.UtcNow - _last < Every ? Task.CompletedTask : CheckAsync(CancellationToken.None);

    public async Task CheckAsync(CancellationToken ct)
    {
        // A check already under way (downloading, say) is waited for, not skipped: Check now in Settings then says what it found.
        await _gate.WaitAsync(ct);
        try
        {
            _last = DateTimeOffset.UtcNow;
            Problem = null;
            var key = Preferences.Get(KeyPreference, "");
            if (key.Length == 0)
            {
                key = await delta.GetUpdateKeyAsync(ct) ?? throw new InvalidOperationException("Delta has no update key.");
                Preferences.Set(KeyPreference, key);
            }
            if (await delta.GetUpdateAsync(Component, ct) is not { } latest)
            {
                return;  // nothing published
            }
            var manifest = UpdateManifest.Verify(latest.Manifest, latest.Signature, key, Component, out var why)
                ?? throw new InvalidOperationException($"Delta's update was refused: {why}");
            if (!manifest.NewerThan(Running) || Ready?.Manifest.Version == manifest.Version)
            {
                return;
            }
            var folder = Path.Combine(FileSystem.CacheDirectory, "updates");
            Directory.CreateDirectory(folder);
            var file = Path.Combine(folder, $"Delta-{manifest.Version}.apk");
            if (!File.Exists(file) || !manifest.Matches(file))
            {
                await delta.DownloadUpdateAsync(Component, file + ".part", ct);
                File.Move(file + ".part", file, overwrite: true);
                if (!manifest.Matches(file))
                {
                    File.Delete(file);
                    throw new InvalidOperationException("The file Delta sent isn't the one its update names.");
                }
            }
            foreach (var old in Directory.EnumerateFiles(folder).Where(f => f != file))
            {
                File.Delete(old);
            }
            Ready = (manifest, file);
            Found?.Invoke(manifest);
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or IOException or System.Text.Json.JsonException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            Problem = ex.Message;
            log.Append($"Update check: {ex.Message}");
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Opens Android's installer on the ready build (it asks you to confirm; the first time, to allow Delta to install apps).</summary>
    public Task InstallAsync() => Ready is { } ready
        ? Launcher.Default.OpenAsync(new OpenFileRequest("Update Delta", new ReadOnlyFile(ready.File, "application/vnd.android.package-archive")))
        : Task.CompletedTask;
}
