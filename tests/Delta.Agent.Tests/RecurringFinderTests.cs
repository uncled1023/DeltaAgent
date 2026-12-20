using Xunit;
using Delta.Agent;

namespace Delta.Agent.Tests;

/// <summary>What recurs, from the transactions themselves (made-up transactions and amounts).</summary>
public class RecurringFinderTests
{
    private static readonly DateOnly Today = new(2026, 11, 28);

    private static MonarchTransaction T(string date, string merchant, double amount, string category, string account = "Checking") =>
        new($"{date}|{merchant}|{amount}", DateOnly.Parse(date), merchant, merchant, amount, category, account, false);

    private static List<MonarchStream> Find(params MonarchTransaction[] t) => RecurringFinder.Find(t, Today);

    [Fact]
    public void APaycheckTwiceAMonthWithTheOddBonusIsTwiceAMonth()
    {
        var found = Find(
            T("2026-07-10", "PayFlow", 477.08, "Paychecks"), T("2026-07-15", "PayFlow", 2171.18, "Paychecks"), T("2026-07-31", "PayFlow", 2171.18, "Paychecks"),
            T("2026-08-14", "PayFlow", 2171.18, "Paychecks"), T("2026-08-31", "PayFlow", 2171.18, "Paychecks"), T("2026-09-15", "PayFlow", 2171.19, "Paychecks"),
            T("2026-09-30", "PayFlow", 2652.59, "Paychecks"), T("2026-10-15", "PayFlow", 2171.18, "Paychecks"), T("2026-10-30", "PayFlow", 2431.37, "Paychecks"),
            T("2026-11-13", "PayFlow", 2171.18, "Paychecks"));

        var pay = Assert.Single(found);
        Assert.Equal(("income", "semimonthly", 2171.18), (pay.Kind, pay.Frequency, pay.Amount));
        Assert.Equal(new DateOnly(2026, 11, 30), pay.Next);
    }

    [Fact]
    public void AMonthlyTransferIsFoundThoughItSkippedAMonthAndHadOddOnesBetween()
    {
        var found = Find(
            T("2026-04-29", "Granite Brokerage", -210, "Transfer"), T("2026-05-28", "Granite Brokerage", -210, "Transfer"),
            T("2026-07-30", "Granite Brokerage", -210, "Transfer"), T("2026-08-28", "Granite Brokerage", -210, "Transfer"),
            T("2026-09-15", "Granite Brokerage", -840, "Transfer"), T("2026-09-15", "Granite Brokerage", -1080, "Transfer"),
            T("2026-10-29", "Granite Brokerage", -210, "Transfer"), T("2026-11-19", "Granite Brokerage", -1418.50, "Transfer"));

        var transfer = Assert.Single(found);
        Assert.Equal(("monthly", -210.00), (transfer.Frequency, transfer.Amount));
        Assert.Equal(new DateOnly(2026, 11, 28), transfer.Next);  // its earliest usual day (28th to 30th), on the safe side
    }

    [Fact]
    public void CardPaymentsNeverRecur()
    {
        var found = Find(
            // Meridian's autopay minimum: its emails say it, for the month they're about.
            T("2026-08-24", "Meridian", -88, "Credit Card Payment"), T("2026-09-24", "Meridian", -87, "Credit Card Payment"),
            T("2026-10-26", "Meridian", -86, "Credit Card Payment"), T("2026-11-24", "Meridian", -86, "Credit Card Payment"),
            // Harbor: the user's own payments, whatever they could.
            T("2026-09-01", "Harbor", -1800, "Credit Card Payment"), T("2026-10-01", "Harbor", -1350.68, "Credit Card Payment"),
            T("2026-10-19", "Harbor", -424.15, "Credit Card Payment"), T("2026-11-03", "Harbor", -600, "Credit Card Payment"),
            // Keystone: the user's own too, two of them the same.
            T("2026-10-16", "Keystone", -1080, "Credit Card Payment"), T("2026-11-16", "Keystone", -1200, "Credit Card Payment"),
            T("2026-12-03", "Keystone", -1200, "Credit Card Payment"));

        Assert.Empty(found);
    }

    [Fact]
    public void ABillMayVaryButShoppingAtTheSameStoreIsntABill()
    {
        var found = Find(
            T("2026-08-11", "City Gas Co", -20.72, "Gas"), T("2026-09-15", "City Gas Co", -18.18, "Gas"),
            T("2026-10-15", "City Gas Co", -17.53, "Gas"), T("2026-11-13", "City Gas Co", -21.41, "Gas"),
            T("2026-06-02", "7-Eleven", -12.40, "Convenience"), T("2026-07-19", "7-Eleven", -42.72, "Convenience"),
            T("2026-08-03", "7-Eleven", -8.99, "Convenience"), T("2026-10-21", "7-Eleven", -31.10, "Convenience"));

        var gas = Assert.Single(found);
        Assert.Equal("City Gas Co", gas.Merchant);
        Assert.Equal(-21.41, gas.Amount);  // the latest, being more than the usual
    }

    [Fact]
    public void TwoOneOffsAreNotARhythmAndWhatStoppedIsGone()
    {
        var found = Find(
            T("2026-03-31", "Lantern Bank", -8160, "Transfer"), T("2026-09-30", "Lantern Bank", -8160, "Transfer"),
            T("2026-02-05", "Old Gym", -40, "Fitness"), T("2026-03-05", "Old Gym", -40, "Fitness"), T("2026-04-05", "Old Gym", -40, "Fitness"));

        Assert.Empty(found);
    }

    [Fact]
    public void AYearlyChargeNeedsTheSameAmountTwice()
    {
        var found = Find(T("2025-12-02", "Bike Shield", -72, "Insurance"), T("2026-12-01", "Bike Shield", -72, "Insurance"),
            T("2025-12-20", "Costco", -65, "Membership"), T("2026-11-20", "Costco", -78, "Membership"));

        var yearly = Assert.Single(found);
        Assert.Equal(("Bike Shield", "yearly"), (yearly.Merchant, yearly.Frequency));
    }

    [Fact]
    public void TheMonthlyTransferIntoSavingsIsMoneyLeavingChecking()
    {
        MonarchAccount[] accounts =
        [
            new("c", "Checking", "Checking", "Granite Brokerage", 2320.20, "self"),
            new("a", "Savings Account (...8807)", "Savings", "Lantern Bank", 0, "self"),
        ];
        // Only the savings side shows it every month.
        var streams = Find(
            T("2026-06-30", "Granite Brokerage", 210, "Transfer", "Savings Account (...8807)"), T("2026-07-31", "Granite Brokerage", 210, "Transfer", "Savings Account (...8807)"),
            T("2026-08-31", "Granite Brokerage", 210, "Transfer", "Savings Account (...8807)"), T("2026-09-30", "Granite Brokerage", 210, "Transfer", "Savings Account (...8807)"),
            T("2026-10-30", "Granite Brokerage", 210, "Transfer", "Savings Account (...8807)"),
            T("2026-09-02", "Pioneer", -302.62, "Loan Repayment"), T("2026-10-01", "Pioneer", -302.62, "Loan Repayment"), T("2026-11-03", "Pioneer", -302.62, "Loan Repayment"));

        var plan = CashPlanner.Build(accounts, streams, [], Today, horizon: 35, cushion: 300);

        Assert.Contains(plan.Flows, f => f.What == "Transfer to Savings Account (...8807)" && f.Amount == -210 && f.Account == "Checking");
        Assert.Equal(["Checking"], plan.Spending.Select(a => a.Name));
    }
}
