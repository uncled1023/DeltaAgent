using System.Globalization;

namespace Delta.Agent;

/// <summary>
/// What recurs, worked out from the transactions themselves (Monarch's own recurring list misses things: transfers to savings,
/// card minimums paid by autopay, bills it hasn't matched). For each account, money going the same way with the same merchant
/// and category is a candidate. It recurs when:
/// <list type="bullet">
/// <item><b>the amount holds:</b> a bill (utilities, phone, insurance...) may vary any amount (with the season); anything
/// else keeps its amount (within 5%), and one merchant with a few fixed amounts (a $350 transfer and the odd $1,800 one) is
/// split by amount. A paycheck's odd bonus is left out the same way;</item>
/// <item><b>the rhythm holds:</b> weekly, every 2 weeks, twice a month (mid-month and the month's end, as paychecks go),
/// monthly, every 2, 3, 4 or 6 months, or yearly: nearly every gap a whole number of those, within a quarter of one (a
/// skipped month still fits; so does a mortgage paid anywhere from the 1st to the 8th), most of them just one;</item>
/// <item><b>it came often enough:</b> 3 times, or twice a year apart for yearly;</item>
/// <item><b>it's still going:</b> the last one no more than one and a half gaps ago.</item>
/// </list>
/// Card payments never recur: what goes to a card is the user's own choice (even two the same, $2,000 and $2,000), which the
/// cash plan suggests instead; a card's required minimum comes from its emails, for the month they say. The amount planned
/// on is cautious: a bill's usual or latest, whichever is more; a
/// paycheck's lowest lately.
/// </summary>
public static class RecurringFinder
{
    /// <summary>How often, with its usual gap in days, shortest first.</summary>
    private static readonly (string Name, double Days)[] Rhythms =
    [
        ("weekly", 7), ("biweekly", 14), ("semimonthly", 15.2), ("monthly", 30.4), ("two_month", 61), ("quarterly", 91), ("four_month", 122),
        ("six_month", 182), ("yearly", 365),
    ];

    private static readonly string[] BillWords =
        ["utilit", "electric", "gas", "water", "trash", "garbage", "sewer", "internet", "phone", "cable", "insurance", "propane", "medical", "health"];

    /// <summary>A category whose amount varies with use (a bill), unlike a subscription or a fixed transfer.</summary>
    public static bool Varies(string category) => BillWords.Any(w => category.Contains(w, StringComparison.OrdinalIgnoreCase));

    private static bool CardPayment(string category) => category.Contains("credit card payment", StringComparison.OrdinalIgnoreCase);

    /// <param name="ownBanks">The banks of the user's own accounts: money in from one is moving it around, not income.</param>
    public static List<MonarchStream> Find(IReadOnlyList<MonarchTransaction> transactions, DateOnly today, IReadOnlyCollection<string>? ownBanks = null)
    {
        var found = new List<MonarchStream>();
        var usable = transactions.Where(t => !t.Pending && t.Amount != 0 && !t.Category.Contains("balance adjustment", StringComparison.OrdinalIgnoreCase)
            && !CardPayment(t.Category)).ToList();
        var groups = usable.GroupBy(t => (t.Account, Merchant: MailNotices.Key(t.Merchant), t.Category, Out: t.Amount < 0));
        foreach (var g in groups)
        {
            var list = g.OrderBy(t => t.Date).ToList();
            foreach (var series in Split(list, g.Key.Category))
            {
                if (Recurs(series, today) is { } stream)
                {
                    found.Add(stream);
                }
            }
        }
        found.AddRange(MonthlyHelp(usable, found, today, ownBanks ?? []));
        return [.. found.OrderBy(s => s.Next)];
    }

    /// <summary>
    /// Money that comes in most months but not as a fixed amount on a fixed day (Robin sending what she can from her paycheck):
    /// from the same source into the same account in at least 3 of the last 4 months, $50 or more a month. Counted as monthly
    /// income at the lowest of its last three months (on the safe side), on its latest usual day. Not from the user's own banks
    /// (that's moving money around), and not what's already found as a steady series.
    /// </summary>
    private static IEnumerable<MonarchStream> MonthlyHelp(List<MonarchTransaction> usable, List<MonarchStream> found, DateOnly today,
        IReadOnlyCollection<string> ownBanks)
    {
        var months = Enumerable.Range(0, 4).Select(i => (today.AddMonths(-i).Year, today.AddMonths(-i).Month)).ToList();
        var since = new DateOnly(months[^1].Year, months[^1].Month, 1);
        foreach (var g in usable.Where(t => t.Amount > 0 && t.Date >= since).GroupBy(t => (t.Account, Merchant: MailNotices.Key(t.Merchant))))
        {
            if (g.Key.Merchant.Length < 3 || found.Any(s => s.Account == g.Key.Account && MailNotices.Key(s.Merchant) == g.Key.Merchant && s.Amount > 0)
                || ownBanks.Any(b => MailNotices.Key(b) is var k && k.Length > 2 && (k.Contains(g.Key.Merchant, StringComparison.Ordinal) || g.Key.Merchant.Contains(k, StringComparison.Ordinal))))
            {
                continue;
            }
            var byMonth = months.Select(m => (m, Total: g.Where(t => t.Date.Year == m.Year && t.Date.Month == m.Month).Sum(t => t.Amount)))
                .Where(x => x.Total >= 50).ToList();
            if (byMonth.Count < 3)
            {
                continue;
            }
            var amount = byMonth.Take(3).Min(x => x.Total);
            var last = g.Max(t => t.Date);
            var day = g.Select(t => t.Date.Day).Max();
            var next = new DateOnly(last.AddMonths(1).Year, last.AddMonths(1).Month, Math.Min(day, DateTime.DaysInMonth(last.AddMonths(1).Year, last.AddMonths(1).Month)));
            var merchant = g.OrderBy(t => t.Date).Last().Merchant;
            yield return new MonarchStream($"{g.Key.Account}|{g.Key.Merchant}|monthly-help", "income", merchant, merchant, "monthly", next, last,
                g.Key.Account, g.OrderBy(t => t.Date).Last().Category, Math.Round(amount, 2), "active");
        }
    }

    /// <summary>
    /// One candidate's transactions as series of about the same amount: a bill's within a quarter of its median (the rest are
    /// odd ones out), anything else exactly (within 5%), each repeated amount its own series.
    /// </summary>
    private static IEnumerable<List<MonarchTransaction>> Split(List<MonarchTransaction> list, string category)
    {
        if (list.Count < 2)
        {
            yield break;
        }
        var amounts = list.Select(t => Math.Abs(t.Amount)).Order().ToList();
        var median = amounts[amounts.Count / 2];
        if (Varies(category))
        {
            yield return list;  // a utility swings with the season: every amount is the bill
            yield break;
        }
        var clusters = new List<List<MonarchTransaction>>();
        foreach (var t in list.OrderBy(t => Math.Abs(t.Amount)))
        {
            if (clusters.FirstOrDefault(c => Math.Abs(Math.Abs(t.Amount) - Math.Abs(c[0].Amount)) <= Math.Abs(c[0].Amount) * 0.05) is { } c)
            {
                c.Add(t);
            }
            else
            {
                clusters.Add([t]);
            }
        }
        foreach (var c in clusters.Where(c => c.Count >= 2))
        {
            yield return [.. c.OrderBy(t => t.Date)];
        }
    }

    private static MonarchStream? Recurs(List<MonarchTransaction> series, DateOnly today)
    {
        var dates = series.Select(t => t.Date).Distinct().Order().ToList();
        if (dates.Count < 2)
        {
            return null;
        }
        var gaps = dates.Zip(dates.Skip(1), (a, b) => (double)(b.DayNumber - a.DayNumber)).ToList();
        // The shortest rhythm nearly every gap is a whole number of (a skipped month is two), most of them just one.
        (string Name, double Days)? rhythm = null;
        foreach (var r in Rhythms)
        {
            var tolerance = Math.Max(3, r.Days * 0.25);  // a mortgage paid anywhere from the 1st to the 8th is still monthly
            var steps = gaps.Select(g => Math.Max(1, Math.Round(g / r.Days))).ToList();
            var fits = gaps.Zip(steps, (g, k) => Math.Abs(g - k * r.Days) <= tolerance * Math.Min(k, 2)).Count(f => f);
            if (fits >= Math.Ceiling(gaps.Count * 0.8) && steps.Count(k => k == 1) >= Math.Ceiling(gaps.Count * 0.5))
            {
                rhythm = r;
                break;
            }
        }
        if (rhythm is not { } found)
        {
            return null;
        }
        // Twice a month and every 2 weeks look alike: twice a month falls mid-month and at the end; every 2 weeks drifts.
        if (found.Name is "semimonthly" or "biweekly")
        {
            var twiceAMonth = dates.Count(d => d.Day is >= 10 and <= 17 || d.Day >= 24 || d.Day <= 2) >= dates.Count * 0.8;
            found = twiceAMonth ? Rhythms.First(r => r.Name == "semimonthly") : Rhythms.First(r => r.Name == "biweekly");
        }
        var amounts = series.Select(t => Math.Abs(t.Amount)).ToList();
        // A bill that varies comes monthly or less often (weekly fill-ups at a gas station aren't a gas bill).
        if (Varies(series[0].Category) && found.Days < 28)
        {
            return null;
        }
        if (dates.Count < (found.Name == "yearly" ? 2 : 3)
            || (found.Name == "yearly" && amounts.Max() - amounts.Min() > amounts.Max() * 0.05))
        {
            return null;
        }
        var last = dates[^1];
        if (today.DayNumber - last.DayNumber > found.Days * 1.5)
        {
            return null;  // stopped
        }
        var outgoing = series[0].Amount < 0;
        var category = series[^1].Category;
        var recent = series.OrderBy(t => t.Date).TakeLast(3).Select(t => Math.Abs(t.Amount)).ToList();
        var usual = recent.Order().ElementAt(recent.Count / 2);
        var amount = outgoing ? -Math.Max(usual, recent[^1]) : recent.Min();
        var merchant = series[^1].Merchant;
        return new MonarchStream($"{series[^1].Account}|{MailNotices.Key(merchant)}|{category}|{Math.Round(Math.Abs(amount))}", outgoing ? "expense" : "income",
            merchant, merchant, found.Name, Next(last, found, today, dates, outgoing), last, series[^1].Account, category, Math.Round(amount, 2), "active");
    }

    /// <summary>The next date after the last one (on its usual day of the month, for monthly and longer).</summary>
    private static DateOnly Next(DateOnly last, (string Name, double Days) rhythm, DateOnly today, List<DateOnly> dates, bool outgoing)
    {
        // On the safe side: a bill on its earliest usual day of the month, a paycheck on its latest.
        var days = dates.TakeLast(4).Select(d => d.Day).ToList();
        var day = outgoing ? days.Min() : days.Max();
        DateOnly After(DateOnly d) => rhythm.Name switch
        {
            "weekly" => d.AddDays(7),
            "biweekly" => d.AddDays(14),
            "semimonthly" => d.Day <= 20
                ? new DateOnly(d.Year, d.Month, DateTime.DaysInMonth(d.Year, d.Month))
                : new DateOnly(d.AddMonths(1).Year, d.AddMonths(1).Month, 15),
            _ => OnDay(d.AddMonths((int)Math.Round(MonarchStream.MonthsBetween(rhythm.Name))), day),
        };
        var next = After(last);
        // Overdue (it hasn't posted yet) is still next; more than half a gap behind means one was missed: the one after.
        while (next < today.AddDays(-(int)Math.Max(3, rhythm.Days * 0.5)))
        {
            next = After(next);
        }
        return next;

        static DateOnly OnDay(DateOnly d, int day) => new(d.Year, d.Month, Math.Min(day, DateTime.DaysInMonth(d.Year, d.Month)));
    }

    /// <summary>A series as a line, for checking what was found.</summary>
    public static string Describe(MonarchStream s) =>
        string.Create(CultureInfo.InvariantCulture, $"{s.Account}: {s.Merchant} {MonarchData.Dollars(s.Amount)} {s.Frequency}, last {s.LastPaid:MMM d}, next {s.Next:MMM d} ({s.Category})");
}
