using System.Globalization;

namespace Delta.Agent;

/// <summary>
/// Fetches from each health source that's connected and on: every two hours, and when the user asks. A source is fetched once
/// at a time, whoever asks. How it went is on its <see cref="HealthConnectorState"/>.
/// </summary>
public sealed class HealthSync(HealthStore health, IEnumerable<IHealthConnector> connectors, ILogger<HealthSync> log) : Job
{
    /// <summary>The furthest back a source is asked: its first time, or after a long while off.</summary>
    public const int MostDays = 30;

    /// <summary>One that takes longer hangs.</summary>
    private static readonly TimeSpan Longest = TimeSpan.FromMinutes(15);

    private readonly Dictionary<string, Task> _running = [];
    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _stop = new();

    public IReadOnlyList<IHealthConnector> Connectors { get; } = [.. connectors];

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Delay(TimeSpan.FromMinutes(3), stoppingToken);
        while (!stoppingToken.IsCancellationRequested)
        {
            foreach (var connector in Connectors.Where(c => c.Unavailable.Length == 0 && health.Enabled(c.Name)))
            {
                await Start(connector).WaitAsync(stoppingToken);
            }
            await Task.Delay(TimeSpan.FromHours(2), stoppingToken);
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await _stop.CancelAsync();
        await base.StopAsync(cancellationToken);
    }

    public bool Syncing(string name)
    {
        lock (_gate)
        {
            return _running.TryGetValue(name, out var task) && !task.IsCompleted;
        }
    }

    /// <summary>Fetches from it now, or joins the fetch that's on. Never fails: what went wrong is kept as its last error.</summary>
    public Task Start(IHealthConnector connector)
    {
        lock (_gate)
        {
            return _running.TryGetValue(connector.Name, out var task) && !task.IsCompleted ? task
                : _running[connector.Name] = Task.Run(() => RunAsync(connector));
        }
    }

    /// <summary>How many days to ask for: a few, as a night's sleep can come late; everything missed since the last time.</summary>
    public static int Lookback(DateTimeOffset? last, DateTimeOffset now) =>
        last is { } at ? Math.Clamp((int)Math.Ceiling((now - at).TotalDays) + 2, 3, MostDays) : MostDays;

    /// <summary>The days to ask for, newest first: the last few, and those it didn't answer for before.</summary>
    public static IReadOnlyList<DateOnly> Days(HealthConnectorState? state, DateTimeOffset now)
    {
        var today = DateOnly.FromDateTime(now.LocalDateTime);
        var missed = (state?.Cursor ?? "").Split(',').Select(d => DateOnly.TryParseExact(d, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ? day : default)
            .Where(d => d > today.AddDays(-MostDays) && d <= today);
        return [.. Enumerable.Range(0, Lookback(state?.LastSync, now)).Select(i => today.AddDays(-i)).Union(missed).OrderDescending()];
    }

    private async Task RunAsync(IHealthConnector connector)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        limit.CancelAfter(Longest);
        try
        {
            var now = DateTimeOffset.Now;
            var days = Days(health.Connector(connector.Name), now);
            var got = await connector.SyncAsync(days, limit.Token);
            // What it didn't answer for is kept, and asked for again next time however long ago it was.
            health.UpdateConnectorState(connector.Name, lastSync: now, cursor: string.Join(',', got.Missed.Select(d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))),
                error: got.Missed.Count == 0 ? null : $"{connector.Title} didn't answer for {got.Missed.Count} of {days.Count} days. They're asked for again next time.");
            log.LogInformation("{Source} synced {Count} record(s), {Missed} day(s) missed.", connector.Title, got.Count, got.Missed.Count);
        }
        catch (Exception ex)
        {
            if (_stop.IsCancellationRequested)
            {
                return;
            }
            log.LogWarning(ex, "{Source} sync failed.", connector.Title);
            health.UpdateConnectorState(connector.Name, error: ex is OperationCanceledException ? "It didn't answer in time." : ex.Message);
        }
    }
}
