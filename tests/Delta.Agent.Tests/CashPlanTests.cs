using Xunit;
using Delta.Agent;

namespace Delta.Agent.Tests;

/// <summary>The cash plan, and the checks on Monarch's transactions and budget.</summary>
public class CashPlanTests
{
    private static readonly DateOnly Today = new(2026, 11, 28);
    private static readonly DateTimeOffset Now = new(2026, 11, 28, 9, 0, 0, TimeSpan.FromHours(-7));

    private static MonarchStream S(string merchant, double amount, string next, string frequency = "monthly", string account = "Checking",
        string category = "Mortgage", string? lastPaid = null) =>
        new(merchant, amount > 0 ? "income" : "expense", merchant, merchant, frequency, DateOnly.Parse(next), lastPaid is null ? null : DateOnly.Parse(lastPaid),
            account, category, amount, "pending");

    // Accounts as Monarch lists them (made-up amounts).
    private static readonly MonarchAccount[] Accounts =
    [
        new("c", "Checking", "Checking", "Harbor", 2320.20, "self"),
        new("s", "Savings", "Savings", "Lantern", 1419.13, "self"),
        new("sp", "Topaz", "Credit Card", "Harbor", -1935.05, "self", 19.49),
        new("cv", "Meridian Classic", "Credit Card", "Meridian Online", -4728.49, "self"),
        new("b", "Keystone Onyx", "Credit Card", "Keystone Rewards", -9359.09, "self", 24.49),
    ];

    private static readonly MonarchStream[] Streams =
    [
        S("PayFlow", 2171.18, "2026-11-28", "semimonthly", category: "Paychecks", lastPaid: "2026-11-13"),
        S("Keystone", -2343.61, "2026-12-02"),
        S("Pioneer", -302.62, "2026-12-03", category: "Loan Repayment"),
        S("Lantern Bank", 5.90, "2026-12-03", account: "Savings", category: "Interest"),
    ];

    [Fact]
    public void WhatStaysIsTheLowestPointPlusTheCushionAndTheRestGoesToTheHighestRate()
    {
        CardDue[] dues = [new("Keystone", 180.6, new DateOnly(2026, 11, 30), "minimum"), new("Meridian", 51.6, new DateOnly(2026, 12, 24), "minimum")];

        var plan = CashPlanner.Build(Accounts, Streams, dues, Today, horizon: 35, cushion: 300);

        Assert.Equal(["Checking"], plan.Spending.Select(a => a.Name));  // savings only earns interest: not counted
        Assert.Equal(["Savings"], plan.SetAside.Select(a => a.Name));
        // The paycheck (Saturday's, so Friday's) hasn't come: counted tomorrow. Bills on their days; the mortgage paid through Keystone isn't Keystone's card.
        Assert.Equal(new DateOnly(2026, 11, 29), plan.Flows.First(f => f.What == "PayFlow").Day);
        Assert.Contains(plan.Flows, f => f.What == "Keystone card payment" && f.Amount == -180.6);
        // Lowest: 2320.20 + 2171.18 - 180.6 - 2343.61 - 302.62 = 1664.55 on Dec 3.
        Assert.Equal(1664.55, plan.Low, 2);
        Assert.Equal(new DateOnly(2026, 12, 3), plan.LowDay);
        Assert.Equal(2320.20 - 1664.55 + 300, plan.Reserve, 2);
        Assert.Equal(1364.55, plan.Free, 2);
        // Highest rate first: Keystone (24.49%) after its minimum, then Topaz; Meridian (no rate known) last.
        Assert.Equal(["Keystone Onyx", "Topaz", "Meridian Classic"], plan.Cards.Select(c => c.Name));
        Assert.Equal(1364.55, plan.Cards[0].Pay, 2);
        Assert.Equal(180.6, plan.Cards[0].Due);
    }

    [Fact]
    public void ALaterDayIsSeenTheWayTodayIsAfterWhatGoesToTheCardsNow()
    {
        CardDue[] dues = [new("Keystone", 180.6, new DateOnly(2026, 11, 30), "minimum"), new("Meridian", 51.6, new DateOnly(2026, 12, 24), "minimum")];
        // "And then on the 15th?": walked 35 days past Dec 15, as the chat tool does.
        var plan = CashPlanner.Build(Accounts, Streams, dues, Today, horizon: 35 + 17, cushion: 300);

        // Today is the plan's own answer.
        var today = CashPlanner.On(plan, Today);
        Assert.Equal(1364.55, today.Free, 2);
        Assert.Equal(new DateOnly(2026, 12, 3), today.LowDay);

        // After the 1,364.55 goes to the cards today, 300 is left at the low on Dec 3; Dec 15's paycheck takes it to 2,471.18.
        // From then on the lowest is Jan 3 (Keystone's 2,343.61 on Jan 2, then Pioneer): 2,471.18 - 51.6 - 180.6 + 2,171.18 - 2,343.61 - 302.62.
        var dec15 = CashPlanner.On(plan, new DateOnly(2026, 12, 15), 1364.55);
        Assert.Equal(2471.18, dec15.Balance, 2);
        Assert.Equal(1763.93, dec15.Low, 2);
        Assert.Equal(new DateOnly(2027, 1, 3), dec15.LowDay);
        Assert.Equal(1463.93, dec15.Free, 2);
        // Nothing paid before then: that much more.
        Assert.Equal(1463.93 + 1364.55, CashPlanner.On(plan, new DateOnly(2026, 12, 15)).Free, 2);

        // The walk lists each item with the balance after it.
        var walk = CashPlanner.Timeline(plan, 1364.55);
        Assert.Contains("less $1,364.55 to the cards = $955.65", walk);
        Assert.Contains("Tue Dec 15: PayFlow $2,171.18 (income) -> $2,471.18", walk);
    }

    [Fact]
    public void WhatsAlreadyPostedIsInTheBalanceAndIsntCountedAgain()
    {
        MonarchTransaction[] posted = [new("t1", Today, "PayFlow", "g", 2171.18, "Paychecks", "Checking", false)];

        var plan = CashPlanner.Build(Accounts, Streams, [], Today, posted: posted);

        Assert.DoesNotContain(plan.Flows, f => f.What == "PayFlow" && f.Day <= Today.AddDays(1));
        Assert.Equal(new DateOnly(2026, 12, 15), plan.Flows.First(f => f.What == "PayFlow").Day);  // the next one
    }

    [Fact]
    public void TwiceAMonthPayComesTheBusinessDayBeforeAWeekendOrBankHoliday()
    {
        // As PayFlow has paid: Fri Nov 13 for Sun Nov 15, Fri Oct 30 for Sat Oct 31; a weekday is its own day.
        Assert.Equal(new DateOnly(2026, 11, 13), CashPlanner.BusinessDayOnOrBefore(new DateOnly(2026, 11, 15)));
        Assert.Equal(new DateOnly(2026, 10, 30), CashPlanner.BusinessDayOnOrBefore(new DateOnly(2026, 10, 31)));
        Assert.Equal(new DateOnly(2026, 11, 30), CashPlanner.BusinessDayOnOrBefore(new DateOnly(2026, 11, 30)));
        // Presidents' Day on the 15th, Memorial Day on the 31st; Christmas on a Saturday isn't moved to the Friday.
        Assert.Equal(new DateOnly(2027, 2, 12), CashPlanner.BusinessDayOnOrBefore(new DateOnly(2027, 2, 15)));
        Assert.Equal(new DateOnly(2027, 5, 28), CashPlanner.BusinessDayOnOrBefore(new DateOnly(2027, 5, 31)));
        Assert.False(CashPlanner.BankHoliday(new DateOnly(2027, 12, 24)));
        // Only pay moves: a bill on a Sunday stays on its day (on the safe side).
        var plan = CashPlanner.Build(Accounts, [S("PayFlow", 2171.18, "2026-12-15", "semimonthly", category: "Paychecks"), S("Rent", -60, "2026-12-13")],
            [], Today);
        Assert.Equal([new DateOnly(2026, 12, 15), new DateOnly(2026, 12, 31)], plan.Flows.Where(f => f.What == "PayFlow").Select(f => f.Day));
        Assert.Equal(new DateOnly(2026, 12, 13), plan.Flows.First(f => f.What == "Rent").Day);
        var weekend = CashPlanner.Build(Accounts, [S("PayFlow", 3618.64, "2027-01-31", "semimonthly", category: "Paychecks")], [], Today, horizon: 70);
        Assert.Equal(new DateOnly(2027, 1, 29), weekend.Flows.First(f => f.What == "PayFlow").Day);  // Sun Jan 31: Fri Jan 29
    }

    [Fact]
    public void PaydayMorningCountsTheDaysPaycheckBeforeMonarchShowsIt()
    {
        // Nov 30 as it was: $2,494.80 in checking, PayFlow due that day and not seen yet, Keystone and Pioneer on Dec 1.
        var payday = new DateOnly(2026, 11, 30);
        MonarchStream[] streams =
        [
            S("PayFlow", 2171.18, "2026-11-30", "semimonthly", category: "Paychecks", lastPaid: "2026-11-13"),
            S("Keystone", -2343.61, "2026-12-01"),
            S("Pioneer", -302.62, "2026-12-01", category: "Loan Repayment"),
        ];
        CardDue[] dues = [new("Keystone", 180.6, payday, "minimum")];

        var plan = CashPlanner.Build(Accounts, streams, dues, payday);

        Assert.Equal(payday, plan.Flows.First(f => f.What == "PayFlow").Day);
        Assert.True(plan.Low > 0);
        Assert.Empty(CashPlanner.RunningShort(plan, new DateTimeOffset(2026, 11, 30, 9, 0, 0, TimeSpan.FromHours(-7))));
    }

    [Fact]
    public void ShortBeforeTheSameDaysPaycheckSaysSoNotTheOneAfter()
    {
        var day = new DateOnly(2026, 11, 29);
        MonarchAccount[] accounts = [new("c", "Checking", "Checking", "Harbor", 60, "self")];
        MonarchStream[] streams =
        [
            S("PayFlow", 2171.18, "2026-11-30", "semimonthly", category: "Paychecks"),
            S("Keystone", -300, "2026-11-30"),
        ];

        var plan = CashPlanner.Build(accounts, streams, [], day);
        var insight = Assert.Single(CashPlanner.RunningShort(plan, new DateTimeOffset(2026, 11, 29, 9, 0, 0, TimeSpan.FromHours(-7))));

        Assert.Equal(new DateOnly(2026, 11, 30), plan.LowDay);
        Assert.EndsWith("if they're taken before PayFlow lands that day.", insight.Detail);
        Assert.DoesNotContain("Dec 15", insight.Detail);
    }

    [Fact]
    public void TwiceAMonthIsTheFifteenthAndTheLastDay()
    {
        Assert.Equal([new DateOnly(2026, 11, 30), new DateOnly(2026, 12, 15), new DateOnly(2026, 12, 31)],
            CashPlanner.Occurrences(new DateOnly(2026, 11, 30), "semimonthly", Today, new DateOnly(2027, 1, 2)).ToList());
        Assert.Equal([new DateOnly(2026, 12, 2), new DateOnly(2027, 1, 2)],
            CashPlanner.Occurrences(new DateOnly(2026, 12, 2), "monthly", Today, new DateOnly(2027, 1, 2)).ToList());
    }

    [Fact]
    public void ACardsPaymentComesFromItsEmailOrLikeLastMonth()
    {
        MailNotice N(string payee, NoticeKind kind, string amount, string date, string summary) =>
            new("m" + date, "personal", Now, "x", "x.com", "s", kind, payee, amount, DateOnly.Parse(date, System.Globalization.CultureInfo.InvariantCulture), false,
                summary, "", payee);
        MailNotice[] notices =
        [
            N("Harbor", NoticeKind.PaymentScheduled, "$35.00", "2026-12-04", "Harbor will pay the $35.00 minimum on Juniper Visa Dec 4."),
            N("Keystone", NoticeKind.PaymentScheduled, "$180.60", "2026-09-30", "Automatic minimum payment of $180.60 on Keystone Onyx Card."),
            N("Shield Insurance", NoticeKind.PaymentScheduled, "$269.95", "2026-12-26", "Shield Insurance AutoPay on credit card ending 7310."),  // a charge on a card
            // A payment the user chose: on its day, not again.
            N("Meridian", NoticeKind.PaymentScheduled, "$600.00", "2026-11-02", "Meridian scheduled a $600.00 card payment from your account."),
        ];

        var dues = CashPlanner.FromEmails(notices, Accounts, Today);

        Assert.Equal(2, dues.Count);
        Assert.All(dues, d => Assert.True(d.Minimum));
        Assert.Contains(dues, d => d.Issuer == "Harbor" && d.Amount == 35 && d.Due == new DateOnly(2026, 12, 4));
        Assert.Contains(dues, d => d.Issuer == "Keystone" && d.Amount == 180.6 && d.Due == new DateOnly(2026, 11, 30));  // Sept 30, a month on until it's ahead
    }

    [Fact]
    public void AMinimumIsOnTheCardItsEmailNames()
    {
        // Two of Harbor's, as Monarch names them (its spelling).
        MonarchAccount[] accounts =
        [
            new("c", "Checking", "Checking", "Harbor", 2551.82, "self"),
            new("pv", "Market Juniper Visa", "Credit Card", "Harbor", -186.91, "self", 17.99),
            new("sp", "Topas Preferred Visa", "Credit Card", "Harbor", -2434.25, "self", 25.99),
        ];
        MailNotice N(string service, string amount, string date, string summary) =>
            new("m" + date, "personal", Now, "x", "x.com", "s", NoticeKind.PaymentScheduled, service, amount,
                DateOnly.Parse(date, System.Globalization.CultureInfo.InvariantCulture), false, summary, "", "Harbor");
        MailNotice[] notices =
        [
            N("Juniper Visa automatic minimum payment", "$38.00", "2026-11-04", "Harbor will automatically pay $38.00 minimum on Juniper Visa due Nov 4."),
            N("Harbor Topaz Preferred Visa minimum payment autopay", "$46.70", "2026-12-24", "Harbor will automatically pay $46.70 minimum on Topaz Preferred card due December 24."),
        ];

        var dues = CashPlanner.FromEmails(notices, accounts, Today);
        // Topaz's email has come; Juniper Visa's minimum is still expected, like last month's.
        // On its due day, when that's known.
        Assert.Equal(new DateOnly(2026, 12, 6), CashPlanner.FromEmails(notices, accounts, Today,
            [new CreditCard { Name = "Juniper", MonarchAccountId = "pv", DueDay = 6 }]).Single(d => d.Amount == 38).Due);
        Assert.Equal("sp", CashPlanner.CardOf(dues.Single(d => d.Amount == 46.7), accounts)?.Id);
        Assert.Equal(("pv", new DateOnly(2026, 12, 4)), (CashPlanner.CardOf(dues.Single(d => d.Amount == 38), accounts)?.Id, dues.Single(d => d.Amount == 38).Due));

        var plan = CashPlanner.Build(accounts, Streams, dues, Today, horizon: 35, cushion: 300);
        Assert.Equal(46.7, plan.Cards.Single(c => c.Name == "Topas Preferred Visa").Due);
        Assert.Equal(38, plan.Cards.Single(c => c.Name == "Market Juniper Visa").Due);

        // One that doesn't say which card is still held back, just not put on either.
        Assert.Null(CashPlanner.CardOf(new CardDue("Harbor", 50, new DateOnly(2026, 12, 20), "Your payment is scheduled."), accounts));
    }

    [Fact]
    public void AMinimumIsCountedEachMonthButAPaymentTheUserChoseOnlyOnItsDay()
    {
        CardDue[] dues =
        [
            new("Meridian", 51.6, new DateOnly(2026, 12, 24), "Meridian AutoPay minimum payment of $51.60"),
            new("Keystone", 1200, new DateOnly(2026, 12, 10), "Keystone scheduled a $1,200.00 payment", Minimum: false),
        ];

        var plan = CashPlanner.Build(Accounts, Streams, dues, Today, horizon: 60, cushion: 300);

        Assert.Equal([new DateOnly(2026, 12, 24), new DateOnly(2027, 1, 24)], plan.Flows.Where(f => f.What.StartsWith("Meridian")).Select(f => f.Day));
        Assert.Equal(new DateOnly(2026, 12, 10), Assert.Single(plan.Flows, f => f.What.StartsWith("Keystone card")).Day);
    }

    [Fact]
    public void TheSameChargeTwiceIsQuestionedButNotAPendingCopy()
    {
        MonarchTransaction T(string id, string date, double amount, bool pending = false, string category = "Coffee") =>
            new(id, DateOnly.Parse(date), "Bean Street", "bs", amount, category, "Topaz", pending);

        var found = MonarchData.DoubleCharges([T("1", "2026-11-12", -11.85), T("2", "2026-11-14", -11.85), T("3", "2026-11-20", -11.85, pending: true),
            T("4", "2026-11-21", -11.85), T("5", "2026-11-25", -300, category: "Transfer"), T("6", "2026-11-25", -300, category: "Transfer")], Now);

        var one = Assert.Single(found);
        Assert.Equal("Bean Street: charged $11.85 twice?", one.Title);
    }

    [Fact]
    public void ASubscriptionThatWentUpIsSaid()
    {
        MonarchTransaction T(string date, double amount) => new(date, DateOnly.Parse(date), "Spotify", "sp", amount, "Music", "Topaz", false);
        MonarchStream[] streams = [S("Spotify", -21.99, "2026-12-20", account: "Topaz", category: "Music")];

        var found = MonarchData.PriceIncreases(streams, [T("2026-09-20", -19.99), T("2026-10-20", -19.99), T("2026-11-20", -21.99)], Now);

        var up = Assert.Single(found);
        Assert.Equal("Spotify went up: $19.99 → $21.99", up.Title);
        Assert.Contains("$24.00 more a year", up.Detail);
        // A bill that varies (electricity) isn't a price increase.
        Assert.Empty(MonarchData.PriceIncreases([S("CPL", -258.39, "2026-12-01", category: "Electricity")],
            [new("a", new DateOnly(2026, 9, 1), "CPL", "e", -180, "Electricity", "Checking", false),
             new("b", new DateOnly(2026, 10, 1), "CPL", "e", -180, "Electricity", "Checking", false),
             new("c", new DateOnly(2026, 11, 1), "CPL", "e", -258.39, "Electricity", "Checking", false)], Now));
    }

    [Fact]
    public void TheBudgetIsSaidOnceAndCentsOverArentNews()
    {
        MonarchBudgetLine B(string category, double budget, double actual, BudgetVariability variability = BudgetVariability.Flexible, string group = "") =>
            new(new DateOnly(2026, 11, 1), category, group, BudgetLineType.Expense, budget, actual, variability);

        var found = MonarchData.BudgetWarnings([B("Groceries", 360, 510.74), B("Mortgage", 2340, 2340.01, BudgetVariability.Fixed), B("Water", 60, 38.10, BudgetVariability.Fixed),
            B("", 120, 1124.05, group: "Shopping"), B("Gas", 120, 90)], Now);

        var over = Assert.Single(found);  // gas: $90 of $120 with 2 days left is fine
        Assert.Equal("2 budget categories are over", over.Title);
        Assert.StartsWith("Shopping (all of it) $1,124.05 of $120.00 ($1,004.05 over); Groceries", over.Detail);

        // On the 10th, $90 of $120 is on pace for about $270.
        var pace = Assert.Single(MonarchData.BudgetWarnings([B("Gas", 120, 90)], new DateTimeOffset(2026, 11, 10, 9, 0, 0, TimeSpan.FromHours(-7))));
        Assert.Equal("Gas is on pace to go over", pace.Title);
        Assert.Contains("about $270.00 at this rate", pace.Detail);
    }
}
