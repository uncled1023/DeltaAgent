using Xunit;
using Delta.Agent;

namespace Delta.Agent.Tests;

/// <summary>Reading Monarch's answers, and what Delta makes of them.</summary>
public class MonarchDataTests
{
    // As Monarch answers (the connector's shapes; amounts made up).
    private const string Recurring = """
        {"recurring_income_streams": {"recurring_transaction_streams": [
            {"stream_id": "1", "name": "PayFlow", "merchant": "PayFlow", "frequency": "semimonthly", "next_forecasted_date": "2026-12-15",
             "last_paid_date": "2026-11-30", "account": "Checking", "category": "Paychecks", "amount": 2171.18, "status": "paid"}], "total": 2171.18},
         "recurring_expense_streams": {"recurring_transaction_streams": [
            {"stream_id": "2", "name": "CPL", "merchant": "CPL", "frequency": "monthly", "next_forecasted_date": "2026-12-03",
             "last_paid_date": "2026-11-03", "account": "Checking", "category": "Gas & Electric", "amount": -245.42, "status": "pending"},
            {"stream_id": "3", "name": "Lakeside Mortgage", "merchant": "Lakeside Mortgage", "frequency": "monthly", "next_forecasted_date": "2026-12-05",
             "last_paid_date": "2026-11-05", "account": "Checking", "category": "Mortgage", "amount": -2343.61, "status": "pending"},
            {"stream_id": "4", "name": "TRAILMAPPR", "merchant": "TRAILMAPPR", "frequency": "yearly", "next_forecasted_date": "2027-10-01",
             "last_paid_date": "2026-10-01", "account": "Topas Preferred Visa", "category": "Trailmappr", "amount": -17.99, "status": "paid"}], "total": -2599.06},
         "recurring_credit_card_streams": {"recurring_transaction_streams": [], "total": 0.0},
         "recurring_transfer_streams": {"recurring_transaction_streams": [], "total": 0.0}}
        """;

    private const string Accounts = """
        {"accounts": [
            {"id": "a1", "name": "Topas Preferred Visa", "type": "Credit Card", "balance": -1935.05, "owner": "self", "institution": "Harbor"},
            {"id": "a2", "name": "Checking", "type": "Checking", "balance": 2460.00, "owner": "self", "institution": "Harbor"}],
         "excluded_accounts": [], "total_balance": 352.75}
        """;

    [Fact]
    public void MonarchsAnswersAreRead()
    {
        var streams = MonarchData.ParseRecurring(Recurring);
        var accounts = MonarchData.ParseAccounts(Accounts);

        Assert.Equal(4, streams.Count);
        var cpl = Assert.Single(streams, s => s.Merchant == "CPL");
        Assert.Equal(("expense", -245.42, new DateOnly(2026, 12, 3), "Checking"), (cpl.Kind, cpl.Amount, cpl.Next!.Value, cpl.Account));
        Assert.Equal("income", streams.Single(s => s.Merchant == "PayFlow").Kind);
        Assert.Equal(2, accounts.Count);
        Assert.True(accounts.Single(a => a.Name == "Checking").IsCash);
        Assert.False(accounts.Single(a => a.Type == "Credit Card").IsCash);
    }

    [Fact]
    public void ABudgetsWordsAreReadAsValues()
    {
        var lines = MonarchData.ParseBudget("""
            {"data": [
                {"month": "2026-12-01", "category": "Groceries", "category_group": "Food", "category_type": "expense", "budget_amount": 400,
                 "actual_amount": 212.5, "variability": "flexible"},
                {"month": "2026-12-01", "category": "Car insurance", "category_group": "Auto", "category_type": "expense", "budget_amount": 90,
                 "actual_amount": 0, "variability": "non_monthly"},
                {"month": "2026-12", "category": "", "category_group": "", "category_type": "", "budget_amount": 1500, "actual_amount": 640,
                 "variability": "something new"}]}
            """);

        Assert.Equal([(BudgetLineType.Expense, BudgetVariability.Flexible), (BudgetLineType.Expense, BudgetVariability.NonMonthly), (null, null)],
            lines.Select(l => (l.Type, l.Variability)));
        Assert.Equal([new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 1), null], lines.Select(l => l.Month));  // "2026-12": the month asked for
    }

    [Fact]
    public void ACheckingAccountThatCantCoverItsBillsBeforePaydayIsRaised()
    {
        var now = new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.FromHours(-7));
        var today = DateOnly.FromDateTime(now.Date);
        var streams = MonarchData.ParseRecurring(Recurring);

        var found = CashPlanner.RunningShort(CashPlanner.Build(MonarchData.ParseAccounts(Accounts), streams, [], today), now);

        var insight = Assert.Single(found);  // the card's yearly charge isn't from cash
        Assert.Equal("Checking may run short by Sat Dec 5", insight.Title);
        Assert.Equal(InsightSeverity.Urgent, insight.Severity);
        Assert.Equal("It has $2,460.00, and CPL $245.42 (Dec 3), Lakeside Mortgage $2,343.61 (Dec 5) would take it to -$129.03; PayFlow isn't until Dec 15.", insight.Detail);

        // With enough in it, nothing.
        var flush = MonarchData.ParseAccounts(Accounts.Replace("2460.00", "5460.00"));
        Assert.Empty(CashPlanner.RunningShort(CashPlanner.Build(flush, streams, [], today), now));
    }

    [Fact]
    public void SpendingComesFromMonarchsRecurringList()
    {
        var s = Spending.FromMonarch(MonarchData.ParseRecurring(Recurring));

        Assert.Equal(3, s.Items.Count);  // the paycheck isn't spending
        Assert.Equal("payment", s.Items.Single(i => i.Payee == "Lakeside Mortgage").Category);
        Assert.Equal("bill", s.Items.Single(i => i.Payee == "CPL").Category);
        var trailmappr = s.Items.Single(i => i.Payee == "TRAILMAPPR");
        Assert.Equal(("subscription", "yearly", 1.5), (trailmappr.Category, trailmappr.Every, trailmappr.Monthly));
        Assert.Equal("monarch", trailmappr.Service);

        // Ridgeview Sanitation bills every four months: a third of a month's worth, not a month's.
        var sanitation = Spending.FromMonarch(MonarchData.ParseRecurring(Recurring.Replace("\"frequency\": \"monthly\", \"next_forecasted_date\": \"2026-12-03\"",
            "\"frequency\": \"four_month\", \"next_forecasted_date\": \"2026-12-03\""))).Items.Single(i => i.Payee == "CPL");
        Assert.Equal(("every 4 months", 61.36), (sanitation.Every, sanitation.Monthly));
    }

    [Fact]
    public void DeltaOnlyEverReadsFromMonarch()
    {
        Assert.True(Monarch.ReadsOnly("GetTransactions"));
        Assert.True(Monarch.ReadsOnly("ListRules"));
        Assert.False(Monarch.ReadsOnly("UpdateTransaction"));
        Assert.False(Monarch.ReadsOnly("DeleteTransaction"));
        Assert.False(Monarch.ReadsOnly("CloseAccount"));
        Assert.False(Monarch.ReadsOnly("AllocateToGoal"));
        Assert.False(Monarch.ReadsOnly("SetBudgetAmount"));
    }
}
