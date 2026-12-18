using System.Globalization;
using System.Text;

namespace Delta.Agent;

/// <summary>
/// What actually happened to the household's money, from Monarch's transactions: income by source and month, spending by
/// category and month, and the transactions themselves. For working things out in chat ("is her pay new?", "was it already
/// counted?", "what's driving the gap?") instead of guessing from the recurring list. Counted: checking, savings and the cards
/// (everyone's: a partner's accounts too), as the cash plan's "lately" figure counts them; moving money between them (a
/// transfer, a card payment) isn't income or spending.
/// </summary>
public static class MoneyHistory
{
    /// <summary>Income from one source into one account, by month.</summary>
    public sealed record Source(string From, string Account, string Owner, IReadOnlyDictionary<DateOnly, double> Months)
    {
        public double Total => Months.Values.Sum();
    }

    /// <summary>Checking, savings and the cards, posted (what the cash plan's "lately" counts).</summary>
    public static List<MonarchTransaction> Counted(IEnumerable<MonarchTransaction> transactions, IReadOnlyList<MonarchAccount> accounts)
    {
        var counted = accounts.Where(a => a.IsCash || a.Type.Contains("credit", StringComparison.OrdinalIgnoreCase)).Select(a => a.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return [.. transactions.Where(t => !t.Pending && counted.Contains(t.Account))];
    }

    /// <summary>Money moving between the household's own accounts: a transfer or a card payment. Neither income nor spending.</summary>
    public static bool Moving(MonarchTransaction t) =>
        t.Category.Contains("transfer", StringComparison.OrdinalIgnoreCase) || t.Category.Contains("credit card payment", StringComparison.OrdinalIgnoreCase);

    /// <summary>"partner's", "joint", or nothing for the user's own (Monarch's owner: "self", "User 2 (partner)", "joint").</summary>
    public static string Whose(string owner) =>
        owner.Contains("partner", StringComparison.OrdinalIgnoreCase) ? "partner's"
        : owner.Contains("joint", StringComparison.OrdinalIgnoreCase) ? "joint"
        : owner.Length == 0 || owner.Equals("self", StringComparison.OrdinalIgnoreCase) ? "" : owner;

    private static DateOnly Month(DateOnly d) => new(d.Year, d.Month, 1);

    /// <summary>Income by source and account for the months from <paramref name="from"/> to <paramref name="until"/> (inclusive), biggest first.</summary>
    public static List<Source> Income(IEnumerable<MonarchTransaction> counted, IReadOnlyList<MonarchAccount> accounts, DateOnly from, DateOnly until) =>
        Sources(counted.Where(t => t.Amount > 0 && !Moving(t)), accounts, from, until);

    /// <summary>Transfers into checking and savings from a person or another bank (not income: the household's own money moving).</summary>
    public static List<Source> TransfersIn(IEnumerable<MonarchTransaction> counted, IReadOnlyList<MonarchAccount> accounts, DateOnly from, DateOnly until) =>
        Sources(counted.Where(t => t.Amount > 0 && Moving(t) && !t.Category.Contains("credit card", StringComparison.OrdinalIgnoreCase)
            && accounts.Any(a => a.IsCash && a.Name.Equals(t.Account, StringComparison.OrdinalIgnoreCase))), accounts, from, until);

    private static List<Source> Sources(IEnumerable<MonarchTransaction> list, IReadOnlyList<MonarchAccount> accounts, DateOnly from, DateOnly until) =>
        [.. list.Where(t => t.Date >= from && t.Date <= until)
            .GroupBy(t => (From: t.Merchant.Length > 0 ? t.Merchant : t.Category, t.Account))
            .Select(g => new Source(g.Key.From, g.Key.Account,
                accounts.FirstOrDefault(a => a.Name.Equals(g.Key.Account, StringComparison.OrdinalIgnoreCase))?.Owner ?? "",
                g.GroupBy(t => Month(t.Date)).ToDictionary(m => m.Key, m => Math.Round(m.Sum(t => t.Amount), 2))))
            .OrderByDescending(s => s.Total)];

    /// <summary>
    /// The months as columns: each source's amount each month (a dash for none) and its average over the whole months among
    /// them. Sources under <paramref name="minimum"/> in all go in one "other" line (interest, small refunds).
    /// </summary>
    public static string Table(IReadOnlyList<Source> sources, DateOnly from, DateOnly until, DateOnly today, double minimum = 50)
    {
        var months = new List<DateOnly>();
        for (var m = Month(from); m <= until; m = m.AddMonths(1))
        {
            months.Add(m);
        }
        var whole = months.Where(m => m.AddMonths(1) <= Month(today)).ToList();
        var sb = new StringBuilder();
        foreach (var s in sources.Where(s => s.Total >= minimum))
        {
            var whose = Whose(s.Owner);
            sb.Append(CultureInfo.InvariantCulture, $"- {s.From} -> {s.Account}{(whose.Length > 0 ? $" ({whose})" : "")}: ")
              .Append(string.Join(", ", months.Select(m => $"{m:MMM} {(s.Months.TryGetValue(m, out var v) ? MonarchData.Dollars(v) : "-")}{(m == Month(today) ? " (so far)" : "")}")));
            if (whole.Count > 0)
            {
                sb.Append(CultureInfo.InvariantCulture, $"; whole-month average {MonarchData.Dollars(whole.Sum(m => s.Months.GetValueOrDefault(m)) / whole.Count)}");
            }
            sb.Append('\n');
        }
        var small = sources.Where(s => s.Total < minimum).ToList();
        if (small.Count > 0)
        {
            sb.Append(CultureInfo.InvariantCulture, $"- Other small amounts (interest, refunds; {small.Count} sources): {MonarchData.Dollars(small.Sum(s => s.Total))} in all\n");
        }
        return sb.ToString();
    }

    /// <summary>Each month: what came in, what went out by category (biggest first), and the difference.</summary>
    public static string SpendingByMonth(IEnumerable<MonarchTransaction> counted, DateOnly from, DateOnly today)
    {
        var sb = new StringBuilder();
        foreach (var month in counted.Where(t => t.Date >= from).GroupBy(t => Month(t.Date)).OrderBy(g => g.Key))
        {
            var spent = month.Where(t => !Moving(t) && t.Amount < 0).GroupBy(t => t.Category).Select(g => (g.Key, Sum: -g.Sum(t => t.Amount)))
                .OrderByDescending(x => x.Sum).ToList();
            var income = month.Where(t => !Moving(t) && t.Amount > 0).Sum(t => t.Amount);
            sb.Append(CultureInfo.InvariantCulture,
                $"- {month.Key:MMMM yyyy}{(month.Key == Month(today) ? " (so far)" : "")}: in {MonarchData.Dollars(income)}, out {MonarchData.Dollars(spent.Sum(x => x.Sum))}, net (moving money cancels) {MonarchData.Dollars(month.Sum(t => t.Amount))}. ")
              .Append("Biggest: ").Append(string.Join(", ", spent.Take(12).Select(x => $"{x.Key} {MonarchData.Dollars(x.Sum)}"))).Append('\n');
        }
        return sb.ToString();
    }

    /// <summary>
    /// The transactions whose merchant, category or account has any of the words (newest first, at most
    /// <paramref name="max"/>), and the matches' totals by month.
    /// </summary>
    public static string Search(IEnumerable<MonarchTransaction> transactions, string words, int max = 60)
    {
        var keys = words.ToLowerInvariant().Split([' ', ',', '/'], StringSplitOptions.RemoveEmptyEntries).Where(w => w.Length >= 3)
            .Select(w => w.TrimEnd('s')).Distinct().ToList();
        var found = transactions.Where(t => keys.Count == 0 || keys.Any(k => $"{t.Merchant} {t.Category} {t.Account}".Contains(k, StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(t => t.Date).ToList();
        if (found.Count == 0)
        {
            return $"No transactions match \"{words}\".\n";
        }
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"{found.Count} transactions{(found.Count > max ? $" (the newest {max} listed)" : "")}:\n");
        foreach (var t in found.Take(max))
        {
            sb.Append(CultureInfo.InvariantCulture, $"- {t.Date:yyyy-MM-dd}: {t.Merchant} {MonarchData.Dollars(t.Amount)} ({t.Category}, {t.Account}){(t.Pending ? " pending" : "")}\n");
        }
        sb.Append("By month (in / out): ").Append(string.Join("; ", found.GroupBy(t => Month(t.Date)).OrderBy(g => g.Key)
            .Select(g => $"{g.Key:MMM yyyy} {MonarchData.Dollars(g.Where(t => t.Amount > 0).Sum(t => t.Amount))} / {MonarchData.Dollars(-g.Where(t => t.Amount < 0).Sum(t => t.Amount))}"))).Append('\n');
        return sb.ToString();
    }
}
