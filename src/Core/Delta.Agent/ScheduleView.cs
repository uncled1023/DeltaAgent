using System.Globalization;
using System.Text.Json.Nodes;

namespace Delta.Agent;

/// <summary>
/// Everything you're doing over the next days, by day: the calendar (all-day events and ones without a place too),
/// appointments and plans from email, texts and voicemail, and a trip's flights, check-ins and check-outs. Each thing
/// once: a calendar event that is a booking (Gmail's entry for a reservation) shows as the booking. At least
/// <c>days</c> days, and on until there are at least <c>items</c> things (up to 90 days, or <c>days</c> if longer), so a quiet fortnight still shows
/// what's next. Days with nothing on them, today included, aren't shown.
/// </summary>
public sealed class ScheduleView(CalendarReader calendar, Itineraries itineraries, SourceLinks links, DeltaOptions options,
    Delta.Agent.Picture.Others? others = null, Delta.Agent.Picture.MatchTokens? tokens = null, Delta.Agent.Picture.CalendarShares? shares = null,
    Delta.Agent.Picture.TripShares? trips = null)
{
    private readonly TimeZoneInfo _zone = TimeZoneInfo.FindSystemTimeZoneById(options.You.TimeZone);

    private sealed record Entry(DateTime Start, bool AllDay, JsonObject Item);

    public async Task<JsonObject> DaysAsync(int days, int items, CancellationToken ct)
    {
        var now = TimeZoneInfo.ConvertTime(DateTimeOffset.Now, _zone).DateTime;
        var today = now.Date;
        var end = today.AddDays(Math.Max(days, 90));
        var entries = new List<Entry>();

        // Every workspace's (a Sealed one's read "Work flight" and "Busy (Work)").
        var bookings = itineraries.Once(itineraries.Bookings(calendar.Instant(today)).Concat(others?.Bookings(calendar.Instant(today)) ?? []))
            .Where(b => b.StartsAt is not null || b.EndsAt is not null)
            .ToList();
        var seenAt = trips?.Seen();
        foreach (var b in bookings)
        {
            var start = Local(b.StartsAt ?? b.EndsAt!.Value);
            var timed = b.Start is { HasTime: true };
            switch (b.Kind)
            {
                case BookingKind.Hotel:
                    Add(start, !timed, Item(b, $"Check in · {b.Title}", timed ? start : null, b.Address));
                    if (b.EndsAt is { } outAt && b.End is { HasTime: true })
                    {
                        Add(Local(outAt), false, Item(b, $"Check out · {b.Title}", Local(outAt), b.Address));
                    }
                    break;
                case BookingKind.Car:
                    Add(start, !timed, Item(b, $"Pick up · {b.Title}", timed ? start : null, b.Address.Length > 0 ? b.Address : b.FromPlace));
                    if (b.EndsAt is { } back && b.End is { HasTime: true })
                    {
                        Add(Local(back), false, Item(b, $"Return · {b.Title}", Local(back), b.Address.Length > 0 ? b.Address : b.FromPlace));
                    }
                    break;
                case BookingKind.Flight or BookingKind.Train or BookingKind.Bus:
                    Add(start, !timed, Item(b, b.Title, timed ? start : null,
                        string.Join(" → ", new[] { b.FromPlace, b.ToPlace }.Where(p => p.Length > 0)), b.EndsAt is { } arrive ? Local(arrive) : null));
                    break;
                default:
                    Add(start, !timed, Item(b, b.Title, timed ? start : null, b.Address, b.EndsAt is { } until ? Local(until) : null));
                    break;
            }
        }

        var seen = shares?.Seen();
        foreach (var e in CalendarEvent.Join(await calendar.EventsAsync(today, end, ct), others?.Events(today, end) ?? [], tokens is null ? null : tokens.Title))
        {
            var start = calendar.Instant(e.Start);
            if (bookings.Any(b => itineraries.IsEvent(b, e, start)))
            {
                continue;  // shown as the booking
            }
            var item = new JsonObject
            {
                ["title"] = e.Title,
                ["kind"] = "calendar",
                ["source"] = "calendar",
                ["time"] = e.AllDay ? "All day" : Clock(e.Start),
                ["end"] = e.AllDay || e.End <= e.Start ? "" : Clock(e.End),
                ["location"] = e.Location,
                // Another workspace's event has no link here (its calendar is that workspace's) and says which it is.
                ["link"] = e.Calendar.StartsWith("workspace:", StringComparison.Ordinal) ? null : SourceLinks.Calendar(start, e.Title),
                ["workspace"] = e.InWorkspace(options.House),
                ["gid"] = e.Gid,
                ["hidden"] = e.Hidden?.DeepClone(),
                ["seen"] = seen?.Invoke(e.Gid),  // one of the user's own, on a calendar they share: what the others see of it
                ["card"] = e.Card,  // a Sealed workspace's: the device opens it for the title
                ["past"] = !e.AllDay && (e.End > e.Start ? e.End : e.Start) < now,
            };
            Add(e.Start, e.AllDay, item);
        }

        var result = new JsonArray();
        var shown = 0;
        var through = end.AddDays(-1);  // the last day fully covered
        var byDay = entries.Where(x => x.Start >= today && x.Start < end).GroupBy(x => x.Start.Date).ToDictionary(g => g.Key, g => g.ToList());
        foreach (var (date, dayEntries) in byDay.OrderBy(d => d.Key))
        {
            if (date >= today.AddDays(days) && shown >= items)
            {
                through = date.AddDays(-1);  // the minimum days and enough things: covered up to here
                break;
            }
            shown += dayEntries.Count;
            result.Add(new JsonObject
            {
                ["date"] = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                ["label"] = date == today ? "Today" : date == today.AddDays(1) ? "Tomorrow" : date.ToString("dddd, MMM d", CultureInfo.InvariantCulture),
                ["items"] = new JsonArray([.. dayEntries.OrderBy(x => !x.AllDay).ThenBy(x => x.Start).Select(x => (JsonNode)x.Item)]),
            });
        }
        return new JsonObject
        {
            ["days"] = result,
            // The range it covered (what "nothing found" means, and where "look further" goes on from).
            ["from"] = today.ToString("ddd MMM d", CultureInfo.InvariantCulture),
            ["to"] = through.ToString("ddd MMM d", CultureInfo.InvariantCulture),
            ["covered"] = (through - today).Days + 1,
        };

        void Add(DateTime start, bool allDay, JsonObject item) => entries.Add(new Entry(allDay ? start.Date : start, allDay, item));

        JsonObject Item(Booking b, string title, DateTime? at, string location, DateTime? until = null) => new()
        {
            ["title"] = title,
            ["kind"] = b.Kind.Name(),
            ["source"] = b.Source.Name(),
            ["bookingId"] = b.Id == 0 ? null : b.Id,
            ["bookingKey"] = b.Key,  // another workspace's: its global id
            ["seen"] = b.Theirs is { } theirs ? $"{theirs.Name}'s, shared with you" : seenAt?.One(b),  // one of the user's own: who sees it at home
            ["time"] = at is { } t ? Clock(t) : "All day",
            ["end"] = until is { } u && at is { } s && u > s && u.Date == s.Date ? Clock(u) : "",
            ["location"] = location,
            ["link"] = links.For(b),
            // A Sealed workspace's: the device opens its card, and its title takes the place of cardFor ("Work hotel").
            ["card"] = b.Card,
            ["cardFor"] = b.Card is null ? null : b.Title,
            ["past"] = at is { } p && (until is { } u2 && u2 > p ? u2 : p) < now,
        };
    }

    private DateTime Local(DateTimeOffset at) => TimeZoneInfo.ConvertTime(at, _zone).DateTime;

    private static string Clock(DateTime t) => t.ToString("h:mm tt", CultureInfo.InvariantCulture);
}
