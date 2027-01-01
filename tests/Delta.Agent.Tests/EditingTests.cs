using Xunit;
using Delta.Agent;
using Delta.Agent.Data;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace Delta.Agent.Tests;

/// <summary>Changes made by hand on the website (bookings, loops) against a scratch delta.db.</summary>
public sealed class EditingTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "delta-edit-" + Guid.NewGuid().ToString("N"));
    private readonly DeltaOptions _options;
    private readonly Itineraries _itineraries;
    private readonly Loops _loops;
    private static readonly DateTimeOffset From = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset To = new(2027, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public EditingTests()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "anthropic-key.txt"), "test");
        File.WriteAllText(Path.Combine(_dir, "ha-token.txt"), "test");
        _options = new DeltaOptions { DataDirectory = _dir, You = new You { TimeZone = "America/Denver" } };
        var secrets = new Secrets(_options);
        var http = new NoHttp();
        var models = new ModelSelection(_options, secrets, http, NullLogger<ModelSelection>.Instance);
        var quarantine = new Quarantine(_options, http, models, new Store(_options),
            new Delta.Agent.Compartments.ModelGate(_options, new Delta.Agent.Compartments.Owners(_options), [], NullLogger<Delta.Agent.Compartments.ModelGate>.Instance),
            NullLogger<Quarantine>.Instance);
        _itineraries = new Itineraries(_options, quarantine, NullLogger<Itineraries>.Instance);
        _loops = new Loops(_options, NullLogger<Loops>.Instance);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_dir, true);
        }
        catch (IOException)
        {
        }
    }

    /// <summary>A calendar entry: the calendar sync re-reads it every time, like an email read again.</summary>
    private static Booking Dinner(string title, string address, string start = "2026-12-22T16:50-05:00") =>
        new(0, BookingKind.Restaurant, BookingStatus.Confirmed, "", title, "", null, WallTime.Parse(start), null, DateTimeOffset.Parse(start), null,
            "", "", address, "Dinner for 6", "", "", "") { Source = BookingSource.Calendar };

    private void ReadCalendar(Booking b) => _itineraries.Sync(BookingSource.Calendar, From, To, [("dinner", b)]);

    private Booking Only() => Assert.Single(_itineraries.Bookings(From, includeCancelled: true));

    [Fact]
    public void WhatYouChangeStaysWhenTheSourceIsReadAgain()
    {
        ReadCalendar(Dinner("Boathouse Grill", "Willow Park"));
        var id = Only().Id;

        Assert.True(_itineraries.Edit(id, new BookingEdit(null, null, null, "Boathouse Grill (party of 2)", null, "2026-12-22T17:15",
            null, null, null, null, "Dinner for 2")));
        var edited = Only();
        Assert.Equal(BookingFields.Details | BookingFields.Start | BookingFields.Title, edited.YourFields);
        Assert.Equal("2026-12-22T17:15", edited.Start.ToString());
        Assert.Equal(DateTimeOffset.Parse("2026-12-22T22:15:00Z"), edited.StartsAt);  // in the booking's own zone (-05:00), not Delta's

        // The source says something new: the fields you didn't touch follow it, yours stay.
        ReadCalendar(Dinner("Boathouse Grill", "Lakeside Pier, Adventure Park", "2026-12-22T16:30-05:00"));
        var after = Only();
        Assert.Equal("Boathouse Grill (party of 2)", after.Title);
        Assert.Equal("2026-12-22T17:15", after.Start.ToString());
        Assert.Equal(DateTimeOffset.Parse("2026-12-22T22:15:00Z"), after.StartsAt);
        Assert.Equal("Dinner for 2", after.Details);
        Assert.Equal("Lakeside Pier, Adventure Park", after.Address);
    }

    [Fact]
    public void OnlyFieldsThatReallyChangeBecomeYours()
    {
        ReadCalendar(Dinner("Boathouse Grill", "DCA"));
        var b = Only();
        // The editor sends every field back; unchanged ones (and the same time without its offset) aren't claimed.
        Assert.True(_itineraries.Edit(b.Id, new BookingEdit(b.Kind, b.Status, b.Provider, b.Title, b.Confirmation, "2026-12-22T16:50", "",
            b.FromPlace, b.ToPlace, "Lakeside Pier", b.Details)));
        Assert.Equal(BookingFields.Address, Only().YourFields);
    }

    [Fact]
    public void ARemovedBookingStaysRemoved()
    {
        ReadCalendar(Dinner("Boathouse Grill", "DCA"));
        Assert.True(_itineraries.Remove(Only().Id));
        Assert.Empty(_itineraries.Bookings(From, includeCancelled: true));
        ReadCalendar(Dinner("Boathouse Grill", "DCA"));
        Assert.Empty(_itineraries.Bookings(From, includeCancelled: true));
    }

    [Fact]
    public void YourStatusWinsOverTheSource()
    {
        ReadCalendar(Dinner("Boathouse Grill", "DCA"));
        var id = Only().Id;
        Assert.True(_itineraries.Edit(id, new BookingEdit(null, BookingStatus.Cancelled, null, null, null, null, null, null, null, null, null)));
        ReadCalendar(Dinner("Boathouse Grill", "DCA"));
        Assert.Equal(BookingStatus.Cancelled, Only().Status);
    }

    private const string Showing = "2026-12-04T15:45:00-07:00";

    private async Task ReadAsync(string id, string subject, string number, string title, DateTimeOffset sent, string start = Showing, bool cancelled = false,
        string type = "EventReservation", string text = "Your tickets")
    {
        using (var db = EngineDb.Open(_options))
        {
            if (!db.Emails.Any(e => e.MessageId == id))
            {
                db.Emails.Add(new StoredEmail { Account = "personal", Uid = db.Emails.Count() + 1, UidValidity = 1, MessageId = id, Date = sent, Subject = subject });
                db.SaveChanges();
            }
        }
        var what = type == "EventReservation"
            ? $$"""
                "reservationFor":{"@type":"Event","name":"{{title}}","startDate":"{{start}}","location":{"@type":"Place","name":"Cinemaplex","address":"1 Park Ave, Portland"} }
                """
            : $$"""
                "startTime":"{{start}}","reservationFor":{"@type":"FoodEstablishment","name":"{{title}}","address":"2 Park Ave, Portland"}
                """;
        var email = new MimeKit.MimeMessage { Subject = subject };
        email.From.Add(new MimeKit.MailboxAddress("Ticketeer", "no-reply@ticketeer.example"));
        email.Body = new MimeKit.TextPart("html")
        {
            Text = $$"""
                <html><head><script type="application/ld+json">{"@type":"{{type}}","reservationNumber":"{{number}}",
                "reservationStatus":"{{(cancelled ? "http://schema.org/ReservationCancelled" : "http://schema.org/ReservationConfirmed")}}",{{what}} }</script></head>
                <body>{{text}}</body></html>
                """,
        };
        await _itineraries.FromEmailAsync(email, "personal", id, "", sent, CancellationToken.None);
    }

    private static readonly DateTimeOffset Bought = new(2026, 8, 18, 17, 0, 0, TimeSpan.Zero);

    /// <summary>As if an older reader had read everything: it's read again.</summary>
    private void NewReader()
    {
        using var db = EngineDb.Open(_options);
        foreach (var e in db.BookingEmails)
        {
            e.Version = 1;
        }
        db.SaveChanges();
    }

    [Fact]
    public async Task TakingOffWhatTwoEmailsToldOfTakesItOffAndUndoBringsItBack()
    {
        await ReadAsync("m1", "Purchase Confirmation", "AB12CD3", "Cinemaplex", Bought);
        await ReadAsync("m2", "Your visit is coming up", "AB12CD3", "Sand Planet at Cinemaplex", Bought.AddDays(60));
        var shown = Assert.Single(_itineraries.Bookings(From));

        Assert.True(_itineraries.Remove(shown.Id));
        Assert.Empty(_itineraries.Bookings(From));
        await ReadAsync("m3", "Reminder: your visit is tomorrow", "AB12CD3", "Sand Planet, big screen", Bought.AddDays(100));  // still to come then
        Assert.Empty(_itineraries.Bookings(From));

        Assert.True(_itineraries.Edit(shown.Id, new BookingEdit(null, BookingStatus.Confirmed, null, null, null, null, null, null, null, null, null)));
        Assert.Single(_itineraries.Bookings(From));
    }

    [Fact]
    public async Task OneTakenOffThenBookedAgainIsShown()
    {
        await ReadAsync("m1", "Purchase Confirmation", "AB12CD3", "Sand Planet at Cinemaplex", Bought);
        Assert.True(_itineraries.Remove(Only().Id));
        await ReadAsync("m2", "Purchase Confirmation", "XY98ZW7", "Sand Planet at Cinemaplex", DateTimeOffset.Now.AddMinutes(1));
        Assert.Equal("XY98ZW7", Assert.Single(_itineraries.Bookings(From)).Confirmation);
    }

    [Fact]
    public async Task OneTakenOffStaysOffWhenItsEmailIsReadAgainUnderAnotherName()
    {
        await ReadAsync("m1", "Purchase Confirmation", "AB12CD3", "Cinemaplex", Bought);
        Assert.True(_itineraries.Remove(Only().Id));
        NewReader();
        await ReadAsync("m1", "Purchase Confirmation", "AB12CD3", "Sand Planet at Cinemaplex", Bought);
        Assert.Empty(_itineraries.Bookings(From));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnExchangeThatNamesOnlyWhatWasGivenUpTakesItOff(bool readAgain)
    {
        const string text = "You're all set. Your exchange was a success. Exchange summary: Credit $42.00";
        await ReadAsync("m1", "Purchase Confirmation", "AB12CD3", "Cinemaplex", Bought);
        await ReadAsync("m2", "Exchange Confirmation", "AB12CD3", "Sand Planet (2026) at Cinemaplex", Bought.AddDays(60), text: text);
        await ReadAsync("m3", "Purchase Confirmation", "XY98ZW7", "Sand Planet at Cinemaplex", Bought.AddDays(60).AddMinutes(1), "2026-12-06T19:00:00-07:00");
        if (readAgain)
        {
            NewReader();
            await ReadAsync("m2", "Exchange Confirmation", "AB12CD3", "Sand Planet (2026) at Cinemaplex", Bought.AddDays(60), text: text);
            await ReadAsync("m1", "Purchase Confirmation", "AB12CD3", "Cinemaplex", Bought);  // the newest first, as the mail pass does
        }
        Assert.Equal("XY98ZW7", Assert.Single(_itineraries.Bookings(From)).Confirmation);
    }

    [Fact]
    public async Task AnExchangesNewBookingIsKept()
    {
        await ReadAsync("m1", "Purchase Confirmation", "AB12CD3", "Sand Planet at Cinemaplex", Bought);
        await ReadAsync("m2", "Exchange Confirmation", "XY98ZW7", "Sand Planet at Cinemaplex", Bought.AddDays(60), "2026-12-06T19:00:00-07:00",
            text: "Your exchange was a success. Credit left: $4.00");
        Assert.Contains(_itineraries.Bookings(From), b => b.Confirmation == "XY98ZW7");
    }

    [Fact]
    public async Task ACancellationUnderItsOwnNumberAndNameFindsWhatItCancels()
    {
        const string table = "FoodEstablishmentReservation";
        await ReadAsync("m1", "Reservation Confirmation", "3563001", "Cafe Luna Lunch", Bought, type: table);
        await ReadAsync("m2", "Your Reservation has been Canceled", "257", "Cafe Luna", Bought.AddDays(1), cancelled: true, type: table);
        Assert.Empty(_itineraries.Bookings(From));
        await ReadAsync("m3", "Reservation Confirmation", "3563002", "Lunch at Cafe Luna", Bought.AddDays(2), type: table);  // booked again
        Assert.Equal("3563002", Assert.Single(_itineraries.Bookings(From)).Confirmation);
    }

    [Fact]
    public async Task CancellingOneOrderLeavesAnotherForTheSameShow()
    {
        await ReadAsync("m1", "Purchase Confirmation", "AB12CD3", "Sand Planet: The Movie", Bought);
        await ReadAsync("m2", "Purchase Confirmation", "XY98ZW7", "Sand Planet at Cinemaplex", Bought.AddDays(1));
        await ReadAsync("m3", "Order Cancelled", "AB12CD3", "Sand Planet: The Movie", Bought.AddDays(2), cancelled: true);
        Assert.Equal("XY98ZW7", Assert.Single(_itineraries.Bookings(From)).Confirmation);
    }

    [Theory]
    [InlineData("Your flight to Portland is confirmed", true)]
    [InlineData("You've got tickets to the Dome Theater", true)]
    [InlineData("Lakeside Park Confirmation (#LP12340000)", true)]
    [InlineData("Ticketeer Purchase Confirmation - Please Read", true)]   // no travel word, from a site never seen before
    [InlineData("Ticketeer Exchange Confirmation - Please Read", true)]
    [InlineData("Thank You for your order. ( OB - 4471930 )", true)]
    [InlineData("Your order #112-4456789 has shipped", false)]           // a package, not a booking
    [InlineData("Don't Miss 30% Off Movie Night", false)]                // the same site's marketing
    [InlineData("Black Friday Is Here: 30% Off Select Events", false)]
    [InlineData("We're looking forward to seeing you!", false)]          // from someone it never booked with
    public void ABookingIsReadByWhatItsSubjectSaysNotWhoSentIt(string subject, bool read) =>
        Assert.Equal(read, Itineraries.LooksLikeBooking(subject));

    [Theory]
    [InlineData("We're looking forward to seeing you!", true)]
    [InlineData("Your visit is tomorrow", true)]
    [InlineData("A change to your seats", true)]
    [InlineData("Save 20% on Weekday Shows", false)]
    [InlineData("Upgrade Your Weekend Plans", false)]
    public void ASenderThatGaveABookingIsReadForItsChangesAndReminders(string subject, bool read) =>
        Assert.Equal(read, Itineraries.LooksLikeBooking(subject, bookedBefore: true));

    [Theory]
    [InlineData("tickets@mail.dometheater.example", "dometheater.example")]
    [InlineData("No-Reply@DomeTheater.Example", "dometheater.example")]
    [InlineData("orders@shop.example.co.uk", "example.co.uk")]
    [InlineData("\"Dome\" <hello@experience.dometheater.example>", "dometheater.example")]
    public void ASenderIsItsOrganizationsDomain(string from, string sender) => Assert.Equal(sender, Itineraries.SenderOf(from));

    [Fact]
    public async Task ASenderIsLearnedFromTheBookingItsEmailGave()
    {
        const string reminder = "We're looking forward to seeing you!";
        Assert.False(_itineraries.WorthReading(reminder, "hello@experience.dometheater.example"));

        var ticket = new MimeKit.MimeMessage { Subject = "You've got tickets to the Dome Theater" };
        ticket.From.Add(new MimeKit.MailboxAddress("Dome Theater", "tickets@mail.dometheater.example"));
        ticket.Body = new MimeKit.TextPart("html")
        {
            Text = """
                <html><head><script type="application/ld+json">
                {"@context":"http://schema.org","@type":"EventReservation","reservationNumber":"DT12345",
                 "reservationFor":{"@type":"Event","name":"Planetarium show","startDate":"2027-01-16T19:00:00-07:00",
                   "location":{"@type":"Place","name":"Dome Theater","address":"1 Park Ave, Portland"}}}
                </script></head><body>Your tickets</body></html>
                """,
        };
        Assert.Equal(1, await _itineraries.FromEmailAsync(ticket, "personal", "<t1@dometheater.example>", "", DateTimeOffset.Now, CancellationToken.None));

        // Another address of the same sender: its reminder is read now, its marketing still isn't.
        Assert.True(_itineraries.WorthReading(reminder, "hello@experience.dometheater.example"));
        Assert.False(_itineraries.WorthReading("Upgrade Your Weekend Plans", "hello@experience.dometheater.example"));
        Assert.False(_itineraries.WorthReading(reminder, "hello@othertheater.example"));
    }

    [Fact]
    public void TwoThingsFromOneEmailStayTwoThingsEvenAtTheSameTimeAndPlace()
    {
        // The zoo's confirmation: the 10:00 elephant tour, and the day pass that comes with it (dated, no time, stored at 10:00 too).
        var tour = _itineraries.Add(new BookingEdit(BookingKind.Event, null, "Oregon Zoo", "Early Morning with Elephants Walking Tour", "20261102-100000001",
            "2026-12-19T10:00", null, null, null, "4001 Zoo Way, Portland, OR 97221", "Group A, 2 tickets"));
        var pass = _itineraries.Add(new BookingEdit(BookingKind.Event, null, "Oregon Zoo", "Oregon Zoo Day Pass", "20261102-100000001",
            "2026-12-19", null, null, null, "4001 Zoo Way, Portland, OR 97221", "valid any day, 2 passes; for the visit with Early Morning with Elephants Walking Tour"));
        using (var db = EngineDb.Open(_options))
        {
            var at = db.Bookings.Single(b => b.Id == tour).StartsAt;
            foreach (var b in db.Bookings.Where(b => b.Id == tour || b.Id == pass))
            {
                (b.Source, b.MessageId, b.StartsAt) = (BookingSource.Email, "zoo-1", at);
            }
            db.SaveChanges();
        }

        var all = _itineraries.Bookings(From);

        Assert.Equal(2, all.Count);
        Assert.Equal("2026-12-19T10:00", all.Single(b => b.Id == tour).Start.ToString());  // its time isn't lost to the pass's date
        Assert.Equal("Oregon Zoo Day Pass", all.Single(b => b.Id == pass).Title);
        Assert.Contains("Early Morning with Elephants Walking Tour, Sat Dec 19 10:00 AM", _itineraries.Describe(_itineraries.Trips(From)));
    }

    [Fact]
    public void APlanAddedByHandUsesDeltasTimeZoneAndIsDeletedOutright()
    {
        var id = _itineraries.Add(new BookingEdit(BookingKind.Event, null, "Dome Theater", "Journey to the Stars", null, "2026-12-10T19:00", "2026-12-10T21:00",
            null, null, "Portland", null));
        var b = Only();
        Assert.Equal(id, b.Id);
        Assert.Equal(BookingSource.Manual, b.Source);
        Assert.Equal(DateTimeOffset.Parse("2026-12-11T02:00:00Z"), b.StartsAt);  // 7 PM Mountain
        Assert.Equal(DateTimeOffset.Parse("2026-12-11T04:00:00Z"), b.EndsAt);
        // A calendar sync of the same window leaves it alone (it isn't the calendar's).
        _itineraries.Sync(BookingSource.Calendar, From, To, []);
        Assert.Single(_itineraries.Bookings(From));
        Assert.True(_itineraries.Remove(id));
        Assert.Null(_itineraries.Get(id));
    }

    [Fact]
    public void ALoopIsRewrittenAndTheSyncClockSeesIt()
    {
        var id = _loops.Add(Loops.Mine, LoopSource.Email, "personal", "Hazel Wynn", null, "Write the message", Days.Parse("2026-12-09"), DateTimeOffset.Now, "msg-1")!.Value;
        Assert.True(_loops.Edit(id, "Write the newsletter and send it", "Hazel E.", Loops.Theirs));
        var loop = _loops.Source(id)!.Loop;
        Assert.Equal(("Write the newsletter and send it", "Hazel E.", Loops.Theirs, Days.Parse("2026-12-09")), (loop.What, loop.Person, loop.Direction, loop.Due));
    }

    [Fact]
    public void ADeletedLoopIsGoneAndItsSourceDoesntMakeItAgain()
    {
        var now = DateTimeOffset.Now;
        var fromEmail = _loops.Add(Loops.Mine, LoopSource.Email, "personal", "Sam", null, "Send the photos", null, now, "msg-2")!.Value;
        var byHand = _loops.Add(Loops.Theirs, LoopSource.Manual, "", "Ana", null, "Return the drill", null, now, null)!.Value;

        Assert.True(_loops.Delete(fromEmail));
        Assert.True(_loops.Delete(byHand));
        Assert.DoesNotContain(_loops.List(includeClosed: true), l => l.Id == fromEmail || l.Id == byHand);
        Assert.Null(_loops.Source(byHand));  // added by hand: no source to re-read, so the row goes
        // Reading the email again doesn't bring it back, and it can't be reopened.
        Assert.Null(_loops.Add(Loops.Mine, LoopSource.Email, "personal", "Sam", null, "Send the photos", null, now, "msg-2"));
        Assert.False(_loops.SetStatus(fromEmail, LoopStatus.Open));
    }

    private sealed class NoHttp : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }
}
