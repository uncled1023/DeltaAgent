using Xunit;
using Delta.Agent;

namespace Delta.Agent.Tests;

/// <summary>How long the cards take to pay off at a set amount a month, with interest and promotions ending.</summary>
public class CardProjectionTests
{
    private static readonly DateOnly Today = new(2026, 12, 2);

    private static CardPayoff Card(string name, double owed, double apr, double? after = null, string? promoEnds = null, double? promoBalance = null) =>
        new(name, name, owed, apr, 0, 0, after ?? apr, promoEnds is null ? null : DateOnly.Parse(promoEnds), promoEnds is null ? null : PromoKind.Intro, promoBalance);

    [Fact]
    public void ZeroInterestTakesTheBalanceOverTheMonthly()
    {
        var r = CardProjection.Project([Card("A", 1800, 0)], 600, 0, Today);

        Assert.Equal(3, r.Payments);
        Assert.Equal(new DateOnly(2027, 2, 2), r.AllPaidOff);
        Assert.Equal(0, r.Interest);
    }

    [Fact]
    public void InterestMakesItLongerThanTheBalanceOverTheMonthly()
    {
        // $6,000 at 24% with $300 a month: about 25 months (the textbook amortization), not 20.
        var r = CardProjection.Project([Card("A", 6_000, 24)], 300, 0, Today);

        Assert.InRange(r.Payments!.Value, 25, 26);
        Assert.InRange(r.Interest, 1320, 1620);
        Assert.Equal(r.Paid, 6_000 + r.Interest, 0);
    }

    [Fact]
    public void AOneTimePaymentLaterCountsInItsMonth()
    {
        var plain = CardProjection.Project([Card("A", 6_000, 24)], 300, 0, Today);
        var early = CardProjection.Project([Card("A", 6_000, 24)], 300, 0, Today, [(new DateOnly(2027, 1, 15), 1800)]);
        var late = CardProjection.Project([Card("A", 6_000, 24)], 300, 0, Today, [(new DateOnly(2027, 10, 15), 1800)]);

        Assert.True(early.Payments < plain.Payments);
        Assert.True(early.Interest < late.Interest && late.Interest < plain.Interest);  // sooner saves more
        Assert.Equal(early.Paid, 6_000 + early.Interest, 0);
    }

    [Fact]
    public void LessThanTheInterestIsNeverPaidOff()
    {
        var r = CardProjection.Project([Card("A", 12_000, 24)], 180, 0, Today);

        Assert.Null(r.AllPaidOff);
        Assert.True(r.Growing);
    }

    [Fact]
    public void AnIntroEndingSoonIsPaidBeforeALowerRateAndALongZeroWaits()
    {
        var r = CardProjection.Project(
        [
            Card("Topaz", 1800, 19.49),
            Card("Keystone", 1800, 10, after: 26.99, promoEnds: "2027-02-07"),
            Card("Meridian", 1800, 0, after: 22.74, promoEnds: "2028-02-18"),
        ], 600, 0, Today);

        Assert.Equal(["Keystone", "Topaz", "Meridian"], r.Cards.Select(c => c.Name));
        Assert.Equal(0, r.Cards.Single(c => c.Name == "Meridian").Interest);
    }

    [Fact]
    public void ABalanceTransfersRestIsAtTheRegularRateAndPaidFirst()
    {
        // $3,261.60 owed, $3,000 of it at 0% until next spring: the $261.60 of purchases (22.74%) goes first.
        var r = CardProjection.Project([Card("Bank", 3261.6, 0, after: 22.74, promoEnds: "2027-04-20", promoBalance: 3_000)], 261.6, 0, Today);

        Assert.True(r.Cards[0].Interest > 0);  // the transfer is charged once its 0% ends
        Assert.InRange(r.FirstMonthInterest, 0, 0.005);  // after the first month's $261.60, only the 0% part is left
    }

    [Fact]
    public void ACardWithNoRateAfterItsPromotionIsLeftOut()
    {
        var unknown = new CardPayoff("Store", "Store", 300, 0, 0, 0, null, new DateOnly(2027, 6, 1), PromoKind.DeferredInterest);

        var r = CardProjection.Project([Card("A", 600, 20), unknown], 360, 0, Today);

        Assert.Equal(["Store"], r.LeftOut);
        Assert.Single(r.Cards);
    }

    [Theory]
    [InlineData("Topaz", "Topas Preferred Visa", "Harbor", true)]
    [InlineData("Meridian", "Meridian® Classic Card", "Meridian Online", true)]
    [InlineData("Topaz", "Market Juniper Visa", "Harbor", false)]
    [InlineData("Keystone", "Built Card", "Other Bank", false)]  // short names match only as written
    public void SavedTermsMatchAMisspelledCard(string saved, string name, string bank, bool matches)
    {
        var card = new CreditCard { Name = saved, Apr = 25.99 };

        Assert.Equal(matches, card.Matches(new MonarchAccount("x", name, "Credit Card", bank, -60, "self")));
    }
}
