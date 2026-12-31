using System.Globalization;

namespace Delta.Agent;

/// <summary>A card payment that's due, from the card's own email ("Harbor will pay the $35.00 minimum on Juniper Visa Dec 4").</summary>
/// <param name="Amount">Null when the email doesn't say (Pinecrest Bank's "autopay of the minimum").</param>
/// <param name="Minimum">The card's required minimum, which comes every month; not a payment the user chose and scheduled
/// ("Harbor scheduled a $1,000.00 payment"), which is counted on its day and never again.</param>
/// <param name="Card">What the email calls the card ("Harbor Topaz Preferred Visa minimum payment"): which of the issuer's
/// cards it's about (<see cref="CashPlanner.CardOf"/>).</param>
public sealed record CardDue(string Issuer, double? Amount, DateOnly Due, string Summary, bool Minimum = true, string Card = "");

/// <summary>Money in or out of the spending accounts on a day: a paycheck (+), a bill (-), a card payment (-).</summary>
/// <param name="Kind">income, bill, or card.</param>
public sealed record CashFlow(DateOnly Day, string What, double Amount, string Kind, string Account);

/// <summary>What to put toward one card: its balance, rate, what's already due, and the suggested extra payment.</summary>
/// <param name="Apr">The rate now (the promotion's, while it's on).</param>
/// <param name="AprAfter">The rate once the promotion ends.</param>
/// <param name="ToClear">For a promotion: what it takes each month to pay its balance off before it ends.</param>
/// <param name="PayInFull">Paid in full every month (its whole balance is a bill on its due date, not extra).</param>
public sealed record CardPayoff(string Name, string Institution, double Owed, double? Apr, double Due, double Pay, double? AprAfter = null,
    DateOnly? PromoEnds = null, PromoKind? PromoKind = null, double? PromoBalance = null, double? ToClear = null, bool PayInFull = false,
    double? LeftAtEnd = null, DateOnly? PaidOff = null, bool RateKnown = true, string? Terms = null, string AccountId = "", int? DueDay = null);

/// <summary>
/// How much cash is free for the cards, and how much has to stay for what's coming (<see cref="CashPlanner.Build"/>).
/// </summary>
/// <param name="Spending">The cash accounts the recurring paychecks and bills go through (checking).</param>
/// <param name="SetAside">Other cash accounts (savings): not counted, listed.</param>
/// <param name="Low">The lowest the spending accounts get over the horizon, and when.</param>
/// <param name="Reserve">What has to stay: enough that the lowest point is still the cushion.</param>
/// <param name="Free">What can go to the cards today without that.</param>
public sealed record CashPlan(DateOnly From, DateOnly Until, IReadOnlyList<MonarchAccount> Spending, IReadOnlyList<MonarchAccount> SetAside,
    double Cash, double Cushion, double Low, DateOnly LowDay, double Reserve, double Free, IReadOnlyList<CashFlow> Flows,
    IReadOnlyList<CardPayoff> Cards, IReadOnlyList<CardDue> Unknown, double? MonthlyLeft = null)
{
    /// <summary>The months <see cref="MonthlyLeft"/> was measured over.</summary>
    public DateOnly? LeftFrom { get; init; }

    public DateOnly? LeftUntil { get; init; }

    /// <summary>A what-if: this much more (or less) each month than <see cref="MonthlyLeft"/>, counted on for the cards.</summary>
    public double MonthlyChange { get; init; }

    /// <summary>What the plan counts on each month after today: what was left over lately, plus the what-if.</summary>
    public double? MonthlyCounted => MonthlyLeft is null && MonthlyChange == 0 ? null : (MonthlyLeft ?? 0) + MonthlyChange;

    public double CardsOwed => Cards.Sum(c => c.Owed);
}

/// <summary>The cash plan as of now, from what's been synced from Monarch and read from the cards' emails.</summary>
public sealed class CashPlans(MonarchData monarch, MailNotices notices, CreditCards cards, DeltaOptions options)
{
    /// <summary>Null until Monarch is connected and synced.</summary>
    /// <param name="days">How far ahead to walk (default <see cref="DeltaOptions.CashPlanDays"/>): further, to look at a later day
    /// with as much ahead of it as today has.</param>
    /// <param name="monthlyChange">What-if: this much more (or less) each month than lately ("her pay is up $1,290 a month").</param>
    public CashPlan? Now(int? days = null, double monthlyChange = 0)
    {
        if (!monarch.Ready)
        {
            return null;
        }
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.Now, TimeZoneInfo.FindSystemTimeZoneById(options.You.TimeZone)).Date);
        var accounts = monarch.Accounts();
        var known = cards.All();
        var left = CashPlanner.MonthlyLeft(monarch.Transactions(new DateOnly(today.Year, today.Month, 1).AddMonths(-3)), accounts, today);
        // 75 days of the cards' emails: one that's only emailed every other month still gives last time's minimum.
        // A card shared with the house has its payments from its owner's emails, not the house's.
        var shared = monarch.Shared();
        var dues = CashPlanner.FromEmails(notices.Recent(75), accounts, today, known);
        dues = [.. dues.Where(d => CashPlanner.CardOf(d, accounts) is not { } card || shared.All(s => s.Row.Id != card.Id)), .. SharedMoney.Dues(shared, today)];
        return CashPlanner.Build(accounts, monarch.Recurring(), dues, today,
            days ?? options.CashPlanDays, options.CashCushion, monarch.Transactions(today.AddDays(-10)), known,
            left is null && monthlyChange == 0 ? null : (left?.Average ?? 0) + monthlyChange)
            with { MonthlyLeft = left?.Average, MonthlyChange = monthlyChange, LeftFrom = left?.From, LeftUntil = left?.Until };
    }
}

/// <summary>
/// Plans the user's cash: from Monarch's balances and recurring items (<see cref="MonarchData"/>) and the cards' payment emails
/// (<see cref="MailNotices"/>), it walks the next weeks day by day: the spending accounts' balance, plus each paycheck, minus
/// each bill, loan and card payment, on its day. The lowest point says what has to stay (with a cushion on top); the rest is
/// free, and goes to the cards with the highest rates first (avalanche).
/// </summary>
public static class CashPlanner
{
    /// <param name="cardDues">What each card has due (from its emails).</param>
    /// <param name="horizon">How many days ahead (35: a whole month, and the start of the next).</param>
    /// <param name="cushion">What should always be left in the spending accounts.</param>
    /// <param name="posted">Recent transactions: a bill or paycheck already in them is in the balance, and isn't counted again.</param>
    /// <param name="known">The user's cards, as Delta knows them: rates and promotions Monarch doesn't have, and which are paid in full.</param>
    public static CashPlan Build(IReadOnlyList<MonarchAccount> accounts, IReadOnlyList<MonarchStream> streams, IReadOnlyList<CardDue> cardDues,
        DateOnly today, int horizon = 35, double cushion = 500, IReadOnlyList<MonarchTransaction>? posted = null,
        IReadOnlyList<CreditCard>? known = null, double? monthlyLeft = null)
    {
        var until = today.AddDays(horizon);
        var cash = accounts.Where(a => a.IsCash).ToList();
        // The accounts the recurring bills are paid from (an account a paycheck or interest only lands in isn't one); if none,
        // the checking accounts.
        var used = streams.Where(s => s.Amount < 0).Select(s => s.Account).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var spending = cash.Where(a => used.Contains(a.Name)).ToList();
        if (spending.Count == 0)
        {
            spending = [.. cash.Where(a => a.Type.Contains("check", StringComparison.OrdinalIgnoreCase))];
        }
        var names = spending.Select(a => a.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var flows = new List<CashFlow>();
        // A regular transfer into savings shows up for sure on the savings side ("Granite Brokerage" into Lantern every month), even
        // when the spending account's side is labeled otherwise or missed a month: from a spending account's own bank, it's money
        // leaving that account. (Unless the spending side has it as a series too.)
        var outOfSpending = streams.Where(s => s.Amount > 0 && !names.Contains(s.Account) && cash.Any(a => a.Name == s.Account)
                && spending.FirstOrDefault(a => Same(MailNotices.Key(a.Institution), MailNotices.Key(s.Merchant))) is not null
                && !streams.Any(o => names.Contains(o.Account) && o.Amount < 0 && Math.Abs(-o.Amount - s.Amount) <= s.Amount * 0.02))
            .Select(s => s with
            {
                Amount = -s.Amount, Account = spending.First(a => Same(MailNotices.Key(a.Institution), MailNotices.Key(s.Merchant))).Name,
                Merchant = $"Transfer to {s.Account}", Next = s.Next?.AddDays(-1),
            })
            .ToList();
        foreach (var s in streams.Where(s => names.Contains(s.Account) && s.Next is not null && s.Amount != 0).Concat(outOfSpending))
        {
            foreach (var nominal in Occurrences(s.Next!.Value, s.Frequency, today.AddDays(-5), until))
            {
                var due = PayDay(s, nominal);
                if (Posted(s, due, today, posted))
                {
                    continue;  // already in the balance
                }
                // A paycheck due today counts today (after the day's bills): payday morning, before Monarch has seen the
                // deposit, isn't a day without it. One whose day has passed without it isn't counted on before tomorrow. A bill
                // that's due counts today.
                var day = due < today ? (s.Amount > 0 ? today.AddDays(1) : today) : due;
                // Money moving in from the household's own accounts (a partner's transfer into checking) is a transfer, not income:
                // it's real cash here, but it isn't anyone's pay.
                var kind = s.Category.Contains("credit card", StringComparison.OrdinalIgnoreCase) && s.Amount < 0 ? "card"
                    : s.Category.Contains("transfer", StringComparison.OrdinalIgnoreCase) || s.Merchant.StartsWith("Transfer to", StringComparison.Ordinal) ? "transfer"
                    : s.Amount > 0 ? "income"
                    : "bill";
                flows.Add(new CashFlow(day, s.Merchant.Length > 0 ? s.Merchant : s.Name, s.Amount, kind, s.Account));
            }
        }

        // The cards: what's owed, and what's due from their emails (a payment the recurring list already has isn't counted twice).
        var allCards = accounts.Where(a => a.Type.Contains("credit", StringComparison.OrdinalIgnoreCase)).ToList();
        var cards = allCards.Where(a => a.Balance < 0).ToList();
        var unknown = new List<CardDue>();
        var dueByCard = new Dictionary<string, double>();

        // A card paid in full every month: its whole balance is a bill on its due date (from its emails, else its due day, else
        // about 25 days out), and after that, each month, what recurs on it (the Signal bill on the Signal card). It gets no extra.
        var full = allCards.Where(c => CreditCard.For(known, c)?.PaidInFull == true).ToList();
        foreach (var c in full)
        {
            var dues = cardDues.Where(d => CardOf(d, allCards) == c && d.Due >= today).Select(d => d.Due).Order().ToList();
            var first = dues.FirstOrDefault(d => d <= until) is var f && f != default ? f
                : CreditCard.For(known, c)?.NextDue(today) ?? today.AddDays(25);
            var monthly = streams.Where(s => s.Account.Equals(c.Name, StringComparison.OrdinalIgnoreCase) && s.Amount < 0).Sum(s => s.Monthly);
            var owedNow = Math.Max(0, -c.Balance);
            for (var (due, i) = (first, 0); due <= until; due = due.AddMonths(1), i++)
            {
                var amount = Math.Round(i == 0 ? owedNow : monthly, 2);
                if (amount > 0)
                {
                    flows.Add(new CashFlow(due, $"{c.Name} (paid in full)", -amount, "card", ""));
                }
                if (i == 0)
                {
                    dueByCard[c.Id] = amount;
                }
            }
        }

        foreach (var d in cardDues.Where(d => d.Due >= today && d.Due <= until))
        {
            var issuer = MailNotices.Key(d.Issuer);
            var named = CardOf(d, allCards);
            if (named is not null && full.Contains(named))
            {
                continue;  // paid in full: above
            }
            // Already in the recurring list: the same company and about the same amount (the mortgage paid through Keystone isn't
            // Keystone's card payment).
            if (d.Amount is { } a && streams.Any(s => names.Contains(s.Account) && s.Amount < 0 && Same(MailNotices.Key(s.Merchant), issuer)
                && Math.Abs(-s.Amount - a) <= a * 0.1))
            {
                continue;
            }
            if (d.Amount is not { } amount)
            {
                unknown.Add(d);  // the email doesn't say how much: said, not guessed
                continue;
            }
            flows.Add(new CashFlow(d.Due, $"{d.Issuer} card payment", -amount, "card", ""));
            if (d.Minimum && d.Due.AddMonths(1) <= until)
            {
                flows.Add(new CashFlow(d.Due.AddMonths(1), $"{d.Issuer} card payment (next month, about)", -amount, "card", ""));
            }
            // On the card the email is about (Topaz's minimum isn't Juniper Visa's, both being Harbor's); if it doesn't say which,
            // it's still held back above, just not shown on a card.
            if (named is not null && cards.Contains(named))
            {
                dueByCard[named.Id] = dueByCard.GetValueOrDefault(named.Id) + amount;
            }
        }
        flows = [.. flows.OrderBy(f => f.Day).ThenBy(f => f.Amount)];

        // Day by day: the lowest point of the running total (0 before anything happens).
        double running = 0, low = 0;
        var lowDay = today;
        foreach (var day in flows.GroupBy(f => f.Day).OrderBy(g => g.Key))
        {
            // On a day with both, the bills are counted before the paycheck: it may land after they're taken.
            foreach (var f in day.OrderBy(f => f.Amount))
            {
                running += f.Amount;
                if (running < low)
                {
                    low = running;
                    lowDay = day.Key;
                }
            }
        }
        var balance = spending.Sum(a => a.Balance);
        var reserve = cushion - low;
        var free = Math.Max(0, balance - reserve);

        // The free cash to the cards, where it saves the most interest (CardAllocator): today's, and each month after what's
        // been left over lately (nothing, when spending runs ahead of income).
        var payoffs = cards.Concat(full.Where(c => c.Balance >= 0)).Select(c =>
        {
            var term = CreditCard.For(known, c);
            var after = term?.Apr ?? c.Apr;
            var promo = term is not null && term.PromoOn(today) ? term : null;
            var owed = Math.Max(0, -c.Balance);
            var promoBalance = promo is null ? (double?)null : Math.Min(owed, promo.PromoBalance ?? owed);
            double? toClear = promo?.PromoEnds is { } ends && promoBalance > 0
                ? Math.Round(promoBalance.Value / Math.Max(1, Math.Ceiling((ends.DayNumber - today.DayNumber) / 30.4)), 2) : null;
            return new CardPayoff(c.Name, c.Institution, owed, promo?.PromoApr ?? after, dueByCard.GetValueOrDefault(c.Id), 0, after, promo?.PromoEnds,
                promo?.PromoKind, promoBalance, toClear, full.Contains(c), Terms: term?.Name, AccountId: c.Id, DueDay: term?.DueDay);
        }).ToList();
        var toPay = payoffs.Where(c => !c.PayInFull).ToList();
        var split = CardAllocator.Allocate(toPay, free, Math.Max(0, monthlyLeft ?? 0), today);
        for (var i = 0; i < toPay.Count; i++)
        {
            payoffs[payoffs.IndexOf(toPay[i])] = toPay[i] with
            {
                Pay = split[i].Now, LeftAtEnd = split[i].LeftAtEnd, PaidOff = split[i].PaidOff, RateKnown = CardAllocator.Known(toPay[i], today),
            };
        }
        // In the order the money goes: the most now first, then the highest rate; cards paid in full last.
        var ordered = payoffs.OrderBy(c => c.PayInFull).ThenByDescending(c => c.Pay).ThenByDescending(c => c.Apr ?? -1).ThenBy(c => c.Owed).ToList();
        return new CashPlan(today, until, spending, [.. cash.Except(spending)], balance, cushion, balance + low, lowDay, reserve, free,
            flows, ordered, unknown, monthlyLeft);

    }

    private static bool Same(string a, string b) => a.Length > 2 && b.Length > 2 && (a.Contains(b, StringComparison.Ordinal) || b.Contains(a, StringComparison.Ordinal));

    /// <summary>Words that don't tell one of an issuer's cards from another.</summary>
    private static readonly HashSet<string> CardWords = new(["visa", "card", "credit", "mastercard", "signature", "rewards", "world", "elite",
        "the", "and", "account", "payment", "minimum", "autopay", "bank"], StringComparer.Ordinal);

    /// <summary>
    /// The card a payment email is about, of the user's cards from its issuer: the one it names ("Juniper Visa", "Topaz
    /// Preferred", "ending 5506"; a letter off counts, as Monarch's "Topas" does); the only one, when the issuer has just one;
    /// else none (two of Harbor's and it doesn't say which).
    /// </summary>
    public static MonarchAccount? CardOf(CardDue d, IEnumerable<MonarchAccount> cards)
    {
        var issuer = MailNotices.Key(d.Issuer);
        var theirs = cards.Where(c => c.Type.Contains("credit", StringComparison.OrdinalIgnoreCase) && Same(MailNotices.Key(c.Institution), issuer)).ToList();
        if (theirs.Count <= 1)
        {
            return theirs.FirstOrDefault();
        }
        var said = Words($"{d.Card} {d.Summary}");
        var scored = theirs
            .Select(c => (Card: c, Score: Words(c.Name).Where(w => !CardWords.Contains(w) && !issuer.Contains(w, StringComparison.Ordinal))
                .Sum(w => said.Any(s => Like(w, s)) ? (w.All(char.IsDigit) ? 2 : 1) : 0)))
            .OrderByDescending(x => x.Score).ToList();
        return scored[0].Score > 0 && scored[0].Score > scored[1].Score ? scored[0].Card : null;

        static List<string> Words(string text) => [.. System.Text.RegularExpressions.Regex.Split(text.ToLowerInvariant(), "[^a-z0-9]+").Where(w => w.Length >= 3)];

        // The same word, or a letter off in a longer one ("topas", "topaz").
        static bool Like(string a, string b)
        {
            if (a == b)
            {
                return true;
            }
            if (a.Length < 5 || b.Length < 5 || Math.Abs(a.Length - b.Length) > 1 || a.All(char.IsDigit))
            {
                return false;
            }
            var (i, j, edits) = (0, 0, 0);
            while (i < a.Length && j < b.Length)
            {
                if (a[i] == b[j])
                {
                    (i, j) = (i + 1, j + 1);
                    continue;
                }
                if (++edits > 1)
                {
                    return false;
                }
                (i, j) = a.Length > b.Length ? (i + 1, j) : a.Length < b.Length ? (i, j + 1) : (i + 1, j + 1);
            }
            return edits + (a.Length - i) + (b.Length - j) <= 1;
        }
    }

    /// <summary>
    /// What was left over each month lately, on average (negative: more went out than came in): over the last 3 whole months,
    /// everything in and out of checking, savings and the credit cards together. Moving money between them (a card payment, a
    /// transfer to savings, a balance transfer) cancels out; interest and fees count. Null without 3 months of transactions.
    /// </summary>
    public static (double Average, DateOnly From, DateOnly Until)? MonthlyLeft(IReadOnlyList<MonarchTransaction> transactions,
        IReadOnlyList<MonarchAccount> accounts, DateOnly today)
    {
        var counted = accounts.Where(a => a.IsCash || a.Type.Contains("credit", StringComparison.OrdinalIgnoreCase)).Select(a => a.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var until = new DateOnly(today.Year, today.Month, 1);
        var from = until.AddMonths(-3);
        var months = transactions.Where(t => !t.Pending && counted.Contains(t.Account) && t.Date >= from && t.Date < until)
            .GroupBy(t => (t.Date.Year, t.Date.Month)).ToList();
        if (months.Count < 3 || transactions.Min(t => t.Date) > from.AddDays(7))
        {
            return null;
        }
        return (Math.Round(months.Sum(g => g.Sum(t => t.Amount)) / 3, 2), from, until.AddDays(-1));
    }

    /// <summary>
    /// Whether this occurrence already happened: a transaction from the same merchant on the same account, within 5% of the
    /// amount, from 5 days before it to today.
    /// </summary>
    public static bool Posted(MonarchStream s, DateOnly due, DateOnly today, IReadOnlyList<MonarchTransaction>? posted)
    {
        if (posted is null || due > today.AddDays(3))
        {
            return false;
        }
        var key = MailNotices.Key(s.Merchant.Length > 0 ? s.Merchant : s.Name);
        return posted.Any(t => t.Date >= due.AddDays(-5) && t.Date <= today && t.Account.Equals(s.Account, StringComparison.OrdinalIgnoreCase)
            && MailNotices.Key(t.Merchant) == key && Math.Sign(t.Amount) == Math.Sign(s.Amount) && Math.Abs(t.Amount - s.Amount) <= Math.Abs(s.Amount) * 0.05);
    }

    /// <summary>
    /// The day money comes: twice-a-month pay doesn't land on a weekend or bank holiday, it comes the business day before (PayFlow
    /// paid Fri Nov 13 for Sun Nov 15, Fri Oct 30 for Sat Oct 31). Anything else on its day.
    /// </summary>
    public static DateOnly PayDay(MonarchStream s, DateOnly day) =>
        s.Amount > 0 && s.Frequency.ToLowerInvariant() is "semimonthly" or "twice_a_month" ? BusinessDayOnOrBefore(day) : day;

    /// <summary>The day itself, or the last business day before it (not a weekend or a Federal Reserve holiday).</summary>
    public static DateOnly BusinessDayOnOrBefore(DateOnly day)
    {
        while (day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday || BankHoliday(day))
        {
            day = day.AddDays(-1);
        }
        return day;
    }

    /// <summary>
    /// A day the banks are closed (the Federal Reserve's holidays): one on a Sunday is observed the Monday after; one on a
    /// Saturday isn't moved (the Friday before is a business day).
    /// </summary>
    public static bool BankHoliday(DateOnly day)
    {
        return Holiday(day) || (day.DayOfWeek == DayOfWeek.Monday && Holiday(day.AddDays(-1)));

        static bool Holiday(DateOnly d)
        {
            static DateOnly Nth(int year, int month, DayOfWeek weekday, int n)
            {
                var first = new DateOnly(year, month, 1);
                return first.AddDays(((int)weekday - (int)first.DayOfWeek + 7) % 7 + (n - 1) * 7);
            }
            static DateOnly Last(int year, int month, DayOfWeek weekday)
            {
                var end = new DateOnly(year, month, DateTime.DaysInMonth(year, month));
                return end.AddDays(-(((int)end.DayOfWeek - (int)weekday + 7) % 7));
            }
            var y = d.Year;
            return (d.Month, d.Day) is (1, 1) or (6, 19) or (7, 4) or (11, 11) or (12, 25)
                || d == Nth(y, 1, DayOfWeek.Monday, 3)       // Martin Luther King Jr. Day
                || d == Nth(y, 2, DayOfWeek.Monday, 3)       // Presidents' Day
                || d == Last(y, 5, DayOfWeek.Monday)         // Memorial Day
                || d == Nth(y, 9, DayOfWeek.Monday, 1)       // Labor Day
                || d == Nth(y, 10, DayOfWeek.Monday, 2)      // Columbus Day
                || d == Nth(y, 11, DayOfWeek.Thursday, 4);   // Thanksgiving
        }
    }

    /// <summary>
    /// The days something recurring comes between <paramref name="from"/> and <paramref name="until"/>, from its next date and how
    /// often (twice a month: the 15th and the month's last day, as paychecks go).
    /// </summary>
    public static IEnumerable<DateOnly> Occurrences(DateOnly next, string frequency, DateOnly from, DateOnly until)
    {
        var day = next;
        for (var i = 0; i < 200 && day <= until; i++)
        {
            if (day >= from)
            {
                yield return day;
            }
            day = frequency.ToLowerInvariant() switch
            {
                "weekly" => day.AddDays(7),
                "biweekly" => day.AddDays(14),
                "semimonthly" or "twice_a_month" => day.Day <= 15
                    ? new DateOnly(day.Year, day.Month, DateTime.DaysInMonth(day.Year, day.Month))
                    : new DateOnly(day.AddMonths(1).Year, day.AddMonths(1).Month, 15),
                _ => day.AddMonths(Math.Max(1, (int)Math.Round(MonarchStream.MonthsBetween(frequency)))),
            };
        }
    }

    /// <summary>
    /// What the cards' emails say is due: a scheduled payment, autopay or bill from a card's issuer (one of the user's credit card
    /// accounts' institutions in Monarch), still to come. A charge on a card ("Shield Insurance on card ending 7310") isn't one.
    /// </summary>
    /// <param name="known">The user's cards: one whose due day is known is expected on it.</param>
    public static List<CardDue> FromEmails(IReadOnlyList<MailNotice> notices, IReadOnlyList<MonarchAccount> accounts, DateOnly today,
        IReadOnlyList<CreditCard>? known = null)
    {
        var cards = accounts.Where(a => a.Type.Contains("credit", StringComparison.OrdinalIgnoreCase)).ToList();
        var issuers = cards.Select(a => MailNotices.Key(a.Institution)).Where(k => k.Length > 2).Distinct().ToList();
        var all = notices
            .Where(n => n.Kind is NoticeKind.PaymentScheduled or NoticeKind.BillDue or NoticeKind.Autopay && n.Date is not null)
            .Where(n => MailNotices.Key(n.Payee.Length > 0 ? n.Payee : n.Service) is var p && p.Length > 2
                && issuers.Any(i => i.Contains(p, StringComparison.Ordinal) || p.Contains(i, StringComparison.Ordinal)))
            .Select(n => new CardDue(n.Payee.Length > 0 ? n.Payee : n.Service, n.Value is > 0 ? n.Value : null,
                n.Date!.Value, n.Summary,
                $"{n.Service} {n.Summary}".Contains("minimum", StringComparison.OrdinalIgnoreCase), n.Service))
            .GroupBy(d => (Of(d), d.Due)).Select(g => g.Last()).ToList();
        var dues = all.Where(d => d.Due >= today).ToList();
        // A card whose email for this month hasn't come yet: last month's minimum, a month on (minimums are much the same). A
        // payment the user chose isn't a minimum: it isn't expected again.
        // Each card its own: Juniper Visa's minimum is still expected when Topaz's email has come.
        foreach (var card in all.Where(d => d.Due < today && d.Minimum).GroupBy(Of))
        {
            if (dues.Any(d => Of(d) == card.Key))
            {
                continue;
            }
            var last = card.MaxBy(d => d.Due)!;
            var next = last.Due.AddMonths(1);
            while (next < today)
            {
                next = next.AddMonths(1);
            }
            if (CardOf(last, cards) is { } account && CreditCard.For(known, account)?.NextDue(today) is { } onItsDay)
            {
                next = onItsDay;  // on its due day (a month on from the 31st of January isn't the 28th of every month after)
            }
            dues.Add(last with { Due = next, Summary = $"Expected like last month ({last.Due:MMM d}): {last.Summary}" });
        }
        return dues;

        // Which card: the one it names, else just the issuer.
        string Of(CardDue d) => $"{MailNotices.Key(d.Issuer)}|{CardOf(d, cards)?.Id}";
    }

    /// <summary>
    /// Payday (a paycheck Monarch saw land today or yesterday): what's free for the cards now, and where it would go first.
    /// Nothing when under $100 is free.
    /// </summary>
    public static List<Insight> Payday(CashPlan? plan, IReadOnlyList<MonarchStream> streams, DateTimeOffset now)
    {
        var today = DateOnly.FromDateTime(now.Date);
        // A paycheck into the spending accounts (one into an account the plan doesn't count isn't this money).
        if (plan is null || plan.Free < 100
            || streams.Where(s => s.Amount > 0 && s.LastPaid is { } l && l >= today.AddDays(-1) && l <= today
                && plan.Spending.Any(a => a.Name.Equals(s.Account, StringComparison.OrdinalIgnoreCase))).MaxBy(s => s.Amount) is not { } paycheck)
        {
            return [];
        }
        var first = plan.Cards.Where(c => c.Pay > 0).ToList();
        return [new Insight($"cash-plan:{paycheck.LastPaid:yyyyMMdd}", InsightKind.CashPlan, InsightSeverity.Fyi,
            $"Payday: {MonarchData.Dollars(plan.Free)} is free for the cards",
            $"After keeping {MonarchData.Dollars(plan.Reserve)} for what's due through {plan.Until:MMM d}" +
            (first.Count > 0 ? $": {string.Join(", ", first.Take(3).Select(c => $"{MonarchData.Dollars(c.Pay)} to {c.Name}{(c.Apr is { } r ? $" ({r:0.##}%)" : "")}"))}." : "."),
            "today")];
    }

    /// <summary>
    /// The spending accounts may go under $100 in the plan's next 10 days: what takes them there (the bills by then) and when the
    /// next paycheck comes. Urgent under zero.
    /// </summary>
    public static List<Insight> RunningShort(CashPlan? plan, DateTimeOffset now)
    {
        var today = DateOnly.FromDateTime(now.Date);
        if (plan is null || plan.Spending.Count == 0 || plan.Low >= 100 || plan.LowDay > today.AddDays(10))
        {
            return [];
        }
        var bills = plan.Flows.Where(f => f.Amount < 0 && f.Day <= plan.LowDay).ToList();
        // The next paycheck: one that lands the same day as the low point is counted after that day's bills (it may come after
        // they're taken), so it's said that way, not as if it were the one after.
        var paycheck = plan.Flows.FirstOrDefault(f => f.Amount > 0 && f.Kind == "income" && f.Day >= plan.LowDay);
        var name = string.Join(" and ", plan.Spending.Select(a => a.Name));
        return [new Insight($"short:{MailNotices.Key(name)}:{plan.LowDay:yyyyMMdd}", InsightKind.Money, plan.Low < 0 ? InsightSeverity.Urgent : InsightSeverity.Soon,
            $"{name} may run {(plan.Low < 0 ? "short" : "low")} by {plan.LowDay:ddd MMM d}",
            $"It has {MonarchData.Dollars(plan.Cash)}, and {string.Join(", ", bills.Select(b => $"{b.What} {MonarchData.Dollars(-b.Amount)} ({b.Day:MMM d})"))} " +
            $"would take it to {MonarchData.Dollars(plan.Low)}" + (paycheck is null ? "."
                : paycheck.Day == plan.LowDay ? $" if they're taken before {paycheck.What} lands that day."
                : $"; {paycheck.What} isn't until {paycheck.Day:MMM d}."),
            plan.LowDay.ToString("MMM d", CultureInfo.InvariantCulture))];
    }

    private static string PromoName(PromoKind? kind) => kind switch
    {
        PromoKind.BalanceTransfer => "the balance transfer rate",
        PromoKind.DeferredInterest => "the deferred-interest promotion",
        _ => "the intro rate",
    };

    /// <summary>
    /// A card's terms and where it's headed, in a line (the website, the phone, chat): paid in full; a promotion, when it ends
    /// and what's still on it then at this pace; when it's paid off; or that its rate isn't known (so it gets nothing yet).
    /// </summary>
    public static string? CardNote(CardPayoff c)
    {
        if (c.PayInFull)
        {
            return "paid in full each month";
        }
        var parts = new List<string>();
        if (c.PromoEnds is { } e)
        {
            parts.Add(string.Create(CultureInfo.InvariantCulture,
                $"{char.ToUpperInvariant(PromoName(c.PromoKind)[4])}{PromoName(c.PromoKind)[5..]} ends {e:MMM d, yyyy}, then {(c.AprAfter is { } a ? $"{a:0.##}%" : "the regular rate")}"));
            if (c.ToClear is { } t)
            {
                parts.Add($"about {MonarchData.Dollars(t)} a month clears it in time");
            }
            if (c.LeftAtEnd is > 0 && c.RateKnown)
            {
                parts.Add($"at this pace {MonarchData.Dollars(c.LeftAtEnd.Value)} is still on it then");
            }
        }
        if (!c.RateKnown && c.Owed > 0)
        {
            parts.Add(c.Apr is null ? "rate unknown, so it's left out until Delta knows it" : "the rate after isn't known, so it's left out until Delta knows it");
        }
        else if (c.PaidOff is { } p && c.Owed > c.Due)
        {
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"paid off by {p:MMM yyyy} at this pace"));
        }
        return parts.Count == 0 ? null : string.Join("; ", parts);
    }

    /// <summary>The days before a promotion ends that it's raised (each once).</summary>
    private static readonly int[] PromoNotice = [90, 60, 30, 14, 7];

    /// <summary>
    /// A card's promotion ending within 90 days, with a balance still on it: when, what it'll cost after (a month's interest at
    /// the rate after), what clears it in time, and what else can cut the cost. Said at 90, 60, 30, 14 and 7 days.
    /// </summary>
    public static List<Insight> PromoWarnings(CashPlan? plan, DateTimeOffset now)
    {
        var found = new List<Insight>();
        var today = DateOnly.FromDateTime(now.Date);
        foreach (var c in plan?.Cards.Where(c => c.PromoEnds is { } e && e.DayNumber - today.DayNumber <= 90 && c.PromoBalance > 0) ?? [])
        {
            var days = c.PromoEnds!.Value.DayNumber - today.DayNumber;
            var notice = PromoNotice.Where(n => days <= n).Min();
            var balance = c.PromoBalance!.Value;
            var monthlyCost = c.AprAfter is { } a ? balance * a / 100 / 12 : (double?)null;
            var options = c.PromoKind == PromoKind.DeferredInterest
                ? "It's deferred interest: if any of it is left when the promotion ends, the interest from the start is charged. Pay it off in full before then."
                : "Options: pay it down before then (every dollar paid saves the rate after); move what's left to a card with a new 0% balance transfer " +
                  "(usually a 3–5% fee, so it pays when the rate after is much higher); or ask the bank for a lower rate or a new promotion.";
            found.Add(new Insight($"promo:{MailNotices.Key(c.Name)}:{c.PromoEnds:yyyyMMdd}:{notice}", InsightKind.Money, days <= 14 ? InsightSeverity.Urgent : InsightSeverity.Soon,
                $"{c.Name}: {PromoName(c.PromoKind)} ends {(days == 0 ? "today" : days == 1 ? "tomorrow" : $"in {days} days")}",
                $"{MonarchData.Dollars(balance)} is still on it; after {c.PromoEnds:MMM d} it's {(c.AprAfter is { } r ? $"{r:0.##}%" : "the regular rate")}" +
                (monthlyCost is { } m ? $", about {MonarchData.Dollars(m)} a month in interest" : "") + ". " +
                (c.ToClear is { } t ? $"About {MonarchData.Dollars(t)} a month clears it in time" + (c.Pay > 0 ? $" (the plan puts {MonarchData.Dollars(c.Pay)} toward it now)" : "") + ". " : "") +
                (c.LeftAtEnd is > 0 && c.RateKnown ? $"At the plan's pace, about {MonarchData.Dollars(c.LeftAtEnd.Value)} will still be on it then. " : "") +
                options,
                c.PromoEnds.Value.ToString("MMM d", CultureInfo.InvariantCulture)));
        }
        return found;
    }

    /// <summary>What's been left over each month lately, in a line: what the plan counts on after today, or why nothing.</summary>
    private static string? LatelyOnly(CashPlan p) => p.MonthlyLeft switch
    {
        null => null,
        < 0 and var m => string.Create(CultureInfo.InvariantCulture,
            $"Lately ({p.LeftFrom:MMM}–{p.LeftUntil:MMM}) about {MonarchData.Dollars(-m)} a month more went out than came in, across checking, savings and the cards. ") +
            "So there's nothing more each month for the cards: only what's free now, and the balances grow until spending comes under income.",
        var m => string.Create(CultureInfo.InvariantCulture,
            $"Lately ({p.LeftFrom:MMM}–{p.LeftUntil:MMM}) about {MonarchData.Dollars(m.Value)} a month was left over, across checking, savings and the cards; the plan counts on that each month."),
    };

    /// <summary>What's been left over each month lately, and with a what-if (<see cref="CashPlan.MonthlyChange"/>), what that makes.</summary>
    public static string? Lately(CashPlan p)
    {
        if (p.MonthlyChange == 0)
        {
            return LatelyOnly(p);
        }
        var counted = p.MonthlyCounted ?? 0;
        return (LatelyOnly(p) is { } lately ? lately + " " : "") + string.Create(CultureInfo.InvariantCulture,
            $"What-if: {(p.MonthlyChange > 0 ? "" : "-")}{MonarchData.Dollars(Math.Abs(p.MonthlyChange))} a month {(p.MonthlyChange > 0 ? "more" : "less")}, so ") +
            (counted < 0 ? $"still {MonarchData.Dollars(-counted)} a month short: nothing more for the cards each month."
                : $"{MonarchData.Dollars(counted)} a month for the cards; the plan below counts on it.");
    }

    /// <summary>The order the walk takes money in and out: by day, and on a day the bills before the paycheck.</summary>
    private static IEnumerable<CashFlow> Walk(CashPlan p) => p.Flows.OrderBy(f => f.Day).ThenBy(f => f.Amount);

    /// <summary>
    /// A later day seen the way today is: the spending accounts' balance at its end, the lowest they get from that day's own
    /// paychecks and bills to the end of the plan, and what's free for the cards then (that low, less the cushion). With
    /// <paramref name="paidNow"/> going to the cards today, everything after is that much lower. For a fair answer the plan
    /// should run as far past the day as <see cref="DeltaOptions.CashPlanDays"/> (<see cref="CashPlans.Now"/>).
    /// </summary>
    public static (double Balance, double Low, DateOnly LowDay, double Free) On(CashPlan p, DateOnly day, double paidNow = 0)
    {
        var running = p.Cash - paidNow;
        var balance = running;
        // Today, what's there now is a floor too (the money is paid out of it before anything lands).
        double? low = day <= p.From ? running : null;
        var lowDay = day;
        foreach (var f in Walk(p))
        {
            running += f.Amount;
            if (f.Day <= day)
            {
                balance = running;
            }
            // From the day's own first bill or paycheck on: what was before it doesn't hold money back then.
            if (f.Day >= day && (low is null || running < low))
            {
                low = running;
                lowDay = f.Day;
            }
        }
        var lowest = low ?? balance;  // nothing on or after the day: it stays where it is
        return (balance, lowest, lowDay, Math.Max(0, lowest - p.Cushion));
    }

    /// <summary>
    /// The walk itself, for working things out in chat: today's balance, then each paycheck, bill and card payment on its day
    /// with the balance after it (less <paramref name="paidNow"/> when that goes to the cards today).
    /// </summary>
    public static string Timeline(CashPlan p, double paidNow = 0, DateOnly? until = null)
    {
        var sb = new System.Text.StringBuilder();
        var running = p.Cash - paidNow;
        sb.Append(CultureInfo.InvariantCulture, $"- {p.From:ddd MMM d} (today): {MonarchData.Dollars(p.Cash)}")
          .Append(paidNow > 0 ? $", less {MonarchData.Dollars(paidNow)} to the cards = {MonarchData.Dollars(running)}" : "").Append('\n');
        foreach (var f in Walk(p).Where(f => until is null || f.Day <= until))
        {
            running += f.Amount;
            sb.Append(CultureInfo.InvariantCulture, $"- {f.Day:ddd MMM d}: {f.What} {MonarchData.Dollars(f.Amount)} ({f.Kind}) -> {MonarchData.Dollars(running)}\n");
        }
        return sb.ToString().TrimEnd();
    }

    /// <summary>What the walk counts, and what it doesn't: so a figure worked out from it says what it assumes.</summary>
    public const string WalkCounts = "The walk counts the recurring paychecks and bills from Monarch and what the cards' emails say is due. " +
        "Everyday spending isn't in it: on a card it shows up later as that card's payment; paid straight from checking it isn't counted.";

    /// <summary>The plan in words, for chat and the brief.</summary>
    public static string Describe(CashPlan p)
    {
        var sb = new System.Text.StringBuilder();
        if (p.Spending.Count == 0)
        {
            sb.Append("No checking account is here, so there's no saying what's free for the cards, nor how low the cash gets: only the cards are known.\n");
        }
        sb.Append(CultureInfo.InvariantCulture, $"Spending accounts ({string.Join(", ", p.Spending.Select(a => $"{a.Name} {MonarchData.Dollars(a.Balance)}"))}): {MonarchData.Dollars(p.Cash)}.\n");
        sb.Append(CultureInfo.InvariantCulture, $"Through {p.Until:MMM d}, with paychecks, bills and card payments on their days, the lowest they get is {MonarchData.Dollars(p.Low)} on {p.LowDay:ddd MMM d}.\n");
        sb.Append(CultureInfo.InvariantCulture, $"Keep {MonarchData.Dollars(p.Reserve)} (that, plus a {MonarchData.Dollars(p.Cushion)} cushion). Free for the cards now: {MonarchData.Dollars(p.Free)}.\n");
        if (Lately(p) is { } lately)
        {
            sb.Append(lately).Append('\n');
        }
        if (p.Cards.Count > 0)
        {
            sb.Append(CultureInfo.InvariantCulture, $"Cards ({MonarchData.Dollars(p.CardsOwed)} owed), the money where it saves the most interest over the next {CardAllocator.Months / 12} years:\n");
            foreach (var c in p.Cards)
            {
                sb.Append(CultureInfo.InvariantCulture, $"- {c.Name} ({c.Institution}{(c.Apr is { } r ? $", {r:0.##}% APR" : ", rate unknown")}): owes {MonarchData.Dollars(c.Owed)}")
                  .Append(c.Due > 0 ? $", {MonarchData.Dollars(c.Due)} due" : "")
                  .Append(c.Pay > 0 ? $"; pay {MonarchData.Dollars(c.Pay)} extra" : "")
                  .Append(CardNote(c) is { } note ? $" ({note})" : "").Append('\n');
            }
        }
        foreach (var u in p.Unknown)
        {
            sb.Append(CultureInfo.InvariantCulture, $"Also due: {u.Issuer} on {u.Due:MMM d}, amount not in the email.\n");
        }
        if (p.SetAside.Count > 0)
        {
            sb.Append(CultureInfo.InvariantCulture, $"Not counted (savings): {string.Join(", ", p.SetAside.Select(a => $"{a.Name} {MonarchData.Dollars(a.Balance)}"))}.\n");
        }
        return sb.ToString().TrimEnd();
    }
}
