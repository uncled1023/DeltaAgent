using Delta.Door;

namespace Delta.Installing;

/// <summary>The machine's services, as what updates Delta uses them.</summary>
public interface IServiceControl
{
    /// <summary>The services whose name starts with this.</summary>
    IReadOnlyList<string> Named(string prefix);

    /// <summary>running, stopped, starting, stopping or paused; null when there's no such service.</summary>
    string? State(string service);
    void Start(string service);
    void Stop(string service);
}

/// <summary>The services that run from Delta's app folder (a workspace's runs from its own copy).</summary>
public static class ServerServices
{
    public const string Host = "DeltaHost";
    public const string Delta = "Delta";
    public const string Door = "DeltaDoor";
    public const string PersonPrefix = "DeltaPerson-";

    /// <summary>Those that are here, in the order they stop: Host first (it starts others), then the way in.</summary>
    public static IReadOnlyList<string> Here(IServiceControl services) =>
        [.. new[] { Host, Door }.Concat(services.Named(PersonPrefix)).Append(Delta).Where(s => services.State(s) is not null)];
}

/// <summary>
/// Every Delta on this server and the front door, which all run from one app folder: so a new version goes in for everyone
/// at once, or for nobody (docs/operations/updates.md, "The server"). A database the new version upgraded goes back with the
/// app, from the copy made just before the upgrade: the old version can't be counted on to read the new one's.
/// Delta Host is stopped here with the rest, and started again by whoever calls this.
/// </summary>
/// <param name="data">The install's data folder.</param>
/// <param name="publicUrl">Delta's address from this machine: the door's, when there is one.</param>
/// <param name="healthy">Whether what's at this address answers, given this long.</param>
/// <param name="wait">How long a new version gets to answer, its database upgrade included.</param>
public sealed class EveryDelta(IServiceControl services, string data, string publicUrl, Action<string> log,
    Func<string, TimeSpan, Task<bool>>? healthy = null, TimeSpan? wait = null, TimeSpan? patience = null)
{
    private const string Backups = "database-backups";  // DataContext.BackupFolder
    private const string Before = ".before-";

    private readonly Func<string, TimeSpan, Task<bool>> _healthy = healthy ?? ((url, time) => WaitForHealthyAsync(url, time));
    private readonly TimeSpan _wait = wait ?? TimeSpan.FromSeconds(60);

    private sealed record One(string Service, string Who, string Url);

    /// <summary>In the order they start: the door last, once there's something behind it.</summary>
    private List<One> All()
    {
        var plan = DoorPlan.Load(data);
        var all = new List<One> { new(ServerServices.Delta, "Delta", plan?.Primary ?? publicUrl) };
        if (plan is not null)
        {
            all.AddRange(plan.People.Select(p => new One(ServerServices.PersonPrefix + p.Id, $"{p.Name}'s Delta", p.Url)));
            all.Add(new(ServerServices.Door, "The front door", publicUrl));
        }
        return [.. all.Where(o => services.State(o.Service) is not null)];
    }

    /// <summary>The services that answer now. Only these have to answer after an update: one that was broken before doesn't hold it up.</summary>
    public async Task<IReadOnlyList<string>> AnsweringAsync()
    {
        var all = All().Where(o => services.State(o.Service) == "running").ToList();
        var answers = await Task.WhenAll(all.Select(o => _healthy(Health(o), TimeSpan.FromSeconds(10))));
        return [.. all.Where((_, i) => answers[i]).Select(o => o.Service)];
    }

    /// <summary>
    /// Puts <paramref name="staged"/> in place of <paramref name="app"/> (kept at <paramref name="old"/>) and starts everyone.
    /// When one that answered before doesn't now, the old version and everyone's databases are put back and this throws.
    /// </summary>
    /// <param name="placed">What else the new version needs before it starts (permissions, services).</param>
    /// <param name="deltaMust">Delta itself has to answer, whether or not it did before.</param>
    public async Task UpdateAsync(string app, string staged, string old, Action? placed = null, bool deltaMust = false)
    {
        var must = (await AnsweringAsync()).ToHashSet();
        if (deltaMust)
        {
            must.Add(ServerServices.Delta);
        }
        try
        {
            StopAll();
            await FolderSwap.SwapAsync(app, staged, old, patience);
        }
        catch
        {
            StartAll();  // as it was
            throw;
        }

        var since = DateTime.UtcNow;
        string? problem;
        try
        {
            placed?.Invoke();
            problem = await StartAsync(must);
        }
        catch (Exception ex)
        {
            problem = ex.Message;
        }
        if (problem is null)
        {
            return;
        }

        log($"{problem} Putting the version before back.");
        try
        {
            StopAll();
            await RestoreDatabasesAsync(since);
        }
        catch (Exception ex)
        {
            // An old app on some new databases would be worse: the new version stays, and says so.
            StartAll();
            throw new InvalidOperationException($"{problem} The version before couldn't be put back: {ex.Message}", ex);
        }
        await FolderSwap.DeleteAsync(app, patience);
        await FolderSwap.MoveAsync(old, app, patience);
        var still = await StartAsync(must);
        throw new InvalidOperationException($"{problem} The version before was put back for everyone{(still is null ? "." : $", but: {still}")}");
    }

    public void StopAll()
    {
        foreach (var service in ServerServices.Here(services))
        {
            services.Stop(service);
        }
    }

    /// <summary>Starts whoever can be; what couldn't be is logged.</summary>
    public void StartAll()
    {
        foreach (var one in All())
        {
            TryStart(one);
        }
    }

    /// <summary>Starts everyone and waits for them; what's wrong when one of <paramref name="must"/> doesn't answer, else null.</summary>
    public async Task<string?> StartAsync(IReadOnlyCollection<string> must)
    {
        StartAll();
        var all = All();
        var answers = await Task.WhenAll(all.Select(o => _healthy(Health(o), _wait)));
        var silent = all.Where((_, i) => !answers[i]).ToList();
        foreach (var one in silent.Where(o => !must.Contains(o.Service)))
        {
            log($"{one.Who} doesn't answer. It didn't before either.");
        }
        var failed = silent.Where(o => must.Contains(o.Service)).Select(o => o.Who).ToList();
        return failed.Count == 0 ? null : $"{string.Join(" and ", failed)} didn't answer within {_wait.TotalSeconds:0} seconds.";
    }

    /// <summary>
    /// Puts back every database that was upgraded since then, from the copy its Delta made just before. The upgraded one is
    /// kept beside the copies. Only while everyone is stopped: the folders are their Deltas' own, so nobody may be there to
    /// swap a file for a link meanwhile.
    /// </summary>
    public async Task RestoreDatabasesAsync(DateTime since)
    {
        var folders = (DoorPlan.Load(data)?.People ?? []).Select(p => DoorPlan.PersonFolder(data, p.Id)).Prepend(data);
        foreach (var folder in folders)
        {
            var backups = new DirectoryInfo(Path.Combine(folder, Backups));
            if (!backups.Exists || IsLink(backups))
            {
                continue;
            }
            var made = backups.GetFiles($"*{Before}*").Where(f => !IsLink(f) && f.CreationTimeUtc >= since)
                .GroupBy(f => f.Name[..f.Name.IndexOf(Before, StringComparison.Ordinal)]);
            foreach (var copies in made)
            {
                // The first one: a second try at the same upgrade copied what the first had left.
                var copy = copies.OrderBy(f => f.CreationTimeUtc).ThenBy(f => f.Name.Length).First();
                var database = Path.Combine(folder, copies.Key);
                var ready = database + ".restoring";
                File.Delete(ready);
                File.Copy(copy.FullName, ready);
                var kept = Path.Combine(backups.FullName, $"{copies.Key}.undone-{DateTime.UtcNow:yyyyMMddHHmmss}");
                foreach (var part in new[] { "-wal", "-shm", "" })
                {
                    if (File.Exists(database + part))
                    {
                        await FolderSwap.RetryAsync(() => File.Move(database + part, kept + part), patience);
                    }
                }
                File.Move(ready, database);
                log($"Put {database} back as it was before its upgrade.");
            }
        }
    }

    private void TryStart(One one)
    {
        try
        {
            services.Start(one.Service);
        }
        catch (Exception ex)
        {
            log($"{one.Who} didn't start: {ex.Message}");
        }
    }

    private static string Health(One one) => one.Url.TrimEnd('/') + "/api/health";

    private static bool IsLink(FileSystemInfo item) => item.Attributes.HasFlag(FileAttributes.ReparsePoint);

    public static async Task<bool> WaitForHealthyAsync(string healthUrl, TimeSpan timeout, HttpMessageHandler? handler = null)
    {
        using var http = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        http.Timeout = TimeSpan.FromSeconds(5);
        var until = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < until)
        {
            try
            {
                using var answer = await http.GetAsync(healthUrl);
                if (answer.IsSuccessStatusCode)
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
}
