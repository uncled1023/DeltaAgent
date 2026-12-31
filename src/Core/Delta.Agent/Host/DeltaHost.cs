using System.Text.Json;
using Delta.Sealing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Delta.Host;

/// <summary>What Host does to the workspaces on the server (the Windows services, <see cref="WindowsHostActions"/>).</summary>
public interface IHostActions
{
    IReadOnlyList<HostedWorkspace> List();
    Task CreateAsync(string name, string hub, string code, CancellationToken ct);
    Task StartAsync(string name, CancellationToken ct);
    Task StopAsync(string name, CancellationToken ct);

    /// <summary>Every workspace's app from Delta's own (the version just installed), restarting the ones that were running.</summary>
    Task UpdateAsync(CancellationToken ct);

    /// <summary>Its service goes; its data folder stays.</summary>
    Task RemoveAsync(string name, CancellationToken ct);
}

/// <summary>
/// Delta Host (docs/orchestrator.md, "Where workspaces run"): creates, starts, stops, updates and removes the workspaces on
/// the server, on requests signed by one of the user's approved devices. It checks each signature itself against the owner
/// key it pinned the first time, so a request Delta makes up, or one replayed, does nothing. Host runs as LocalSystem and
/// Delta as its own account (NT SERVICE\Delta, install-service.ps1): the queue's folder is the one place both write, and
/// what Host keeps for itself (the owner key it pinned, the requests it did) is in a folder Delta can't write
/// (<see cref="HostProgram.PrivateFolder"/>).
/// </summary>
public sealed class DeltaHost(HostQueue queue, IHostActions actions, string pinPath, ILogger log, string version = "", ReleaseUpdater? releases = null,
    PeopleHost? people = null, string? person = null)
{
    private bool _repaired;

    /// <summary>
    /// What another person's devices may ask: workspaces of their own, nothing about the server or anyone else's. Theirs come
    /// through their own Delta's folder and are checked against their own owner key, so nobody asks for another.
    /// </summary>
    private static readonly string[] TheirOps = ["create", "start", "stop", "remove"];

    public static bool IsTheirs(string op) => TheirOps.Contains(op);

    private readonly Dictionary<string, DeltaHost> _persons = [];

    private string TrustedOf(string id) => Path.Combine(Path.GetDirectoryName(pinPath)!, "people", id);

    /// <summary>A signature older than this (or this far ahead) isn't taken.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(10);

    private string SeenPath => Path.Combine(Path.GetDirectoryName(pinPath)!, "seen.json");

    /// <summary>Does what's waiting; returns how many it did.</summary>
    public async Task<int> PassAsync(DateTimeOffset now, CancellationToken ct)
    {
        if (!_repaired && people is not null)
        {
            _repaired = true;
            try
            {
                await people.RepairAsync();
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                log.LogError(ex, "Couldn't check everyone's Delta.");
            }
        }
        var done = 0;
        foreach (var (file, envelope) in queue.Waiting().ToList())
        {
            var request = HostRequest.Parse(envelope?.Json);
            if (envelope is null || request is null)
            {
                log.LogWarning("Dropped a request that isn't one ({File}).", Path.GetFileName(file));
                File.Delete(file);
                continue;
            }
            var refusal = Check(envelope, request, now);
            if (refusal is not null)
            {
                log.LogWarning("Refused {Op} {Name}: {Why}", request.Op, request.Name, refusal);
                queue.Answer(file, request.Id, new HostResult(false, refusal, now.ToString("o")));
                continue;
            }
            Seen(request.Id, now);
            string? error = null;
            var handedOff = false;
            try
            {
                log.LogInformation("{Op} {Name}, as {By} asked.", request.Op, request.Name ?? "host", envelope.Signature.By);
                switch (request.Op)
                {
                    // The code Delta made, with the owner check from the owner key Host trusts (pinned, and checked against
                    // this request's signature above): the workspace pins the owner key Delta shows only when it matches.
                    case "create" when envelope.Code is { } code && LocalAddress(envelope.Hub) is { } hub:
                        await actions.CreateAsync(request.Name!, hub, $"{code}-{SealFormat.OwnerCheck(envelope.Directory.OwnerPub!, request.Name!)}", ct);
                        break;
                    case "create":
                        throw new InvalidOperationException("Delta sent no pairing code, or an address that isn't its own.");
                    case "start":
                        await actions.StartAsync(request.Name!, ct);
                        break;
                    case "stop":
                        await actions.StopAsync(request.Name!, ct);
                        break;
                    case "update":
                        await actions.UpdateAsync(ct);
                        break;
                    case "remove":
                        await actions.RemoveAsync(request.Name!, ct);
                        break;
                    case "check-updates":
                        if (releases is null) throw new InvalidOperationException("Release updater is not configured.");
                        await releases.CheckAsync(now, ct);
                        break;
                    case "configure-releases":
                        if (releases is null) throw new InvalidOperationException("Release updater is not configured.");
                        releases.SaveConfig(request.Repo, request.Token, request.ClearToken);
                        await releases.CheckAsync(now, ct);
                        break;
                    case "update-server":
                        if (releases is null) throw new InvalidOperationException("Release updater is not configured.");
                        handedOff = await releases.StageAndLaunchUpdateAsync(request.Id, file, ct);
                        break;
                    case "add-person":
                        await Everyone.AddAsync(request.Name!, request.Title!, request.Invitation!, ct, request.DailyTokens);
                        break;
                    case "remove-person":
                        await Everyone.RemoveAsync(request.Name!);
                        Forget(request.Name!);  // whoever has that id next is somebody else
                        break;
                    case "invite-person":
                        Everyone.Invite(request.Name!, request.Invitation!);
                        break;
                    case "limit-person":
                        Everyone.Limit(request.Name!, request.DailyTokens);
                        break;
                    default:
                        throw new InvalidOperationException($"Unknown: {request.Op}");
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                error = ex.Message;
                log.LogWarning(ex, "{Op} {Name} failed.", request.Op, request.Name);
            }
            if (!handedOff)
            {
                queue.Answer(file, request.Id, new HostResult(error is null, error, DateTimeOffset.UtcNow.ToString("o")));
            }
            done++;
        }
        var releaseStatus = releases is not null ? await releases.MaybeCheckAsync(now, ct) : null;
        // Another person's workspaces are theirs to see, not whoever runs the server's.
        queue.WriteStatus(new HostStatus(DateTimeOffset.UtcNow.ToString("o"), version, [.. actions.List().Where(w => !w.Name.Contains('.'))], releaseStatus,
            person is null ? ListPeople() : null));
        queue.Prune(now);
        return done + await TheirsAsync(now, ct);
    }

    /// <summary>What the others' own devices ask. One whose folder can't be read doesn't hold up the rest.</summary>
    private async Task<int> TheirsAsync(DateTimeOffset now, CancellationToken ct)
    {
        if (people is null)
        {
            return 0;
        }
        IReadOnlyList<Door.DoorPerson> here;
        try
        {
            here = people.Here();
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or JsonException or UnauthorizedAccessException)
        {
            return 0;  // said by ListPeople
        }
        var done = 0;
        foreach (var gone in _persons.Keys.Except(here.Select(p => p.Id)).ToList())
        {
            _persons.Remove(gone);
        }
        foreach (var p in here)
        {
            try
            {
                if (!_persons.TryGetValue(p.Id, out var host))
                {
                    _persons[p.Id] = host = new DeltaHost(new HostQueue(people.QueueOf(p.Id)), new PersonsWorkspaces(actions, people, p),
                        Path.Combine(TrustedOf(p.Id), "owner.pin"), log, version, person: p.Id);
                }
                done += await host.PassAsync(now, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                log.LogWarning("Couldn't see to what {Id} asked: {Error}", p.Id, ex.Message);
            }
        }
        return done;
    }

    private void Forget(string id)
    {
        _persons.Remove(id);
        if (Directory.Exists(TrustedOf(id)))
        {
            Directory.Delete(TrustedOf(id), recursive: true);
        }
    }

    /// <summary>Delta's address on this machine as it said it, or null: it goes on a command line that runs as Host.</summary>
    private static string? LocalAddress(string? hub) =>
        Uri.TryCreate(hub, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" && uri is { UserInfo.Length: 0, HostNameType: not UriHostNameType.Unknown }
            ? uri.GetLeftPart(UriPartial.Authority) : null;

    private PeopleHost Everyone => people ?? throw new InvalidOperationException("This Host can't add people.");

    private IReadOnlyList<HostedPerson> ListPeople()
    {
        try
        {
            return people?.List() ?? [];
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or JsonException or UnauthorizedAccessException)
        {
            log.LogWarning("Couldn't list who has a Delta here: {Error}", ex.Message);
            return [];
        }
    }

    /// <summary>Why not, or null when it's signed by an approved device, fresh and not done before.</summary>
    public string? Check(HostEnvelope envelope, HostRequest request, DateTimeOffset now)
    {
        if (person is not null && !TheirOps.Contains(request.Op))
        {
            return "Only whoever runs this server can do that.";
        }
        var owner = envelope.Directory.OwnerPub;
        if (owner is null)
        {
            return "Encryption isn't set up, so no device can sign for Host yet.";
        }
        var pinned = File.Exists(pinPath) ? File.ReadAllText(pinPath).Trim() : null;
        if (pinned is { Length: > 0 } && pinned != owner)
        {
            return $"Delta shows a different owner key than Host trusted: after an encryption reset, run `Delta.Agent.exe host --repin{(person is null ? "" : $" {person}")}` on the server.";
        }
        if (HostRequest.Signer(envelope.Json, envelope.Signature, envelope.Directory.Keys, owner) is null)
        {
            return "It isn't signed by one of your approved devices.";
        }
        if (!DateTimeOffset.TryParse(envelope.Signature.At, out var at) || now - at > Window || at - now > Window)
        {
            return "It was signed too long ago (or the device's clock is off).";
        }
        if (SeenIds().ContainsKey(request.Id))
        {
            return "It was done already.";
        }
        if (pinned is not { Length: > 0 })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(pinPath)!);
            File.WriteAllText(pinPath, owner);  // trusted from now on: another owner later means something is wrong
            log.LogInformation("Pinned the owner key ({Fingerprint}).", SealFormat.OwnerFingerprint(owner));
        }
        return null;
    }

    /// <summary>Forgets the pinned owner key (after an encryption reset): the next signed request pins the new one.</summary>
    /// <param name="id">Another person's, rather than that of whoever runs the server.</param>
    public void Repin(string? id = null)
    {
        var path = id is null ? pinPath : Path.Combine(TrustedOf(id), "owner.pin");
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }

    private Dictionary<string, string> SeenIds()
    {
        try
        {
            return File.Exists(SeenPath) ? JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(SeenPath)) ?? [] : [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>Kept for twice the window: an older one is refused for its age anyway.</summary>
    private void Seen(string id, DateTimeOffset now)
    {
        var seen = SeenIds().Where(s => DateTimeOffset.TryParse(s.Value, out var at) && now - at < Window * 2).ToDictionary();
        seen[id] = now.ToString("o");
        Directory.CreateDirectory(Path.GetDirectoryName(SeenPath)!);
        File.WriteAllText(SeenPath, JsonSerializer.Serialize(seen));
    }
}

/// <summary>
/// <c>Delta.Agent.exe host</c>: Delta Host, run as the DeltaHost service (install-service.ps1 installs it beside Delta).
/// <c>host --repin</c> forgets the owner key it trusted, after an encryption reset; <c>host --repin robin</c>, another person's.
/// </summary>
public static class HostProgram
{
    public static readonly TimeSpan Every = TimeSpan.FromSeconds(3);

    public static async Task<int> RunAsync(string[] args)
    {
        var builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder(new Microsoft.Extensions.Hosting.HostApplicationBuilderSettings
        {
            Args = args, ContentRootPath = AppContext.BaseDirectory,
        });
        builder.Services.AddWindowsService(o => o.ServiceName = "DeltaHost");
        Delta.Agent.Supervisor.Keep(builder.Services);  // a loop that fails is started again instead of stopping Host
        var options = Microsoft.Extensions.Configuration.ConfigurationBinder.Get<Delta.Agent.DeltaOptions>(builder.Configuration.GetSection("Delta"))
            ?? new Delta.Agent.DeltaOptions();
        var folder = options.DataPath("host");
        var own = PrivateFolder(options);
        var untrusted = HostFolders.EnsurePrivate(own);
        MoveOwnState(folder, own);
        builder.Services.AddSingleton(sp =>
        {
            var log = sp.GetRequiredService<ILoggerFactory>().CreateLogger("DeltaHost");
            var ver = ReleaseUpdater.NormalizeVersion(typeof(HostProgram).Assembly.GetName().Version?.ToString());
            var install = Delta.Agent.DeltaOptions.OnThisServer();  // with its setup, which may say where Delta listens
            var healthUrl = HostEndpoints.LocalHub(install.Urls) + "/api/health";
            var releases = new ReleaseUpdater(own, options.DataDirectory, AppContext.BaseDirectory, healthUrl, ver, log);
            var people = new PeopleHost(Path.GetFullPath(options.DataDirectory), install.Urls, options.DataPath(install.AnthropicKeyFile),
                new WindowsServices(Path.Combine(AppContext.BaseDirectory, "Delta.Agent.exe")),
                url => ReleaseUpdater.WaitForHealthyAsync(url, TimeSpan.FromSeconds(60)), log);
            return new DeltaHost(new HostQueue(folder), WindowsHostActions.ForServer(log, options), Path.Combine(own, "owner.pin"), log, ver, releases, people);
        });
        if (args.Contains("--repin"))
        {
            using var once = builder.Build();
            once.Services.GetRequiredService<DeltaHost>().Repin(args.SkipWhile(a => a != "--repin").Skip(1).FirstOrDefault(Door.PersonId.IsValid));
            Console.WriteLine("Forgot the owner key Host trusted: the next request signed by an approved device pins the new one.");
            return 0;
        }
        builder.Services.AddHostedService<HostLoop>();
        using var app = builder.Build();
        if (untrusted.Count > 0)
        {
            app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("DeltaHost").LogWarning(
                "Deleted what someone other than Host or an administrator put in {Folder}: {Files}.", own, string.Join(", ", untrusted));
        }
        await app.RunAsync();
        return 0;
    }

    /// <summary>
    /// Where Host keeps what it trusts (owner.pin, seen.json): not in the queue's folder, which Delta writes, but beside it in
    /// one only Administrators and LocalSystem can (install-service.ps1 sets that), so Delta can't change the owner key Host
    /// checks requests against.
    /// </summary>
    public static string PrivateFolder(Delta.Agent.DeltaOptions options) => options.DataPath("host-private");

    /// <summary>
    /// Moves the owner key and the requests done from where Host kept them before (the queue's folder), once. Only what Host
    /// wrote there itself (owned by LocalSystem or Administrators) is moved: one Delta's account wrote, in the time between
    /// its update and Host's, is dropped (the owner key is then pinned again from the next request, as on a new server).
    /// </summary>
    public static void MoveOwnState(string queueFolder, string privateFolder)
    {
        Directory.CreateDirectory(privateFolder);
        foreach (var file in new[] { "owner.pin", "seen.json" })
        {
            var old = new FileInfo(Path.Combine(queueFolder, file));
            var now = Path.Combine(privateFolder, file);
            if (old.Exists || old.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                if (!File.Exists(now) && HostFolders.Trusted(old))
                {
                    File.Copy(old.FullName, now);
                }
                old.Delete();
            }
        }
    }

    private sealed class HostLoop(DeltaHost host, ILogger<HostLoop> log) : Microsoft.Extensions.Hosting.BackgroundService
    {
        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            log.LogInformation("Delta Host is running.");
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await host.PassAsync(DateTimeOffset.UtcNow, stoppingToken);
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    log.LogWarning(ex, "A round of requests failed; trying again shortly.");
                }
                await Task.Delay(Every, stoppingToken);
            }
        }
    }
}
