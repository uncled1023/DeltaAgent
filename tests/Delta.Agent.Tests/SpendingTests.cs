using Xunit;
using Delta.Agent;

namespace Delta.Agent.Tests;

/// <summary>What's paid regularly, from money notices: what counts, how often, a month, and price increases.</summary>
public sealed class SpendingTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 27, 9, 0, 0, TimeSpan.FromHours(-7));

    private static MailNotice N(string id, NoticeKind kind, string payee, string amount, DateTimeOffset received, string? date = null, string summary = "") =>
        new(id, "personal", received, payee, payee.ToLowerInvariant() + ".com", "", kind, "", amount, date is null ? null : DateOnly.Parse(date, System.Globalization.CultureInfo.InvariantCulture), false, summary, "", payee);

    private static List<MailNotice> Notices()
    {
        var list = new List<MailNotice>();
        // A streaming service: $15.49 for months, then $17.99 last week.
        for (var m = 6; m <= 10; m++)
        {
            list.Add(N($"s{m}", NoticeKind.Receipt, "Streamly", "$15.49", new DateTimeOffset(2026, m, 3, 8, 0, 0, Now.Offset)));
        }
        list.Add(N("s11", NoticeKind.Receipt, "Streamly", "$17.99", Now.AddDays(-7)));
        // Pay-as-you-go: varies every month (not a price change).
        foreach (var (m, amount) in new[] { (8, "$60.00"), (9, "$58.15"), (10, "$54.57"), (11, "$64.20") })
        {
            list.Add(N($"a{m}", NoticeKind.Receipt, "Anthropic", amount, new DateTimeOffset(2026, m, 24, 8, 0, 0, Now.Offset)));
        }
        // A yearly membership, renewing in 18 days.
        list.Add(N("mon", NoticeKind.Renewal, "Monarch", "$55.79", Now.AddDays(-5), "2026-12-15", "Annual membership auto-renews"));
        // A utility bill.
        foreach (var (m, amount) in new[] { (8, "$141.60"), (9, "$122.40"), (10, "$114.60"), (11, "$245.42") })
        {
            list.Add(N($"b{m}", NoticeKind.BillDue, "CPL", amount, new DateTimeOffset(2026, m, 10, 8, 0, 0, Now.Offset), $"2026-{m:00}-30"));
        }
        // One-offs: dinner twice, a single payment.
        list.Add(N("r1", NoticeKind.Receipt, "Copper Kettle", "$54.21", Now.AddDays(-60)));
        list.Add(N("r2", NoticeKind.Receipt, "Copper Kettle", "$73.88", Now.AddDays(-9)));
        list.Add(N("p1", NoticeKind.PaymentReceived, "23andMe", "$165.00", Now.AddDays(-40)));
        return list;
    }

    [Fact]
    public void OnlyWhatRecursIsListedWithItsMonthlyCost()
    {
        var s = Spending.Build(Notices(), [], Now);
        var byPayee = s.Items.ToDictionary(i => i.Payee);

        Assert.DoesNotContain("Copper Kettle", byPayee.Keys);
        Assert.DoesNotContain("23andMe", byPayee.Keys);
        Assert.Equal(("subscription", "monthly", 17.99), (byPayee["Streamly"].Category, byPayee["Streamly"].Every, byPayee["Streamly"].Monthly));
        Assert.Equal(("subscription", "yearly", (DateOnly?)new DateOnly(2026, 12, 15)), (byPayee["Monarch"].Category, byPayee["Monarch"].Every, byPayee["Monarch"].Next));
        Assert.Equal(55.79 / 12, byPayee["Monarch"].Monthly!.Value, 2);
        Assert.Equal(("bill", 122.40), (byPayee["CPL"].Category, byPayee["CPL"].Amount));  // the median of the last three (131.4, 123, 245.42)
    }

    [Fact]
    public void APriceIncreaseIsFlaggedButUsageChargesArent()
    {
        var s = Spending.Build(Notices(), [], Now);

        Assert.Null(s.Items.Single(i => i.Payee == "Anthropic").Change);
        var up = Assert.Single(Spending.PriceIncreases(s, Now));
        Assert.Equal("Streamly went up: $15.49 → $17.99", up.Title);
        Assert.Contains("$30.00 more a year", up.Detail);
    }

    [Fact]
    public void ABiggerRenewalGetsAMonthsNotice()
    {
        var renewal = N("mon", NoticeKind.Renewal, "Monarch", "$55.79", Now.AddDays(-1), Now.AddDays(28).ToString("yyyy-MM-dd"), "Annual membership auto-renews");
        var small = N("zap", NoticeKind.Renewal, "SoundShelf", "$4.99", Now.AddDays(-1), Now.AddDays(28).ToString("yyyy-MM-dd"));

        var found = Watchtower.Money([renewal, small], Now);

        Assert.Equal("Monarch: renews in 28 days ($55.79)".Split(':')[0], Assert.Single(found).Title.Split(':')[0]);
    }
}
