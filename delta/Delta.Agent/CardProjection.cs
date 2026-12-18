namespace Delta.Agent;

/// <summary>
/// How long the cards take to pay off at a set amount a month ("if we put $1,000 a month on the cards, when are they paid
/// off?"), worked out month by month with the interest: each month the cards' balances grow by a month of their rates (a
/// promotion's until it ends, then the rate after), then the month's money goes on them.
/// <para>
/// The money goes where the rate is highest over the coming year, so a promotion ending soon counts the rate after it (a 10%
/// intro that becomes 26.99% in two months is paid before a card at 19.49%), and one with a year or more left waits. A balance
/// transfer covers only its part of a card; the rest of the card is at the regular rate, and is paid first.
/// </para>
/// The amount is everything that goes to the cards, minimums included; nothing new is charged on them.
/// </summary>
public static class CardProjection
{
    /// <summary>How far it looks: past this, it says they aren't paid off.</summary>
    public const int MaxMonths = 360;

    private const int LookAhead = 12;

    /// <param name="PaidOff">The month the last of it is paid; null when not within <see cref="MaxMonths"/>.</param>
    public sealed record Card(string Name, double Owed, DateOnly? PaidOff, double Interest);

    /// <param name="Payments">How many monthly payments it takes (the last may be a part one); null when they're never paid off.</param>
    /// <param name="Growing">The amount is less than the interest: the balances grow instead.</param>
    /// <param name="LeftOut">Cards whose rate isn't known (no rate, or a promotion with no rate after): not in it.</param>
    public sealed record Result(DateOnly? AllPaidOff, int? Payments, double Interest, double Paid, bool Growing, double FirstMonthInterest,
        IReadOnlyList<Card> Cards, IReadOnlyList<string> LeftOut);

    private sealed class Part(int card, double balance, double? promoApr, DateOnly? promoEnds, double after)
    {
        public int CardIndex { get; } = card;
        public double Balance { get; set; } = balance;
        public double Rate(DateOnly today, int k) => promoEnds is { } e && promoApr is { } p && today.AddMonths(k) <= e ? p : after;
        public double After => after;
    }

    /// <param name="cards">The cards (pay-in-full ones are left out by the caller).</param>
    /// <param name="monthly">What goes to the cards each month, this month included.</param>
    /// <param name="now">What goes on today too, on top of this month's.</param>
    /// <param name="extra">One-time payments on later days (a tax refund in April, a bonus), on top: each counts in the month it falls in.</param>
    public static Result Project(IReadOnlyList<CardPayoff> cards, double monthly, double now, DateOnly today,
        IReadOnlyList<(DateOnly Day, double Amount)>? extra = null)
    {
        var parts = new List<Part>();
        var leftOut = new List<string>();
        var owing = cards.Where(c => c.Owed > 0.005).ToList();
        for (var i = 0; i < owing.Count; i++)
        {
            var c = owing[i];
            var after = c.AprAfter ?? (c.PromoEnds is null ? c.Apr : null);
            if (after is not { } a || (c.PromoEnds is not null && c.Apr is null))
            {
                leftOut.Add(c.Name);
                continue;
            }
            if (c.PromoEnds is { } ends && c.Apr is { } promo)
            {
                var onPromo = Math.Min(c.Owed, c.PromoBalance ?? c.Owed);
                parts.Add(new Part(i, onPromo, promo, ends, a));
                if (c.Owed - onPromo > 0.005)
                {
                    parts.Add(new Part(i, c.Owed - onPromo, null, null, a));
                }
            }
            else
            {
                parts.Add(new Part(i, c.Owed, null, null, a));
            }
        }

        var interest = new double[owing.Count];
        var paidOff = new DateOnly?[owing.Count];
        double paid = 0, firstInterest = 0;
        DateOnly? allPaid = null;
        int? payments = null;
        var growing = false;
        var history = new List<double>();
        for (var k = 0; k < MaxMonths && parts.Count > 0; k++)
        {
            if (k > 0)
            {
                foreach (var p in parts.Where(p => p.Balance > 0.005))
                {
                    var charge = p.Balance * p.Rate(today, k - 1) / 1200;
                    p.Balance += charge;
                    interest[p.CardIndex] += charge;
                    if (k == 1)
                    {
                        firstInterest += charge;
                    }
                }
            }
            var money = Math.Max(0, monthly) + (k == 0 ? Math.Max(0, now) : 0)
                + (extra?.Where(e => (k == 0 || e.Day >= today.AddMonths(k)) && e.Day < today.AddMonths(k + 1)).Sum(e => Math.Max(0, e.Amount)) ?? 0);
            while (money > 0.005 && parts.Where(p => p.Balance > 0.005)
                       .OrderByDescending(p => Enumerable.Range(k, LookAhead).Average(j => p.Rate(today, j)))
                       .ThenByDescending(p => p.After).ThenBy(p => p.Balance).FirstOrDefault() is { } next)
            {
                var amount = Math.Min(money, next.Balance);
                next.Balance -= amount;
                money -= amount;
                paid += amount;
            }
            for (var c = 0; c < owing.Count; c++)
            {
                if (paidOff[c] is null && parts.Any(p => p.CardIndex == c) && parts.Where(p => p.CardIndex == c).All(p => p.Balance <= 0.005))
                {
                    paidOff[c] = today.AddMonths(k);
                }
            }
            var left = parts.Sum(p => Math.Max(0, p.Balance));
            if (left <= 0.005)
            {
                allPaid = today.AddMonths(k);
                payments = k + 1;
                break;
            }
            history.Add(left);
            // A year on, more is owed than a year before: the money doesn't cover the interest.
            if (k >= 24 && left >= history[k - 12] - 0.005)
            {
                growing = true;
                break;
            }
        }

        var results = owing.Select((c, i) => (c, i)).Where(x => !leftOut.Contains(x.c.Name))
            .Select(x => new Card(x.c.Name, x.c.Owed, paidOff[x.i], Math.Round(interest[x.i], 2)))
            .OrderBy(c => c.PaidOff ?? DateOnly.MaxValue).ToList();
        return new Result(allPaid, payments, Math.Round(interest.Sum(), 2), Math.Round(paid, 2), growing, Math.Round(firstInterest, 2), results, leftOut);
    }
}
