using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Delta.Agent.Data.Conversion;

/// <summary>The bookings area's old tables (an engine's): bookings and what was read for them, flights, calendar kinds.</summary>
internal static class OldBookings
{
    public static StoredBooking Booking(OldRow r)
    {
        var title = r.Text("title");
        return new StoredBooking
        {
            Id = r.Long("id"), Key = r.Text("key"), Kind = r.Enum<BookingKind>("kind"), Status = r.Enum<BookingStatus>("status"),
            Provider = r.Text("provider"), Title = title, NormTitle = (r.Has("norm_title") ? r.TextOrNull("norm_title") : null) ?? Itineraries.NormTitle(title),
            Confirmation = r.Text("confirmation"), FlightNumber = r.TextOrNull("flight_number"),
            Start = Wall(r, "start"), End = Wall(r, "end"),
            // 0 was an open-dated ticket (a pass for any day): no time at all now.
            StartsAt = r.Long("start_utc") is var start and not 0 ? DateTimeOffset.FromUnixTimeMilliseconds(start) : null,
            EndsAt = r.InstantOrNull("end_utc"),
            FromPlace = r.Text("from_place"), ToPlace = r.Text("to_place"), Address = r.Text("address"), Details = r.Text("details"),
            Account = r.Text("account"), MessageId = r.Text("message_id"), ThreadId = r.Text("thread_id"), Updated = r.Instant("updated"),
            Source = r.Has("source") ? r.Enum<BookingSource>("source") : BookingSource.Email,
            YourFields = r.Has("user_fields") ? Yours(r.TextOrNull("user_fields")) : BookingFields.None,
        };
    }

    /// <summary>A booked wall time ("2026-12-16T19:00", a day, with an offset the old reader sometimes kept); "" is none.</summary>
    private static WallTime? Wall(OldRow r, string column) => r.TextOrNull(column) switch
    {
        null or "" => null,
        var s => WallTime.Parse(s) ?? throw new ConversionException("bookings", column, $"not a time: {s}"),
    };

    /// <summary>The fields you changed by hand, as the old ",from_place,title," list.</summary>
    private static BookingFields Yours(string? fields)
    {
        var yours = BookingFields.None;
        foreach (var name in (fields ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            yours |= EnumText.Parse<BookingFields>(name) ?? throw new ConversionException("bookings", "user_fields", $"not a field: {name}");
        }
        return yours;
    }

    public static BookingChange Change(OldRow r) => new()
    {
        Id = r.Long("id"), Starts = r.Instant("start_utc"), Title = r.Text("title"), Message = r.Text("message"),
        Created = r.Instant("created"), Sent = r.Bool("sent"),
    };

    public static TrackedFlight Flight(OldRow r) => new()
    {
        BookingId = r.Long("booking_id"),
        Heard = new FlightState(r.Enum<FlightStage>("status"), r.Text("gate"), r.Text("terminal"), r.Text("departs"), r.Text("arrives"),
            r.Text("summary"), r.Enum<FlightNews>("source"), r.Instant("updated")),
    };

    public static CalendarKind CalendarKind(OldRow r) => new() { Hash = r.Text("hash"), Kind = r.Enum<BookingKind>("kind"), Read = r.Instant("read") };

    public static TripTake TripTake(OldRow r)
    {
        var notes = new List<TripNote>();
        using var json = JsonDocument.Parse(r.Text("notes"));
        foreach (var n in json.RootElement.EnumerateArray())
        {
            string? Text(string name) => n.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            notes.Add(new TripNote(
                EnumText.Parse<TripNoteKind>(Text("kind")) ?? throw new ConversionException("trip_takes", "notes", $"not a note kind: {Text("kind")}"),
                Text("icon") ?? "info", Text("text") ?? "", Text("booking")));
        }
        return new TripTake { TripKey = r.Text("trip_key"), Hash = r.Text("hash"), Notes = notes, Created = r.Instant("created") };
    }
}

/// <summary>
/// The emails read for bookings, and the senders that gave them. An install from before senders were kept has none in
/// <c>booking_senders</c> (or no such table): they're learned here from the mail index next to it (each email that gave a booking, by its
/// sender's domain), as the old reader did once on start.
/// </summary>
internal sealed class OldBookingEmails() : OldTable("booking_emails")
{
    public override (int Read, int Added) CopyInto(SqliteConnection old, DataContext db)
    {
        var rows = OldRow.All(old, Name);
        db.AddRange(rows.Select(r => new BookingEmail
        {
            MessageId = r.Text("message_id"), Found = r.Int("found"), Checked = r.Instant("checked"),
            Version = r.Has("version") ? r.Int("version") : 1,
        }));
        var senders = Has(old, "booking_senders") && OldRow.All(old, "booking_senders").Count > 0 ? [] : Learned(old);
        db.AddRange(senders);
        return (rows.Count, rows.Count + senders.Count);
    }

    public override bool Accounts(int read, int added) => added >= read;

    private static List<BookingSender> Learned(SqliteConnection old)
    {
        if (!Has(old, "emails"))
        {
            return [];
        }
        using var cmd = old.CreateCommand();
        cmd.CommandText = """
            SELECT e.from_address, e.date FROM emails e JOIN booking_emails b ON b.message_id = e.message_id
            WHERE b.found > 0 AND e.from_address IS NOT NULL
            """;
        using var reader = cmd.ExecuteReader();
        var senders = new Dictionary<string, BookingSender>();
        while (reader.Read())
        {
            var sender = Itineraries.SenderOf(reader.GetString(0));
            if (sender.Length == 0)
            {
                continue;
            }
            DateTimeOffset? when = !reader.IsDBNull(1) && DateTimeOffset.TryParse(reader.GetString(1), out var w) ? w : null;
            if (senders.TryGetValue(sender, out var known))
            {
                known.Bookings++;
                known.Last = when > known.Last || known.Last is null ? when : known.Last;
            }
            else
            {
                senders[sender] = new BookingSender { Sender = sender, Bookings = 1, Last = when };
            }
        }
        return [.. senders.Values];
    }
}

/// <summary>
/// What the travel notices last told about each flight (<c>flight-status:{booking}</c> → the status as it was), now the
/// flight's <see cref="TrackedFlight.Told"/>. Read after <c>flight_status</c>, whose flights it completes.
/// </summary>
internal sealed class OldTravelNotices() : OldTable("travel_notices")
{
    private sealed record OldState(string Status, string Gate, string Terminal, string Departs, string Arrives, string Summary, string Source,
        DateTimeOffset Updated);

    public override (int Read, int Added) CopyInto(SqliteConnection old, DataContext db)
    {
        var rows = OldRow.All(old, Name);
        var flights = db.ChangeTracker.Entries<TrackedFlight>().Select(e => e.Entity).ToDictionary(f => f.BookingId);
        var told = 0;
        foreach (var r in rows)
        {
            var key = r.Text("key");
            if (!key.StartsWith("flight-status:", StringComparison.Ordinal) || !long.TryParse(key[14..], out var id))
            {
                throw new ConversionException(Name, "key", $"not one Delta kept: {key}");
            }
            if (!flights.TryGetValue(id, out var flight))
            {
                continue;  // its flight's status is gone (the booking was read again): nothing to compare with
            }
            var s = JsonSerializer.Deserialize<OldState>(r.Text("value")) ?? throw new ConversionException(Name, "value", "empty");
            flight.Told = new FlightState(EnumText.Parse<FlightStage>(s.Status) ?? throw new ConversionException(Name, "value", $"not a status: {s.Status}"),
                s.Gate, s.Terminal, s.Departs, s.Arrives, s.Summary,
                EnumText.Parse<FlightNews>(s.Source) ?? throw new ConversionException(Name, "value", $"not a source: {s.Source}"), s.Updated);
            told++;
        }
        return (rows.Count, told);
    }

    /// <summary>One told status for each row, but for a flight no longer tracked (nothing left to compare it with).</summary>
    public override bool Accounts(int read, int added) => added <= read;
}
