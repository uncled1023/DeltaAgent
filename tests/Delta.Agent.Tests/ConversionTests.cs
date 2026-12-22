using Xunit;
using Delta.Agent;
using Delta.Agent.Data;
using Delta.Agent.Data.Conversion;
using Delta.Agent.Picture;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Delta.Agent.Tests;

/// <summary>Each database from before EF Core is rebuilt once (docs/data.md): every row carried, or nothing changed.</summary>
public sealed class ConversionTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "delta-convert-" + Guid.NewGuid().ToString("N"));

    public ConversionTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_dir, true);
        }
        catch (IOException)
        {
            // still held by a pooled connection being closed; the temp folder is cleaned later
        }
    }

    private string Db => Path.Combine(_dir, "delta.db");

    /// <summary>A database as Delta made it before EF Core: <paramref name="sql"/> run on a new file (<c>delta.db</c>, or <paramref name="file"/>), in WAL mode as Delta ran.</summary>
    private void Old(string sql, string? file = null)
    {
        using var db = new SqliteConnection($"Data Source={file ?? Db};Pooling=False");
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "PRAGMA journal_mode=WAL;" + sql;
        cmd.ExecuteNonQuery();
    }

    private ConversionReport ConvertEngine() =>
        Converter.Convert(Db, path => new EngineDb(path), OldTables.Engine);

    [Fact]
    public void AFileNamedInSnakeCaseMovesToItsNameNowOnce()
    {
        File.WriteAllText(Path.Combine(_dir, "anthropic_key.txt"), "sk-old");
        File.WriteAllText(Path.Combine(_dir, "phone_location.json"), "{}");
        Directory.CreateDirectory(Path.Combine(_dir, "hf_cache", "models"));
        File.WriteAllText(Path.Combine(_dir, "ha_token.txt"), "old");
        File.WriteAllText(Path.Combine(_dir, "ha-token.txt"), "new");  // already under its new name: kept, the old one left

        Assert.Equal(3, OldFileNames.Move(_dir).Count);

        Assert.Equal("sk-old", File.ReadAllText(Path.Combine(_dir, "anthropic-key.txt")));
        Assert.False(File.Exists(Path.Combine(_dir, "anthropic_key.txt")));
        Assert.True(File.Exists(Path.Combine(_dir, "phone-location.json")));
        Assert.True(Directory.Exists(Path.Combine(_dir, "hf-cache", "models")));
        Assert.Equal("new", File.ReadAllText(Path.Combine(_dir, "ha-token.txt")));
        Assert.Empty(OldFileNames.Move(_dir));
    }

    [Fact]
    public void TheBridgesKeyIsReadUnderItsOldNameUntilTheBridgeMovesIt()
    {
        var options = new DeltaOptions { DataDirectory = _dir };
        Directory.CreateDirectory(Path.Combine(_dir, "bridge"));
        Assert.Equal(Path.Combine(_dir, "bridge", "bridge-key.txt"), options.BridgeKeyPath);  // none yet: where it will be

        File.WriteAllText(Path.Combine(_dir, "bridge", "bridge_key.txt"), "old");
        Assert.Equal(Path.Combine(_dir, "bridge", "bridge_key.txt"), options.BridgeKeyPath);

        File.Move(Path.Combine(_dir, "bridge", "bridge_key.txt"), Path.Combine(_dir, "bridge", "bridge-key.txt"));
        Assert.Equal(Path.Combine(_dir, "bridge", "bridge-key.txt"), options.BridgeKeyPath);
    }

    [Fact]
    public void AnEnginesWatchesAreCarriedWithTheirTimesInUtc()
    {
        Old(OldSchemas.Watches + """
            INSERT INTO watches VALUES (3, 'packages', '2026-12-14T22:11:16.0000000-08:00', '2026-12-28T22:11:16.0000000-08:00',
                '2026-12-15T09:00:00.0000000-08:00', 'active', 2);
            INSERT INTO watches VALUES (7, 'an email from Hazel', '2026-12-01T10:00:00Z', '2026-12-04T10:00:00Z', '2026-12-01T10:00:00Z',
                'stopped', 0);
            """);
        Assert.True(Converter.IsOld(Db));

        var report = ConvertEngine();

        Assert.Equal([("watches", 2, 2)], report.Tables);
        Assert.False(Converter.IsOld(Db));
        Assert.True(File.Exists(report.Backup));
        var options = new DeltaOptions { DataDirectory = _dir, Engine = true };
        using var db = EngineDb.Open(options);
        var watches = db.Watches.OrderBy(w => w.Id).ToList();
        Assert.Equal([3L, 7L], watches.Select(w => w.Id));  // ids kept
        Assert.Equal(new DateTimeOffset(2026, 12, 14, 22, 11, 16, TimeSpan.FromHours(-8)), watches[0].Created);
        Assert.Equal(WatchStatus.Active, watches[0].Status);
        Assert.Equal(2, watches[0].Hits);
        Assert.Equal(new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero), watches[1].Created);
        Assert.Equal(WatchStatus.Stopped, watches[1].Status);
        // A new one gets the next id after the carried ones.
        db.Watches.Add(new Watch { What = "flights", Created = DateTimeOffset.Now, Until = DateTimeOffset.Now.AddDays(1), Since = DateTimeOffset.Now });
        db.SaveChanges();
        Assert.Equal(8, db.Watches.Max(w => w.Id));
    }

    [Fact]
    public void EveryProcesssOwnTablesAreCarriedFromEitherFile()
    {
        foreach (var engine in new[] { true, false })
        {
            Old(OldSchemas.Geo + OldSchemas.LocalModelWatch + OldSchemas.Routines + """
                INSERT INTO geocache VALUES ('410 maple dr, ridgeview, co', 39.5, -105.25, 1, '2026-11-02T08:00:00.0000000-07:00');
                INSERT INTO geocache VALUES ('nowhere at all', NULL, NULL, 0, '2026-11-02T08:00:00.0000000-07:00');
                INSERT INTO routecache VALUES ('car:39.5,-105.25>39.6,-105.2', 14, 9.3, 1, '2026-12-01T09:00:00Z');
                INSERT INTO routecache VALUES ('foot:39.5,-105.25>40,-104', NULL, NULL, 0, '2026-12-01T09:00:00Z');
                INSERT INTO local_models_down VALUES ('http://localhost:11434', '2026-12-17T03:00:00.0000000+00:00');
                INSERT INTO routines VALUES (4, 'alarm', '', 390, 'weekdays', '2026-12-01T20:00:00.0000000-07:00', 12, 0);
                INSERT INTO routines VALUES (5, 'home', 'turn off the porch lights', 1350, 'Tuesday', '2026-12-02T20:00:00.0000000-07:00', NULL, 1);
                INSERT INTO routine_runs VALUES (4, '2026-12-14', '2026-12-13T19:00:00.0000000-07:00', 'Alarm set for 06:30.');
                """);

            var report = engine ? ConvertEngine() : Converter.Convert(Db, path => new DeltaDb(path), OldTables.Delta);

            Assert.Equal([("geocache", 2, 2), ("routecache", 2, 2), ("local_models_down", 1, 1), ("routines", 2, 2), ("routine_runs", 1, 1)],
                report.Tables);
            using var db = LocalDb.Open(new DeltaOptions { DataDirectory = _dir, Engine = engine });
            Assert.Equal(new GeoPoint(39.5, -105.25), db.CachedPlaces.Find("410 maple dr, ridgeview, co")!.Point);
            Assert.Null(db.CachedPlaces.Find("nowhere at all")!.Point);
            Assert.Equal(new Route(14, 9.3), db.CachedRoutes.Find("car:39.5,-105.25>39.6,-105.2")!.Route);
            Assert.Null(db.CachedRoutes.Find("foot:39.5,-105.25>40,-104")!.Route);
            Assert.Equal(new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero), db.CachedRoutes.Find("foot:39.5,-105.25>40,-104")!.Fetched);
            Assert.Equal(new DateTimeOffset(2026, 12, 17, 3, 0, 0, TimeSpan.Zero), db.LocalModelsDown.Single().Since);
            var routines = db.Routines.Include(r => r.Runs).OrderBy(r => r.Id).ToList();
            Assert.Equal((RoutineKind.Alarm, new TimeOnly(6, 30), RoutineDays.Weekdays, 12L, false),
                (routines[0].Kind, routines[0].At, routines[0].Days, routines[0].SuggestionId, routines[0].Removed));
            Assert.Equal((RoutineKind.Home, new TimeOnly(22, 30), RoutineDays.Tuesday, true),
                (routines[1].Kind, routines[1].At, routines[1].Days, routines[1].Removed));
            Assert.Equal(new DateOnly(2026, 12, 14), Assert.Single(routines[0].Runs).Day);
            db.Dispose();
            SqliteConnection.ClearAllPools();
            DataContext.ForgetMigrated();
            File.Delete(Db);
        }
    }

    [Fact]
    public void InsightsAreCarriedTypedAndTheirBookkeepingBecomesRows()
    {
        Old(OldSchemas.Insights + """
            INSERT INTO insights VALUES (9, 'cash-plan:20261201', 'cash-plan', 'fyi', 'Pay down the Meridian card', '$300 is free on payday.',
                'Dec 15', NULL, NULL, '2026-12-16T00:00:00.0000000-07:00', 'active', '2026-12-01T07:00:00.0000000-07:00',
                '2026-12-01T07:00:00.0000000-07:00', '2026-12-02T07:00:00.0000000-07:00', '2026-12-01T09:00:00.0000000-07:00', 'not_useful',
                '2026-12-03T18:30', NULL, 'delta,personal');
            INSERT INTO insights VALUES (12, 'home-battery:front-door', 'home-battery', 'soon', 'Front door lock battery low', '15% left.',
                NULL, NULL, NULL, NULL, 'done', '2026-12-02T07:00:00Z', '2026-12-02T07:00:00Z', '2026-12-02T07:00:00Z', NULL, NULL,
                NULL, NULL, NULL);
            INSERT INTO insight_state VALUES ('review', '2026-11-28');
            INSERT INTO insight_state VALUES ('calendar-history', '2026-12-18');
            INSERT INTO insight_state VALUES ('specialist:finance', '2026-12-18');
            INSERT INTO insight_state VALUES ('specialist:finance:at', '2026-12-18T06:15:00.0000000-07:00');
            INSERT INTO insight_state VALUES ('specialist:finance:basis', 'free=240');
            INSERT INTO insight_state VALUES ('specialist:travel', '2026-12-17');
            """);

        var report = ConvertEngine();

        Assert.Equal([("insights", 2, 2), ("insight_state", 6, 3)], report.Tables);
        using var db = LocalDb.Open(new DeltaOptions { DataDirectory = _dir, Engine = true });
        var plan = db.Insights.Find(9L)!;
        Assert.Equal((InsightKind.CashPlan, InsightSeverity.Fyi, InsightStatus.Active, InsightReaction.NotUseful),
            (plan.Kind, plan.Severity, plan.Status, plan.Reaction));
        Assert.Equal((new DateTime(2026, 12, 3, 18, 30, 0), "delta,personal", "Dec 15"), (plan.SnoozedUntil, plan.MadeFrom, plan.When));
        Assert.Equal(new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.FromHours(-7)), plan.NotifiedAt);
        var battery = db.Insights.Find(12L)!;
        Assert.Equal((InsightKind.HomeBattery, InsightSeverity.Soon, InsightStatus.Done, (InsightReaction?)null), (battery.Kind, battery.Severity, battery.Status, battery.Reaction));
        Assert.Equal(new DateOnly(2026, 12, 18), db.WatchtowerStates.Single().CalendarHistoryRead);
        var runs = db.SpecialistRuns.OrderBy(r => r.Name).ToList();
        Assert.Equal(["finance", "travel"], runs.Select(r => r.Name));
        Assert.Equal((new DateOnly(2026, 12, 18), "free=240"), (runs[0].Day, runs[0].Basis));
        Assert.Equal(new DateTimeOffset(2026, 12, 18, 6, 15, 0, TimeSpan.FromHours(-7)), runs[0].At);
        Assert.Equal((new DateOnly(2026, 12, 17), (DateTimeOffset?)null, ""), (runs[1].Day, runs[1].At, runs[1].Basis));
    }

    [Fact]
    public void AStateKeyDeltaNeverKeptStopsIt()
    {
        Old(OldSchemas.Insights + "INSERT INTO insight_state VALUES ('horoscope', 'leo');");

        var e = Assert.ThrowsAny<Exception>(() => ConvertEngine());

        Assert.Contains("horoscope", e.ToString());
        Assert.True(Converter.IsOld(Db));
    }

    [Fact]
    public void CardTermsAreCarriedWithTheirKinds()
    {
        Old(OldSchemas.CardTerms + """
            INSERT INTO card_terms VALUES ('Meridian', 26.99, 0, '2027-01-31', 'balance_transfer', 4200, '', '2026-11-20T10:00:00.0000000-07:00');
            INSERT INTO card_terms VALUES ('Store', NULL, 0, '2027-06-01', 'deferred_interest', NULL, 'the couch', '2026-11-21T10:00:00.0000000-07:00');
            INSERT INTO card_terms VALUES ('Keystone', 22.5, NULL, NULL, 'intro', NULL, '', '2026-11-22T10:00:00.0000000-07:00');
            """);

        Assert.Equal([("card_terms", 3, 3)], ConvertEngine().Tables);

        var terms = new CreditCards(new DeltaOptions { DataDirectory = _dir, Engine = true }).All();
        Assert.Equal(["Keystone", "Meridian", "Store"], terms.Select(t => t.Name));
        var meridian = terms[1];
        Assert.Equal((26.99, 0.0, new DateOnly(2027, 1, 31), PromoKind.BalanceTransfer, 4200.0, ""),
            (meridian.Apr, meridian.PromoApr, meridian.PromoEnds, meridian.PromoKind, meridian.PromoBalance, meridian.Note));
        Assert.Equal(new DateTimeOffset(2026, 11, 20, 10, 0, 0, TimeSpan.FromHours(-7)), meridian.Learned);
        // What the user said is theirs and confirmed; whether it's paid in full and which Monarch account it is aren't known yet.
        Assert.Equal(("you", true, (bool?)null, (string?)null), (meridian.Source, meridian.Confirmed, meridian.PaidInFull, meridian.MonarchAccountId));
        Assert.Equal(["Apr", "PromoApr", "PromoEnds", "PromoKind", "PromoBalance"], meridian.YourFields);
        Assert.Equal((PromoKind.DeferredInterest, "the couch"), (terms[2].PromoKind, terms[2].Note));
        Assert.Contains("Note", terms[2].YourFields);
        Assert.Equal((PromoKind.Intro, (DateOnly?)null), (terms[0].PromoKind, terms[0].PromoEnds));
        Assert.Equal(["Apr"], terms[0].YourFields);
    }

    private static long Ms(string at) => DateTimeOffset.Parse(at, System.Globalization.CultureInfo.InvariantCulture).ToUnixTimeMilliseconds();

    [Fact]
    public void BookingsAreCarriedWithTheirWallTimesTheirInstantsAndWhatYouChanged()
    {
        Old(OldSchemas.Bookings + OldSchemas.BookingSenders + OldSchemas.Flights + OldSchemas.CalendarKinds + OldSchemas.TripTakes + $$"""
            INSERT INTO bookings VALUES (1, 'flight|ABC123|WN740|2027-01-10', 'flight', 'confirmed', 'Southwest', 'Southwest 740', 'ABC123',
                'WN740', '2027-01-10T08:00-07:00', '2027-01-10T10:15-08:00', {{Ms("2027-01-10T15:00:00Z")}}, {{Ms("2027-01-10T18:15:00Z")}},
                'Denver (DEN)', 'Portland (PDX)', '', '', 'personal', '<f1@southwest.example>', 't1', '2026-12-01T09:00:00.0000000-07:00',
                'southwest740', 'email', ',from_place,title,');
            INSERT INTO bookings VALUES (2, 'event|zoo|oregon zoo day pass|1970-01-01', 'event', 'cancelled', 'Oregon Zoo', 'Oregon Zoo Day Pass', '',
                NULL, '', NULL, 0, NULL, '', '', '4001 Zoo Way, Portland, OR 97221', '2 passes', 'personal', '<z1@zoo.example>', 't2',
                '2026-12-02T09:00:00Z', 'oregonzoodaypass', 'email', NULL);
            INSERT INTO bookings (id, key, kind, status, provider, title, confirmation, start, start_utc, from_place, to_place, address, details,
                account, message_id, thread_id, updated, source) VALUES (3, 'text|robin|pickuphazel|2026-12-20', 'errand', 'confirmed', 'Robin',
                'Pick up Hazel', '', '2026-12-20T15:30', {{Ms("2026-12-20T22:30:00Z")}}, '', '', '410 Maple Dr', '', '', 'sms:41', 'robin',
                '2026-12-03T09:00:00Z', 'text');
            INSERT INTO booking_changes VALUES (5, {{Ms("2027-01-10T15:00:00Z")}}, 'Changed: Southwest 740', 'now Sun Jan 10 8:00 AM.',
                '2026-12-04T09:00:00Z', 1);
            INSERT INTO booking_emails VALUES ('<f1@southwest.example>', 2, '2026-12-01T09:00:00Z', 4);
            INSERT INTO booking_emails VALUES ('<n1@shop.example>', 0, '2026-12-02T09:00:00Z', 1);
            INSERT INTO booking_senders VALUES ('southwest.example', 3, '2026-12-01T09:00:00Z');
            INSERT INTO booking_senders VALUES ('zoo.example', 1, '');
            INSERT INTO flight_status VALUES (1, 'gate_change', 'B12', '1', '8:00 AM', '10:15 AM', 'Now leaving from gate B12', 'app',
                '2027-01-10T06:00:00.0000000-07:00');
            INSERT INTO travel_notices VALUES ('flight-status:1', '{"BookingId":1,"Status":"on_time","Gate":"A3","Terminal":"1","Departs":"8:00 AM","Arrives":"10:15 AM","Summary":"On time","Source":"email","Updated":"2027-01-09T20:00:00-07:00"}');
            INSERT INTO travel_notices VALUES ('flight-status:44', '{"BookingId":44,"Status":"landed","Gate":"","Terminal":"","Departs":"","Arrives":"","Summary":"","Source":"app","Updated":"2026-11-01T20:00:00-07:00"}');
            INSERT INTO calendar_kinds VALUES ('3F2A9C', 'appointment', '2026-12-05T09:00:00Z');
            INSERT INTO trip_takes VALUES ('trip:portland:2027-01-10', 'AB12CD34EF56AB78',
                '[{"kind":"warn","icon":"schedule","text":"Check-in is at 4 PM; your flight lands at 10:15 AM.","booking":"hotel|H77"},{"kind":"good","icon":"check_circle","text":"Your car is booked.","booking":null}]',
                '2026-12-06T09:00:00Z');
            """);

        var report = ConvertEngine();

        Assert.Equal([("trip_takes", 1, 1), ("bookings", 3, 3), ("booking_emails", 2, 2), ("booking_senders", 2, 2), ("booking_changes", 1, 1),
            ("flight_status", 1, 1), ("travel_notices", 2, 1), ("calendar_kinds", 1, 1)], report.Tables);
        using var db = EngineDb.Open(new DeltaOptions { DataDirectory = _dir, Engine = true });
        var flight = db.Bookings.Find(1L)!;
        Assert.Equal((BookingKind.Flight, BookingStatus.Confirmed, BookingSource.Email, BookingFields.FromPlace | BookingFields.Title),
            (flight.Kind, flight.Status, flight.Source, flight.YourFields));
        // The wall time as booked (its offset was the instant's, kept there), the instant as it was.
        Assert.Equal(("2027-01-10T08:00", "2027-01-10T10:15"), (flight.Start.ToString(), flight.End.ToString()));
        Assert.Equal((DateTimeOffset.Parse("2027-01-10T15:00:00Z"), DateTimeOffset.Parse("2027-01-10T18:15:00Z")), (flight.StartsAt!.Value, flight.EndsAt!.Value));
        Assert.Equal(("flight|ABC123|WN740|2027-01-10", "WN740", "southwest740"), (flight.Key, flight.FlightNumber, flight.NormTitle));
        var pass = db.Bookings.Find(2L)!;
        Assert.Equal((BookingStatus.Cancelled, (WallTime?)null, (DateTimeOffset?)null, BookingFields.None), (pass.Status, pass.Start, pass.StartsAt, pass.YourFields));
        var pickup = db.Bookings.Find(3L)!;
        Assert.Equal((BookingKind.Errand, BookingSource.Text, "pickuphazel"), (pickup.Kind, pickup.Source, pickup.NormTitle));  // an older row, titled now
        Assert.True(db.BookingChanges.Single().Sent);
        Assert.Equal(4, db.BookingEmails.Find("<f1@southwest.example>")!.Version);
        Assert.Equal((3, (DateTimeOffset?)DateTimeOffset.Parse("2026-12-01T09:00:00Z")), (db.BookingSenders.Find("southwest.example")!.Bookings,
            db.BookingSenders.Find("southwest.example")!.Last));
        Assert.Null(db.BookingSenders.Find("zoo.example")!.Last);
        var tracked = db.Flights.Single();
        Assert.Equal((FlightStage.GateChange, FlightNews.App, "B12"), (tracked.Heard.Status, tracked.Heard.Source, tracked.Heard.Gate));
        Assert.Equal((FlightStage.OnTime, FlightNews.Email, "A3"), (tracked.Told!.Status, tracked.Told.Source, tracked.Told.Gate));
        Assert.Equal(BookingKind.Appointment, db.CalendarKinds.Single().Kind);
        var take = db.TripTakes.Single();
        Assert.Equal([TripNoteKind.Warn, TripNoteKind.Good], take.Notes.Select(n => n.Kind));
        Assert.Equal(("hotel|H77", (string?)null), (take.Notes[0].Booking, take.Notes[1].Booking));
    }

    [Fact]
    public void SendersAreLearnedFromTheMailIndexWhenNoneWereKept()
    {
        // An install from before senders were kept: the mail index says who sent the emails that gave bookings.
        Old(OldSchemas.Bookings + OldSchemas.Mail + """
            INSERT INTO emails (account, uid_validity, uid, date, from_address, message_id) VALUES
                ('personal', 1, 1, '2026-06-01T10:00:00Z', 'tickets@movies.ticketeer.example', '<b1>'),
                ('personal', 1, 2, '2026-06-03T10:00:00Z', 'Orders@Ticketeer.example', '<b2>'),
                ('personal', 1, 3, '2026-06-02T10:00:00Z', 'deals@shop.example', '<n1>');
            INSERT INTO booking_emails VALUES ('<b1>', 2, '2026-06-01T10:00:00Z', 4), ('<b2>', 1, '2026-06-03T10:00:00Z', 4),
                ('<n1>', 0, '2026-06-02T10:00:00Z', 4);
            """);

        ConvertEngine();

        var options = new DeltaOptions { DataDirectory = _dir, Engine = true };
        using var db = EngineDb.Open(options);
        var sender = db.BookingSenders.Single();
        Assert.Equal(("ticketeer.example", 2, (DateTimeOffset?)DateTimeOffset.Parse("2026-06-03T10:00:00Z")), (sender.Sender, sender.Bookings, sender.Last));
        var itineraries = new Itineraries(options, null!, Microsoft.Extensions.Logging.Abstractions.NullLogger<Itineraries>.Instance);
        Assert.True(itineraries.BookedBefore("hello@ticketeer.example"));
        Assert.False(itineraries.BookedBefore("deals@shop.example"));  // read, but it gave no booking
    }

    [Fact]
    public void EmailsAreCarriedWithWhatTriageMadeOfThemAndTheColumnsAddedLaterWorkedOut()
    {
        Old(OldSchemas.Mail + OldSchemas.MailNotices + """
            INSERT INTO emails (account, uid_validity, uid, thread_id, date, from_name, from_address, known, subject, bulk, needs_reply, urgency,
                summary, commitment, due, itinerary, replied, message_id, subject_norm, labeled, person, refs, meeting, meeting_done, addressed, deadline)
            VALUES ('hgc', 3, 41, '1790', '2026-12-01T16:00:00.0000000+00:00', 'Hazel', 'hazel@garden.example', 1, 'Re: Spring planting',
                0, 1, 'high', 'Asks for the plant list', 'Send the plant list', '2026-12-05', 0, 0, '<q1@garden.example>', 'spring planting', 1,
                'Hazel Ellis', '<p0@garden.example>', 0, 0, 'someone_else', '2026-12-08');
            INSERT INTO emails (account, uid_validity, uid, date, from_name, from_address, subject, bulk)
            VALUES ('hgc', 3, 42, '2026-12-02T09:30:00.0000000+00:00', 'Meet via Read AI', 'notes@read.ai', 'Meeting notes: Garden board', 1);
            INSERT INTO mail_state VALUES ('hgc', 'INBOX', 3, 42), ('hgc', 'SENT', 5, 9);
            INSERT INTO mail_rules VALUES ('rules', 2), ('tried', 20261202);
            INSERT INTO sent_checked VALUES ('<s1@ellis.example>');
            INSERT INTO sent_messages VALUES (7, 'hgc', '<s1@ellis.example>', '2026-12-01T18:00:00.0000000+00:00', '<q1@garden.example>',
                'hazel@garden.example', 'spring planting');
            INSERT INTO mail_notices VALUES ('<n1@cpl.example>', 'hgc', '2026-12-03T08:00:00.0000000+00:00', 'City Power', 'cpl.example',
                'Your bill is ready', 'bill_due', 'electricity', '$84.10', '2026-12-30', 1, 'The bill is ready', 't9', '2026-12-03T08:05:00.0000000+00:00',
                'CPL', 2);
            """);

        var report = ConvertEngine();

        Assert.Contains(("emails", 2, 2), report.Tables);
        using var db = EngineDb.Open(new DeltaOptions { DataDirectory = _dir, Engine = true });
        var asked = db.Emails.Single(e => e.Uid == 41);
        Assert.Equal((EmailUrgency.High, (Addressee?)Addressee.SomeoneElse, (DateOnly?)new DateOnly(2026, 12, 5), (DateOnly?)new DateOnly(2026, 12, 8)),
            (asked.Urgency, asked.Addressed, asked.Due, asked.Deadline));
        Assert.Equal(("1790", "Hazel Ellis", "<p0@garden.example>", true), (asked.ThreadId, asked.Person, asked.Refs, asked.Labeled));
        Assert.Equal(DateTimeOffset.Parse("2026-12-01T16:00:00Z"), asked.Date);
        // A row from before the later columns: its person from the sender's name, its meeting flag from who sent it.
        var notes = db.Emails.Single(e => e.Uid == 42);
        Assert.Equal(("Meet", "meeting notes: garden board", true, (Addressee?)null, EmailUrgency.Normal, ""),
            (notes.Person, notes.SubjectNorm, notes.Meeting, notes.Addressed, notes.Urgency, notes.MessageId));
        Assert.Equal([(MailFolder.Inbox, 42L), (MailFolder.Sent, 9L)], db.MailFolders.OrderBy(f => f.Folder).AsEnumerable().Select(f => (f.Folder, f.LastUid)));
        var state = db.MailStates.Single();
        Assert.Equal((2, (DateOnly?)new DateOnly(2026, 12, 2)), (state.RulesChecked, state.RecheckTried));
        Assert.Equal("<s1@ellis.example>", db.CheckedSentMessages.Single().MessageId);
        var sent = db.SentMessages.Single();
        Assert.Equal((7L, "<q1@garden.example>", "hazel@garden.example"), (sent.Id, sent.Refs, sent.Recipients));
        var notice = db.MailNotices.Single();
        Assert.Equal((NoticeKind.BillDue, (DateOnly?)new DateOnly(2026, 12, 30), true, "CPL", 2), (notice.Kind, notice.Date, notice.ActionNeeded, notice.Payee, notice.Version));
    }

    [Fact]
    public void LoopsAreCarriedWithTheirWordsReadAsValuesAndWhatTheyLeftBehindIsLeft()
    {
        Old(OldSchemas.Loops + """
            INSERT INTO waiting_migrated (id, kind, account, person, what, created) VALUES (1, 'sent', 'hgc', 'Hazel', 'The plant list', '2026-11-02T10:00:00Z');
            INSERT INTO loops (id, direction, source, account, person, address, what, due, created, source_ref, thread_id, subject_norm, context,
                status, resolved_at, sent_uid, sent_validity, labeled)
            VALUES (3, 'theirs', 'email-sent', 'hgc', 'Hazel Wynn', 'hazel@garden.example', 'The plant list', '2026-12-05',
                '2026-12-01T09:00:00.0000000-07:00', '<s1@ellis.example>', '1790', 'spring planting', 'Spring planting', 'open', NULL, 41, 3, 1);
            INSERT INTO loops (id, direction, source, person, what, created, source_ref, status, resolved_at, closed_by, close_reason, close_note,
                reviewed, quote, quote_checked, quote_version, deadline, dates_set)
            VALUES (5, 'mine', 'text', 'Robin', 'Open the sliding door', '2026-12-02T18:00:00.0000000-07:00', 'text:9', 'not_mine',
                '2026-12-02T18:05:00.0000000-07:00', 'delta', 'in_the_moment', 'Asked in the moment', 0, 'can you open the sliding door', 1, 2,
                '2026-12-09', 1);
            INSERT INTO loops (id, direction, source, person, what, created, source_ref, status, snoozed_until, edited)
            VALUES (8, 'mine', 'when-talking', 'Sam', 'Ask about the move', '2026-12-03T08:00:00.0000000-07:00', '', 'open', '2026-12-20T18:00', 1);
            INSERT INTO loops (id, direction, source, person, what, created, status, merged_into)
            VALUES (9, 'mine', 'manual', 'Hazel Wynn', 'Send the plant list', '2026-12-04T08:00:00.0000000-07:00', 'merged', 3);
            UPDATE sqlite_sequence SET seq = 480 WHERE name = 'loops';
            INSERT INTO loop_sources VALUES ('note:4', 'Call the venue about the chairs', '2026-12-04T08:00:00Z');
            INSERT INTO loop_labels VALUES (5, 'wrong', 'in_the_moment', '2026-12-02T19:00:00Z', 1), (3, 'real', 'done', '2026-12-06T09:00:00Z', 0);
            INSERT INTO loop_evidence VALUES (5, 'Texts with Robin', 'Jordan owes Robin: Open the sliding door', 1, X'0000803F00000040', '2026-12-02T19:00:00Z'),
                (2, 'Email from Owen', 'Jordan owes Owen: Review the minutes', 0, NULL, '2026-11-20T09:00:00Z');
            INSERT INTO loop_rechecks VALUES (3, '{"LoopId":12,"Verdict":"wrong","Reason":"no_ask","Source":"email","Direction":"mine","Person":"Store","Evidence":"Email from Store","Item":"Jordan owes Store: Use the coupon","Created":"2026-12-05T10:00:00-07:00","SourceRef":null}', '2026-12-05T10:01:00Z');
            INSERT INTO loop_merges VALUES (3, 9, 1, '2026-12-04T09:00:00Z', 2, 'model'), (3, 5, 0, '2026-12-04T09:00:00Z', 2, 'user'),
                (3, 2, 1, '2026-11-20T09:00:00Z', 1, 'model');
            INSERT INTO loop_merge_checked VALUES (3, 2), (9, 2);
            INSERT INTO loop_links VALUES (3, 'hgc:loop:17', 1, '2026-12-04T09:00:00Z', 1);
            """);

        var report = ConvertEngine();

        Assert.Contains(("loops", 4, 4), report.Tables);
        Assert.Contains(("loop_evidence", 2, 1), report.Tables);  // loop 2 is gone: what was said about it with it
        Assert.Contains(("loop_merges", 3, 2), report.Tables);
        Assert.Contains(("waiting_migrated", 1, 0), report.Tables);  // already in loops
        using var db = EngineDb.Open(new DeltaOptions { DataDirectory = _dir, Engine = true });
        var waiting = db.Loops.Single(l => l.Id == 3);
        Assert.Equal((LoopDirection.Theirs, LoopSource.EmailSent, LoopStatus.Open, (DateOnly?)new DateOnly(2026, 12, 5), 41L, true),
            (waiting.Direction, waiting.Source, waiting.Status, waiting.Due, waiting.SentUid, waiting.Labeled));
        Assert.Equal(DateTimeOffset.Parse("2026-12-01T16:00:00Z"), waiting.Created);
        var moment = db.Loops.Single(l => l.Id == 5);
        Assert.Equal((LoopStatus.NotMine, (LoopCloser?)LoopCloser.Delta, (LoopReason?)LoopReason.InTheMoment, true, 2, (DateOnly?)new DateOnly(2026, 12, 9), true),
            (moment.Status, moment.ClosedBy, moment.CloseReason, moment.QuoteChecked, moment.QuoteVersion, moment.Deadline, moment.DatesSet));
        var later = db.Loops.Single(l => l.Id == 8);
        Assert.Equal((LoopSource.WhenTalking, (string?)null, WallTime.Parse("2026-12-20T18:00"), "", true),
            (later.Source, later.SourceRef, later.SnoozedUntil, later.Context, later.Edited));
        Assert.Equal((LoopStatus.Merged, (long?)3), (db.Loops.Single(l => l.Id == 9).Status, db.Loops.Single(l => l.Id == 9).MergedInto));
        Assert.Equal("Call the venue about the chairs", db.LoopSourceTexts.Single().Text);
        Assert.Equal([(5L, LabelVerdict.Wrong, LoopReason.InTheMoment, true), (3L, LabelVerdict.Real, LoopReason.Done, false)],
            db.LoopLabels.OrderByDescending(b => b.LoopId).AsEnumerable().Select(b => (b.LoopId, b.Verdict, b.Reason, b.Applied)));
        Assert.Equal([1f, 2f], db.LoopEvidence.Single().Embedding!);
        var recheck = db.LoopRechecks.Single().Example;
        Assert.Equal((LabelVerdict.Wrong, LoopReason.NoAsk, LoopSource.Email, LoopDirection.Mine, "Jordan owes Store: Use the coupon"),
            (recheck.Verdict, recheck.Reason, recheck.Source, recheck.Direction, recheck.Item));
        Assert.Equal([(5L, false, JudgedBy.User), (9L, true, JudgedBy.Model)],
            db.LoopMerges.OrderBy(m => m.B).AsEnumerable().Select(m => (m.B, m.Same, m.By)));
        Assert.Equal([3L, 9L], db.LoopMergeChecks.Select(c => c.LoopId).Order());
        Assert.Equal("hgc:loop:17", db.LoopLinks.Single().Gid);
        // Ids given before (and deleted since) aren't given again.
        db.Loops.Add(new StoredLoop { Direction = LoopDirection.Mine, Source = LoopSource.Manual, Person = "Sam", What = "Call Sam", Created = DateTimeOffset.Now });
        db.SaveChanges();
        Assert.Equal(481, db.Loops.Max(l => l.Id));
    }

    [Fact]
    public void PackagesAreCarriedWithTheirHistoriesTheirDaysAndWhatTheUserDid()
    {
        Old(OldSchemas.Packages + """
            INSERT INTO packages VALUES (4, '9400100000000000000001', 'usps', '9400100000000000000001', 'Hillside Seeds', 'Bulbs', '', 'held',
                '2026-12-03', 'post office', 1, '2026-12-04', '2026-12-19', NULL, 1, 'picked_up', '2026-12-01T09:00:00.0000000-07:00',
                '2026-12-06T10:00:00.0000000-07:00', '2026-12-04T08:00:00.0000000-07:00', 'Available for pickup', 'PO Box 118, Ridgeview, CO 80000');
            INSERT INTO packages (id, key, carrier, tracking, store, items, order_ref, status, expected, location, signature, to_po_box, state,
                created, updated, status_at, detail)
            VALUES (6, 'garden:5200000001', '', '', 'Garden Supply', 'Trowel', '5200000001', 'label_created', NULL, '', 0, 0, 'active',
                '2026-12-05T09:00:00Z', '2026-12-05T09:00:00Z', '2026-12-05T09:00:00Z', '');
            UPDATE sqlite_sequence SET seq = 72 WHERE name = 'packages';
            INSERT INTO package_events (id, package_id, at, status, detail, source, message_id) VALUES
                (10, 4, '2026-12-02T08:00:00.0000000-07:00', 'in_transit', 'On its way', 'email', '<t1@seeds.example>'),
                (11, 4, '2026-12-04T08:00:00.0000000-07:00', 'held', 'Available for pickup', 'digest', '<d1@usps.example>'),
                (12, 4, '2026-12-06T10:00:00.0000000-07:00', 'picked_up', 'You picked it up', 'user', NULL),
                (13, 2, '2026-11-20T08:00:00Z', 'delivered', 'Left at the door', 'carrier', NULL);
            INSERT INTO package_reads VALUES ('<t1@seeds.example>', 4, 'shipping', '2026-12-02T08:05:00Z'), ('<d1@usps.example>', 2, 'digest', '2026-12-04T08:05:00Z'),
                ('<x@gone.example>', 4, 'gone', '2026-12-04T08:05:00Z');
            INSERT INTO package_state VALUES ('built', '8');
            INSERT INTO package_decisions (tracking, order_ref, store, items, state, at, applied)
                VALUES ('9400100000000000000001', '', 'Hillside Seeds', 'Bulbs', 'picked_up', '2026-12-06T10:00:00Z', 1);
            INSERT INTO mail_pieces (message_id, day, idx, sender, kind, important, summary) VALUES
                ('<d1@usps.example>', '2026-12-04', 0, 'Ridgeview County', 'government', 1, 'A tax notice'),
                ('<d1@usps.example>', '2026-12-04', 1, 'Seed Catalog', 'catalog_or_ad', 0, 'Spring catalog');
            INSERT INTO carrier_checks VALUES (4, '2026-12-04T09:00:00Z', 'ab12'), (2, '2026-11-20T09:00:00Z', NULL);
            """);

        var report = ConvertEngine();

        Assert.Contains(("packages", 2, 2), report.Tables);
        Assert.Contains(("package_events", 4, 3), report.Tables);  // package 2 is gone: its history with it
        Assert.Contains(("carrier_checks", 2, 1), report.Tables);
        using var db = EngineDb.Open(new DeltaOptions { DataDirectory = _dir, Engine = true });
        var held = db.Packages.Single(p => p.Id == 4).ToPackage();
        Assert.Equal((PackageCarrier.Usps, PackageStatus.Held, PackageState.PickedUp, (DateOnly?)new DateOnly(2026, 12, 3)),
            (held.Carrier, held.Status, held.State, held.Expected));
        Assert.Equal(((DateOnly?)new DateOnly(2026, 12, 4), (DateOnly?)new DateOnly(2026, 12, 19), "PO Box 118, Ridgeview, CO 80000", true),
            (held.HeldSince, held.PickupBy, held.ShipTo, held.Signature));
        Assert.Equal(DateTimeOffset.Parse("2026-12-04T15:00:00Z"), held.StatusAt);
        // One from before the shipping address, with no carrier known yet.
        var ordered = db.Packages.Single(p => p.Id == 6);
        Assert.Equal((PackageCarrier.Other, PackageStatus.LabelCreated, ""), (ordered.Carrier, ordered.Status, ordered.ShipTo));
        Assert.Equal([(PackageStatus.InTransit, PackageSource.Email), (PackageStatus.Held, PackageSource.Digest), (PackageStatus.PickedUp, PackageSource.User)],
            db.PackageEvents.OrderBy(e => e.Id).AsEnumerable().Select(e => (e.Status, e.Source)));
        Assert.Equal([PackageReadKind.Digest, PackageReadKind.Shipping, PackageReadKind.Gone],
            db.PackageReads.OrderBy(r => r.MessageId).AsEnumerable().Select(r => r.Kind));
        Assert.Equal(8, db.PackageBuilds.Single().Version);
        Assert.Equal((PackageState.PickedUp, true), (db.PackageDecisions.Single().State, db.PackageDecisions.Single().Applied));
        Assert.Equal([(MailPieceKind.Government, true), (MailPieceKind.CatalogOrAd, false)],
            db.MailPieces.OrderBy(m => m.Index).AsEnumerable().Select(m => (m.Kind, m.Important)));
        Assert.Equal(new DateOnly(2026, 12, 4), db.MailPieces.First().Day);
        Assert.Equal("ab12", db.CarrierChecks.Single().Hash);
        // Ids given before aren't given again.
        db.Packages.Add(new StoredPackage { Key = "new", Created = DateTimeOffset.Now, Updated = DateTimeOffset.Now, StatusAt = DateTimeOffset.Now });
        db.SaveChanges();
        Assert.Equal(73, db.Packages.Max(p => p.Id));
    }

    [Fact]
    public void APackageStateDeltaNeverKeptStopsIt()
    {
        Old(OldSchemas.Packages + "INSERT INTO package_state VALUES ('built', '8'), ('reread', '1');");

        var problem = Assert.Throws<ConversionException>(ConvertEngine);

        Assert.Contains("reread", problem.Message);
        Assert.True(Converter.IsOld(Db));
    }

    [Fact]
    public void WhatMonarchSyncedIsCarriedWithTheBudgetsWordsReadAsValues()
    {
        Old(OldSchemas.Monarch + """
            INSERT INTO monarch_accounts VALUES ('a1', 'Meridian Visa', 'Credit Card', 'Meridian', -812.4, 'Jordan Ellis', 24.99),
                ('a2', 'Joint checking', 'Checking', 'Ridgeview Credit Union', 3120.55, 'shared', NULL);
            INSERT INTO monarch_recurring VALUES ('s1', 'expense', 'Ridgeview Water', 'Ridgeview Water', 'monthly', '2027-01-04', '2026-12-04',
                'Joint checking', 'Water', -48.2, 'paid');
            INSERT INTO monarch_transactions VALUES ('t1', '2026-12-04', 'Ridgeview Water', 'm9', -48.2, 'Water', 'Joint checking', 0),
                ('t2', '2026-12-15', 'Hillside Seeds', '', -23.5, 'Garden', 'Meridian Visa', 1);
            INSERT INTO monarch_budget VALUES ('2026-12-01', 'Groceries', 'Food', 'expense', 500, 212.5, 'flexible'),
                ('2026-12', 'Car insurance', 'Auto', 'expense', 90, 0, 'non_monthly'),
                ('2026-12-01', '', '', '', 1500, 640, '');
            INSERT INTO monarch_state VALUES ('synced', '2026-12-17T06:05:00.0000000-07:00'), ('history', '2025-11-12'),
                ('transactions', '2026-12-17'), ('accounts', 'all');
            """);

        var report = ConvertEngine();

        Assert.Contains(("monarch_recurring", 1, 0), report.Tables);
        using var db = EngineDb.Open(new DeltaOptions { DataDirectory = _dir, Engine = true });
        Assert.Equal([("a1", (double?)24.99), ("a2", null)], db.MonarchAccounts.OrderBy(a => a.Id).AsEnumerable().Select(a => (a.Id, a.Apr)));
        Assert.Equal([(new DateOnly(2026, 12, 4), false), (new DateOnly(2026, 12, 15), true)],
            db.MonarchTransactions.OrderBy(t => t.Date).AsEnumerable().Select(t => (t.Date, t.Pending)));
        Assert.Equal([(BudgetLineType.Expense, BudgetVariability.Flexible), (BudgetLineType.Expense, BudgetVariability.NonMonthly), (null, null)],
            db.MonarchBudget.OrderBy(b => b.Id).AsEnumerable().Select(b => (b.Type, b.Variability)));
        Assert.All(db.MonarchBudget, b => Assert.Equal(new DateOnly(2026, 12, 1), b.Month));
        var state = db.MonarchStates.Single();
        Assert.Equal((DateTimeOffset.Parse("2026-12-17T13:05:00Z"), "all", (DateOnly?)new DateOnly(2025, 11, 12), (DateOnly?)new DateOnly(2026, 12, 17)),
            (state.Synced!.Value, state.Accounts, state.HistoryFrom, state.TransactionsThrough));
    }

    [Fact]
    public void AHistoryToReadAgainIsCarriedAsNone()
    {
        Old(OldSchemas.Monarch + "INSERT INTO monarch_state VALUES ('history', ''), ('accounts', 'a2');");

        ConvertEngine();

        using var db = EngineDb.Open(new DeltaOptions { DataDirectory = _dir, Engine = true });
        Assert.Equal((null, "a2"), (db.MonarchStates.Single().HistoryFrom, db.MonarchStates.Single().Accounts));
    }

    [Fact]
    public void WhatDeltaKnowsAboutPeopleIsCarriedTypedWithWhatWasAskedAndHowFarItRead()
    {
        Old(OldSchemas.People + """
            INSERT INTO people_notes (person, kind, topic, text, why, ask, until, status, source, created, happens, version) VALUES
                ('Robin Ellis', 'fact', 'likes', 'Robin loves dahlias.', 'Said so twice', NULL, NULL, 'pending', 'texts', '2026-12-01T09:00:00Z', NULL, 1),
                ('Robin Ellis', 'now', 'other', 'Robin has the garden show Friday.', '', 'How did the show go?', '2026-12-20', 'kept', 'email',
                    '2026-12-02T09:00:00Z', '2026-12-12', 4),
                ('Paige Ellis', 'fact', 'wants', 'Paige wants a red serving dish.', '', NULL, NULL, 'turned_down', 'capture:3', '2026-12-03T09:00:00Z', NULL, 2),
                ('Paige Ellis', 'fact', 'other', 'Paige moved to Ridgeview.', '', NULL, NULL, 'kept', 'user', '2026-12-04T09:00:00Z', NULL, 1),
                ('Paige Ellis', 'fact', 'home', 'Paige has a new porch.', '', NULL, '', 'removed', 'notes', '2026-12-05T09:00:00Z', NULL, 1);
            INSERT INTO people_state VALUES ('run', '2026-12-17'), ('needs', '2026-12-14T03:00:00.0000000-07:00'),
                ('read:robin ellis', '2026-12-16T20:00:00Z'), ('ask-notified:2', '2026-12-13T08:00:00Z');
            INSERT INTO people_needs (person, need, times, last, before, lead_days, every_days, loop_ids, status, updated) VALUES
                ('Robin Ellis', 'The garden club dues', 3, '2026-11-30T10:00:00Z', 'the club meeting', 2, 30, '[4,9]', 'kept', '2026-12-01T10:00:00Z');
            """);

        var report = ConvertEngine();

        Assert.Contains(("people_notes", 5, 5), report.Tables);
        using var db = EngineDb.Open(new DeltaOptions { DataDirectory = _dir, Engine = true });
        var notes = db.PersonNotes.OrderBy(n => n.Id).ToList();
        Assert.Equal([PersonNoteStatus.Pending, PersonNoteStatus.Kept, PersonNoteStatus.TurnedDown, PersonNoteStatus.Kept, PersonNoteStatus.Removed],
            notes.Select(n => n.Status));
        Assert.Equal([PersonTopic.Likes, PersonTopic.Other, PersonTopic.Wants, PersonTopic.Other, PersonTopic.Home], notes.Select(n => n.Topic));
        Assert.Equal([(PersonNoteSource.Texts, null), (PersonNoteSource.Email, null), (PersonNoteSource.Capture, "capture:3"), (PersonNoteSource.User, null),
            (PersonNoteSource.Capture, (string?)null)], notes.Select(n => (n.Source, n.SourceRef)));
        var show = notes[1];
        Assert.Equal((PersonNoteKind.Now, (DateOnly?)new DateOnly(2026, 12, 12), (DateOnly?)new DateOnly(2026, 12, 20), 4),
            (show.Kind, show.Happens, show.Until, show.Version));
        Assert.Equal(DateTimeOffset.Parse("2026-12-13T08:00:00Z"), show.AskNotified);
        Assert.All(notes.Where(n => n.Id != show.Id), n => Assert.Null(n.AskNotified));
        Assert.Null(notes[4].Until);  // an empty day is none
        var state = db.PeopleStates.Single();
        Assert.Equal(((DateOnly?)new DateOnly(2026, 12, 17), (DateTimeOffset?)DateTimeOffset.Parse("2026-12-14T10:00:00Z")), (state.LastRun, state.NeedsLooked));
        Assert.Equal([("robin ellis", DateTimeOffset.Parse("2026-12-16T20:00:00Z"))], db.PersonReads.AsEnumerable().Select(r => (r.Person, r.Through)));
        var need = db.PersonNeeds.Single();
        Assert.Equal([4L, 9L], need.LoopIds);
        Assert.Equal((PersonNeedStatus.Kept, (int?)2, (int?)30), (need.Status, need.LeadDays, need.EveryDays));
        // How far a person's messages were read is found by their name as it's written now.
        Assert.Single(db.PersonReads.Where(r => r.Person == "Robin Ellis"));
    }

    [Fact]
    public void APeopleStateDeltaNeverKeptStopsIt()
    {
        Old(OldSchemas.People + "INSERT INTO people_state VALUES ('mood:robin ellis', 'sunny');");

        var problem = Assert.Throws<ConversionException>(ConvertEngine);

        Assert.Contains("people_state.key", problem.Message);
        Assert.True(Converter.IsOld(Db));
    }

    [Fact]
    public void TextsAreCarriedAndOnesFromBeforeThreadsGetTheThreadTheyWouldHaveHad()
    {
        Old(OldSchemas.Texts + """
            INSERT INTO texts (app, conversation, is_group, sender, from_me, body, time, kind, hash, processed, received, thread_key, ts, address) VALUES
                ('sms', 'Robin Ellis', 0, 'Robin Ellis', 0, 'Home by six?', '2026-12-16T17:00:00-07:00', 'text', 'h1', 1, '2026-12-16T17:00:05-07:00',
                    'p:robin ellis', 1797465600000, '+1 555 010 2030'),
                ('sms', '+1 (555) 010-4477', 0, '+1 (555) 010-4477', 0, 'Your table is ready', '2026-12-10T12:00:00Z', 'text', 'h2', 0, '2026-12-10T12:00:01Z',
                    NULL, NULL, NULL),
                ('messenger', 'Hillside Garden Club', 1, 'Paige Ellis', 0, 'Bulbs on Saturday', '2026-12-11T12:00:00Z', 'text', 'h3', 1, '2026-12-11T12:00:01Z',
                    NULL, NULL, NULL),
                ('dialer', 'Paige Ellis', 0, 'Paige Ellis', 0, 'Call me back', '2026-12-12T12:00:00Z', 'voicemail', 'h4', 1, '2026-12-12T12:00:01Z',
                    NULL, NULL, NULL);
            INSERT INTO text_refs VALUES ('p:robin ellis', 'sms', '+15550102030', '2026-12-16T17:00:05Z');
            INSERT INTO text_state VALUES ('rules', '4');
            """);

        var report = ConvertEngine();

        Assert.Contains(("texts", 4, 4), report.Tables);
        using var db = EngineDb.Open(new DeltaOptions { DataDirectory = _dir, Engine = true });
        var texts = db.Texts.OrderBy(t => t.Id).ToList();
        Assert.Equal(["p:robin ellis", "n:5550104477", "gn:hillside garden club", "v:p:paige ellis"], texts.Select(t => t.ThreadKey));
        Assert.Equal([TextKind.Text, TextKind.Text, TextKind.Text, TextKind.Voicemail], texts.Select(t => t.Kind));
        Assert.Equal((DateTimeOffset.Parse("2026-12-17T00:00:00Z"), "+1 555 010 2030", true, false),
            (texts[0].Time, texts[0].Address, texts[0].Processed, texts[1].Processed));
        Assert.Equal(("+15550102030", "sms"), (db.TextRefs.Single().Ref, db.TextRefs.Single().App));
        Assert.Equal(4, db.TextRules.Single().Version);
    }

    [Fact]
    public void ATextStateDeltaNeverKeptStopsIt()
    {
        Old(OldSchemas.Texts + "INSERT INTO text_state VALUES ('rules', '2'), ('mood', 'sunny');");

        var problem = Assert.Throws<ConversionException>(ConvertEngine);

        Assert.Contains("text_state.key", problem.Message);
    }

    [Fact]
    public void ContactsAreCarriedAsRowsFromTheirCardsInEitherProcess()
    {
        Old(OldSchemas.Contacts + """
            INSERT INTO people VALUES ('c1', '{"ResourceName":"c1","Name":"Jordan Ellis","Nicknames":["Jordy"],"BirthMonth":4,"BirthDay":9,"BirthYear":null,"Relations":[["Robin Ellis","spouse"]],"Emails":["jordan@ridgeview.example"],"Phones":["+1 555 010 1000"],"City":"Ridgeview","Organization":null,"Notes":null,"IsMe":true}', 1, '2026-12-17T08:00:00Z'),
                ('c2', '{"ResourceName":"c2","Name":"Paige Ellis","Nicknames":[],"BirthMonth":null,"BirthDay":null,"BirthYear":null,"Relations":[],"Emails":[],"Phones":["555-010-4477"],"City":null,"Organization":"Hillside Garden Club","Notes":"Sister","IsMe":false}', 0, '2026-12-17T08:00:00Z');
            INSERT INTO directory VALUES ('person:hazel', '{"ResourceName":"person:hazel","Name":"Hazel Brook","Nicknames":[],"BirthMonth":null,"BirthDay":null,"BirthYear":null,"Relations":[],"Emails":["hazel@hgc.example"],"Phones":[],"City":null,"Organization":"HGC","Notes":null,"IsMe":false}', '2026-12-16T08:00:00Z');
            """);

        var report = Converter.Convert(Db, path => new DeltaDb(path), OldTables.Delta);

        Assert.Contains(("people", 2, 2), report.Tables);
        Assert.Contains(("directory", 1, 1), report.Tables);
        var options = new DeltaOptions { DataDirectory = _dir, Engine = false };
        using (var db = DeltaDb.Open(options))
        {
            var me = db.Contacts.Single(c => c.ResourceName == "c1");
            Assert.Equal((ContactSource.Phone, true, (int?)4, (int?)9, (int?)null), (me.Source, me.IsMe, me.BirthMonth, me.BirthDay, me.BirthYear));
            Assert.Equal([new ContactRelation("Robin Ellis", "spouse")], me.Relations);
            Assert.Equal(["Jordy"], me.Nicknames);
            Assert.Equal(ContactSource.Directory, db.Contacts.Single(c => c.ResourceName == "person:hazel").Source);
        }
        // Read back through the store: the phone's first, then the directory's people it doesn't have.
        var contacts = new Contacts(options, NullLogger<Contacts>.Instance);
        Assert.Equal(["Jordan Ellis", "Paige Ellis", "Hazel Brook"], contacts.AllCards().Select(c => c.Name));
        Assert.Equal("Paige Ellis", contacts.ByPhone("(555) 010-4477")?.Name);
        Assert.Equal(DateTimeOffset.Parse("2026-12-17T08:00:00Z"), contacts.LastSync);
    }

    [Fact]
    public void AContactsRelationThatIsntAPersonAndWhatTheyAreStopsIt()
    {
        Old(OldSchemas.Contacts + """
            INSERT INTO people VALUES ('c1', '{"ResourceName":"c1","Name":"Jordan Ellis","Relations":[["Robin Ellis"]],"IsMe":true}', 1, '2026-12-17T08:00:00Z');
            """);

        var problem = Assert.Throws<ConversionException>(ConvertEngine);

        Assert.Contains("people.card", problem.Message);
    }

    [Fact]
    public void WhatTheUserSavedIsCarriedTypedWithItsPassagesButNotAPassageOfOneGone()
    {
        Old(OldSchemas.Captures + """
            INSERT INTO captures (kind, kind_set, title, title_set, source, created, at, status, text, transcript, summary, decisions, questions,
                people, speakers, me, event_title, event_start, event_set, file, file_name, media_type, file_size, note, hash, duration, read_at) VALUES
                ('meeting', 0, 'Garden club board', 1, 'web', '2026-12-10T18:00:00Z', '2026-12-10T17:00:00-07:00', 'done',
                    '[0:00:01] Hazel Brook: The bulbs come Saturday.', 1, 'Bulbs on Saturday.', '["Order 200 bulbs"]', '[]',
                    '["Hazel Brook","Robin Ellis"]', '["Hazel Brook","Jordan Ellis"]', 'Jordan Ellis', 'HGC board', '2026-12-10T17:00:00-07:00', 0,
                    '1.vtt', 'board.vtt', 'text/vtt', 2048, 'I''m the treasurer', 'abc123', 3600.5, '2026-12-10T18:05:00Z'),
                ('note', 1, '', 0, '', '2026-12-11T09:00:00Z', '2026-12-11T09:00:00Z', 'reading', 'The gate code is 4826.', 0, '', '[]', '[]',
                    '[]', '[]', NULL, NULL, NULL, 0, NULL, NULL, NULL, 0, NULL, NULL, NULL, NULL);
            INSERT INTO capture_passages VALUES (1, 0, 'Hazel Brook', 1.0, 'The bulbs come Saturday.', X'0000803F'),
                (2, 0, '', NULL, 'The gate code is 4826.', NULL), (9, 0, '', NULL, 'From a note already deleted.', NULL);
            """);

        var report = ConvertEngine();

        Assert.Contains(("capture_passages", 3, 2), report.Tables);
        using var db = EngineDb.Open(new DeltaOptions { DataDirectory = _dir, Engine = true });
        var board = db.Captures.Single(c => c.Id == 1);
        Assert.Equal((CaptureKind.Meeting, CaptureStatus.Done, (CaptureSource?)CaptureSource.Web, true, false),
            (board.Kind, board.Status, board.Source, board.TitleChosen, board.KindChosen));
        Assert.Equal(["Order 200 bulbs"], board.Decisions);
        Assert.Equal(["Hazel Brook", "Jordan Ellis"], board.Speakers);
        Assert.Equal((DateTimeOffset.Parse("2026-12-11T00:00:00Z"), (double?)3600.5, (long)2048), (board.At, board.Duration, board.FileSize));
        var note = db.Captures.Single(c => c.Id == 2);
        Assert.Equal(((CaptureSource?)null, CaptureStatus.Reading, true), (note.Source, note.Status, note.KindChosen));
        Assert.Equal([1f], MemoryIndex.FromBytes(db.CapturePassages.Single(p => p.CaptureId == 1).Embedding!));
        Assert.Null(db.CapturePassages.Single(p => p.CaptureId == 2).Embedding);
    }

    [Fact]
    public void APeopleNoteFromBeforeNotesKeptTheirCaptureFindsTheCaptureReadJustAfterIt()
    {
        Old(OldSchemas.Captures + OldSchemas.People + """
            INSERT INTO captures (kind, created, at, status, read_at) VALUES ('note', '2026-12-01T09:00:00Z', '2026-12-01T09:00:00Z', 'done', '2026-12-01T09:00:40Z'),
                ('meeting', '2026-12-02T09:00:00Z', '2026-12-02T09:00:00Z', 'done', '2026-12-02T09:01:00Z');
            INSERT INTO people_notes (person, kind, topic, text, status, source, created) VALUES
                ('Robin Ellis', 'fact', 'other', 'Robin chairs the plant sale.', 'pending', 'notes', '2026-12-02T09:00:50Z'),
                ('Robin Ellis', 'fact', 'other', 'Robin keeps bees.', 'pending', 'notes', '2026-12-03T09:00:00Z');
            """);

        ConvertEngine();

        using var db = EngineDb.Open(new DeltaOptions { DataDirectory = _dir, Engine = true });
        Assert.Equal([(PersonNoteSource.Capture, "capture:2"), (PersonNoteSource.Capture, (string?)null)],
            db.PersonNotes.OrderBy(n => n.Id).AsEnumerable().Select(n => (n.Source, n.SourceRef)));
    }

    [Fact]
    public void ACaptureFromASourceDeltaNeverHadStopsIt()
    {
        Old(OldSchemas.Captures + "INSERT INTO captures (kind, source, created, at) VALUES ('note', 'fax', '2026-12-01T09:00:00Z', '2026-12-01T09:00:00Z');");

        var problem = Assert.Throws<ConversionException>(ConvertEngine);

        Assert.Contains("captures.source", problem.Message);
    }

    [Fact]
    public void TheShoppingListIsCarriedTypedWithWhatWasSaidNotNowToAndWhereErrandsAreDone()
    {
        Old(OldSchemas.Shopping + """
            INSERT INTO shopping_items (id, name, key, quantity, note, store, added, source, status, done_at, ref) VALUES
                (3, 'Ground beef', 'ground beef', '2 lbs', 'lean', 'Costco', '2026-12-10T09:00:00-07:00', 'home assistant', 'open', NULL, 'ha:todo.shopping:u1'),
                (5, 'Bulbs', 'bulbs', '200', 'Robin asked (texts)', '', '2026-12-01T09:00:00Z', 'text', 'bought', '2026-12-02T10:00:00Z', NULL),
                (6, 'Milk', 'milk', '', '', '', '2026-12-03T09:00:00Z', 'offline', 'removed', '2026-12-03T10:00:00Z', 'local:s1');
            INSERT INTO shopping_dismissed VALUES ('coffee', '2026-12-20T09:00:00Z');
            INSERT INTO shopping_meta VALUES ('history_imported', '2026-11-01T09:00:00Z');
            INSERT INTO errand_kinds VALUES ('ground beef', 'grocery,general', '2026-12-10T09:00:00Z'), ('call hazel', '', '2026-12-10T09:00:00Z');
            """);

        var report = ConvertEngine();

        Assert.Contains(("shopping_items", 3, 3), report.Tables);
        Assert.Contains(("shopping_meta", 1, 0), report.Tables);
        using var db = EngineDb.Open(new DeltaOptions { DataDirectory = _dir, Engine = true });
        var beef = db.ShoppingItems.Single(i => i.Id == 3);
        Assert.Equal((ShoppingSource.HomeAssistant, ShoppingStatus.Open, "2 lbs", "Costco", "ha:todo.shopping:u1", (DateTimeOffset?)null),
            (beef.Source, beef.Status, beef.Quantity, beef.Store, beef.Ref, beef.DoneAt));
        var bulbs = db.ShoppingItems.Single(i => i.Id == 5);
        Assert.Equal((ShoppingSource.Text, ShoppingStatus.Bought, (DateTimeOffset?)DateTimeOffset.Parse("2026-12-02T10:00:00Z")),
            (bulbs.Source, bulbs.Status, bulbs.DoneAt));
        Assert.Equal((ShoppingSource.Offline, ShoppingStatus.Removed), (db.ShoppingItems.Single(i => i.Id == 6).Source, db.ShoppingItems.Single(i => i.Id == 6).Status));
        Assert.Equal(DateTimeOffset.Parse("2026-12-20T09:00:00Z"), db.ShoppingDismissals.Single(d => d.Key == "coffee").Until);
        Assert.Equal([PlaceKind.Grocery, PlaceKind.General], db.ErrandKinds.Single(k => k.Key == "ground beef").Kinds);
        Assert.Empty(db.ErrandKinds.Single(k => k.Key == "call hazel").Kinds);  // asked, and not done at a store: not asked again

        var options = new DeltaOptions { DataDirectory = _dir, Engine = true };
        var shopping = new Shopping(options, new Activity(options), NullLogger<Shopping>.Instance);
        Assert.Equal("Ground beef (2 lbs)", Assert.Single(shopping.OpenItems()).Text);
        Assert.Equal(7, shopping.Add("eggs", null, null, null, ShoppingSource.Web).Item.Id);  // the old counter carries on: 6 was taken
    }

    [Fact]
    public void AShoppingListThatNeverReadItsHistoryReadsItFromTheActivityLogNow()
    {
        Old(OldSchemas.Shopping + OldSchemas.Activity + """
            INSERT INTO shopping_items (name, key, added, source, status, done_at, ref) VALUES
                ('Oat milk', 'oat milk', '2026-11-01T09:00:00Z', 'history', 'bought', '2026-11-01T09:00:00Z', 'activity:list-done:shopping:oat milk:1');
            INSERT INTO activity (stream, entity, kind, time, ref, label) VALUES
                ('list', 'oat milk', 'bought', '2026-11-01T09:00:00Z', 'list-done:shopping:oat milk:1', 'shopping'),
                ('list', '2 lbs ground beef', 'bought', '2026-11-05T09:00:00Z', 'list-done:shopping:ground beef:1', 'shopping'),
                ('list', 'renew passport', 'bought', '2026-11-06T09:00:00Z', 'list-done:notes:x:1', 'notes'),
                ('list', 'ground beef', 'added', '2026-11-04T09:00:00Z', 'list-add:shopping:ground beef:1', 'shopping');
            """);

        var report = ConvertEngine();

        Assert.Contains(("shopping_meta", 0, 1), report.Tables);
        Assert.Contains(("activity", 4, 4), report.Tables);  // and the log itself is carried as it was
        using var db = EngineDb.Open(new DeltaOptions { DataDirectory = _dir, Engine = true });
        var beef = db.ShoppingItems.Single(i => i.Key == "ground beef");
        Assert.Equal(("Ground beef", "2 lbs", ShoppingSource.History, ShoppingStatus.Bought, (DateTimeOffset?)DateTimeOffset.Parse("2026-11-05T09:00:00Z")),
            (beef.Name, beef.Quantity, beef.Source, beef.Status, beef.DoneAt));
        Assert.Equal(2, db.ShoppingItems.Count());  // oat milk was read already: once
    }

    [Fact]
    public void ExchangesAndTheDaysUsageAreCarriedAndTheBudgetsCountOnFromThem()
    {
        Old(OldSchemas.Store + """
            INSERT INTO episodes (ts, source, conversation, question, answer, tools, input_tokens, output_tokens, cache_read_tokens, elapsed_ms) VALUES
                ('2026-12-18T09:00:00-07:00', 'watch', '12', 'What''s on today?', 'Garden club at 6.', 'get_calendar_events,open_loops', 900, 40, 3000, 2100),
                ('2026-12-18T09:05:00-07:00', 'app', 'a10b67ee1795', 'Lights off', 'Done.', '', 0, 0, 0, 300);
            INSERT INTO usage VALUES ('2026-12-18', 3, 1000, 100, 3000, 50);
            INSERT INTO usage_kind VALUES ('2026-12-18', 'chat', 2, 900, 40, 3000, 50), ('2026-12-18', 'background', 1, 100, 60, 0, 0);
            INSERT INTO usage_job VALUES ('2026-12-18', 'chat', 'claude-sonnet', 2, 900, 40, 3000, 50, 4000), ('2026-12-18', 'email-triage', 'claude-haiku', 1, 100, 60, 0, 0, 900);
            """);

        var report = Converter.Convert(Db, path => new DeltaDb(path), OldTables.Delta);

        Assert.Contains(("usage_job", 2, 2), report.Tables);
        var options = new DeltaOptions { DataDirectory = _dir, Engine = false };
        using (var db = LocalDb.Open(options))
        {
            var asked = db.Episodes.Single(e => e.Id == 1);
            Assert.Equal(["getCalendarEvents", "openLoops"], asked.Tools);
            Assert.Equal(("watch", "12", (long?)2100), (asked.Source, asked.Conversation, asked.ElapsedMs));
            Assert.Empty(db.Episodes.Single(e => e.Id == 2).Tools);
        }
        var store = new Store(options);
        var day = new DateOnly(2026, 12, 18);
        Assert.Equal(900 + 40 + 50 + 300, store.TokensUsed(day, UsageKind.Chat));
        store.AddUsage(day.ToDateTime(new TimeOnly(9, 0)), new ModelCall("email-triage", ModelEngine.Claude, "claude-haiku", CallEffort.Low, 10, 5, 0, 0, 0, 100), UsageKind.Background);
        Assert.Equal(100 + 60 + 15, store.TokensUsed(day, UsageKind.Background));
        var triage = Assert.Single(store.JobUsageSince(90), u => u.Job == "email-triage");
        Assert.Equal((2L, 1000L), (triage.Requests, triage.ElapsedMs));
        store.AddEpisode("web", "13", "Thanks", "Any time.", [], 1, 1, 0, 10);
        using var after = LocalDb.Open(options);
        Assert.Equal(3, after.Episodes.Single(e => e.Conversation == "13").Id);
    }

    [Fact]
    public void NotificationsAndReactionsAreCarriedTypedInOneSpelling()
    {
        var now = DateTimeOffset.Now;
        string At(double hours) => now.AddHours(hours).ToString("o");
        Old(OldSchemas.Outbox + $$"""
            INSERT INTO outbox (created, kind, title, message, tag, lead, items, subject, actions) VALUES
                ('{{At(-5)}}', 'brief', 'Morning', 'Garden club at 6.', 'delta-brief', 'Today:', '[{"Title":"Garden club","Detail":"Hall","When":"6 pm","Category":"schedule"}]', '', ''),
                ('{{At(-4)}}', 'nudge', 'Talking with Robin', '• Bulbs', 't', '', '', 'loop:4,loop:7',
                    '[{"Id":"done","Label":"Handled","Subject":"loop:4,loop:7","Opens":false},{"Id":"not_a_thing","Label":"Not a thing","Subject":"loop:4,loop:7","Opens":false}]'),
                ('{{At(-3)}}', 'command', 'alarm', '{"at":"07:00"}', 'cmd-1', '', '', '', '');
            INSERT INTO feedback (ts, kind, subject, signal, detail, via) VALUES
                ('{{At(-4.5)}}', 'notification', '1', 'opened', NULL, 'phone'),
                ('{{At(-3.5)}}', 'notification', '2', 'dismissed', NULL, 'phone'),
                ('{{At(-3.4)}}', 'loop', '4', 'wont_do', 'Bulbs', 'sync'),
                ('{{At(-3.35)}}', 'loop', '7', 'not_mine', 'someone_else', 'app'),
                ('{{At(-3.3)}}', 'insight', 'budget:2026-12:over:1', 'not_useful', 'Over on dining', 'app'),
                ('{{At(-3.2)}}', 'suggestion', '3', 'turned_down', 'fact: likes tulips', 'web'),
                ('{{At(-3.1)}}', 'chat', '127', 'thumbs_up', NULL, 'phone'),
                ('{{At(-3.0)}}', 'tool', 'add_todo', 'error', 'No such list', 'chat');
            """);

        var report = Converter.Convert(Db, path => new DeltaDb(path), OldTables.Delta);

        Assert.Contains(("feedback", 8, 8), report.Tables);
        var options = new DeltaOptions { DataDirectory = _dir, Engine = false };
        using (var db = LocalDb.Open(options))
        {
            var brief = db.Notifications.Single(n => n.Id == 1);
            Assert.Equal((NotificationKind.Brief, "Today:"), (brief.Kind, brief.Lead));
            Assert.Equal(new NoticeItem("Garden club", "Hall", "6 pm", "schedule"), Assert.Single(brief.Items));
            var nudge = db.Notifications.Single(n => n.Id == 2);
            Assert.Equal(["loop:4", "loop:7"], nudge.Subjects);
            Assert.Equal([new NoticeAction("done", "Handled", "loop:4,loop:7"), new NoticeAction(Triage.NotAThing, "Not a thing", "loop:4,loop:7")], nudge.Actions);
            Assert.Equal([FeedbackSignal.Opened, FeedbackSignal.Dismissed, FeedbackSignal.WontDo, FeedbackSignal.NotMine, FeedbackSignal.NotUseful, FeedbackSignal.TurnedDown, FeedbackSignal.ThumbsUp,
                FeedbackSignal.Error], db.Feedback.OrderBy(f => f.Id).Select(f => f.Signal));
            Assert.Equal("addTodo", db.Feedback.Single(f => f.Kind == FeedbackKind.Tool).Subject);  // a tool by its name now
            Assert.Equal(["Bulbs", "someoneElse"], db.Feedback.Where(f => f.Kind == FeedbackKind.Loop).OrderBy(f => f.Id).Select(f => f.Detail));
        }
        var outbox = new Outbox(options);
        var feedback = new Feedback(options, NullLogger<Feedback>.Instance);
        Assert.Equal(1, outbox.Dismissed("loop:7"));
        Assert.Equal("loop:4,loop:7", outbox.Since(now.AddDays(-1)).Single(i => i.Id == 2).Subject);
        var reactions = feedback.NotificationReactions(1).ToDictionary(r => r.Id, r => r.Reaction);
        Assert.Equal((NotificationReaction.Opened, NotificationReaction.Dismissed, false), (reactions[1], reactions[2], reactions.ContainsKey(3)));
        Assert.Equal(4, outbox.Add(NotificationKind.Note, "Read: minutes", "…", "n"));
    }

    [Fact]
    public void TheActivityLogAndItsPatternsAreCarriedInTheSpellingDeltaWritesNow()
    {
        var now = DateTimeOffset.Now;
        string At(double days) => now.AddDays(days).ToString("o");
        string Params(string extra = "") => $$"""{"Day":1,"Weekday":null,"Weekdays":false,"Daily":false,"Minutes":null,"EveryDays":null,"Median":null,"Spread":null,"LastValue":null,"After":{{(extra.Length > 0 ? $"\"{extra}\"" : "null")}},"AfterLast":null,"Window":null,"AfterName":null}""";
        Old(OldSchemas.Activity + OldSchemas.Patterns + $$"""
            INSERT INTO activity (stream, entity, kind, time, value, due, ref, label) VALUES
                ('money', 'Ridgeview Power', 'bill_due', '{{At(-20)}}', 112.5, '2026-12-30', '<m1@power.example>', 'Your bill is ready'),
                ('money', 'Ridgeview Power', 'payment_received', '{{now.AddDays(-2).ToOffset(TimeSpan.FromHours(-7)).ToString("o")}}', 112.5, NULL, '<m2@power.example>', ''),
                ('calendar', 'Garden club', 'all_day', '{{At(-6)}}', NULL, NULL, 'cal:garden club:1', 'Hall'),
                ('action', 'alarm', 'set_alarm', '{{At(-1)}}', NULL, NULL, 'set_alarm:a1', ''),
                ('action', 'search', 'web_search', '{{At(-1)}}', NULL, NULL, 'web_search:s1', ''),
                ('home', 'Robin', 'arrived', '{{At(-0.5)}}', NULL, NULL, 'person.robin:1', ''),
                ('delta', 'morning brief', 'opened', '{{At(-300)}}', NULL, NULL, 'opened:morning brief:1', '');
            INSERT INTO patterns (key, stream, entity, kind, type, text, confidence, support, last, next, params, updated, active, hidden, verdict) VALUES
                ('money|ridgeviewpower|payment_received|cadence', 'money', 'Ridgeview Power', 'payment_received', 'cadence', 'You pay Ridgeview Power on about the 1st of the month',
                    0.5, 4, '{{At(-2)}}', '{{At(28)}}', '{{Params()}}', '{{At(-1)}}', 1, 0, 'yes'),
                ('follows|money|ridgeviewpower|bill_due|text|robin|in', 'text', 'Robin', 'in', 'follows', 'Robin texts you within 2 hours after Ridgeview Power''s bill comes',
                    0.7, 6, '{{At(-3)}}', NULL, '{{Params("money|ridgeviewpower|bill_due")}}', '{{At(-1)}}', 1, 0, NULL),
                ('home|robin|left|cadence', 'home', 'Robin', 'left', 'cadence', 'Robin leaves home on weekdays', 0.6, 9, '{{At(-1)}}', NULL, '{{Params()}}', '{{At(-1)}}', 1, 1, 'no'),
                ('call|hazel|call|cadence', 'call', 'Hazel', 'call', 'cadence', 'A call with Hazel on Sundays', 0.6, 5, '{{At(-40)}}', NULL, '{{Params()}}', '{{At(-30)}}', 0, 0, NULL);
            """);

        var report = Converter.Convert(Db, path => new DeltaDb(path), OldTables.Delta);

        Assert.Contains(("activity", 7, 7), report.Tables);
        Assert.Contains(("patterns", 4, 4), report.Tables);
        var options = new DeltaOptions { DataDirectory = _dir, Engine = false };
        using (var db = LocalDb.Open(options))
        {
            // A tool's name as it's called now; the model's server tools keep the API's.
            Assert.Equal(["billDue", "paymentReceived", "allDay", "setAlarm", "web_search", "arrived", "opened"], db.Activity.OrderBy(a => a.Id).Select(a => a.Kind));
            Assert.Equal(["setAlarm:a1", "web_search:s1"], db.Activity.Where(a => a.Stream == ActivityStream.Action).OrderBy(a => a.Id).Select(a => a.Ref));
            var bill = db.Activity.Single(a => a.Id == 1);
            Assert.Equal((ActivityStream.Money, (DateOnly?)new DateOnly(2026, 12, 30), (double?)112.5), (bill.Stream, bill.Due, bill.Value));
            var follows = db.Patterns.Single(p => p.Type == PatternType.Follows);
            Assert.Equal("follows|money|ridgeviewpower|billDue|text|robin|in", follows.Key);
            Assert.Equal("money|ridgeviewpower|billDue", follows.Params.After);
            Assert.Equal((true, (bool?)false), (db.Patterns.Single(p => p.Key == "home|robin|left|cadence").Hidden, db.Patterns.Single(p => p.Key == "home|robin|left|cadence").Right));
        }

        var activity = new Activity(options);
        Assert.Equal(now.AddDays(-0.5).ToUnixTimeSeconds(), activity.Latest(ActivityStream.Home)!.Value.ToUnixTimeSeconds());
        // Compared as instants, whatever offset each was written in; oldest first.
        Assert.Equal(["Garden club", "Ridgeview Power", "alarm", "search", "Robin"], activity.Since(now.AddDays(-10)).Select(e => e.Entity));
        var patterns = new Patterns(options, activity);
        var all = patterns.All();
        Assert.Equal(3, all.Count);  // the one not found last time isn't used
        var paid = all.Single(p => p.Kind == "paymentReceived");
        Assert.Equal((true, 0.8, 1), (paid.Right, paid.Confidence, paid.P.Day));  // the user said it's right: trusted
        Assert.True(all.Single(p => p.Stream == ActivityStream.Home).Hidden);

        // Found again under the spelling Delta writes now: the same pattern, still the user's.
        activity.Record(new ActivityEvent(ActivityStream.Money, "Ridgeview Power", "paymentReceived", now.AddDays(-1), Ref: "<m3@power.example>"));
        Assert.True(patterns.SetHidden("money|ridgeviewpower|paymentReceived|cadence", true));
        Assert.False(patterns.SetVerdict("money|ridgeviewpower|payment_received|cadence", false));
    }

    [Fact]
    public void APatternKeptUnderBothSpellingsOfItsKindIsOneWithWhatTheUserSaid()
    {
        Old(OldSchemas.Patterns + """
            INSERT INTO patterns (key, stream, entity, kind, type, text, confidence, support, last, next, params, updated, active, hidden, verdict) VALUES
                ('money|ridgeviewpower|bill_due|cadence', 'money', 'Ridgeview Power', 'bill_due', 'cadence', 'old', 0.5, 4, '2026-10-01T09:00:00Z', NULL, '{}', '2026-10-02T09:00:00Z', 0, 0, 'yes'),
                ('money|ridgeviewpower|billDue|cadence', 'money', 'Ridgeview Power', 'billDue', 'cadence', 'new', 0.6, 6, '2026-12-01T09:00:00Z', NULL, '{}', '2026-12-02T09:00:00Z', 1, 0, NULL);
            """);

        var report = Converter.Convert(Db, path => new DeltaDb(path), OldTables.Delta);

        Assert.Contains(("patterns", 2, 1), report.Tables);
        using var db = LocalDb.Open(new DeltaOptions { DataDirectory = _dir, Engine = false });
        var bill = Assert.Single(db.Patterns);
        Assert.Equal(("new", true, (bool?)true), (bill.Text, bill.Active, bill.Right));
    }

    [Fact]
    public void SuggestionsLessonsAndTheReflectionsRunsAreCarriedTyped()
    {
        var now = DateTimeOffset.Now;
        string At(double days) => now.AddDays(days).ToString("o");
        var vector = MemoryIndex.ToBytes([0.6f, 0.8f]);
        Old(OldSchemas.Suggestions + $$"""
            INSERT INTO suggestions (kind, text, why, source, confidence, created, status, decided, result_id, setting, value) VALUES
                ('lesson', 'Keep briefs under four items.', 'You said so.', 'chat', 'high', '{{At(-9)}}', 'kept', '{{At(-8)}}', 1, NULL, NULL),
                ('fact', 'Jordan banks with Harbor.', 'Statements.', 'bills', 'medium', '{{At(-3)}}', 'pending', NULL, NULL, NULL, NULL),
                ('preference', 'Jordan prefers morning appointments.', 'Calendar.', 'calendar', 'medium', '{{At(-7)}}', 'turned_down', '{{At(-6)}}', NULL, NULL, NULL),
                ('tuning', 'Remember a little less.', 'Measured.', 'measured', 'high', '{{At(-5)}}', 'replaced', '{{At(-4)}}', NULL, 'MemoryMinScore', '0.42'),
                ('fact', 'Hazel keeps the minutes.', 'Garden club notes.', 'notes', 'medium', '{{At(-2)}}', 'pending', NULL, NULL, NULL, NULL);
            INSERT INTO lessons (text, created, source) VALUES
                ('Keep briefs under four items.', '{{At(-8)}}', 'suggested:1'),
                ('Say the weather in Celsius.', '{{At(-20)}}', 'user'),
                ('Ask Pat before booking the hall.', '{{At(-1)}}', 'shared:hgc:suggestion:4');
            INSERT INTO reflection_runs (time, since, proposed, duplicates, note) VALUES
                ('{{At(-3)}}', '{{At(-4)}}', 1, 2, '1 new'), ('{{At(-2)}}', '{{At(-3)}}', 1, 0, '1 new');
            """);
        using (var old = new SqliteConnection($"Data Source={Db};Pooling=False"))
        {
            old.Open();
            using var cmd = old.CreateCommand();
            cmd.CommandText = "UPDATE suggestions SET embedding = $e WHERE id = 2";
            cmd.Parameters.AddWithValue("$e", vector);
            cmd.ExecuteNonQuery();
        }

        var report = Converter.Convert(Db, path => new DeltaDb(path), OldTables.Delta);

        Assert.Contains(("suggestions", 5, 5), report.Tables);
        var options = new DeltaOptions { DataDirectory = _dir, Engine = false };
        using (var db = LocalDb.Open(options))
        {
            Assert.Equal([SuggestionStatus.Kept, SuggestionStatus.Pending, SuggestionStatus.TurnedDown, SuggestionStatus.Replaced, SuggestionStatus.Pending],
                db.Suggestions.OrderBy(s => s.Id).Select(s => s.Status));
            var tuning = db.Suggestions.Single(s => s.Id == 4);
            Assert.Equal((SuggestionKind.Tuning, SuggestionSource.Measured, SuggestionConfidence.High, "MemoryMinScore", "0.42"),
                (tuning.Kind, tuning.Source, tuning.Confidence, tuning.Setting, tuning.Value));
            Assert.Equal(SuggestionSource.Notes, db.Suggestions.Single(s => s.Id == 5).Source);
            Assert.Equal(((long?)1, (string?)null), (db.Lessons.Single(l => l.Id == 1).SuggestionId, db.Lessons.Single(l => l.Id == 1).SharedFrom));
            Assert.Equal(((long?)null, (string?)null), (db.Lessons.Single(l => l.Id == 2).SuggestionId, db.Lessons.Single(l => l.Id == 2).SharedFrom));
            Assert.Equal("hgc:suggestion:4", db.Lessons.Single(l => l.Id == 3).SharedFrom);
        }

        var suggestions = new Suggestions(options, null!, new Feedback(options, NullLogger<Feedback>.Instance), null!, null!);
        Assert.Equal([5L, 2L], suggestions.Pending().Select(s => s.Id));
        Assert.Equal([0.6f, 0.8f], suggestions.AllWithVectors().Single(v => v.Suggestion.Id == 2).Vector!);
        Assert.Equal((1, "1 new"), (suggestions.LastRun()!.Value.Proposed, suggestions.LastRun()!.Value.Note));
        // Deleting a lesson kept from a suggestion still turns the suggestion down; one the user added has none to.
        Assert.True(suggestions.DeleteLesson(1, "web"));
        Assert.Equal(SuggestionStatus.Removed, suggestions.Get(1)!.Status);
        Assert.Equal(4, suggestions.AddLesson("Text Robin before 9.").Id);  // the old counter carries on
    }

    [Fact]
    public void OlderSpecialistNotesGetTheUsersWordsFromTheChatOnce()
    {
        var created = DateTimeOffset.Now.AddHours(-2);
        string At(TimeSpan after) => created.Add(after).ToOffset(TimeSpan.FromHours(-7)).ToString("o");  // the chat wrote local times
        Old(OldSchemas.SpecialistNotes + OldSchemas.Thread + $$"""
            INSERT INTO topics (started) VALUES ('{{created:o}}');
            INSERT INTO specialist_notes (specialist, note, about_key, about_title, created) VALUES
                ('travel', 'The Boathouse Grill booking is the Riverside Cafe one', 'travel:dinner-6', 'A dinner for 6', '{{created:o}}'),
                ('travel', 'Told from the command line', NULL, NULL, '{{created.AddMinutes(30):o}}');
            INSERT INTO messages (ts, topic_id, role, text, tools) VALUES
                ('{{At(TimeSpan.FromSeconds(1))}}', 1, 'user', '  the riverside cafe booking is for the whole family ', ''),
                ('{{At(TimeSpan.FromSeconds(1))}}', 1, 'assistant', 'Got it.', 'correct_specialist'),
                ('{{At(TimeSpan.FromMinutes(31))}}', 1, 'user', 'what''s the weather', ''),
                ('{{At(TimeSpan.FromMinutes(31))}}', 1, 'assistant', 'Sunny.', '');
            """);

        var report = Converter.Convert(Db, path => new DeltaDb(path), OldTables.Delta);

        Assert.Contains(("specialist_notes", 2, 2), report.Tables);
        var notes = new SpecialistNotes(new DeltaOptions { DataDirectory = _dir, Engine = false }).For("travel");
        var boathouse = notes.Single(n => n.Note.StartsWith("The Boathouse", StringComparison.Ordinal));
        Assert.Equal(("the riverside cafe booking is for the whole family", "travel:dinner-6"), (boathouse.Said, boathouse.AboutKey));
        Assert.Null(notes.Single(n => n.Note.StartsWith("Told", StringComparison.Ordinal)).Said);  // no correction turn within ten minutes
    }

    [Fact]
    public void TheConversationsAreCarriedTypedAndTheTopicSearchIsMadeAgain()
    {
        Old(OldSchemas.Thread + """
            INSERT INTO topics (id, started, ended, title, summary, facts, open_items, packaged, category, conversation, label) VALUES
                (1, '2026-12-01T09:00:00.0000000-07:00', '2026-12-01T10:00:00.0000000-07:00', 'Robin''s visit', 'Robin visits in December.',
                    '["Robin likes window seats"]', '["Book the airport ride"]', 1, 'travel', 'main', 'delta'),
                (2, '2026-12-02T09:00:00.0000000-07:00', NULL, NULL, NULL, NULL, NULL, 0, NULL, 'main', NULL),
                (3, '2026-12-02T09:30:00.0000000-07:00', NULL, NULL, NULL, NULL, NULL, 0, NULL, 'kitchen', NULL);
            INSERT INTO topic_search (rowid, title, summary, facts, open_items) VALUES (1, 'stale', 'stale', '', '');
            INSERT INTO messages (id, ts, topic_id, role, text, tools, source, cards, label) VALUES
                (1, '2026-12-01T09:00:00.0000000-07:00', 1, 'user', 'When does Robin land?', '', 'app', NULL, 'delta'),
                (2, '2026-12-01T09:00:01.0000000-07:00', 1, 'assistant', 'At 4.', 'get_calendar_events,search_memory', 'app', '', 'delta'),
                (3, '2026-12-02T09:00:00.0000000-07:00', 2, 'user', 'Where''s my package?', '', 'watch', NULL, NULL),
                (4, '2026-12-02T09:00:02.0000000-07:00', 2, 'assistant', 'On the porch.', 'get_packages', 'watch', '[{"kind":"package","data":{"id":4}}]', NULL);
            INSERT INTO side_messages (ts, thread, role, text, tools, cards) VALUES
                ('2026-12-02T10:00:00.0000000-07:00', 'notice:7', 'assistant', 'Dismissed it.', 'noticed', '');
            INSERT INTO profile_facts (id, text, created, source, pinned) VALUES
                (1, 'Drives a hatchback', '2026-11-01T09:00:00Z', 'user', 1),
                (2, 'Robin likes window seats', '2026-12-01T10:05:00Z', 'topic:1', 0),
                (3, 'Ray Mercer is the HGC treasurer', '2026-12-03T09:00:00Z', 'suggested:4', 0),
                (4, 'The board meets Thursdays', '2026-12-04T09:00:00Z', 'shared:board/7', 0),
                (5, 'Takes the early train', '2026-12-05T09:00:00Z', '', 0);
            INSERT INTO turns (id, created, conversation, source, text, status, client_key, side, message_id, topic_id, ended, person) VALUES
                (1, '2026-12-02T16:00:00.0000000+00:00', 'main', 'watch', '', 'done', 'k1', 0, 4, 2, '2026-12-02T16:00:02.0000000+00:00', 'owner'),
                (2, '2026-12-02T16:30:00.0000000+00:00', 'kitchen', 'guest', '', 'interrupted', NULL, 0, NULL, NULL, NULL, 'guest');
            INSERT INTO retrieval_log (at, phase, kind, item_id, score, included, question) VALUES
                ('2026-12-01T09:00:00.5000000-07:00', 'context', 'topic', 1, 0.41, 1, 'When does Robin land?'),
                ('2026-12-01T09:00:00.5000000-07:00', 'context', 'fact', 5, 0.15, 0, 'When does Robin land?');
            INSERT INTO memory_judged (at, kind, item_id, relevant) VALUES ('2026-12-01T09:00:00.5000000-07:00', 'topic', 1, 1);
            """);

        var report = Converter.Convert(Db, path => new DeltaDb(path), OldTables.Delta);

        Assert.Contains(("messages", 4, 4), report.Tables);
        Assert.Contains(("retrieval_log", 2, 2), report.Tables);
        var options = new DeltaOptions { DataDirectory = _dir, Engine = false };
        var thread = new ThreadStore(options);
        // The search is made again from the topics: the packaged one, by its facts' and open items' words too.
        Assert.Equal([1L], thread.SearchTopics("window seats", 5).Select(t => t.Id));
        Assert.Equal([1L], thread.SearchTopics("airport", 5).Select(t => t.Id));
        Assert.Empty(thread.SearchTopics("stale", 5));
        Assert.Equal(TopicCategory.Travel, thread.TopicsByIds([1]).Single().Category);
        var page = thread.Page(null, 10);
        Assert.Equal([MessageRole.User, MessageRole.Assistant, MessageRole.User, MessageRole.Assistant], page.Select(m => m.Role));
        Assert.Equal(["getCalendarEvents", "searchMemory"], page[1].Tools);
        Assert.Equal(("", """[{"kind":"package","data":{"id":4}}]"""), (page[1].Cards, page[3].Cards));
        Assert.Equal(new DateTimeOffset(2026, 12, 2, 16, 0, 2, TimeSpan.Zero), page[3].Time);
        Assert.Equal(2, thread.OpenTopicId());  // each conversation keeps its open topic
        Assert.Equal(3, thread.OpenTopicId("kitchen"));
        Assert.Equal(["noticed"], Assert.Single(thread.SideMessages("notice:7")).Tools);
        var facts = thread.ProfileFacts();
        Assert.Equal([1L, 2, 3, 4, 5], facts.Select(f => f.Id));  // pinned first
        Assert.Equal((1L, 4L, "board/7"), (facts[1].TopicId, facts[2].SuggestionId, facts[3].SharedFrom));
        Assert.True(facts[0].Pinned);
        Assert.Equal((null, null, null), (facts[4].TopicId, facts[4].SuggestionId, facts[4].SharedFrom));  // the user's own
        Assert.Equal(TurnStatus.Done, thread.Turn(1)!.Status);
        Assert.Equal(1, thread.TurnByKey("k1"));
        Assert.Equal(TurnStatus.Interrupted, Assert.Single(thread.OpenTurns(DateTimeOffset.MinValue, "kitchen")).Status);
        // What was retrieved and how it was judged still go together (by when, what and which).
        var index = new MemoryIndex(null!, thread, options, new Store(options), NullLogger<MemoryIndex>.Instance);
        var logged = index.Logged(100000);
        Assert.Equal([(RetrievalPhase.Context, MemoryKind.Topic, 1L, true), (RetrievalPhase.Context, MemoryKind.Fact, 5L, false)],
            logged.Select(r => (r.Phase, r.Kind, r.Id, r.Included)));
        var judged = Assert.Single(index.Judgements(100000));
        Assert.Equal((logged[0].At, MemoryKind.Topic, 1L, true), (judged.At, judged.Kind, judged.Id, judged.Relevant));
        // New messages carry on after the old ones' ids.
        Assert.Equal(5, thread.AddMessage(2, MessageRole.User, "thanks", [], "app"));
    }

    [Fact]
    public void AFactFromSomewhereDeltaNeverKeptOneStopsIt()
    {
        Old(OldSchemas.Thread + "INSERT INTO profile_facts (text, created, source) VALUES ('Something', '2026-12-01T09:00:00Z', 'web:3');");

        var problem = Assert.Throws<ConversionException>(() => Converter.Convert(Db, path => new DeltaDb(path), OldTables.Delta));

        Assert.Contains("profile_facts.source", problem.Message);
    }

    [Fact]
    public void TuningChangesAndTrialsAreCarriedTypedAndTheLastChangeStillApplies()
    {
        Old(OldSchemas.Tuning + """
            INSERT INTO tuning_changes (key, value, previous, at, by, action, why, suggestion_id) VALUES
                ('MemoryMinScore', '0.18', '0.22', '2026-12-01T09:00:00Z', 'user', 'set', 'measured', 4),
                ('NudgeLimits', 'insight:money', '', '2026-12-02T09:00:00Z', 'delta', 'set', 'opened 2 of 12', NULL),
                ('NudgeLimits', '', 'insight:money', '2026-12-03T09:00:00Z', 'user', 'undo', '', NULL),
                ('ReviewMinScore', '0.70', '0.75', '2026-12-04T09:00:00Z', 'self', 'set', 'its own corrections', NULL);
            INSERT INTO tuning_trials (at, key, candidate, outcome, detail, labels) VALUES
                ('2026-12-01T08:00:00Z', 'MemoryMinScore', '0.18', 'offered', '12 near misses', 0),
                ('2026-12-02T08:00:00Z', 'MemoryMinScore', '0.18', 'not_offered', 'waiting', 0),
                ('2026-12-04T08:00:00Z', 'ReviewMinScore', '0.70', 'not_better', 'fewer caught', 9),
                ('2026-12-05T03:00:00Z', 'run', '', 'done', 'memory: same', 0);
            """);

        var report = Converter.Convert(Db, path => new DeltaDb(path), OldTables.Delta);

        Assert.Contains(("tuning_trials", 4, 4), report.Tables);
        var options = new DeltaOptions { DataDirectory = _dir, Engine = false };
        var tuning = new Tuning(options);
        Assert.Equal(0.18, options.MemoryMinScore);  // a change to a setting in DeltaOptions is applied again at start
        Assert.Equal(0.70, options.ReviewMinScore);
        Assert.Empty(options.NudgeLimits);
        Assert.Equal((TuningBy.User, TuningAction.Undo), (tuning.Last(Tuning.Limited)!.By, tuning.Last(Tuning.Limited)!.Action));
        Assert.True(tuning.WasUndone(Tuning.Limited, "insight:money", days: 100000));
        Assert.Equal((long?)4, tuning.Last(Tuning.MemoryScore)!.SuggestionId);
        Assert.Equal([TrialOutcome.Done, TrialOutcome.NotBetter, TrialOutcome.NotOffered, TrialOutcome.Offered], tuning.Trials().Select(t => t.Outcome));
        Assert.Equal(9, tuning.Trials(Tuning.ReviewScore).Single().Labels);
    }

    [Fact]
    public void ALessonFromSomewhereDeltaNeverKeptOneStopsIt()
    {
        Old(OldSchemas.Suggestions + "INSERT INTO lessons (text, created, source) VALUES ('Be brief.', '2026-12-01T09:00:00Z', 'imported');");

        var problem = Assert.Throws<ConversionException>(ConvertEngine);

        Assert.Contains("lessons.source", problem.Message);
    }

    [Fact]
    public void ActivityFromAStreamDeltaNeverHadStopsIt()
    {
        Old(OldSchemas.Activity + "INSERT INTO activity (stream, entity, kind, time, ref) VALUES ('fax', 'Hazel', 'in', '2026-12-01T09:00:00Z', 'f1');");

        var problem = Assert.Throws<ConversionException>(ConvertEngine);

        Assert.Contains("activity.stream", problem.Message);
    }

    [Fact]
    public void ANotificationOfAKindDeltaNeverHadStopsIt()
    {
        Old(OldSchemas.Outbox + "INSERT INTO outbox (created, kind, title, message) VALUES ('2026-12-01T09:00:00Z', 'pager', 'Hi', 'Hi');");

        var problem = Assert.Throws<ConversionException>(ConvertEngine);

        Assert.Contains("outbox.kind", problem.Message);
    }

    [Fact]
    public void UsageCountedForABudgetDeltaNeverHadStopsIt()
    {
        Old(OldSchemas.Store + "INSERT INTO usage_kind VALUES ('2026-12-18', 'overtime', 1, 1, 1, 0, 0);");

        var problem = Assert.Throws<ConversionException>(ConvertEngine);

        Assert.Contains("usage_kind.kind", problem.Message);
    }

    [Fact]
    public void AShoppingItemPutThereByAWayDeltaNeverHadStopsIt()
    {
        Old(OldSchemas.Shopping + "INSERT INTO shopping_items (name, key, added, source) VALUES ('Milk', 'milk', '2026-12-01T09:00:00Z', 'fax');");

        var problem = Assert.Throws<ConversionException>(ConvertEngine);

        Assert.Contains("shopping_items.source", problem.Message);
    }

    [Fact]
    public void ALoopFromASourceDeltaNeverHadStopsIt()
    {
        Old(OldSchemas.Loops + "INSERT INTO loops (direction, source, person, what, created) VALUES ('mine', 'fax', 'Sam', 'Read the fax', '2026-12-01T10:00:00Z');");

        var problem = Assert.Throws<ConversionException>(ConvertEngine);

        Assert.Contains("loops.source", problem.Message);
        Assert.True(Converter.IsOld(Db));
    }

    [Fact]
    public void AMailRuleDeltaNeverKeptStopsIt()
    {
        Old(OldSchemas.Mail + "INSERT INTO mail_rules VALUES ('labels', 3);");

        var e = Assert.ThrowsAny<Exception>(() => ConvertEngine());

        Assert.Contains("labels", e.ToString());
        Assert.True(Converter.IsOld(Db));
    }

    [Fact]
    public void ATravelNoticeDeltaNeverKeptStopsIt()
    {
        Old(OldSchemas.Flights + "INSERT INTO travel_notices VALUES ('boarding-pass:1', 'x');");

        var e = Assert.ThrowsAny<Exception>(() => ConvertEngine());

        Assert.Contains("boarding-pass:1", e.ToString());
        Assert.True(Converter.IsOld(Db));
    }

    [Fact]
    public void ATableNobodyMapsStopsItAndTheOldFileStaysAsItWas()
    {
        Old(OldSchemas.Watches + "CREATE TABLE mystery (x TEXT); INSERT INTO mystery VALUES ('kept');");
        var before = File.ReadAllBytes(Db);

        var problem = Assert.Throws<ConversionException>(ConvertEngine);

        Assert.Contains("mystery", problem.Message);
        Assert.True(Converter.IsOld(Db));
        Assert.Equal(before, File.ReadAllBytes(Db));
        Assert.Equal(["delta.db"], Directory.GetFiles(_dir).Select(Path.GetFileName));
    }

    [Fact]
    public void AValueThatDoesntConvertStopsIt()
    {
        Old(OldSchemas.Watches + """
            INSERT INTO watches VALUES (1, 'packages', '2026-12-14T22:11:16-08:00', '2026-12-28T22:11:16-08:00', '2026-12-14T22:11:16-08:00', 'paused', 0);
            """);

        var problem = Assert.Throws<ConversionException>(ConvertEngine);

        Assert.Equal("watches.status: not a known WatchStatus: paused", problem.Message);
        Assert.True(Converter.IsOld(Db));
    }

    [Fact]
    public void DevicesAndWhatEncryptionRelaysAreCarriedWithTheirSignaturesAsMadeAndTheOldFixUpsDoneOnce()
    {
        var hash = Accounts.HashPassword("correct horse");
        Old(OldSchemas.Devices + $"""
            INSERT INTO devices (id, name, kind, token_hash, paired, last_seen, paired_by, revoked, person, named) VALUES
                (1, 'Robin''s phone', 'phone', 'h1', '2026-11-27T06:03:45.2432194+00:00', '2026-12-18T07:00:00+00:00', 'server', NULL, 'owner', NULL),
                (2, 'HOME-PC', 'pc', 'h2', '2026-11-28T06:00:00+00:00', NULL, 'Robin''s phone', NULL, NULL, NULL),
                (3, 'Study', 'pc', 'h3', '2026-11-28T06:00:00+00:00', NULL, 'server', NULL, 'owner', '2026-12-01T00:00:00+00:00'),
                (4, 'Old', 'browser', 'h4', '2026-11-26T00:00:00Z', NULL, 'server', NULL, NULL, NULL),
                (5, 'Kitchen', 'homeassistant', 'h5', '2026-11-29T00:00:00Z', NULL, 'server', NULL, NULL, NULL),
                (6, 'Firefox', 'session', 'h6', '2026-11-30T00:00:00Z', NULL, 'robin', '2026-12-02T00:00:00Z', 'owner', NULL);
            INSERT INTO pairing_codes VALUES ('c1', '2026-12-18T07:00:00Z', '2099-01-01T00:00:00Z', 'server', 'hgc');
            INSERT INTO accounts (id, username, password_hash, created) VALUES (1, 'Robin', '{hash}', '2026-11-27T06:00:00Z');
            INSERT INTO seal_owner VALUES (1, 'owner-pub', '2026-12-14T19:46:37Z');
            INSERT INTO device_keys VALUES
                ('k1', 1, 'Robin''s phone', 'a1', 's1', '2026-12-14T19:46:29.3975196Z', 'owner', '2026-12-14T19:46:37.4023491Z', 'sig1', NULL, NULL, NULL),
                ('k2', NULL, 'Laptop', 'a2', 's2', '2026-12-15T21:22:56Z', 'k1', '2026-12-15T21:23:00Z', 'sig2', 'owner', '2026-12-16T00:00:00Z', 'sig3');
            INSERT INTO workspaces VALUES ('hgc', 'ws-pub', 'k1', '2026-12-14T20:00:00.1000000Z', 'sig4', '2026-12-14T19:59:00Z'),
                ('work', 'ws2-pub', NULL, NULL, NULL, '2026-12-15T00:00:00Z');
            INSERT INTO sealed_items VALUES ('hgc:T1', 'hgc', '2026-12-14T20:01:00Z', '', '{"{"}"v":1{"}"}'),
                ('hgc:audit-20991231', 'hgc', '2026-12-14T20:02:00.5Z', '2099-12-31T00:00:00Z', '{"{"}"v":2{"}"}');
            """);

        var report = Converter.Convert(Db, path => new DeltaDb(path), OldTables.Delta);

        Assert.Contains(("devices", 6, 6), report.Tables);
        var options = new DeltaOptions { DataDirectory = _dir, Engine = false };
        using (var db = DeltaDb.Open(options))
        {
            var devices = db.Devices.OrderBy(d => d.Id).ToList();
            // A computer goes by "Delta on" its name unless the user named it; whose a device is follows its kind.
            Assert.Equal(["Robin's phone", "Delta on HOME-PC", "Study", "Old", "Kitchen", "Firefox"], devices.Select(d => d.Name));
            Assert.Equal([Who.Owner, Who.Owner, Who.Owner, Who.Guest, Who.Guest, Who.Owner], devices.Select(d => d.Person));
            // A browser that paired with a code is removed; the rest keep whether and when they were.
            Assert.NotNull(devices[3].Revoked);
            Assert.Equal([false, false, false, true, false, true], devices.Select(d => d.Revoked is not null));
            Assert.Equal(DateTimeOffset.Parse("2026-12-02T00:00:00Z"), devices[5].Revoked);
            Assert.Equal(DateTimeOffset.Parse("2026-11-27T06:03:45.2432194+00:00"), devices[0].Paired);
            Assert.Equal(DateTimeOffset.Parse("2026-12-01T00:00:00Z"), devices[2].Named);
            Assert.Equal("hgc", db.PairingCodes.Single().Workspace);
            Assert.Null(db.SealedItems.Single(i => i.Ref == "hgc:T1").Expires);
            Assert.Equal("{\"v\":2}", db.SealedItems.Single(i => i.Ref == "hgc:audit-20991231").Envelope);
        }
        Assert.Equal(["Robin's phone", "Delta on HOME-PC", "Study", "Kitchen"],
            new Devices(options, NullLogger<Devices>.Instance).List().Select(d => d.Name));
        Assert.Equal("Robin", new Accounts(options).Verify("robin", "correct horse"));

        // The signatures are what was signed: kept to the character.
        var keys = new KeyDirectory(options, NullLogger<KeyDirectory>.Instance);
        Assert.Equal("owner-pub", keys.OwnerPub);
        var (k1, k2) = (keys.All()[0], keys.All()[1]);
        Assert.Equal((1L, new Delta.Sealing.KeySignature("owner", "2026-12-14T19:46:37.4023491Z", "sig1")), (k1.DeviceId!.Value, k1.Key.Approval));
        Assert.Null(k1.Key.Revocation);
        Assert.Equal(new Delta.Sealing.KeySignature("owner", "2026-12-16T00:00:00Z", "sig3"), k2.Key.Revocation);
        Assert.Null(k2.DeviceId);
        var sealedStore = new SealedStore(options, NullLogger<SealedStore>.Instance);
        Assert.Equal(new Delta.Sealing.KeySignature("k1", "2026-12-14T20:00:00.1000000Z", "sig4"), sealedStore.Workspace("hgc")!.Approval);
        Assert.Null(sealedStore.Workspace("work")!.Approval);
        Assert.Equal(["hgc:audit-20991231"], sealedStore.Refs("hgc", "audit-").Select(r => r.Ref));
        Assert.Equal(2, sealedStore.Count("hgc"));
    }

    [Fact]
    public void ADeviceOfSomeoneDeltaNeverKnewStopsIt()
    {
        Old(OldSchemas.Devices + "INSERT INTO devices (name, kind, token_hash, paired, paired_by, person) VALUES ('Den', 'phone', 'h', '2026-12-01T00:00:00Z', 'server', 'neighbour');");

        var problem = Assert.Throws<ConversionException>(() => Converter.Convert(Db, path => new DeltaDb(path), OldTables.Delta));

        Assert.Contains("devices.person", problem.Message);
    }

    [Fact]
    public void PhoneSyncIsCarriedTypedByEachFieldsPropertyAndTheUnreadDeletesAreLeft()
    {
        Old(OldSchemas.Sync + """
            INSERT INTO sync_clock VALUES ('loop', 4, 'snoozed_until', '2026-12-10T09:00:00.123Z'), ('memory', 2, 'open_items', '2026-12-11T09:00:00.000Z'),
                ('fact', 7, 'pinned', '2026-12-12T09:00:00.000Z');
            INSERT INTO sync_deleted VALUES ('fact', 3, '2026-12-01T00:00:00.000Z');
            INSERT INTO sync_ops VALUES ('op-1', 'Robin''s phone', 'loop.status', '2026-12-10T08:59:00.000Z', '2026-12-10T09:00:00.123Z', 'kept_server',
                'changed later on the server', 4), ('op-2', 'Robin''s phone', 'fact.add', '2026-12-12T08:00:00.000Z', '2026-12-12T08:00:01.000Z', 'applied', NULL, 7);
            INSERT INTO sync_ids VALUES ('local:abc', 'fact', 7), ('local:def', 'shopping', 12);
            """);

        var report = ConvertEngine();

        Assert.Contains(("sync_deleted", 1, 0), report.Tables);
        using var db = EngineDb.Open(new DeltaOptions { DataDirectory = _dir });
        Assert.Equal([(SyncEntity.Fact, 7L, nameof(StoredProfileFact.Pinned)), (SyncEntity.Memory, 2L, nameof(StoredTopic.OpenItems)),
            (SyncEntity.Loop, 4L, nameof(StoredLoop.SnoozedUntil))], db.FieldChanges.AsEnumerable().Select(c => (c.Entity, c.ItemId, c.Field)).Order());
        Assert.Equal(DateTimeOffset.Parse("2026-12-10T09:00:00.123Z", System.Globalization.CultureInfo.InvariantCulture),
            db.FieldChanges.Single(c => c.Entity == SyncEntity.Loop).Modified);
        var replayed = db.SyncedOps.Find("op-1")!.ToResult();
        Assert.Equal(new SyncResult("op-1", SyncStatus.KeptServer, "changed later on the server", 4), replayed);
        Assert.Equal(SyncEntity.Shopping, db.SyncRefs.Find("local:def")!.Entity);
    }

    [Fact]
    public void AClockOnAFieldThePhoneNeverChangesStopsIt()
    {
        Old(OldSchemas.Sync + "INSERT INTO sync_clock VALUES ('loop', 4, 'quote', '2026-12-10T09:00:00.000Z');");

        var problem = Assert.Throws<ConversionException>(ConvertEngine);

        Assert.Contains("sync_clock.field", problem.Message);
    }

    [Fact]
    public void PlacesAreCarriedByKindAndAReminderForAWholeDayStaysOne()
    {
        Old(OldSchemas.Places + """
            INSERT INTO places VALUES (1, 'node/11', 'Ridgeview Market', 'grocery', 39.7, -105.2, 100), (2, 'way/12', 'Ridgeview Post Office', 'post_office', 39.71, -105.21, 100),
                (3, 'home', 'Home', 'home', 39.72, -105.22, 120);
            INSERT INTO place_cells VALUES ('198:-526', '2026-11-01T00:00:00Z'), ('v2:198:-526', '2026-12-01T00:00:00Z');
            INSERT INTO place_reminders (id, what, kinds, store, from_at, until_at, created, done_at, done_place) VALUES
                (1, 'get cheese', 'grocery,general', '', '2026-11-29T00:00:00', '2026-11-29T23:59:59', '2026-11-28T23:08:11Z', NULL, ''),
                (2, 'mail the return', 'post_office', '', NULL, '2026-12-20T17:30:00', '2026-12-18T09:00:00Z', '2026-12-19T12:00:00Z', 'Ridgeview Post Office');
            """);

        var report = Converter.Convert(Db, path => new DeltaDb(path), OldTables.Delta);

        Assert.Contains(("place_cells", 2, 1), report.Tables);
        var options = new DeltaOptions { DataDirectory = _dir, Engine = false };
        using (var db = DeltaDb.Open(options))
        {
            Assert.Equal([PlaceKind.Grocery, PlaceKind.PostOffice, PlaceKind.Home], db.Places.OrderBy(p => p.Id).Select(p => p.Kind));
            Assert.Equal((198, -526), db.MapSquares.AsEnumerable().Select(s => (s.Row, s.Col)).Single());
            var cheese = db.PlaceReminders.Single(r => r.Id == 1);
            Assert.Equal((new WallTime(new DateOnly(2026, 11, 29)), new WallTime(new DateOnly(2026, 11, 29))), (cheese.From!.Value, cheese.Until));
            Assert.Null(cheese.DonePlace);
        }
        var reminders = new PlaceReminders(options);
        var whole = reminders.Get(1)!;
        Assert.Equal((new DateTime(2026, 11, 29), new DateTime(2026, 11, 29, 23, 59, 59)), (whole.From, whole.Until));
        Assert.Equal([PlaceKind.Grocery, PlaceKind.General], whole.Kinds);
        var mailed = reminders.Get(2)!;
        Assert.Equal((new DateTime(2026, 12, 20, 17, 30, 0), "Ridgeview Post Office", "a post office"), (mailed.Until, mailed.DonePlace, mailed.Where));
    }

    [Fact]
    public void AReminderForAPlaceDeltaDoesntKnowStopsIt()
    {
        Old(OldSchemas.Places + "INSERT INTO place_reminders (what, kinds, store, until_at, created) VALUES ('x', 'grocery,bakery', '', '2026-12-20T00:00:00', '2026-12-18T09:00:00Z');");

        var problem = Assert.Throws<ConversionException>(() => Converter.Convert(Db, path => new DeltaDb(path), OldTables.Delta));

        Assert.Contains("place_reminders.kinds", problem.Message);
    }

    [Fact]
    public void DeltasOwnTablesInAWorkspacesFileAreLeftWhileEmpty()
    {
        Old(OldSchemas.Places);

        Assert.Contains(("places", 0, 0), ConvertEngine().Tables);
    }

    [Fact]
    public void ARowOfDeltasOwnInAWorkspacesFileStopsIt()
    {
        Old(OldSchemas.Places + "INSERT INTO places (osm_id, name, kind, lat, lon, radius) VALUES ('node/1', 'Market', 'grocery', 39.7, -105.2, 100);");

        var problem = Assert.Throws<ConversionException>(ConvertEngine);

        Assert.Contains("places.*", problem.Message);
    }

    [Fact]
    public void ProactivesStateByKeyBecomesATableForEachThingItKept()
    {
        Old(OldSchemas.Proactive + """
            INSERT INTO proactive VALUES
                ('morning:2026-12-18', 'sent'), ('evening:2026-12-18', 'sending'),
                ('brief:2026-12-18:morning', '{"Kind":"morning","Time":"2026-12-18T07:31:02.1234567-07:00","Blurb":"A quiet day.","Items":[{"Category":"owe","Title":"Answer Hazel","Detail":"About the garden club.","Person":"Hazel Brook","When":"today"}],"Noticed":[4],"Parts":[{"Workspace":"work","Line":"two meetings.","Ref":"work:abc"}],"NoticedIds":["personal:insight:4"],"SeenInFull":["delta","personal"]}'),
                ('brief:2026-12-17:evening', '{"Kind":"evening","Time":"2026-12-17T20:01:00-07:00","Blurb":"","Items":[],"Noticed":null,"Parts":null}'),
                ('brief:2026-11-25:morning', '{"Kind":"morning","Time":"2026-11-25T07:30:00-07:00","Headline":"The first one.","Items":[]}'),
                ('setting:brief-time:morning', '07:30'),
                ('birthday-wished', '2026-11-29'),
                ('nudges:2026-12-18', '3'), ('nudges:2026-12-18:insight:money', '1'), ('nudges:2026-12-18:due', '2'),
                ('place:335', '2026-12-18T11:36:43.8785750-07:00'),
                ('checkin:flight:2026-12-20T08:15:ua 512', '2026-12-19T09:00:00.0000000-07:00'),
                ('flight-status:42', '{"Status":"delayed","Gate":"B4","Terminal":"","Departs":"8:55 AM","Arrives":"","Summary":"Delayed 40 min","Source":"app","Updated":"2026-12-20T06:00:00-07:00"}'),
                ('leave:event:1797476400000:dinner with hazel: the late seating', '{"Checked":"2026-12-18T16:54:40.5008608-07:00","LeaveBy":"2026-12-18T17:40:00-07:00","Alerted":null,"AlertedLeaveBy":null}'),
                ('due-loop:26', '2026-12-09'), ('due-list:reminders:call the vet', '2026-11-30'), ('duecheck:2026-11-24', 'done');
            INSERT INTO later VALUES ('loop:12', '2026-12-19T09:00', 'Call Ray Mercer back', '2026-12-18T15:00:00Z'), ('insight:4', '2026-12-20', 'The heating bill', '2026-12-18T15:00:00Z');
            """);

        var report = Converter.Convert(Db, path => new DeltaDb(path), OldTables.Delta);

        Assert.Contains(("proactive", 17, 14), report.Tables);  // the due checks' three are left
        using var db = DeltaDb.Open(new DeltaOptions { DataDirectory = _dir, Engine = false });
        Assert.Equal([(BriefKind.Morning, true), (BriefKind.Evening, false)], db.BriefSends.AsEnumerable().OrderBy(b => b.Kind).Select(b => (b.Kind, b.Sent)));
        var morning = db.Briefs.Single(b => b.Kind == BriefKind.Morning && b.Day == new DateOnly(2026, 12, 18)).ToBrief();
        Assert.Equal(("Hazel Brook", "work:abc"), (morning.Items[0].Person, morning.Parts![0].Ref));
        Assert.Equal(["personal:insight:4"], morning.NoticedIds!);
        Assert.Equal(["delta", "personal"], morning.SeenInFull!);
        var evening = db.Briefs.Single(b => b.Kind == BriefKind.Evening);
        Assert.Equal((new DateOnly(2026, 12, 17), (List<string>?)null), (evening.Day, evening.NoticedIds));  // from before they were kept: rewritten once
        Assert.Equal("The first one.", db.Briefs.Single(b => b.Day == new DateOnly(2026, 11, 25)).Blurb);  // a blurb was first its headline
        Assert.Equal(new TimeOnly(7, 30), db.BriefTimes.Single().At);
        Assert.Equal(new DateOnly(2026, 11, 29), db.BirthdayWishes.Single().Day);
        Assert.Equal(3, db.InterruptionCounts.Single(c => c.Day == new DateOnly(2026, 12, 18)).Count);
        Assert.Equal([("due", 2), ("insight:money", 1)], db.NudgeKindCounts.OrderBy(c => c.Kind).AsEnumerable().Select(c => (c.Kind, c.Count)));
        Assert.Equal(DateTimeOffset.Parse("2026-12-18T11:36:43.8785750-07:00"), db.PlaceNudges.Single(n => n.PlaceId == 335).At);
        Assert.Equal("flight:2026-12-20T08:15:ua 512", db.FlightCheckIns.Single().BookingKey);
        Assert.Equal((FlightStage.Delayed, "B4", FlightNews.App), (db.FlightStatusesSeen.Single().State.Status, db.FlightStatusesSeen.Single().State.Gate, db.FlightStatusesSeen.Single().State.Source));
        var leave = db.LeaveChecks.Single();
        Assert.Equal((BookingKind.Event, DateTimeOffset.FromUnixTimeMilliseconds(1797476400000), "dinner with hazel: the late seating"), (leave.Kind, leave.Starts, leave.Title));
        Assert.Equal((DateTimeOffset.Parse("2026-12-18T17:40:00-07:00"), (DateTimeOffset?)null), (leave.LeaveBy!.Value, leave.Alerted));
        Assert.Equal([("insight:4", new WallTime(new DateOnly(2026, 12, 20))), ("loop:12", WallTime.Parse("2026-12-19T09:00")!.Value)],
            db.LaterItems.OrderBy(l => l.Subject).AsEnumerable().Select(l => (l.Subject, l.Until)));
    }

    [Fact]
    public void AKeyProactiveNeverKeptStopsIt()
    {
        Old(OldSchemas.Proactive + "INSERT INTO proactive VALUES ('mystery:1', 'x');");

        var problem = Assert.Throws<ConversionException>(() => Converter.Convert(Db, path => new DeltaDb(path), OldTables.Delta));

        Assert.Contains("proactive.key: mystery", problem.Message);
    }

    [Fact]
    public void WorkspaceLinksAreCarriedWithTheirSignedSettingsAsSigned()
    {
        Old(OldSchemas.WorkspaceLinks + """
            INSERT INTO workspace_links VALUES
                ('hgc', 7, '2026-12-14T21:00:16.6725701Z', '2026-12-19T03:10:43.7549063Z', '{"version":2,"out":"structure"}', 'keyA', '2026-12-15T21:39:31.1670000Z', 'c2ln', 'agree', 'agreeSig', 'mk1'),
                ('lab', 9, '2026-12-18T00:19:11.5638450Z', NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL);
            INSERT INTO workspace_inbound VALUES ('n1', 'hgc', '{"v":1}', 2048, '2026-12-18T10:00:00.0000000Z');
            INSERT INTO workspace_problems VALUES ('hgc', 'signin:imap', 'HGC needs you to sign in to its mail again', NULL, '2026-12-18T10:00:00Z');
            INSERT INTO workspace_failures VALUES ('cmd1', 'lab', 'Couldn''t close a loop in Lab', 'Lab has no such loop any more.', '2026-12-18T11:00:00Z');
            """);

        Converter.Convert(Db, path => new DeltaDb(path), OldTables.Delta);

        var options = new DeltaOptions { DataDirectory = _dir, Engine = false };
        var hub = new Delta.Workspaces.WorkspaceHub(options,
            new SealedStore(options, Microsoft.Extensions.Logging.Abstractions.NullLogger<SealedStore>.Instance),
            new KeyDirectory(options, Microsoft.Extensions.Logging.Abstractions.NullLogger<KeyDirectory>.Instance),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<Delta.Workspaces.WorkspaceHub>.Instance);
        var hgc = hub.Link("hgc")!;
        Assert.Equal((7L, DateTimeOffset.Parse("2026-12-19T03:10:43.7549063Z"), "mk1"), (hgc.DeviceId, hgc.LastSeen!.Value, hgc.MatchKeyId));
        Assert.Equal(("{\"version\":2,\"out\":\"structure\"}", new Delta.Sealing.KeySignature("keyA", "2026-12-15T21:39:31.1670000Z", "c2ln")), hub.Settings("hgc"));
        Assert.Equal((null, (DateTimeOffset?)null), (hub.Link("lab")!.SettingsSignature, hub.Link("lab")!.LastSeen));
        using var db = DeltaDb.Open(options);
        Assert.Equal((2048L, "hgc"), (db.InboundNotes.Single().Size, db.InboundNotes.Single().Workspace));
        Assert.Equal("signin:imap", db.LinkProblems.Single().Kind);
        Assert.Equal("cmd1", db.FailedCommands.Single().Id);
    }

    private string PictureFile => Path.Combine(_dir, "picture.db");

    [Fact]
    public void ThePictureIsCarriedWithTheJsonTheWorkspacesSentAndEachDecisionTyped()
    {
        var key = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();
        // Skipped records are remembered by a keyed hash of their ids: the key must come along, or none would ever clear.
        var skippedRef = Convert.ToHexString(System.Security.Cryptography.HMACSHA256.HashData(key, "hgc:loop:5"u8.ToArray()), 0, 16);
        Old(OldSchemas.Picture + $$"""
            INSERT INTO records VALUES
                ('hgc:loop:4', 'hgc', 'loop', 'h4', '{"status":"open","tokens":["t1"]}', '{"what":"Order the tulip bulbs"}', 'hgc', NULL, 'hgc', 12, '2026-12-18T09:00:00.0000000-08:00'),
                ('lab:activity:2', 'lab', 'activity', 'h2', '{"at":"2026-12-17"}', NULL, '', 'card-2', 'lab', 3, '2026-12-18T10:00:00.0000000Z');
            INSERT INTO feeds VALUES ('hgc', 12, '2026-12-18T09:00:00.0000000-08:00', 'abc'), ('lab', 3, NULL, NULL);
            INSERT INTO skipped VALUES ('hgc', '{{skippedRef}}', 'loop', 'a loop whose content isn''t labeled as its own', 1, '2026-12-18T09:00:00Z'),
                ('lab', 'R2', '?trip', 'a trip, a kind this Delta doesn''t know', 0, '2026-12-18T10:00:00Z');
            INSERT INTO picture_meta VALUES ('ref_key', '{{Convert.ToBase64String(key)}}');
            INSERT INTO commands VALUES
                ('c1', 'hgc', 'hgc:loop:4', '{"id":"c1","target":"hgc:loop:4","verb":"snooze","args":{"until":"2026-12-20"},"at":"2026-12-18T08:00:00Z"}',
                    '2026-12-18T08:00:00.0000000+00:00', '2026-12-18T08:00:02.0000000+00:00', 1, NULL, NULL, 0, 13),
                ('c2', 'lab', 'lab:activity:2', '{"id":"c2","target":"lab:activity:2","verb":"hide","args":{},"at":"2026-12-18T08:00:00Z"}',
                    '2026-12-18T08:05:00.0000000+00:00', NULL, NULL, NULL, '2026-12-18T08:09:00.0000000+00:00', 2, NULL);
            INSERT INTO attention_done VALUES ('hgc:insight:notify-1', '2026-12-17T07:00:18.1133719-08:00', 'note'),
                ('hgc:insight:notify-2', '2026-12-17T07:00:18Z', 'nudge'), ('lab:insight:notify-1', '2026-12-17T07:00:18Z', 'too old');
            INSERT INTO cross_rechecks VALUES ('hgc:loop:4', '2026-12-18T09:00:00Z');
            INSERT INTO loop_groups VALUES ('hgc:loop:4', 'lab:loop:9', 1, '2026-12-18T09:00:00-08:00', 2, 'model'),
                ('hgc:loop:5', 'lab:loop:9', 0, '2026-12-18T09:00:00Z', 1, 'user'),
                ('hgc:loop:6', 'lab:loop:7', 1, '2026-12-18T09:00:00Z', 2, 'lab');
            INSERT INTO person_ids VALUES ('hgc:person:1', 'pa1b2c3', '2026-12-15T16:42:19.8793634+00:00'),
                ('lab:person:o-Hz_9kQ2mVw7xYp4LrT1aBc', 'pa1b2c3', '2026-12-16T10:00:00Z'), ('hgc:person:phone_12', 'pd4e5f6', '2026-12-16T10:00:00Z');
            INSERT INTO person_matches VALUES ('hgc:person:1', 'lab:person:named_hazel_ellis', 0, '2026-12-16T10:00:00Z');
            INSERT INTO workspace_jobs VALUES ('brief:hgc', 'hgc', 'brief', 'Two loops due this week', NULL, NULL, '2026-12-18T07:00:00Z');
            """, PictureFile);

        var report = Converter.Convert(PictureFile, path => new PictureDb(path), OldTables.Picture);

        Assert.All(report.Tables, t => Assert.Equal(t.Read, t.Added));
        var options = new DeltaOptions { DataDirectory = _dir, Engine = false };
        using var db = PictureDb.Open(options);
        var loop = db.Records.Single(r => r.Id == "hgc:loop:4").ToRecord()!;
        Assert.Equal(("open", "Order the tulip bulbs", "hgc"), ((string?)loop.Structure["status"], (string?)loop.Content!["what"], loop.ContentLabel.Parts.Single()));
        var activity = db.Records.Single(r => r.Id == "lab:activity:2");
        Assert.Equal((null, true, "card-2", 3L), (activity.Content, activity.ContentLabel.IsNone, activity.Card, activity.Seq));
        Assert.Equal(("abc", 12L), (db.Feeds.Find("hgc")!.BatchHash, db.Feeds.Find("hgc")!.LastSeq));
        Assert.Equal(key, db.PictureKeys.Single().RefKey);
        Assert.Equal(skippedRef, db.SkippedRecords.Single(k => k.Feed == "hgc").Ref);
        var trip = db.SkippedRecords.Single(k => k.Feed == "lab");
        Assert.Equal(("trip", false, false), (trip.Kind, trip.KnownKind, trip.Open));
        var done = db.Commands.Find("c1")!;
        Assert.Equal(("snooze", "2026-12-20", true, 13L), (done.Command.Verb, (string?)done.Command.Args["until"], done.Ok, done.DoneSeq));
        var waiting = db.Commands.Find("c2")!;
        Assert.Equal((null, (bool?)null, 2, DateTimeOffset.Parse("2026-12-18T08:09:00Z")), (waiting.Done, waiting.Ok, waiting.Tries, waiting.RetryAt!.Value));
        Assert.Equal([(AttentionHow.Posted, NotificationKind.Note), (AttentionHow.Nudged, null), (AttentionHow.TooOld, null)],
            db.AttentionDone.OrderBy(a => a.Id).AsEnumerable().Select(a => (a.How, a.PostedAs)).ToList());
        Assert.Equal([(JudgedBy.Model, null), (JudgedBy.User, null), (JudgedBy.Workspace, "lab")],
            db.LoopPairs.OrderBy(p => p.A).AsEnumerable().Select(p => (p.By, p.Workspace)).ToList());
        Assert.Equal(DateTimeOffset.Parse("2026-12-15T16:42:19.8793634Z"), db.PersonIds.Find("hgc:person:1")!.Since);
        // A person's id as made now; a Sealed workspace's opaque one as it is (the workspace keeps it).
        Assert.Equal(["hgc:person:1", "hgc:person:phone-12", "lab:person:o-Hz_9kQ2mVw7xYp4LrT1aBc"],
            db.PersonIds.Select(p => p.Gid).AsEnumerable().Order(StringComparer.Ordinal));
        Assert.Equal(((string?)"hgc:person:1", (string?)"lab:person:named-hazel-ellis", false),
            (db.PersonDecisions.Single().A, db.PersonDecisions.Single().B, db.PersonDecisions.Single().Same));  // a person's id as made now
        Assert.Equal("Two loops due this week", db.JobAnswers.Single().ToResult().Line);
        Assert.Equal("hgc:loop:4", db.CrossRechecks.Single().Gid);
    }

    [Fact]
    public void ACommandWhoseBodyIsAnothersStopsIt()
    {
        Old(OldSchemas.Picture + """
            INSERT INTO commands VALUES ('c1', 'hgc', 'hgc:loop:4', '{"id":"c9","target":"hgc:loop:4","verb":"snooze","args":{},"at":""}',
                '2026-12-18T08:00:00Z', NULL, NULL, NULL, NULL, 0, NULL);
            """, PictureFile);

        var e = Assert.Throws<ConversionException>(() => Converter.Convert(PictureFile, path => new PictureDb(path), OldTables.Picture));

        Assert.StartsWith("commands.body:", e.Message);
        Assert.True(Converter.IsOld(PictureFile));
    }

    [Fact]
    public void TheCommandsAProcessAppliedAreCarriedInItsOwnFile()
    {
        Old(OldSchemas.CommandsApplied + """
            INSERT INTO commands_applied VALUES ('c1', 'personal:loop:3', 'status', 1, NULL, '2026-12-18T08:00:00Z'),
                ('c2', 'personal:loop:4', 'snooze', 0, 'There''s no such item.', '2026-12-18T08:01:00Z');
            """);

        ConvertEngine();

        using var db = EngineDb.Open(new DeltaOptions { DataDirectory = _dir });
        Assert.Equal([("c1", true, null), ("c2", false, "There's no such item.")],
            db.AppliedCommands.OrderBy(c => c.Id).AsEnumerable().Select(c => (c.Id, c.Ok, c.Error)).ToList());
    }

    private string PublishFile => Path.Combine(_dir, "publish.db");

    [Fact]
    public void WhatWasPublishedIsCarriedWithItsProgressTypedAndTheBatchOnItsWay()
    {
        Old(OldSchemas.Publish + """
            INSERT INTO published VALUES ('hgc:loop:4', 'loop', 'h4'), ('hgc:message:o-abc', 'message', 'h9');
            INSERT INTO publish_state VALUES ('seq', 41), ('reset', 1), ('scheme', 2);
            INSERT INTO publish_pending VALUES
                (0, 42, 1, 'loop', '{"id":"hgc:loop:4","hash":"h4","structure":{"status":"open"}}'),
                (1, 42, 1, NULL, '{"id":"hgc:loop:5","deleted":true}');
            INSERT INTO opaque_ids VALUES ('hgc:message:o-abc', 'hgc:message:acct-7-12'),
                ('hgc:person:o-Hz_9kQ2mVw7xYp4LrT1aBc', 'hgc:person:named_hazel_ellis');
            """, PublishFile);

        var report = Converter.Convert(PublishFile, path => new PublishDb(path), OldTables.Publish);

        Assert.Equal([("published", 2, 2), ("publish_state", 3, 1), ("publish_pending", 2, 3), ("opaque_ids", 2, 2)], report.Tables);
        using var db = PublishDb.Open(new DeltaOptions { DataDirectory = _dir });
        var progress = db.Progress.Single();
        Assert.Equal((41L, IdScheme.Sealed, true), (progress.Seq, progress.Scheme, progress.ResetPending));
        Assert.Equal((42L, true), (db.PendingBatches.Single().Seq, db.PendingBatches.Single().Reset));
        Assert.Equal([(0, "loop", "hgc:loop:4"), (1, null, "hgc:loop:5")],
            db.PendingRecords.OrderBy(r => r.Ord).AsEnumerable().Select(r => (r.Ord, r.Projector, (string?)r.Record["id"])).ToList());
        Assert.Equal("hgc:message:acct-7-12", db.OpaqueIds.Find("hgc:message:o-abc")!.Id);
        Assert.Equal("message", db.Published.Find("hgc:message:o-abc")!.Projector);

        // A person's id is respelled, and keeps the opaque id Delta knows it by: Delta, which never saw the id, sees the same person.
        Assert.Equal("hgc:person:named-hazel-ellis", db.OpaqueIds.Find("hgc:person:o-Hz_9kQ2mVw7xYp4LrT1aBc")!.Id);
        var ids = new OpaqueIds(new DeltaOptions { DataDirectory = _dir });
        Assert.Equal("hgc:person:o-Hz_9kQ2mVw7xYp4LrT1aBc", ids.Of(ItemId.Of("hgc", RecordKinds.Person, "named-hazel-ellis")).ToString());
        Assert.Equal("hgc:person:named-hazel-ellis", ids.Resolve(ItemId.Of("hgc", RecordKinds.Person, "o-Hz_9kQ2mVw7xYp4LrT1aBc")).ToString());
        var other = ids.Of(ItemId.Of("hgc", RecordKinds.Person, "named-robin-ellis"));  // one never given an opaque id gets its own
        Assert.True(other.Local.StartsWith(SealedShape.OpaquePrefix) && other.Local != "o-Hz_9kQ2mVw7xYp4LrT1aBc");
        Assert.Equal(other, ids.Of(ItemId.Of("hgc", RecordKinds.Person, "named-robin-ellis")));
    }

    [Fact]
    public void AnEmptyBatchOnItsWayIsABatchWithNoRecords()
    {
        Old(OldSchemas.Publish + """
            INSERT INTO publish_state VALUES ('seq', 7), ('scheme', 1);
            INSERT INTO publish_pending VALUES (-1, 8, 1, NULL, '');
            """, PublishFile);

        Converter.Convert(PublishFile, path => new PublishDb(path), OldTables.Publish);

        using var db = PublishDb.Open(new DeltaOptions { DataDirectory = _dir });
        Assert.Equal((8L, true), (db.PendingBatches.Single().Seq, db.PendingBatches.Single().Reset));
        Assert.Empty(db.PendingRecords);
        Assert.Equal((7L, IdScheme.Open, false), (db.Progress.Single().Seq, db.Progress.Single().Scheme, db.Progress.Single().ResetPending));
    }

    [Fact]
    public void AKeyThePublisherNeverKeptStopsIt()
    {
        Old(OldSchemas.Publish + "INSERT INTO publish_state VALUES ('seq', 7), ('cursor', 3);", PublishFile);

        var e = Assert.Throws<ConversionException>(() => Converter.Convert(PublishFile, path => new PublishDb(path), OldTables.Publish));

        Assert.Equal("publish_state.key: not one it kept: cursor", e.Message);
    }

    [Fact]
    public void AWorkspacesAuditLogIsCarriedWithItsOutcomesTypedAndTheSameWordsInItsCard()
    {
        var file = Path.Combine(_dir, "workspace.db");
        Old(OldSchemas.Workspace + """
            INSERT INTO audit VALUES
                (7, '2026-12-18T16:00:00.0000000Z', 'a1', 'Is Thursday 2-4 free?', 'a meeting until 3', 'passed', NULL, 'hgc:x1'),
                (8, '2026-12-18T16:05:00.0000000Z', 'a2', 'Who''s waiting on me?', '', 'held: nothing crossed', 'name: Acme; a ticket number', NULL),
                (9, '2026-12-18T16:06:00.0000000Z', '', 'Delta''s context', 'busy (2)', 'came in', NULL, NULL),
                (10, '2026-12-18T16:07:00.0000000Z', 'a3', 'page: GET /api/captures', '200', 'structure; passages sealed', NULL, NULL);
            DELETE FROM audit WHERE id = 10;
            INSERT INTO audit_sealed VALUES ('2026-12-17', 'ABC');
            INSERT INTO received VALUES ('hgc:n1', '2026-12-18T16:06:00Z', 12), ('hgc:n2', '2026-12-18T16:07:00Z', NULL);
            INSERT INTO outbox VALUES ('a4', '{"id":"a4","at":"2026-12-18T16:08:00Z","forDelta":"","sealed":null,"sig":"c2ln"}', '2026-12-18T16:08:00Z', 2, 'timeout');
            """, file);
        var oldCard = System.Text.Encoding.UTF8.GetString(Delta.Workspaces.Spoke.AuditSealer.Card(new DateOnly(2026, 12, 18), [
            new() { Id = 7, At = DateTimeOffset.Parse("2026-12-18T16:00:00Z"), AskId = "a1", Question = "Is Thursday 2-4 free?", ForDelta = "a meeting until 3",
                Outcome = Delta.Workspaces.Spoke.AuditOutcome.Passed, Ref = "hgc:x1" },
            new() { Id = 8, At = DateTimeOffset.Parse("2026-12-18T16:05:00Z"), AskId = "a2", Question = "Who's waiting on me?",
                Outcome = Delta.Workspaces.Spoke.AuditOutcome.Held, Reasons = ["name: Acme", "a ticket number"] },
            new() { Id = 9, At = DateTimeOffset.Parse("2026-12-18T16:06:00Z"), Question = "Delta's context", ForDelta = "busy (2)",
                Outcome = Delta.Workspaces.Spoke.AuditOutcome.CameIn }]));

        Converter.Convert(file, path => new WorkspaceDb(path), OldTables.Workspace);

        using var db = new WorkspaceDb(file);
        var audit = db.Audit.OrderBy(e => e.Id).ToList();
        Assert.Equal([(7L, Delta.Workspaces.Spoke.AuditOutcome.Passed), (8, Delta.Workspaces.Spoke.AuditOutcome.Held), (9, Delta.Workspaces.Spoke.AuditOutcome.CameIn)],
            audit.Select(e => (e.Id, e.Outcome)).ToList());
        Assert.Equal(["name: Acme", "a ticket number"], audit[1].Reasons);
        Assert.Null(audit[2].AskId);
        // The day's card says it in the same words, so a day already sealed isn't sealed again.
        Assert.Equal(oldCard, System.Text.Encoding.UTF8.GetString(Delta.Workspaces.Spoke.AuditSealer.Card(new DateOnly(2026, 12, 18), audit)));
        Assert.Contains("To Delta (held: nothing crossed): nothing", oldCard);
        Assert.Contains("Held for: name: Acme; a ticket number", oldCard);
        Assert.Equal("ABC", db.SealedAuditDays.Find(new DateOnly(2026, 12, 17))!.Hash);
        Assert.Equal([12L, null], db.ReceivedNotes.OrderBy(n => n.Ref).Select(n => n.NoteId).ToList());
        var waiting = db.Outbox.Single();
        Assert.Equal(("a4", "c2ln", 2, "timeout"), (waiting.Answer.Id, waiting.Answer.Sig, waiting.Attempts, waiting.LastError));
        // An id once given isn't given again (the old counter came along: 10 was taken, then deleted).
        db.Audit.Add(new Delta.Workspaces.Spoke.AuditEntry { At = DateTimeOffset.UtcNow, Question = "q", Outcome = Delta.Workspaces.Spoke.AuditOutcome.CameIn });
        db.SaveChanges();
        Assert.Equal(11, db.Audit.Max(e => e.Id));
    }

    [Fact]
    public void AnAuditOutcomeInNoOnesWordsStopsIt()
    {
        var file = Path.Combine(_dir, "workspace.db");
        Old(OldSchemas.Workspace + "INSERT INTO audit VALUES (1, '2026-12-18T16:00:00Z', 'a1', 'q', '', 'maybe', NULL, NULL);", file);

        var e = Assert.Throws<ConversionException>(() => Converter.Convert(file, path => new WorkspaceDb(path), OldTables.Workspace));

        Assert.Equal("audit.outcome: not an outcome: maybe", e.Message);
    }

    /// <summary>Delta's file as it was: its own places, and tables the engine made there when Delta ran the engine itself.</summary>
    private const string DeltasOldFile = OldSchemas.Places + """
        INSERT INTO places VALUES (1, 'node/1', 'Ridgeview Market', 'grocery', 39.1, -105.2, 120);
        CREATE TABLE mail_rules (key TEXT PRIMARY KEY, value INTEGER NOT NULL);
        INSERT INTO mail_rules VALUES ('rules', 2);
        CREATE TABLE list_seen (list TEXT NOT NULL, item TEXT NOT NULL, since TEXT NOT NULL, PRIMARY KEY (list, item));
        INSERT INTO list_seen VALUES ('shopping', 'beans', '2026-11-28T23:15:22-08:00');
        """ + OldSchemas.CardTerms;

    [Fact]
    public void DeltaConvertsItsOwnFilesOnceAtStartAndLeavesTheEnginesBookkeepingBehind()
    {
        var options = new DeltaOptions { DataDirectory = _dir, Engine = false };
        Old(DeltasOldFile);
        Old(OldSchemas.Picture, Path.Combine(_dir, "picture.db"));
        Old(OldSchemas.Publish, Path.Combine(_dir, "publish.db"));

        var converted = Databases.ReadyDelta(options);

        Assert.Equal(3, converted.Count);
        Assert.StartsWith("delta.db: converted to EF Core", converted[0], StringComparison.Ordinal);
        Assert.Contains("  card_terms: not carried", converted[0]);
        Assert.Contains("  mail_rules: not carried", converted[0]);
        Assert.Contains("  list_seen: 1 rows read, 0 written", converted[0]);
        using (var db = DeltaDb.Open(options))
        {
            Assert.Equal("Ridgeview Market", db.Places.Single().Name);
        }
        // What each did is kept next to its old file.
        Assert.Equal(3, Directory.GetFiles(Path.Combine(_dir, DataContext.BackupFolder), "*.txt").Length);
        Assert.All(new[] { "delta.db", "picture.db", "publish.db" }, f => Assert.False(Converter.IsOld(Path.Combine(_dir, f))));
        // Once: the next start converts nothing.
        Assert.Empty(Databases.ReadyDelta(options));
    }

    [Fact]
    public void TheUsersThingsInAnEngineTableOfDeltasFileStopItAndLeaveTheFileAsItWas()
    {
        var options = new DeltaOptions { DataDirectory = _dir, Engine = false };
        Old(DeltasOldFile + "INSERT INTO card_terms VALUES ('Visa', 24.9, NULL, NULL, 'Intro', NULL, '', '2026-12-01T00:00:00Z');");
        var before = File.ReadAllBytes(Db);

        var e = Assert.Throws<ConversionException>(() => Databases.ReadyDelta(options));

        Assert.Equal("card_terms.*: 1 rows of a workspace engine's in Delta's file: Delta has no engine, so they'd be lost", e.Message);
        SqliteConnection.ClearAllPools();
        Assert.True(Converter.IsOld(Db));
        Assert.Equal(before, File.ReadAllBytes(Db));
        Assert.False(Directory.Exists(Path.Combine(_dir, DataContext.BackupFolder)));
    }

    [Fact]
    public void AWorkspaceConvertsItsLinkAndItsEnginesFilesAtStart()
    {
        var instance = new Delta.Workspaces.Spoke.WorkspaceInstance("hgc", Path.Combine(_dir, "hgc"), machineScope: false);
        var engine = new DeltaOptions { DataDirectory = instance.DataDirectory };
        Old(OldSchemas.Workspace + "INSERT INTO audit VALUES (1, '2026-12-18T16:00:00Z', '', 'Delta''s context', 'busy (2)', 'came in', NULL, NULL);",
            instance.PathOf("workspace.db"));
        Old(OldSchemas.CardTerms + "INSERT INTO card_terms VALUES ('Visa', 24.9, NULL, NULL, 'Intro', NULL, '', '2026-12-01T00:00:00Z');", instance.PathOf("delta.db"));
        Old(OldSchemas.Publish, instance.PathOf("publish.db"));

        var converted = Databases.ReadyWorkspace(instance, engine);

        Assert.Equal(["workspace.db", "delta.db", "publish.db"], converted.Select(c => c[..c.IndexOf(':')]).ToList());
        Assert.Equal(Delta.Workspaces.Spoke.AuditOutcome.CameIn, Assert.Single(new Delta.Workspaces.Spoke.WorkspaceStore(instance).RecentAudit(5)).Outcome);
        using (var db = EngineDb.Open(engine))
        {
            Assert.Equal("Visa", db.CreditCards.Single().Name);
        }
        Assert.Empty(Databases.ReadyWorkspace(instance, engine));
    }

    [Fact]
    public void AWorkspaceWithNoEngineGetsNoEngineFiles()
    {
        var instance = new Delta.Workspaces.Spoke.WorkspaceInstance("hgc", Path.Combine(_dir, "hgc"), machineScope: false);
        var engine = new DeltaOptions { DataDirectory = instance.DataDirectory };

        Assert.Empty(Databases.ReadyWorkspace(instance, engine));

        Assert.True(File.Exists(instance.PathOf("workspace.db")));
        Assert.False(File.Exists(instance.PathOf("delta.db")));
    }

    [Fact]
    public void ADatabaseIsBackedUpBeforeItTakesAMigration()
    {
        var instance = new Delta.Workspaces.Spoke.WorkspaceInstance("hgc", Path.Combine(_dir, "hgc"), machineScope: false);
        Directory.CreateDirectory(instance.DataDirectory);
        // Made by a build whose last migration came before this one's: this build's migrations are still to run.
        Old("""
            CREATE TABLE "__EFMigrationsHistory" (MigrationId TEXT NOT NULL PRIMARY KEY, ProductVersion TEXT NOT NULL);
            INSERT INTO "__EFMigrationsHistory" VALUES ('20260101000000_Before', '10.0.0');
            CREATE TABLE kept (what TEXT);
            INSERT INTO kept VALUES ('as it was');
            """, instance.PathOf("workspace.db"));

        WorkspaceDb.Open(instance).Dispose();

        var backup = Assert.Single(Directory.GetFiles(Path.Combine(instance.DataDirectory, DataContext.BackupFolder)));
        Assert.StartsWith("workspace.db.before-", Path.GetFileName(backup), StringComparison.Ordinal);
        Assert.EndsWith("_Initial", backup, StringComparison.Ordinal);
        using (var copy = new SqliteConnection($"Data Source={backup};Pooling=False"))
        {
            copy.Open();
            using var cmd = copy.CreateCommand();
            cmd.CommandText = "SELECT what FROM kept";
            Assert.Equal("as it was", cmd.ExecuteScalar());
        }
        // A new file has nothing to keep, and one already up to date takes nothing.
        DataContext.ForgetMigrated();
        WorkspaceDb.Open(instance).Dispose();
        Assert.Single(Directory.GetFiles(Path.Combine(instance.DataDirectory, DataContext.BackupFolder)));
        var fresh = new Delta.Workspaces.Spoke.WorkspaceInstance("new", Path.Combine(_dir, "new"), machineScope: false);
        WorkspaceDb.Open(fresh).Dispose();
        Assert.False(Directory.Exists(Path.Combine(fresh.DataDirectory, DataContext.BackupFolder)));
    }
}
