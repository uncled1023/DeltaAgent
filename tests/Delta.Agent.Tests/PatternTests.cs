using Xunit;
using Delta.Agent;

namespace Delta.Agent.Tests;

/// <summary>Patterns found in made-up activity (pure functions), and what the watchtower makes of them.</summary>
public sealed class PatternTests
{
    private static readonly TimeSpan Mountain = TimeSpan.FromHours(-7);

    private static DateTimeOffset At(int month, int day, int hour = 9, int minute = 0, int year = 2026) => new(year, month, day, hour, minute, 0, Mountain);

    /// <summary>
    /// The CPL example: the bill comes around the 10th–12th, due the 30th; the payment goes out on the 2nd, from a payment
    /// processor's address but the same payee. October's past-due notice came the day before.
    /// </summary>
    private static List<ActivityEvent> Cpl()
    {
        var events = new List<ActivityEvent>();
        var billDays = new[] { (6, 12), (7, 14), (8, 12), (9, 11), (10, 10), (11, 10) };
        var amounts = new[] { 105.0, 129.0, 141.6, 122.4, 114.6, 245.42 };
        for (var i = 0; i < billDays.Length; i++)
        {
            var (m, d) = billDays[i];
            var due = new DateOnly(2026, m, Math.Min(30, DateTime.DaysInMonth(2026, m)));
            events.Add(new ActivityEvent(ActivityStream.Money, "CPL", "billDue", At(m, d), amounts[i], due, $"bill{m}"));
        }
        foreach (var (m, d) in new[] { (7, 2), (8, 2), (9, 2), (10, 2), (11, 2) })
        {
            events.Add(new ActivityEvent(ActivityStream.Money, "CPL", "paymentReceived", At(m, d, 8), null, null, $"paid{m}"));
        }
        events.Add(new ActivityEvent(ActivityStream.Money, "CPL", "pastDue", At(11, 1), null, null, "pastdue10"));
        return events;
    }

    [Fact]
    public void YouPayCplOnTheSecondAfterItsDue()
    {
        var found = Patterns.Detect(Cpl(), At(11, 27)).ToDictionary(p => p.Type.Name() + ":" + p.Kind);

        var day = found["cadence:paymentReceived"];
        Assert.Equal("You pay CPL on about the 2nd of the month", day.Text);
        Assert.Equal(2, day.P.Day);
        Assert.Equal(new DateTime(2026, 12, 2), day.Next!.Value.Date);

        var lag = found["lag:paymentReceived"];
        Assert.Equal("You usually pay CPL 3 days after it's due", lag.Text);  // due the 30th, paid the 2nd (31-day months: 3)

        Assert.Equal("CPL's bill comes on about the 11th of the month", found["cadence:billDue"].Text);
    }

    [Fact]
    public void ThisMonthsBillWouldBePaidLateSoItSaysSo()
    {
        var events = Cpl();
        var patterns = Patterns.Detect(events, At(11, 27));
        var notices = new[]
        {
            new MailNotice("bill11", "personal", At(11, 10), "CPL", "cpl.com", "Bill is Ready", NoticeKind.BillDue, "electricity", "$245.42", new DateOnly(2026, 11, 30), true, "", "", "CPL"),
            new MailNotice("pastdue10", "personal", At(11, 1), "CPL", "cpl.com", "Payment Past Due", NoticeKind.PastDue, "electricity", "", null, true, "", "", "CPL"),
            new MailNotice("paid11", "personal", At(11, 2), "CPLU", "paymentus.com", "Thank you for your payment!", NoticeKind.PaymentReceived, "", "", null, false, "", "", "CPL"),
        };

        var found = Watchtower.FromPatterns(patterns, notices, At(11, 27));

        var habit = Assert.Single(found, i => i.Key.StartsWith("habit:", StringComparison.Ordinal));
        Assert.Equal("Pay CPL by Mon Nov 30", habit.Title);
        Assert.Contains("which would be Wed Dec 2 this time, after it's due", habit.Detail);
        Assert.Contains("past-due notice on Nov 1", habit.Detail);
        Assert.Contains("($245.42)", habit.Detail);

        var unusual = Assert.Single(found, i => i.Key.StartsWith("amount:", StringComparison.Ordinal));
        Assert.Equal("CPL: $245, about 2× usual", unusual.Title);
    }

    [Fact]
    public void APaymentThatUsuallyHappensByNowIsLate()
    {
        var patterns = Patterns.Detect(Cpl(), At(12, 7));  // no December payment yet

        var late = Assert.Single(Watchtower.FromPatterns(patterns, [], At(12, 7)), i => i.Key.StartsWith("late:", StringComparison.Ordinal)
            && i.Title.Contains("payment", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("No payment to CPL yet", late.Title);
        Assert.Equal(InsightSeverity.Soon, late.Severity);
    }

    [Fact]
    public void AWeekdayAlarmIsAPatternWorthAutomating()
    {
        var events = new List<ActivityEvent>();
        for (var day = 2; day <= 27; day++)
        {
            var date = new DateTime(2026, 11, day);
            if (date.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday) && day % 5 != 0)  // most weekdays
            {
                events.Add(new ActivityEvent(ActivityStream.Action, "alarm", "setAlarm", At(11, day, 6, day % 2 == 0 ? 30 : 35), Ref: $"a{day}"));
            }
        }

        var alarm = Assert.Single(Patterns.Detect(events, At(11, 28)));
        Assert.Equal("Your alarm goes off on weekdays around 6:30 AM", alarm.Text);

        // Offered as a routine Delta runs (kept in How I work), not just a note.
        var idea = Assert.Single(Watchtower.RoutineIdeas([alarm]));
        Assert.Equal(("Set your alarm every weekday at 6:30 AM", RoutineDays.Weekdays, new TimeOnly(6, 30)), (idea.Text, idea.Days, idea.At));
    }

    [Fact]
    public void SomethingOnTheListEveryNineDaysIsDueAgain()
    {
        var events = Enumerable.Range(0, 6).Select(i => new ActivityEvent(ActivityStream.Action, "milk", "addTodo", At(9, 1).AddDays(i * 9), Ref: $"m{i}")).ToList();

        var milk = Assert.Single(Patterns.Detect(events, At(10, 20)));
        Assert.Equal("\"milk\" goes on your list every 9 days or so", milk.Text);

        Assert.Empty(Watchtower.FromPatterns([milk], [], At(10, 20)));  // last on Oct 16: not late yet
        var late = Assert.Single(Watchtower.FromPatterns([milk], [], At(10, 31)));
        Assert.Equal("\"milk\" again?", late.Title);
    }

    [Fact]
    public void ReplyTimeIsLearnedPerPerson()
    {
        var events = new List<ActivityEvent>();
        for (var day = 1; day <= 8; day++)
        {
            events.Add(new ActivityEvent(ActivityStream.Text, "Paige Ellis", "in", At(11, day, 10), Ref: $"in{day}"));
            events.Add(new ActivityEvent(ActivityStream.Text, "Paige Ellis", "out", At(11, day, 12), Ref: $"out{day}"));
        }

        var reply = Assert.Single(Patterns.Detect(events, At(11, 9)), p => p.Type == PatternType.Reply);
        Assert.Equal("You usually answer Paige Ellis's texts within 2 hours", reply.Text);
        Assert.Equal(2, reply.P.Median);
    }

    [Fact]
    public void IrregularThingsAreNotPatterns()
    {
        var days = new[] { 1, 3, 10, 11, 25, 26, 40 };
        var events = days.Select(d => new ActivityEvent(ActivityStream.Action, "pizza", "addTodo", At(9, 1).AddDays(d), Ref: $"p{d}")).ToList();

        Assert.Empty(Patterns.Detect(events, At(10, 20)));
    }

    [Fact]
    public void ThePeopleChecksOnlyNoticeFrequentContactsGoneQuiet()
    {
        var mom = Enumerable.Range(0, 8).Select(i => new ActivityEvent(ActivityStream.Text, "Mom", "in", At(9, 1).AddDays(i * 4), Ref: $"t{i}")).ToList();
        var pattern = Assert.Single(Patterns.Detect(mom, At(10, 1)), p => p.Type == PatternType.Cadence);

        Assert.Empty(Watchtower.FromPatterns([pattern], [], At(10, 1)));  // last Sep 29: 2 days
        var quiet = Assert.Single(Watchtower.FromPatterns([pattern], [], At(10, 10)));
        Assert.Equal("Quiet from Mom", quiet.Title);
    }
}
