using Microsoft.Data.Sqlite;

namespace Delta.Agent;

/// <summary>
/// A workspace's travel notices (docs/orchestrator.md, "Attention"): a booking an email moved or cancelled, and a flight's
/// status changing (the gate, a delay, cancelled), on its own bookings. It shows none of them itself: each goes to Delta as a
/// notification candidate (<see cref="Picture.OutboxProjector"/>), and Delta's caps, quiet hours and mutes decide. One soon
/// (a booking within 12 hours, a flight leaving within 12) asks to interrupt, as Delta's own did. Runs only in a workspace;
/// Delta's own engine has <see cref="Proactive"/> do the same.
/// </summary>
public sealed class TravelNotices : BackgroundService
{
    public static readonly TimeSpan Every = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan Soon = TimeSpan.FromHours(12);

    private readonly Itineraries _itineraries;
    private readonly FlightStatus _flights;
    private readonly Outbox _outbox;
    private readonly ILogger<TravelNotices> _log;

    public TravelNotices(Itineraries itineraries, FlightStatus flights, Outbox outbox, ILogger<TravelNotices> log) =>
        (_itineraries, _flights, _outbox, _log) = (itineraries, flights, outbox, log);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                Pass(DateTimeOffset.Now);
            }
            catch (Exception ex) when (ex is SqliteException or IOException or Microsoft.EntityFrameworkCore.DbUpdateException)
            {
                _log.LogWarning(ex, "Travel notices failed; trying again shortly.");
            }
            await Task.Delay(Every, stoppingToken);
        }
    }

    /// <summary>One round: the candidates it handed Delta.</summary>
    public int Pass(DateTimeOffset now)
    {
        var handed = 0;
        foreach (var change in _itineraries.PendingChanges())
        {
            _outbox.Add(change.Starts - now < Soon ? NotificationKind.Interrupt : NotificationKind.Nudge, change.Title, change.Message, $"booking-change-{change.Id}");
            _itineraries.ChangeSent(change.Id);
            handed++;
        }
        foreach (var f in _itineraries.Bookings(now.AddDays(-2)).Where(b => b.Kind == BookingKind.Flight && b.Status != BookingStatus.Cancelled))
        {
            if (f.StartsAt is not { } departs || now < departs.AddHours(-36) || f.EndsAt is { } end && now > end.AddHours(6)
                || _flights.Untold(f.Id) is not (var before, var status))
            {
                continue;  // not now, or nothing new heard
            }
            if (FlightStatus.Change(before, status) is not { } change || FlightStatus.Landed(status))
            {
                continue;  // nothing to say (they know they've landed)
            }
            _outbox.Add(departs - now < Soon ? NotificationKind.Interrupt : NotificationKind.Nudge, $"{f.FlightNumber ?? f.Title}: {change}",
                $"{f.Title}, {f.FromPlace} → {f.ToPlace}: {change}." + (status.Summary.Length > 0 ? $" {status.Summary}" : ""),
                $"flight-{f.Id}-{status.Updated.ToUnixTimeSeconds()}");
            handed++;
        }
        return handed;
    }
}
