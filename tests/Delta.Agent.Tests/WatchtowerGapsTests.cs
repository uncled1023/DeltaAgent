using Xunit;
using Delta.Agent;

namespace Delta.Agent.Tests;

/// <summary>The watchtower's newer checks: IDs expiring, emails left waiting, slipping promises, double charges, tight plans, check-in.</summary>
public sealed class WatchtowerGapsTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 27, 9, 0, 0, TimeSpan.FromHours(-7));

    private static MailNotice Notice(string id, NoticeKind kind, string payee, string amount, DateTimeOffset received, string? date = null, string service = "",
        string subject = "", string summary = "") =>
        new(id, "personal", received, payee, payee.ToLowerInvariant() + ".com", subject, kind, service, amount, date is null ? null : DateOnly.Parse(date, System.Globalization.CultureInfo.InvariantCulture), true, summary, "", payee);

    [Fact]
    public void APassportIsRaisedMonthsAheadOtherThingsThreeWeeks()
    {
        var passport = Notice("p", NoticeKind.Expiring, "US Department of State", "", Now.AddDays(-1), "2027-02-20", "passport", "Your passport expires soon");
        var card = Notice("c", NoticeKind.Expiring, "Harbor", "", Now.AddDays(-1), "2027-02-20", "credit card", "Your card expires soon");

        var found = Watchtower.Money([passport, card], Now);

        Assert.True(Watchtower.IsIdentity(passport));
        Assert.Single(found);  // 85 days out: the passport, not the card
        Assert.Contains("US Department of State", found[0].Title);
    }

    [Fact]
    public void TheSameChargeTwiceIsFlagged()
    {
        var found = Watchtower.DoubleCharges([
            Notice("a1", NoticeKind.Receipt, "Anthropic", "$59.66", Now.AddDays(-3)),
            Notice("a2", NoticeKind.Receipt, "Anthropic", "$59.66", Now.AddDays(-2)),
            Notice("s1", NoticeKind.PaymentReceived, "CPL", "$245.42", Now.AddDays(-20)),
            Notice("s2", NoticeKind.PaymentReceived, "CPL", "$245.42", Now.AddDays(-9)),   // a month apart: just the next bill
            Notice("b1", NoticeKind.BillDue, "Signal", "$89.81", Now.AddDays(-2)),
            Notice("b2", NoticeKind.BillDue, "Signal", "$89.81", Now.AddDays(-1)),        // reminders, not charges
        ], Now);

        var double_ = Assert.Single(found);
        Assert.Equal("Anthropic: charged $59.66 twice?", double_.Title);
    }

    private static TriagedEmail Email(string person, DateTimeOffset date, string subject) =>
        new("personal", date, person, "x@example.com", null, subject, false, true, EmailUrgency.Normal, "Asks for the budget numbers", null, null, false, false,
            person, subject.ToLowerInvariant(), false, $"m-{person}-{date.Ticks}");

    private static Pattern Reply(string person, double hours) =>
        new($"text|{person}|out|reply", ActivityStream.Text, person, "out", PatternType.Reply, $"You usually answer {person}'s texts quickly", 0.8, 10,
            Now, null, new PatternParams(Median: hours));

    [Fact]
    public void AnEmailLeftWaitingFromSomeoneYouAnswerQuickly()
    {
        var found = Watchtower.ColdThreads([
            Email("Owen Stone", Now.AddDays(-4), "Bylaw meeting time"),   // usually answered within a minute: cold
            Email("Owen Stone", Now.AddHours(-20), "Agenda"),            // too soon to say
            Email("Greta Lindqvist", Now.AddDays(-5), "Volunteers"),      // no quick-reply pattern
        ], [Reply("Owen Stone", 0.02), Reply("Greta Lindqvist", 30)], Now);

        var cold = Assert.Single(found);
        Assert.Equal(("Owen's email is still waiting", InsightKind.ColdThread), (cold.Title, cold.Kind));
    }

    private static Loop L(long id, string source, string person, string what, string? due, LoopDirection direction = Loops.Mine) =>
        new(id, direction, EnumText.Parse<LoopSource>(source)!.Value, "personal", person, what, Days.Parse(due), Now.AddDays(-10), LoopStatus.Open, null, "");

    [Fact]
    public void APromiseToSomeonePastItsDate()
    {
        var found = Watchtower.Promises([
            L(1, "email-sent", "Ray Mercer", "Send the plant sale totals", "2026-11-25"),
            L(2, "manual", "someone", "Drop off the library books", "2026-11-23"),                   // the due-date nudge's
            L(3, "text", "Robin Ellis", "Pick up the cake", "2026-11-28"),          // not due yet
            L(4, "email", "Owen Stone", "Review minutes", "2026-11-26", Loops.Theirs), // theirs, not a promise of the user's
        ], Now);

        var promise = Assert.Single(found);
        Assert.Equal("You owe Ray: Send the plant sale totals", promise.Title);
        Assert.Contains("2 days ago", promise.Detail);
    }

    [Fact]
    public void PlansTooFarApartToMakeInTime()
    {
        Slot S(string title, int startHour, int endHour) => new(title, Now.Date.AddHours(startHour), Now.Date.AddHours(endHour), "event", null);
        var legs = new List<Watchtower.Leg>
        {
            new(S("Dentist", 13, 14), S("Steering meeting", 14, 15), "Ridge Lake", "Riverton", 40),   // 0 min between, 40 to drive
            new(S("Lunch", 11, 12), S("Haircut", 13, 14), "Ridgeview", "Mirror Lake", 10),                  // an hour is plenty
        };

        var found = Watchtower.TooTight(legs, new DateTimeOffset(Now.Date.AddHours(8), Now.Offset));

        var tight = Assert.Single(found);
        Assert.Equal("Not enough time to get to Steering meeting", tight.Title);
        Assert.Contains("about 40 min from Ridge Lake to Riverton", tight.Detail);
    }

    [Fact]
    public void CheckInOpensADayBeforeTheFlight()
    {
        Booking Flight(long id, DateTimeOffset departs) => new(id, BookingKind.Flight, BookingStatus.Confirmed, "Southwest", "Southwest 740.4", "ABC123", "WN1234",
            WallTime.Of(departs.DateTime), null, departs, null, "DEN", "PDX", "", "", "personal", "", "");

        var found = Watchtower.CheckIns([Flight(1, Now.AddHours(20)), Flight(2, Now.AddHours(30)), Flight(3, Now.AddHours(-1))], Now);

        var checkIn = Assert.Single(found);
        Assert.Equal(("Check in for WN1234 to PDX", InsightSeverity.Soon), (checkIn.Title, checkIn.Severity));  // listed; Proactive sends the push
        Assert.Contains("Confirmation ABC123", checkIn.Detail);
    }
}
