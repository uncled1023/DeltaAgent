using Xunit;
using Delta.Agent;

namespace Delta.Agent.Tests;

/// <summary>What happened to the money, from the transactions: whose pay, what's a transfer, and the what-if on the plan.</summary>
public class MoneyHistoryTests
{
    private static readonly DateOnly Today = new(2026, 11, 30);

    private static readonly MonarchAccount[] Accounts =
    [
        new("c", "Checking", "Checking", "Granite Brokerage", 4491.38, "self"),
        new("w", "PARTNER CHECKING (...4821)", "Checking", "Pinecrest Bank", 156.08, "User 2 (partner)"),
        new("b", "Keystone Onyx", "Credit Card", "Keystone Rewards", -9954.18, "self", 10),
        new("r", "Roth IRA", "Roth IRA", "Granite Brokerage", 13953.59, "self"),
    ];

    private static MonarchTransaction T(string date, string merchant, double amount, string category, string account) =>
        new(Guid.NewGuid().ToString(), DateOnly.Parse(date), merchant, "", amount, category, account, false);

    // As Robin's pay went on Nov 30, 2026: into her own account, then part of it moved to checking.
    private static readonly MonarchTransaction[] Transactions =
    [
        T("2026-08-28", "Ridgeview Clinic", 90.97, "Paychecks", "PARTNER CHECKING (...4821)"),
        T("2026-09-29", "Ridgeview Clinic", 1002.62, "Paychecks", "PARTNER CHECKING (...4821)"),
        T("2026-09-30", "Robin A Ellis", 1002.62, "Transfer", "Checking"),
        T("2026-10-29", "Ridgeview Clinic", 572.17, "Paychecks", "PARTNER CHECKING (...4821)"),
        T("2026-10-29", "Robin A Ellis", 420, "Transfer", "Checking"),
        T("2026-11-27", "Ridgeview Clinic", 1274.26, "Paychecks", "PARTNER CHECKING (...4821)"),
        T("2026-11-28", "Robin A Ellis", 900, "Transfer", "Checking"),
        T("2026-10-15", "PayFlow", 2171.18, "Paychecks", "Checking"),
        T("2026-10-20", "Costco", -174.34, "Groceries", "Keystone Onyx"),
        T("2026-10-25", "Keystone", 300, "Credit Card Payment", "Keystone Onyx"),
        T("2026-10-10", "Granite", 540, "Dividends", "Roth IRA"),  // not checking, savings or a card: not counted
    ];

    [Fact]
    public void APartnersPayIsIncomeAndWhatSheMovesToCheckingIsntCountedAgain()
    {
        var counted = MoneyHistory.Counted(Transactions, Accounts);
        var from = new DateOnly(2026, 8, 1);
        var until = new DateOnly(2026, 10, 31);

        var income = MoneyHistory.Income(counted, Accounts, from, until);
        Assert.Equal(["PayFlow", "Ridgeview Clinic"], income.Select(s => s.From).OrderBy(x => x));
        var pay = income.Single(s => s.From.StartsWith("Ridgeview Clinic", StringComparison.Ordinal));
        Assert.Equal(1665.76, pay.Total, 2);
        Assert.DoesNotContain(income, s => s.From == "Granite");  // the Roth IRA isn't spending money

        var moved = MoneyHistory.TransfersIn(counted, Accounts, from, until);
        Assert.Equal(["Robin A Ellis"], moved.Select(s => s.From));  // a card payment isn't money moving into checking

        var table = MoneyHistory.Table(income, from, until, Today);
        // Whose account it is, each month, and the average over the whole months: what "lately" already counted of her pay.
        Assert.Contains("Ridgeview Clinic -> PARTNER CHECKING (...4821) (partner's): Aug $90.97, Sep $1,002.62, Oct $572.17; whole-month average $555.25", table);
    }

    [Fact]
    public void TheIncomeViewShowsThisMonthSoFarApartFromTheAverage()
    {
        var counted = MoneyHistory.Counted(Transactions, Accounts);
        var from = new DateOnly(2026, 8, 1);

        var table = MoneyHistory.Table(MoneyHistory.Income(counted, Accounts, from, Today), from, Today, Today);

        Assert.Contains("Nov $1,274.26 (so far); whole-month average $555.25", table);  // the new paycheck, not yet in the average
    }

    [Fact]
    public void SearchFindsByMerchantCategoryOrAccount()
    {
        var found = MoneyHistory.Search(Transactions, "Robin paycheck");

        Assert.Contains("2026-11-28: Robin A Ellis $900.00 (Transfer, Checking)", found);
        Assert.Contains("2026-11-27: Ridgeview Clinic $1,274.26 (Paychecks", found);  // "paycheck" matches Paychecks
        Assert.DoesNotContain("Costco", found);
        Assert.StartsWith("No transactions match", MoneyHistory.Search(Transactions, "Disney World"));
    }

    [Fact]
    public void ATransferInIsntIncomeInTheWalk()
    {
        MonarchStream[] streams =
        [
            new("w", "income", "Robin A Ellis", "Robin A Ellis", "monthly", new DateOnly(2026, 12, 29), null, "Checking", "Transfer", 420, "pending"),
            new("g", "income", "PayFlow", "PayFlow", "semimonthly", new DateOnly(2026, 12, 15), null, "Checking", "Paychecks", 2171.18, "pending"),
            new("u", "expense", "Pioneer", "Pioneer", "monthly", new DateOnly(2026, 12, 1), null, "Checking", "Loan Repayment", -302.62, "pending"),
        ];

        var plan = CashPlanner.Build(Accounts, streams, [], Today);

        Assert.Equal("transfer", plan.Flows.First(f => f.What.StartsWith("Robin", StringComparison.Ordinal)).Kind);
        Assert.Equal("income", plan.Flows.First(f => f.What == "PayFlow").Kind);
    }

    [Fact]
    public void AWhatIfSaysWhatItMakesWithoutChangingWhatHappenedLately()
    {
        var plan = CashPlanner.Build(Accounts, [], [], Today, monthlyLeft: -1345.92 + 773.4) with
        {
            MonthlyLeft = -1345.92, MonthlyChange = 773.4, LeftFrom = new DateOnly(2026, 8, 1), LeftUntil = new DateOnly(2026, 10, 31),
        };

        var lately = CashPlanner.Lately(plan)!;
        Assert.Contains("about $1,345.92 a month more went out than came in", lately);  // what happened stays what happened
        Assert.Contains("What-if: $773.40 a month more, so still $572.52 a month short", lately);
        Assert.Equal(-572.52, plan.MonthlyCounted!.Value, 2);
    }
}
