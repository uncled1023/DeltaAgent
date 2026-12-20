namespace Delta.Agent;

/// <summary>
/// Where the money for the cards does the most good: the split of today's free cash, and of what's left over each month after
/// (when anything is), that saves the most interest over the next <see cref="Months"/> months.
/// <para>
/// Each card has a rate for each month: a promotion's rate until it ends, then the rate after. A dollar paid to a card in a
/// month saves that card's rate for every month left, so a dollar paid now to a 0% balance that jumps to 26.99% in two months
/// saves 34 months of 26.99%, more than one to a card at 19.49% the whole time; one to a 0% balance for another ten months
/// saves less, and the plan pays the 19.49% first and that one later (if later money is coming). It's a transportation problem
/// (the months' cash to the cards' balances), solved exactly as a min-cost flow.
/// </para>
/// <para>
/// Interest is counted simply (not compounded), and new spending on the cards isn't: when spending runs ahead of income, no
/// money is counted on after today, and what's left on a promotion when it ends is at least what's said.
/// </para>
/// A card whose rate isn't known for every month (no rate, or a promotion with no rate after) isn't in it.
/// </summary>
public static class CardAllocator
{
    public const int Months = 36;

    /// <param name="Now">What to pay it now, past what's due.</param>
    /// <param name="LeftAtEnd">For a promotion ending within <see cref="Months"/>: what's still on it when it ends, at this pace.</param>
    /// <param name="PaidOff">The month it's paid off, at this pace; null when it isn't within <see cref="Months"/>.</param>
    public sealed record Result(double Now, double? LeftAtEnd, DateOnly? PaidOff);

    /// <summary>A card's rate (percent a year) in the month <paramref name="k"/> months from today; null when unknown.</summary>
    public static double? Rate(CardPayoff c, DateOnly today, int k) =>
        c.PromoEnds is { } e && today.AddMonths(k) <= e ? c.Apr : c.AprAfter;

    public static bool Known(CardPayoff c, DateOnly today) => Enumerable.Range(0, Months).All(k => Rate(c, today, k) is not null);

    /// <summary>
    /// Splits <paramref name="now"/> (today) and <paramref name="monthly"/> (each month after) across <paramref name="cards"/>,
    /// one result per card, in order. A card with no known rate gets nothing.
    /// </summary>
    public static List<Result> Allocate(IReadOnlyList<CardPayoff> cards, double now, double monthly, DateOnly today)
    {
        var owed = cards.Select(c => Math.Max(0, c.Owed - c.Due)).ToArray();
        var known = cards.Select(c => Known(c, today)).ToArray();
        // What a dollar paid to card c in month k saves: its rate for each month from k on.
        var saves = cards.Select(c => Enumerable.Range(0, Months).Select(k =>
            Enumerable.Range(k, Months - k).Sum(j => Rate(c, today, j) ?? 0) / 1200).ToArray()).ToArray();
        var supply = Enumerable.Range(0, Months).Select(k => k == 0 ? Math.Max(0, now) : Math.Max(0, monthly)).ToArray();

        var flow = new Flow(Months + cards.Count + 2);
        int source = 0, sink = Months + cards.Count + 1;
        var paid = new int[Months, cards.Count];
        for (var k = 0; k < Months; k++)
        {
            if (supply[k] <= 0)
            {
                continue;
            }
            flow.Edge(source, 1 + k, supply[k], 0);
            for (var c = 0; c < cards.Count; c++)
            {
                paid[k, c] = known[c] && owed[c] > 0 ? flow.Edge(1 + k, 1 + Months + c, double.MaxValue, -saves[c][k]) : -1;
            }
        }
        for (var c = 0; c < cards.Count; c++)
        {
            if (known[c] && owed[c] > 0)
            {
                flow.Edge(1 + Months + c, sink, owed[c], 0);
            }
        }
        flow.Run(source, sink);

        var results = new List<Result>();
        for (var c = 0; c < cards.Count; c++)
        {
            var card = cards[c];
            double total = 0, beforeEnd = 0;
            DateOnly? paidOff = null;
            for (var k = 0; k < Months; k++)
            {
                var amount = supply[k] > 0 && paid[k, c] >= 0 ? flow.Sent(paid[k, c]) : 0;
                total += amount;
                if (card.PromoEnds is { } e && today.AddMonths(k) <= e)
                {
                    beforeEnd += amount;
                }
                if (paidOff is null && owed[c] > 0 && total >= owed[c] - 0.005)
                {
                    paidOff = today.AddMonths(k);
                }
            }
            // Payments past the minimum go to the highest-rate part of a card first (the purchases), so the promotion's part is
            // paid down last.
            double? leftAtEnd = card.PromoEnds is { } end && end < today.AddMonths(Months)
                ? Math.Round(Math.Max(0, Math.Min(card.PromoBalance ?? owed[c], owed[c] - beforeEnd)), 2) : null;
            results.Add(new Result(Math.Round(supply[0] > 0 && paid[0, c] >= 0 ? flow.Sent(paid[0, c]) : 0, 2), leftAtEnd, paidOff));
        }
        return results;
    }

    /// <summary>Min-cost flow by successive shortest paths (Bellman-Ford: the costs are negative).</summary>
    private sealed class Flow(int nodes)
    {
        private readonly List<int> _to = [];
        private readonly List<double> _cap = [];
        private readonly List<double> _cost = [];
        private readonly List<int>[] _out = [.. Enumerable.Range(0, nodes).Select(_ => new List<int>())];

        public int Edge(int from, int to, double capacity, double cost)
        {
            var e = _to.Count;
            Add(from, to, capacity, cost);
            Add(to, from, 0, -cost);
            return e;

            void Add(int a, int b, double c, double w)
            {
                _out[a].Add(_to.Count);
                _to.Add(b);
                _cap.Add(c);
                _cost.Add(w);
            }
        }

        /// <summary>What went through an edge.</summary>
        public double Sent(int e) => _cap[e ^ 1];

        /// <summary>Sends flow while a path still saves something (a negative-cost path).</summary>
        public void Run(int source, int sink)
        {
            for (var round = 0; round < 10_000; round++)
            {
                var dist = Enumerable.Repeat(double.PositiveInfinity, nodes).ToArray();
                var via = Enumerable.Repeat(-1, nodes).ToArray();
                dist[source] = 0;
                for (var pass = 0; pass < nodes; pass++)
                {
                    var changed = false;
                    for (var a = 0; a < nodes; a++)
                    {
                        if (double.IsPositiveInfinity(dist[a]))
                        {
                            continue;
                        }
                        foreach (var e in _out[a])
                        {
                            if (_cap[e] > 1e-9 && dist[a] + _cost[e] < dist[_to[e]] - 1e-12)
                            {
                                dist[_to[e]] = dist[a] + _cost[e];
                                via[_to[e]] = e;
                                changed = true;
                            }
                        }
                    }
                    if (!changed)
                    {
                        break;
                    }
                }
                if (via[sink] < 0 || dist[sink] >= -1e-12)
                {
                    return;  // nothing more saves anything
                }
                var amount = double.MaxValue;
                for (var v = sink; v != source; v = _to[via[v] ^ 1])
                {
                    amount = Math.Min(amount, _cap[via[v]]);
                }
                for (var v = sink; v != source; v = _to[via[v] ^ 1])
                {
                    _cap[via[v]] -= amount;
                    _cap[via[v] ^ 1] += amount;
                }
            }
        }
    }
}
