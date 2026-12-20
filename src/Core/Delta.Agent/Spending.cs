using System.Globalization;

namespace Delta.Agent;

/// <summary>
/// What the user pays regularly, worked out from the money notices in email (<see cref="MailNotices"/>) and the patterns in
/// them (<see cref="Patterns"/>): subscriptions (charged: receipts and renewals), bills (a statement to pay, or autopay), and
/// payments (the user paying a card, a loan or rent). Each with its usual amount, how often, what that comes to a month and
/// a year, when it's next, and the last price change. Plain code, nothing read again.
/// </summary>
public static class Spending
{
    /// <param name="Category">subscription, bill, or payment.</param>
    /// <param name="Every">monthly, yearly, weekly, or null if it can't be told yet.</param>
    /// <param name="Amount">The usual amount: a subscription's latest charge, a bill's median of its last three.</param>
    /// <param name="Monthly">What it comes to a month (a yearly one divided by 12), if it's known how often.</param>
    /// <param name="Change">The latest price change (a subscription's charge going up or down), if any.</param>
    public sealed record Recurring(string Payee, string Category, string? Every, double? Amount, double? Monthly, DateOnly? Next, DateTimeOffset Last,
        int Seen, PriceChange? Change, string Service);

    public sealed record PriceChange(double From, double To, DateTimeOffset When);

    /// <summary>Everything paid regularly, most per month first, and the totals.</summary>
    public sealed record Overview(IReadOnlyList<Recurring> Items, double MonthlySubscriptions, double MonthlyBills, double MonthlyPayments);

    private static readonly NoticeKind[] Charges = [NoticeKind.Receipt, NoticeKind.Renewal, NoticeKind.Autopay, NoticeKind.BillDue, NoticeKind.PaymentReceived, NoticeKind.PaymentScheduled];

    public static Overview Build(IReadOnlyList<MailNotice> notices, IReadOnlyList<Pattern> patterns, DateTimeOffset now)
    {
        var items = new List<Recurring>();
        foreach (var payee in notices.Where(n => Charges.Contains(n.Kind) || n.Kind is NoticeKind.TrialEnding or NoticeKind.PlanEnding or NoticeKind.PriceChange or NoticeKind.PastDue)
            .GroupBy(n => n.PayeeKey))
        {
            var all = payee.OrderBy(n => n.Received).ToList();
            var kinds = all.Select(n => n.Kind).ToHashSet();
            var category = kinds.Overlaps([NoticeKind.Receipt, NoticeKind.Renewal, NoticeKind.TrialEnding, NoticeKind.PlanEnding]) ? "subscription"
                : kinds.Overlaps([NoticeKind.BillDue, NoticeKind.Autopay, NoticeKind.PastDue]) ? "bill"
                : "payment";
            // What's charged (a subscription) or billed (a bill) or paid (a payment), one per day.
            var amountKinds = category switch
            {
                "subscription" => new[] { NoticeKind.Receipt, NoticeKind.Renewal },
                "bill" => [NoticeKind.BillDue, NoticeKind.Autopay],
                _ => [NoticeKind.PaymentReceived, NoticeKind.PaymentScheduled],
            };
            var charges = all.Where(n => amountKinds.Contains(n.Kind) && n.Value is > 0)
                .GroupBy(n => n.Date ?? DateOnly.FromDateTime(n.Received.Date))
                .Select(g => g.Last()).OrderBy(n => n.Received).ToList();
            if (charges.Count == 0)
            {
                continue;
            }
            var name = all.Select(n => n.Payee).LastOrDefault(p => p.Length > 0) ?? all[^1].Service;
            var cadence = patterns.FirstOrDefault(p => p.Type == PatternType.Cadence && p.Stream == ActivityStream.Money
                && MailNotices.Key(p.Entity) == payee.Key && amountKinds.Append(NoticeKind.PaymentReceived).Any(k => k.Name() == p.Kind));
            var every = cadence?.P switch
            {
                { Day: not null } => "monthly",
                { EveryDays: >= 300 } => "yearly",
                { EveryDays: >= 25 and <= 35 } => "monthly",
                { Weekday: not null } or { EveryDays: >= 6 and <= 8 } => "weekly",
                _ => Gaps(charges) switch
                {
                    >= 300 => "yearly",
                    >= 25 and <= 35 => "monthly",
                    >= 6 and <= 8 => "weekly",
                    _ => charges.Count == 1 && kinds.Contains(NoticeKind.Renewal) && all.Any(n => n.Kind == NoticeKind.Renewal && n.Summary.Contains("annual", StringComparison.OrdinalIgnoreCase)) ? "yearly" : null,
                },
            };
            // Only what recurs: a receipt alone is a purchase, a lone payment with no rhythm is a one-off. (A bill is a bill even
            // the first time: it says it's due.)
            var recurs = every is not null || (charges.Count >= 3 && Regular(charges));
            if ((category == "subscription" && !recurs && !kinds.Overlaps([NoticeKind.Renewal, NoticeKind.TrialEnding, NoticeKind.PlanEnding]))
                || (category == "payment" && !recurs))
            {
                continue;
            }
            double? amount = category == "bill" ? Median(charges.TakeLast(3).Select(n => n.Value!.Value).ToList()) : charges[^1].Value;
            double? monthly = (every, amount) switch
            {
                ("monthly", { } a) => a,
                ("yearly", { } a) => a / 12,
                ("weekly", { } a) => a * 52 / 12,
                _ => null,
            };
            // When it's next: a notice that says so (renewal, bill due), else the pattern's next.
            var today = DateOnly.FromDateTime(now.Date);
            var next = all.Where(n => n.Kind is NoticeKind.Renewal or NoticeKind.BillDue or NoticeKind.Autopay or NoticeKind.PaymentScheduled or NoticeKind.TrialEnding && n.Date >= today)
                .Select(n => n.Date).Order().FirstOrDefault()
                ?? (cadence?.Next is { } p && p >= now ? DateOnly.FromDateTime(p.Date) : null);
            // A subscription's price change: its latest charge against the ones before, if those were steady (a price, not usage:
            // pay-as-you-go charges vary every time) and it differs by more than rounding.
            PriceChange? change = null;
            var earlier = charges.Take(charges.Count - 1).TakeLast(3).Select(n => n.Value!.Value).ToList();
            var steady = earlier.Count >= 1 && (earlier.Count == 1 ? every == "yearly" || kinds.Contains(NoticeKind.Renewal) : earlier.Max() - earlier.Min() <= earlier.Max() * 0.02);
            if (category == "subscription" && steady && charges.Count >= 2 && charges[^2].Value is { } before && charges[^1].Value is { } after
                && Math.Abs(after - before) >= 1 && Math.Abs(after - before) / before >= 0.03)
            {
                change = new PriceChange(before, after, charges[^1].Received);
            }
            items.Add(new Recurring(name, category, every, amount, monthly, next, charges[^1].Received, charges.Count, change,
                all.Select(n => n.Service).LastOrDefault(s => s.Length > 0) ?? ""));
        }
        var ordered = items.OrderByDescending(i => i.Monthly ?? 0).ThenBy(i => i.Payee).ToList();
        double Sum(string category) => Math.Round(ordered.Where(i => i.Category == category).Sum(i => i.Monthly ?? 0), 2);
        return new Overview(ordered, Sum("subscription"), Sum("bill"), Sum("payment"));
    }

    /// <summary>
    /// What's paid regularly as Monarch sees it (from the accounts themselves, so nothing is missed for lack of an email): its
    /// recurring expenses, each a subscription, a bill or a payment by its category. Price changes still come from the emails
    /// (<see cref="Build"/>); Monarch's list gives the current amount only.
    /// </summary>
    /// <param name="accounts">When given, only what's paid from cash or a card (not moves inside investment accounts).</param>
    public static Overview FromMonarch(IReadOnlyList<MonarchStream> streams, IReadOnlyList<Recurring>? fromEmails = null,
        IReadOnlyList<MonarchAccount>? accounts = null)
    {
        var items = streams.Where(s => s.Amount < 0 && s.Kind is "expense" or "credit_card" or "transfer")
            .Where(s => accounts is null || accounts.Any(a => a.Name == s.Account && (a.IsCash || a.Type.Contains("credit", StringComparison.OrdinalIgnoreCase))))
            .Where(s => !s.Category.Contains("transfer", StringComparison.OrdinalIgnoreCase))  // moving money isn't spending it
            .Select(s =>
            {
                var payee = s.Merchant.Length > 0 ? s.Merchant : s.Name;
                var email = fromEmails?.FirstOrDefault(e => MailNotices.Key(e.Payee) == MailNotices.Key(payee));
                return new Recurring(payee, KindOf(s.Category, s.Kind), Every(s.Frequency), Math.Round(-s.Amount, 2), Math.Round(s.Monthly, 2),
                    s.Next,
                    s.LastPaid is { } l ? new DateTimeOffset(l.ToDateTime(TimeOnly.MinValue)) : DateTimeOffset.MinValue, 0, email?.Change, "monarch");
            })
            .OrderByDescending(i => i.Monthly ?? 0).ThenBy(i => i.Payee).ToList();
        double Sum(string category) => Math.Round(items.Where(i => i.Category == category).Sum(i => i.Monthly ?? 0), 2);
        return new Overview(items, Sum("subscription"), Sum("bill"), Sum("payment"));

        // How often, in words ("every 2 weeks", "every 4 months").
        static string? Every(string f) => f.ToLowerInvariant() switch
        {
            "" => null,
            "weekly" => "weekly",
            "biweekly" => "every 2 weeks",
            "semimonthly" or "twice_a_month" => "twice a month",
            "monthly" => "monthly",
            "yearly" or "annually" => "yearly",
            "quarterly" => "quarterly",
            var other when MonarchStream.MonthsBetween(other) is var m and > 1 => $"every {m:0} months",
            var other => other.Replace('_', ' '),
        };
    }

    /// <summary>A Monarch category as subscription, bill or payment ("Mortgage" is a payment, "Gas & Electric" a bill).</summary>
    public static string KindOf(string category, string kind)
    {
        var c = category.ToLowerInvariant();
        return kind is "credit_card" or "transfer" || PaymentWords.Any(c.Contains) ? "payment"
            : BillWords.Any(c.Contains) ? "bill"
            : "subscription";
    }

    private static readonly string[] PaymentWords = ["mortgage", "rent", "loan", "credit card", "auto payment", "car payment", "student", "hoa", "tax"];
    private static readonly string[] BillWords =
        ["utilit", "electric", "gas", "water", "trash", "sewer", "internet", "phone", "cable", "insurance", "propane", "medical", "health", "childcare", "pest"];

    /// <summary>
    /// A subscription that got more expensive in the last 30 days: "Monarch went from $89.99 to $99.99 a year". (Bills vary
    /// with use; the unusual-amount check covers those.)
    /// </summary>
    public static List<Insight> PriceIncreases(Overview overview, DateTimeOffset now) =>
        [.. overview.Items.Where(i => i.Change is { } c && c.To > c.From && now - c.When <= TimeSpan.FromDays(30))
            .Select(i => new Insight($"price-up:{MailNotices.Key(i.Payee)}:{i.Change!.When:yyyyMMdd}", InsightKind.Money, InsightSeverity.Soon,
                $"{i.Payee} went up: {Patterns.Money(i.Change.From)} → {Patterns.Money(i.Change.To)}",
                $"Charged {Patterns.Money(i.Change.To)} on {i.Change.When.ToOffset(now.Offset):MMM d}, up from {Patterns.Money(i.Change.From)}" +
                (i.Every is { } e ? $" ({e})" : "") + $". That's {Patterns.Money((i.Change.To - i.Change.From) * (i.Every == "monthly" ? 12 : 1))} more a year" +
                (i.Every is "monthly" or "yearly" ? "." : " each time."),
                i.Change.When.ToOffset(now.Offset).ToString("MMM d", CultureInfo.InvariantCulture)))];

    /// <summary>Whether the days between charges are steady (varying under 35%): a rhythm, not just repeat visits.</summary>
    private static bool Regular(List<MailNotice> charges)
    {
        var gaps = charges.Zip(charges.Skip(1), (a, b) => (b.Received - a.Received).TotalDays).ToList();
        var mean = gaps.Average();
        return mean > 0 && Math.Sqrt(gaps.Sum(g => (g - mean) * (g - mean)) / gaps.Count) / mean <= 0.35;
    }

    /// <summary>The median days between charges, or 0 with fewer than two.</summary>
    private static double Gaps(List<MailNotice> charges) => charges.Count < 2 ? 0
        : Median(charges.Zip(charges.Skip(1), (a, b) => (b.Received - a.Received).TotalDays).ToList());

    private static double Median(List<double> values)
    {
        var sorted = values.Order().ToList();
        return sorted.Count == 0 ? 0 : sorted.Count % 2 == 1 ? sorted[sorted.Count / 2] : (sorted[sorted.Count / 2 - 1] + sorted[sorted.Count / 2]) / 2;
    }
}
