using Delta.Agent;
using Delta.Agent.Compartments;
using Delta.Agent.Data;
using Delta.Agent.Picture;
using Microsoft.EntityFrameworkCore;

namespace Delta.Workspaces.Spoke;

/// <summary>
/// The members of a shared workspace (docs/architecture/household.md, "Household"): a link to each one's Delta, beside the
/// link to the Delta of whoever runs it. Each has its own connection, token, pinned owner key, log and place in what it was
/// sent, so one whose Delta is off holds up nobody else, and what they may see and do is asked of the signed settings each
/// time (<see cref="WorkspaceSettings.AccessOf"/>). One added or removed while the workspace runs is taken up within seconds.
/// </summary>
/// <param name="services">The engine's, when it runs one: without it a member's Delta is connected, and has nothing to show.</param>
/// <param name="open">How a link is opened (<see cref="HubConnection"/>); a WebSocket when not given.</param>
public sealed class MemberLinks(WorkspaceInstance instance, WorkspaceSecrets secrets, WorkspaceIdentity identity, IServiceProvider services,
    ILoggerFactory logs, Func<string, string, PublishedFeed, IWorkspaceLink>? open = null) : Job
{
    private static readonly TimeSpan Every = TimeSpan.FromSeconds(5);

    private readonly ILogger _log = logs.CreateLogger<MemberLinks>();
    private readonly Dictionary<string, Running> _running = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _poked = new(0, 1);

    /// <summary>What one member's link was started with: a change starts it again.</summary>
    /// <param name="Token">Paired again, it's another: the old one is refused, and a link that was waits a minute to try again.</param>
    private sealed record Started(string Name, string Hub, string? OwnerCheck, string? Token);

    private sealed record Running(Started With, HubConnection Connection, HubLink Link, Publisher? Records, Action? Unhook)
    {
        public bool Ended => Link.ExecuteTask is { IsCompleted: true } || Records?.ExecuteTask is { IsCompleted: true };
    }

    /// <summary>What the members may see may have changed: their records are gone through now, not at the minute.</summary>
    public void Poke()
    {
        services.GetService<HouseDoers>()?.Settle();
        services.GetService<Publisher>()?.Poke();  // who it's shared with, said to its owner's Delta too
        try
        {
            _poked.Release();
        }
        catch (SemaphoreFullException)
        {
            // already poked
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        Tidy();
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                await ReconcileAsync(stoppingToken);
                if (await _poked.WaitAsync(Every, stoppingToken))
                {
                    foreach (var member in _running.Values)
                    {
                        member.Records?.Poke();
                    }
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // stopping
        }
        finally
        {
            foreach (var id in _running.Keys.ToList())
            {
                await StopAsync(id);
            }
        }
    }

    /// <summary>A link for each member there is now, and none for one there isn't.</summary>
    private async Task ReconcileAsync(CancellationToken ct)
    {
        Dictionary<string, Started> now;
        try
        {
            now = instance.Config.Members.Where(m => WorkspaceHub.NamePattern().IsMatch(m.Id)).DistinctBy(m => m.Id)
                .ToDictionary(m => m.Id, m => new Started(m.Name, m.Hub, m.OwnerCheck, secrets.Get(WorkspaceSecrets.HubTokenOf(m.Id))), StringComparer.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException)
        {
            _log.LogWarning("Couldn't read who its members are just now: {Why}", ex.Message);
            return;
        }
        foreach (var (id, running) in _running.ToList())
        {
            if (!now.TryGetValue(id, out var with) || with != running.With || running.Ended)
            {
                await StopAsync(id);
                if (with is null)
                {
                    Forget(id);
                    services.GetService<HouseDoers>()?.Settle();
                    services.GetService<Publisher>()?.Poke();
                    _log.LogInformation("{Name} isn't a member any more.", running.With.Name);
                }
            }
        }
        foreach (var (id, with) in now.Where(m => !_running.ContainsKey(m.Key)))
        {
            try
            {
                _running[id] = await StartAsync(id, with, ct);
                services.GetService<Publisher>()?.Poke();
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _log.LogError(ex, "Couldn't start the link to {Name}'s Delta; trying again.", with.Name);
            }
        }
    }

    private async Task<Running> StartAsync(string id, Started with, CancellationToken ct)
    {
        var folder = WorkspaceInstance.MemberFolder(id);
        var member = new Member(id, with.Name, () => instance.Settings.AccessOf(id));
        var store = new WorkspaceStore(instance, folder);
        var log = logs.CreateLogger($"{typeof(HubLink).FullName}.{id}");
        var connection = new HubConnection(instance, secrets, open, id);
        var cards = new CardSealer(instance, identity);

        Publisher? records = null;
        Action? unhook = null;
        if (services.GetService<Publisher>() is { } own && services.GetService<DeltaOptions>() is { } options)
        {
            records = new Publisher(options, services.GetRequiredService<Owners>(), services.GetServices<IProjector>(),
                new HubSink(connection, logs.CreateLogger<HubSink>()), logs.CreateLogger<Publisher>(), member.Access, folder, id);
            WorkspaceEngine.Wire(connection, records);
            own.Poked += records.Poke;  // whoever changed something, everyone's Delta hears of it now
            unhook = () => own.Poked -= records.Poke;
        }
        var link = new HubLink(instance, secrets, identity, store, () => null, [], log, connection)
        {
            Member = member,
            Cards = cards,
            Audits = new AuditSealer(instance, store, cards),  // what their Delta asked, for their devices alone
            Notes = services.GetService<Captures>() is { } captures ? new CaptureSink(captures) : null,
            Commands = services.GetService<CommandApplier>(),
            Calls = WorkspaceCalls.From(services, instance, identity, store, log, member),
            Changed = () => records?.Poke(),
            Setup = new WorkspaceSetup(instance, secrets, () => "running") { Identity = identity, Asker = id },
        };
        await link.StartAsync(ct);
        if (records is not null)
        {
            await records.StartAsync(ct);
        }
        _log.LogInformation("Connecting to {Name}'s Delta.", with.Name);
        return new Running(with, connection, link, records, unhook);
    }

    private async Task StopAsync(string id)
    {
        if (!_running.Remove(id, out var member))
        {
            return;
        }
        member.Unhook?.Invoke();
        await member.Link.StopAsync(CancellationToken.None);
        if (member.Records is { } records)
        {
            await records.StopAsync(CancellationToken.None);
            records.Dispose();
        }
        member.Link.Dispose();
        member.Connection.Dispose();
    }

    /// <summary>Someone who's no longer a member: what their Delta asked and was sent isn't kept.</summary>
    private void Forget(string id)
    {
        var folder = WorkspaceInstance.MemberFolder(id);
        using (var db = WorkspaceDb.Open(instance, folder))
        {
            db.Audit.ExecuteDelete();
            db.Outbox.ExecuteDelete();
            db.ReceivedNotes.ExecuteDelete();
            db.SealedAuditDays.ExecuteDelete();
        }
        services.GetService<SharedMoney>()?.Forget(id);
        services.GetService<HouseCalendars>()?.Forget(id);
        services.GetService<HouseTrips>()?.Forget(id);
        services.GetService<HouseDeliveries>()?.Forget(id);
        services.GetService<HousePeople>()?.Forget(id);
        services.GetService<HouseGoals>()?.Forget(id);
        if (services.GetService<DeltaOptions>() is { } options)
        {
            using var sent = PublishDb.Open(options, folder);
            sent.Published.ExecuteDelete();
            sent.PendingRecords.ExecuteDelete();
            sent.PendingBatches.ExecuteDelete();
            sent.Progress.ExecuteDelete();
        }
    }

    /// <summary>As it starts, before any is open: the folders of those removed since.</summary>
    private void Tidy()
    {
        try
        {
            services.GetService<SharedMoney>()?.Keep([.. instance.Config.Members.Select(m => m.Id)]);
            services.GetService<HouseCalendars>()?.Keep([.. instance.Config.Members.Select(m => m.Id)]);
            services.GetService<HouseTrips>()?.Keep([.. instance.Config.Members.Select(m => m.Id)]);
            services.GetService<HouseDeliveries>()?.Keep([.. instance.Config.Members.Select(m => m.Id)]);
            services.GetService<HousePeople>()?.Keep([.. instance.Config.Members.Select(m => m.Id)]);
            services.GetService<HouseGoals>()?.Keep([.. instance.Config.Members.Select(m => m.Id)]);
        }
        catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException)
        {
            _log.LogWarning("Couldn't check whose accounts and calendars are shared here: {Why}", ex.Message);
        }
        var root = instance.PathOf("members");
        if (!Directory.Exists(root))
        {
            return;
        }
        try
        {
            var members = instance.Config.Members.Select(m => m.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var folder in Directory.GetDirectories(root).Where(f => !members.Contains(Path.GetFileName(f))))
            {
                Directory.Delete(folder, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            _log.LogWarning("Couldn't clear what's left of a removed member: {Why}", ex.Message);
        }
    }
}
