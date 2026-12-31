using System.Net.NetworkInformation;
using Delta.Agent;
using Delta.Door;
using Delta.Installing;
using Microsoft.Extensions.Logging;

namespace Delta.Host;

/// <summary>The machine's services, as Host uses them for people (<see cref="WindowsServices"/>; the tests run processes).</summary>
public interface IServices : IServiceControl
{
    /// <summary>Delta's app with these arguments, as a service with an account of its own. Not started.</summary>
    void Install(string service, string arguments, string title, string description);

    /// <summary>Stops it, and it's gone.</summary>
    void Delete(string service);
}

/// <summary>Someone with a Delta of their own on this server, as Host sees it.</summary>
public sealed record HostedPerson(string Id, string Name, string State);

/// <summary>
/// Adds and removes people (docs/architecture/household.md). Each has a folder only their own Delta's account can use, and a
/// service that runs their Delta. The first one added also opens the front door: Delta moves to an address of this machine
/// only, and the door takes the public one. Removing the last closes it again. Adding someone either works whole or is
/// undone.
/// </summary>
/// <param name="data">The install's data folder.</param>
/// <param name="publicUrls">Where Delta listens while there's no door.</param>
/// <param name="modelKey">Delta's model key, which every person's Delta reads.</param>
/// <param name="healthy">Whether the Delta (or door) at this address answers, given a while.</param>
public sealed class PeopleHost(string data, string publicUrls, string modelKey, IServices services, Func<string, Task<bool>> healthy, ILogger log)
{
    public const string Primary = ServerServices.Delta;
    public const string Door = DoorProgram.Service;
    public const string Prefix = ServerServices.PersonPrefix;

    /// <summary>Where a removed person's folder is kept. Not an id anyone can have.</summary>
    private const string Removed = "_removed";

    /// <summary>Addresses for everyone's Delta: clear of Delta's own usual port and the message bridge's.</summary>
    private const int FirstPort = 5201, LastPort = 5399;

    private string People => Path.Combine(data, "people");

    /// <summary>The plan Host made. One that somebody else wrote is refused: it decides who gets whose calls.</summary>
    private DoorPlan? Plan()
    {
        var path = DoorPlan.PathIn(data);
        HostFolders.NotALink(DoorPlan.Folder(data));
        if (File.Exists(path) && !HostFolders.Trusted(new FileInfo(path)))
        {
            throw new InvalidOperationException($"{path} wasn't written by Delta Host or an administrator: remove it.");
        }
        return DoorPlan.Load(data);
    }

    public IReadOnlyList<HostedPerson> List() =>
        [.. (Plan()?.People ?? []).Select(p => new HostedPerson(p.Id, p.Name, services.State(Prefix + p.Id) ?? "missing"))];

    /// <summary>Everyone who has a Delta here.</summary>
    public IReadOnlyList<DoorPerson> Here() => Plan()?.People ?? [];

    /// <summary>Where their Delta leaves what their own devices ask of Host.</summary>
    public string QueueOf(string id) => Path.Combine(DoorPlan.PersonFolder(data, id), "host");

    /// <summary>Their workspaces' services on this server.</summary>
    private IEnumerable<string> WorkspacesOf(string id) => services.Named($"{WorkspaceServices.Prefix}{id}.");

    /// <summary>
    /// What a workspace of theirs uses of the install's: the model key and the plan with their daily limit to read, and where
    /// what they used today is kept. Not their Delta's folder, nor the message bridge's key.
    /// </summary>
    public void ShareWorkspace(string id, string service)
    {
        if (File.Exists(modelKey))
        {
            FolderAccess.Allow(modelKey, service, FolderAccess.Read);
        }
        FolderAccess.Allow(DoorPlan.Folder(data), service, FolderAccess.Read);
        var usage = DailyLimit.Folder(data, id);
        FolderAccess.Own(usage, (Prefix + id, FolderAccess.Change));
        foreach (var each in WorkspacesOf(id).Append(service).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            FolderAccess.Allow(usage, each, FolderAccess.Change);
        }
    }

    public async Task AddAsync(string id, string name, string invitationHash, CancellationToken ct, long? dailyTokens = null)
    {
        var before = Plan();
        var folder = DoorPlan.PersonFolder(data, id);
        if (before?.Find(id) is not null || services.State(Prefix + id) is not null)
        {
            throw new InvalidOperationException($"{id} is on this server already.");
        }
        if (Directory.Exists(folder))
        {
            throw new InvalidOperationException($"There's a folder for {id} already ({folder}). Choose another id, or move it away first.");
        }
        var ports = FreePorts(before);
        string Address() => $"http://127.0.0.1:{ports.Dequeue()}";
        var after = before ?? new DoorPlan(publicUrls, Address(), []);
        var person = new DoorPerson(id, name, Address(), dailyTokens);
        after = after with { People = [.. after.People, person] };

        // What undoes each step, the last one first.
        var undo = new Stack<(string What, Func<Task> Do)>();
        try
        {
            FolderAccess.Own(People);
            undo.Push(("their folder", () => FolderSwap.DeleteAsync(folder)));
            FolderAccess.Own(folder, (Prefix + id, FolderAccess.Change));
            FolderAccess.OwnQueue(QueueOf(id), Prefix + id);
            FolderAccess.Own(DailyLimit.Folder(data, id), (Prefix + id, FolderAccess.Change));
            new Invitation(folder).Keep(invitationHash, DateTimeOffset.UtcNow);

            var moved = false;
            undo.Push(("Delta's address", () => moved ? RestartAsync(before?.Primary ?? HostEndpoints.LocalHub(publicUrls)) : Task.CompletedTask));
            undo.Push(("the front door's plan", () => { Write(before); return Task.CompletedTask; }));
            Write(after);

            undo.Push(("their Delta", () => { services.Delete(Prefix + id); return Task.CompletedTask; }));
            InstallPerson(id);
            services.Start(Prefix + id);
            await AnswersAsync(person.Url, $"{name}'s Delta");
            ct.ThrowIfCancellationRequested();

            if (before is null)
            {
                moved = true;
                await RestartAsync(after.Primary);
                undo.Push(("the front door", () => { services.Delete(Door); return Task.CompletedTask; }));
                InstallDoor();
                services.Start(Door);
                await AnswersAsync(HostEndpoints.LocalHub(after.Public), "The front door");
            }
            log.LogInformation("Added {Id}, with a Delta of their own at {Url}.", id, person.Url);
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Couldn't add {Id}; undoing what was done.", id);
            var left = new List<string>();
            foreach (var (what, back) in undo)
            {
                try
                {
                    await back();
                }
                catch (Exception e)
                {
                    log.LogError(e, "Couldn't undo {What}.", what);
                    left.Add(what);
                }
            }
            throw new InvalidOperationException(left.Count == 0 ? $"{ex.Message} Nothing was changed."
                : $"{ex.Message} This couldn't be undone: {string.Join(", ", left)}.", ex);
        }
    }

    /// <summary>
    /// They can't get in from now on: their Delta stops and its service goes. Their folder is kept, where only Administrators
    /// can open it.
    /// </summary>
    public async Task RemoveAsync(string id)
    {
        var before = Plan();
        if (before?.Find(id) is null)
        {
            throw new InvalidOperationException($"{id} isn't on this server.");
        }
        var after = before with { People = [.. before.People.Where(p => p.Id != id)] };
        Write(after.People.Count > 0 ? after : null);
        services.Delete(Prefix + id);
        var workspaces = WorkspacesOf(id).ToList();
        foreach (var service in workspaces)
        {
            services.Delete(service);
        }
        if (after.People.Count == 0)
        {
            services.Delete(Door);
            await RestartAsync(HostEndpoints.LocalHub(before.Public));
        }
        var folder = DoorPlan.PersonFolder(data, id);
        if (Directory.Exists(folder))
        {
            HostFolders.NotALink(folder);
            FolderAccess.Own(Path.Combine(People, Removed));
            var kept = Path.Combine(People, Removed, $"{id}-{DateTime.UtcNow:yyyyMMddHHmmss}");
            await FolderSwap.MoveAsync(folder, kept);
            // With their workspaces': whichever have a folder, a service or not (one removed before keeps its data).
            var theirs = Path.Combine(data, "workspaces");
            foreach (var each in Directory.Exists(theirs) ? Directory.GetDirectories(theirs, $"{id}.*") : [])
            {
                HostFolders.NotALink(each);
                var into = Path.Combine(kept, "workspaces", WorkspaceServices.Split(Path.GetFileName(each)).Name);
                Directory.CreateDirectory(Path.GetDirectoryName(into)!);
                await FolderSwap.MoveAsync(each, into);
                FolderAccess.Own(into);
            }
            FolderAccess.Own(kept);
            log.LogInformation("Removed {Id}; their data is kept in {Folder}.", id, kept);
        }
    }

    /// <summary>A new invitation in place of the one before (it expired, or the link was lost).</summary>
    public void Invite(string id, string invitationHash)
    {
        if (Plan()?.Find(id) is null)
        {
            throw new InvalidOperationException($"{id} isn't on this server.");
        }
        var folder = DoorPlan.PersonFolder(data, id);
        HostFolders.NotALink(folder);
        new Invitation(folder).Keep(invitationHash, DateTimeOffset.UtcNow);
    }

    /// <summary>How many tokens a day they may use from now on (null: no limit). Their Delta reads it with each call.</summary>
    public void Limit(string id, long? dailyTokens)
    {
        var plan = Plan();
        if (plan?.Find(id) is null)
        {
            throw new InvalidOperationException($"{id} isn't on this server.");
        }
        Write(plan with { People = [.. plan.People.Select(p => p.Id == id ? p with { DailyTokens = dailyTokens } : p)] });
    }

    /// <summary>
    /// Once as Host starts: finishes what stopping in the middle left (the plan says what should be there), and gives each
    /// person's Delta what the machine shares again (an install sets those folders' access anew).
    /// </summary>
    public async Task RepairAsync()
    {
        var plan = Plan();
        foreach (var service in services.Named(Prefix).Where(s => plan?.Find(s[Prefix.Length..]) is null).ToList())
        {
            log.LogWarning("Removing {Service}: nobody in the front door's plan has it. Its data stays.", service);
            services.Delete(service);
        }
        foreach (var service in services.Named(WorkspaceServices.Prefix)
            .Where(s => WorkspaceServices.Split(s[WorkspaceServices.Prefix.Length..]).Person is { Length: > 0 } of && plan?.Find(of) is null).ToList())
        {
            log.LogWarning("Removing {Service}: whoever had it isn't on this server any more. Its data stays.", service);
            services.Delete(service);
        }
        if (plan is null)
        {
            if (services.State(Door) is not null)
            {
                log.LogWarning("Closing the front door: there's no plan for it.");
                services.Delete(Door);
                await RestartAsync(HostEndpoints.LocalHub(publicUrls));
            }
            return;
        }
        ShareDoor(plan);
        foreach (var person in plan.People)
        {
            if (services.State(Prefix + person.Id) is null)
            {
                log.LogWarning("Putting back {Id}'s Delta: its service was missing.", person.Id);
                InstallPerson(person.Id);
                services.Start(Prefix + person.Id);
            }
            else
            {
                Share(person.Id);
            }
            FolderAccess.OwnQueue(QueueOf(person.Id), Prefix + person.Id);
            FolderAccess.Own(DailyLimit.Folder(data, person.Id), (Prefix + person.Id, FolderAccess.Change));
            foreach (var service in WorkspacesOf(person.Id).ToList())
            {
                ShareWorkspace(person.Id, service);
            }
        }
        if (services.State(Door) is null)
        {
            log.LogWarning("Opening the front door: its service was missing.");
            await RestartAsync(plan.Primary);
            InstallDoor();
            services.Start(Door);
        }
    }

    private void InstallPerson(string id)
    {
        services.Install(Prefix + id, $"--Delta:Person={id}", $"Delta for {id}", "Another person's Delta on this server: their own chats, memory and settings.");
        Share(id);
    }

    private void InstallDoor() =>
        services.Install(Door, "door", "Delta front door", "Passes each call to the Delta of whoever it's from.");

    /// <summary>What a person's Delta uses of the install's: the model key and the updates to read, and the GPU's queue.</summary>
    private void Share(string id)
    {
        var service = Prefix + id;
        if (File.Exists(modelKey))
        {
            FolderAccess.Allow(modelKey, service, FolderAccess.Read);
        }
        if (Directory.Exists(Path.Combine(data, "updates")))
        {
            FolderAccess.Allow(Path.Combine(data, "updates"), service, FolderAccess.Read);
        }
        FolderAccess.Allow(Directory.CreateDirectory(Path.Combine(data, "machine")).FullName, service, FolderAccess.Change);
    }

    /// <summary>The door's plan and key: every Delta and the door read them, and only Host changes them.</summary>
    private void ShareDoor(DoorPlan plan) =>
        FolderAccess.Own(DoorPlan.Folder(data), [.. plan.People.SelectMany(p => WorkspacesOf(p.Id).Prepend(Prefix + p.Id)).Prepend(Door).Prepend(Primary).Select(s => (s, FolderAccess.Read))]);

    /// <summary>The plan as it is from now on; null: there's no door.</summary>
    private void Write(DoorPlan? plan)
    {
        if (plan is null)
        {
            File.Delete(DoorPlan.PathIn(data));
            return;
        }
        ShareDoor(plan);
        plan.Save(data);
    }

    private async Task RestartAsync(string url)
    {
        services.Stop(Primary);
        services.Start(Primary);
        await AnswersAsync(url, "Delta");
    }

    private async Task AnswersAsync(string url, string who)
    {
        if (!await healthy(url + "/api/health"))
        {
            throw new InvalidOperationException($"{who} didn't answer at {url}.");
        }
    }

    private static Queue<int> FreePorts(DoorPlan? plan)
    {
        var taken = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Select(l => l.Port)
            .Concat((plan?.People.Select(p => p.Url).Append(plan.Primary) ?? []).Select(u => new Uri(u).Port)).ToHashSet();
        var free = Enumerable.Range(FirstPort, LastPort - FirstPort + 1).Where(p => !taken.Contains(p)).Take(2).ToList();
        return free.Count == 2 ? new Queue<int>(free) : throw new InvalidOperationException($"No free port from {FirstPort} to {LastPort}.");
    }
}
