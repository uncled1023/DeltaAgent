using Xunit;
using Delta.Agent;

namespace Delta.Agent.Tests;

/// <summary>Cards paid in full, promotions ending, money that helps most months, and what costs more now.</summary>
public class CardPlanTests
{
    private static readonly DateOnly Today = new(2026, 11, 28);
    private static readonly DateTimeOffset Now = new(2026, 11, 28, 9, 0, 0, TimeSpan.FromHours(-7));

    private static MonarchStream S(string merchant, double amount, string next, string account = "Checking", string category = "Mortgage",
        string frequency = "monthly") =>
        new(merchant, amount > 0 ? "income" : "expense", merchant, merchant, frequency, DateOnly.Parse(next), null, account, category, amount, "active");

    private static MonarchTransaction T(string date, string merchant, double amount, string category, string account = "Checking") =>
        new($"{date}|{merchant}|{amount}", DateOnly.Parse(date), merchant, merchant, amount, category, account, false);

    private static readonly MonarchAccount[] Accounts =
    [
        new("c", "Checking", "Checking", "Granite Brokerage", 3600, "self"),
        new("sp", "Topaz", "Credit Card", "Harbor", -2100, "self", 19.49),
        new("ci", "Meridian Classic", "Credit Card", "Meridian Online", -5040, "self"),
        new("v", "Signal Visa Signature Card", "Credit Card", "Northfield Bank - Credit Cards", -89.81, "self", 33.49),
    ];

    private static readonly MonarchStream[] Streams =
    [
        S("PayFlow", 2171.18, "2026-11-30", category: "Paychecks", frequency: "semimonthly"),
        S("Keystone", -2343.61, "2026-12-01"),
        S("Signal", -89.81, "2026-12-04", account: "Signal Visa Signature Card", category: "Phone"),
    ];

    [Fact]
    public void ACardPaidInFullIsABillOnItsDueDateAndGetsNoExtra()
    {
        CardDue[] dues = [new("Northfield", null, new DateOnly(2026, 12, 22), "autopay, amount not given")];

        // Said once by the user ("I pay the Northfield card off every month"): matched by its bank, as any card's name is.
        var plan = CashPlanner.Build(Accounts, Streams, dues, Today, known: [new CreditCard { Name = "Northfield", PaidInFull = true }]);

        var signal = plan.Cards.Single(c => c.Institution.StartsWith("Northfield"));
        Assert.True(signal.PayInFull);
        Assert.Equal(0, signal.Pay);
        Assert.Contains(plan.Flows, f => f.Day == new DateOnly(2026, 12, 22) && f.Amount == -89.81 && f.Kind == "card");
        Assert.Empty(plan.Unknown);  // its due date is used, not listed as an unknown amount
        Assert.Equal("Signal Visa Signature Card", plan.Cards[^1].Name);  // last: it isn't where extra goes
    }

    [Fact]
    public void ACardPaidInFullWithNoEmailYetIsDueOnItsDueDay()
    {
        var plan = CashPlanner.Build(Accounts, Streams, [], Today, known: [new CreditCard { Name = "Northfield", PaidInFull = true, DueDay = 22 }]);

        Assert.Contains(plan.Flows, f => f.Day == new DateOnly(2026, 12, 22) && f.Amount == -89.81 && f.Kind == "card");
        Assert.Equal(22, plan.Cards.Single(c => c.Institution.StartsWith("Northfield")).DueDay);
    }

    [Fact]
    public void APromotionEndingSoonIsWeighedByWhatItCostsAfterAndIsWarnedAbout()
    {
        CreditCard Meridian(DateOnly ends) => new()
        {
            Name = "Meridian", Apr = 26.99, PromoApr = 0, PromoEnds = ends, PromoKind = PromoKind.BalanceTransfer, Learned = Now,
        };

        var plan = CashPlanner.Build(Accounts, Streams, [], Today, cushion: 300, known: [Meridian(new DateOnly(2027, 1, 31))]);

        // Where a dollar saves the most over 3 years: the Signal card's $89.81 at 33.49% (not marked paid in full here), then
        // Meridian (0% for 2 more months, then 26.99% for 34: more than 36 months at Topaz's 19.49%), then Topaz.
        Assert.True(plan.Free > 89.81);
        var signal = plan.Cards.Single(c => c.Name.StartsWith("Signal"));
        var meridian = plan.Cards.Single(c => c.Name == "Meridian Classic");
        Assert.Equal(89.81, signal.Pay);
        Assert.Equal(Math.Min(plan.Free - 89.81, 5040), meridian.Pay, 2);
        Assert.Equal(plan.Free - meridian.Pay - 89.81, plan.Cards.Single(c => c.Name == "Topaz").Pay, 2);
        Assert.Equal((0.0, 26.99), (meridian.Apr!.Value, meridian.AprAfter!.Value));
        Assert.Equal(1680, meridian.ToClear);  // $5,040 over the 3 payments left (now, late December, late January)
        Assert.Equal(Math.Round(5040 - meridian.Pay, 2), meridian.LeftAtEnd);  // nothing more each month is counted on
        Assert.StartsWith("Balance transfer rate ends Jan 31, 2027, then 26.99%; about $1,680.00 a month clears it in time", CashPlanner.CardNote(meridian));

        var warning = Assert.Single(CashPlanner.PromoWarnings(plan, Now));
        Assert.Equal("Meridian Classic: the balance transfer rate ends in 64 days", warning.Title);
        Assert.Contains("$5,040.00 is still on it; after Jan 31 it's 26.99%, about $113.36 a month in interest.", warning.Detail);
        Assert.Contains("balance transfer", warning.Detail);
        Assert.Empty(CashPlanner.PromoWarnings(CashPlanner.Build(Accounts, Streams, [], Today,
            known: [Meridian(new DateOnly(2027, 6, 1))]), Now));  // over 90 days out: not yet
    }

    [Fact]
    public void ACardKnownByItsMonarchAccountIsThatCardWhateverItsName()
    {
        // Northfield's card, saved from the Money page: the account, not the name the user gave ("the phone card").
        var account = Accounts.Single(a => a.Institution.StartsWith("Northfield"));
        var card = new CreditCard { Name = "the phone card", PaidInFull = true };
        card.IsAccount(account);

        var plan = CashPlanner.Build(Accounts, Streams, [], Today, known: [card]);

        Assert.True(plan.Cards.Single(c => c.AccountId == account.Id).PayInFull);
        Assert.All(plan.Cards.Where(c => c.AccountId != account.Id), c => Assert.False(c.PayInFull));
    }

    private static CardPayoff Card(string name, double owed, double apr, double? after = null, DateOnly? ends = null) =>
        new(name, name, owed, apr, 0, 0, after ?? apr, ends, ends is null ? null : PromoKind.BalanceTransfer, ends is null ? null : owed);

    [Fact]
    public void WithMoneyComingEachMonthTheHighRateIsPaidFirstAndThePromotionBeforeItEnds()
    {
        // Topaz at 19.49%, and $9,000 at 0% for 10 months, then 22.74%: $1,200 now and $1,200 a month.
        CardPayoff[] cards = [Card("Topaz", 2100, 19.49), Card("PB", 9000, 0, 22.74, Today.AddMonths(10))];

        var split = CardAllocator.Allocate(cards, 1200, 1200, Today);

        Assert.Equal(1200, split[0].Now);  // all to the 19.49% now: the 0% one costs nothing for 10 months
        Assert.Equal(0, split[1].Now);
        Assert.Equal(Today.AddMonths(1), split[0].PaidOff);
        Assert.Equal(0, split[1].LeftAtEnd);  // and still cleared before its rate jumps
        Assert.NotNull(split[1].PaidOff);
        Assert.True(split[1].PaidOff <= Today.AddMonths(10));
    }

    [Fact]
    public void WithNothingMoreComingTodaysCashGoesWhereItSavesTheMostAndUnknownRatesGetNothing()
    {
        CardPayoff[] cards = [Card("Topaz", 2100, 19.49), Card("PB", 9000, 0, 22.74, Today.AddMonths(10)), Card("Keystone", 10200, 0) with { Apr = null, AprAfter = null }];

        var split = CardAllocator.Allocate(cards, 1200, 0, Today);

        // 36 months at 19.49% saves more than 26 months at 22.74%.
        Assert.Equal((1200.00, 0.0, 0.0), (split[0].Now, split[1].Now, split[2].Now));
        Assert.Equal(9000, split[1].LeftAtEnd);
        Assert.False(CardAllocator.Known(cards[2], Today));
    }

    [Fact]
    public void WhatsLeftEachMonthCountsCashAndCardsTogetherSoMovingMoneyCancels()
    {
        MonarchAccount[] accounts = [Accounts[0], Accounts[1], new("s", "Savings", "Savings", "Lantern", 0, "self"), new("r", "Roth IRA", "Roth IRA", "Granite", 0, "self")];
        var t = new List<MonarchTransaction>();
        foreach (var m in new[] { "2026-08", "2026-09", "2026-10" })
        {
            t.Add(T($"{m}-15", "PayFlow", 4200, "Paychecks"));
            t.Add(T($"{m}-03", "Groceries", -5400, "Groceries", "Topaz"));
            t.Add(T($"{m}-20", "Harbor", -3000, "Credit Card Payment"));
            t.Add(T($"{m}-20", "Payment", 3000, "Credit Card Payment", "Topaz"));
            t.Add(T($"{m}-28", "To Lantern", -210, "Transfer"));
            t.Add(T($"{m}-28", "From Checking", 210, "Transfer", "Savings"));
        }
        t.Add(T("2026-11-15", "PayFlow", 4200, "Paychecks"));  // this month isn't whole yet

        var left = CashPlanner.MonthlyLeft(t, accounts, Today);

        Assert.Equal((-1200.00, new DateOnly(2026, 8, 1), new DateOnly(2026, 10, 31)), left);
        Assert.Null(CashPlanner.MonthlyLeft(t.Where(x => x.Date.Month > 8).ToList(), accounts, Today));  // not 3 months of history
    }

    [Fact]
    public void ABalanceTransferIsFoundInTheCardsTransactionsWithoutItsFees()
    {
        MonarchTransaction[] t =
        [
            T("2026-05-20", "Harbor", -4875.73, "Balance Transfer", "Meridian Classic"), T("2026-05-28", "Balance Transfer Fee", -146.27, "Financial Fees", "Meridian Classic"),
            T("2026-09-14", "Electronic Balance Transfer", -1800, "Transfer", "PB Signature"), T("2026-09-14", "Electronic Balance Transfer", -1200, "Transfer", "PB Signature"),
            T("2026-09-14", "Balance Transfer Fee", -90, "Financial Fees", "PB Signature"), T("2026-10-12", "Pinecrest Bank", 75, "Credit Card Payment", "PB Signature"),
        ];

        Assert.Equal((new DateOnly(2026, 9, 14), 3000.00), MonarchData.LatestBalanceTransfer(t, "PB Signature"));
        Assert.Equal((new DateOnly(2026, 5, 20), 4875.73), MonarchData.LatestBalanceTransfer(t, "Meridian Classic"));
        Assert.Null(MonarchData.LatestBalanceTransfer(t, "Topaz"));
    }

    [Fact]
    public void MoneyThatComesMostMonthsCountsAtItsLowestMonth()
    {
        var found = RecurringFinder.Find([
            T("2026-08-31", "Robin A Ellis", 90.97, "Deposit"), T("2026-09-29", "Robin A Ellis", 900, "Transfer"),
            T("2026-09-30", "Robin A Ellis", 165.62, "Transfer"), T("2026-10-29", "Robin A Ellis", 420, "Transfer"),
            T("2026-11-28", "Robin A Ellis", 900, "Transfer"),
            // Moving money from the user's own bank isn't income.
            T("2026-09-02", "Lantern Bank", 1080, "Transfer"), T("2026-10-04", "Lantern Bank", 240, "Transfer"), T("2026-11-19", "Lantern Bank", 1418.50, "Transfer"),
        ], Today, ["Lantern Bank", "Granite Brokerage"]);

        var robin = Assert.Single(found);
        Assert.Equal(("income", "monthly", 420.00), (robin.Kind, robin.Frequency, robin.Amount));  // Nov 900, Oct 420, Sept 1,002.62
        Assert.Equal(new DateOnly(2026, 12, 31), robin.Next);  // her latest usual day
    }

    [Fact]
    public void ARegularPriceGoingUpIsSaidAndABillThatCameInHighToo()
    {
        MonarchStream[] streams = [S("Shield Insurance", -292.03, "2026-12-26", "Keystone", "Car Insurance"), S("CPL", -285.24, "2026-12-20", "Keystone", "Electricity")];
        MonarchTransaction[] t =
        [
            T("2026-08-26", "Shield Insurance", -269.95, "Car Insurance", "Keystone"), T("2026-09-26", "Shield Insurance", -269.95, "Car Insurance", "Keystone"),
            T("2026-10-26", "Shield Insurance", -269.95, "Car Insurance", "Keystone"), T("2026-11-26", "Shield Insurance", -292.03, "Car Insurance", "Keystone"),
            T("2026-07-20", "CPL", -168, "Electricity", "Keystone"), T("2026-08-20", "CPL", -186, "Electricity", "Keystone"),
            T("2026-09-20", "CPL", -180, "Electricity", "Keystone"), T("2026-10-20", "CPL", -174, "Electricity", "Keystone"), T("2026-11-20", "CPL", -285.24, "Electricity", "Keystone"),
        ];

        var found = MonarchData.PriceIncreases(streams, t, Now);

        Assert.Contains(found, i => i.Title == "Shield Insurance went up: $269.95 → $292.03" && i.Detail.Contains("$264.96 more a year"));
        Assert.Contains(found, i => i.Title == "CPL came in higher than usual: $285.24" && i.Detail.Contains("usually about $180.00"));
    }
}
