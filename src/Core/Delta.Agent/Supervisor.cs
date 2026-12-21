namespace Delta.Agent;

/// <summary>
/// Keeps Delta's background loops running. An error that escapes one of them (mail, briefs, the watchtower, …) used to
/// stop the whole host; Windows saw a clean stop and didn't restart it, so Delta stayed down until someone noticed.
/// Now the host leaves the others running (Program sets <see cref="BackgroundServiceExceptionBehavior.Ignore"/>, and the
/// host logs the error) and this starts the failed loop again a minute later. One that fails again within the hour waits
/// twice as long each time (up to an hour), so a loop that can't run doesn't spin.
/// </summary>
public sealed class Supervisor(IServiceProvider services, ILogger<Supervisor> log) : BackgroundService
{
    /// <summary>
    /// The rule for every program here (Delta, each workspace, Delta Host): a loop that fails leaves the others running and is
    /// started again. A workspace without it stopped whole on one loop's timeout, and Windows, seeing a clean stop, left it down.
    /// </summary>
    public static void Keep(IServiceCollection services)
    {
        services.Configure<HostOptions>(o => o.BackgroundServiceExceptionBehavior = BackgroundServiceExceptionBehavior.Ignore);
        services.AddHostedService<Supervisor>();
    }

    private static readonly TimeSpan First = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan Longest = TimeSpan.FromHours(1);

    /// <summary>A failed loop: when to start it next (null once started), how long it waited, when it was last started.</summary>
    private sealed record Retry(DateTimeOffset? Next, TimeSpan Wait, DateTimeOffset? Restarted);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var failed = new Dictionary<BackgroundService, Retry>();
        while (!stoppingToken.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken);
            var now = DateTimeOffset.Now;
            // Resolved here, not in the constructor: the host's hosted services include this one.
            foreach (var service in services.GetServices<IHostedService>().OfType<BackgroundService>().Distinct())
            {
                if (ReferenceEquals(service, this))
                {
                    continue;
                }
                var name = service.GetType().Name;
                failed.TryGetValue(service, out var retry);
                // Cancelled counts too: nobody stops one loop alone, so it's a request that ran out of time and got away.
                if (service.ExecuteTask is not { IsCompleted: true, IsCompletedSuccessfully: false } task)
                {
                    if (retry?.Restarted is { } restarted && now - restarted > Longest)
                    {
                        failed.Remove(service);  // ran an hour without failing: a later failure starts over at a minute
                    }
                    continue;
                }
                if (retry is null || retry.Next is null)
                {
                    // Newly failed (or failed again after a restart): schedule the restart.
                    var wait = retry?.Restarted is { } last && now - last < Longest
                        ? TimeSpan.FromTicks(Math.Min(retry.Wait.Ticks * 2, Longest.Ticks))
                        : First;
                    failed[service] = retry = new Retry(now + wait, wait, retry?.Restarted);
                    log.LogError(task.Exception?.GetBaseException(), "{Service} stopped on an error; starting it again in {Wait}.", name, wait);
                }
                if (now < retry.Next)
                {
                    continue;
                }
                failed[service] = retry with { Next = null, Restarted = now };
                try
                {
                    await service.StartAsync(stoppingToken);
                    log.LogInformation("{Service} started again.", name);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    log.LogError(ex, "{Service} couldn't be started again.", name);
                }
            }
        }
    }
}
