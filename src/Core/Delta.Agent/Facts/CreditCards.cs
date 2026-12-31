using System.Text.RegularExpressions;
using System.Text.Json.Serialization;
using Delta.Agent.Data;
using Microsoft.EntityFrameworkCore;

namespace Delta.Agent;

/// <summary>
/// One of the user's credit cards (docs/data.md, "Facts: typed models"), in a workspace's own <c>delta.db</c> beside its Monarch:
/// which card it is (its bank, product, network and last four digits, the Monarch account it is), what Monarch doesn't have
/// (its rate, a promotion with when it ends and what it's on), and whether it's paid in full every month. Never the full number
/// or the security code.
/// </summary>
[Index(nameof(Name), IsUnique = true)]
[Index(nameof(MonarchAccountId), IsUnique = true)]
[Logged("creditCard", "Credit card", nameof(Name), Quiet = [nameof(Learned), nameof(PromoBalance)])]
public sealed partial class CreditCard : Fact
{
    public long Id { get; set; }

    /// <summary>What the user calls it: matched against the card's name or bank in Monarch ("Meridian", "Keystone", "PB Signature").</summary>
    public required string Name { get; set; }

    /// <summary>Its bank ("Harbor"), from Monarch.</summary>
    public string Issuer { get; set; } = "";

    /// <summary>Its product's name, as Monarch has it without the last digits ("Market Juniper Visa").</summary>
    public string Product { get; set; } = "";

    /// <summary>Visa, Mastercard, American Express or Discover, when its name says.</summary>
    public string Network { get; set; } = "";

    /// <summary>The last four digits, when Monarch's name has them ("(...4821)"); never more.</summary>
    public string Last4 { get; set; } = "";

    /// <summary>The Monarch account it is, once known: matched by this before any name.</summary>
    public string? MonarchAccountId { get; set; }

    /// <summary>The regular rate, percent (when Monarch doesn't have it).</summary>
    public double? Apr { get; set; }

    /// <summary>The promotion's rate (0 for a 0% balance transfer, 10 for a 10% intro rate).</summary>
    public double? PromoApr { get; set; }

    /// <summary>The last day of the promotion; none: no promotion.</summary>
    public DateOnly? PromoEnds { get; set; }

    /// <summary>What the promotion is (when there's one).</summary>
    public PromoKind PromoKind { get; set; }

    /// <summary>How much of the balance is on the promotion (a balance transfer); null: all of it.</summary>
    public double? PromoBalance { get; set; }

    /// <summary>
    /// Paid in full every month: its whole balance is a bill on its due date, and it gets no extra (the cash plan). Null: not
    /// known. Said by the user: a card's transactions don't tell it apart from one paid down on a promotion.
    /// </summary>
    public bool? PaidInFull { get; set; }

    /// <summary>
    /// The day of the month its bill is due (31: the month's last day, whatever its length), learned from its bill and autopay
    /// emails (<see cref="CreditCards.LearnDueDays"/>) or said by the user. Null: not known.
    /// </summary>
    public int? DueDay { get; set; }

    /// <summary>Its next due date on or after <paramref name="from"/>, when its due day is known.</summary>
    public DateOnly? NextDue(DateOnly from)
    {
        if (DueDay is not { } day)
        {
            return null;
        }
        static DateOnly On(int year, int month, int day) => new(year, month, Math.Min(day, DateTime.DaysInMonth(year, month)));
        var due = On(from.Year, from.Month, day);
        return due >= from ? due : On(from.AddMonths(1).Year, from.AddMonths(1).Month, day);
    }

    public string Note { get; set; } = "";

    /// <summary>
    /// It's this Monarch account: by the account once that's known, else the card's name or bank contains its name ("Meridian",
    /// "PB Signature"), or, for a name of five letters or more, one of its words is it give or take one letter: Monarch's own
    /// spelling may be off ("Topas Preferred Visa" is "Topaz").
    /// </summary>
    public bool Matches(MonarchAccount a) => MonarchAccountId is { } id ? id == a.Id : NameMatches(Name, a);

    /// <summary>
    /// The kept card that's this account: the one kept for the account itself, else the first whose name matches it ("Harbor"
    /// saved before the cards were told apart matches both of Harbor's).
    /// </summary>
    public static CreditCard? For(IEnumerable<CreditCard>? known, MonarchAccount a) =>
        known is null ? null : known.FirstOrDefault(k => k.MonarchAccountId == a.Id) ?? known.FirstOrDefault(k => k.Matches(a));

    /// <summary>A name the user gave matches the account (see <see cref="Matches"/>).</summary>
    public static bool NameMatches(string name, MonarchAccount a) =>
        MailNotices.Key(name) is var k && k.Length > 2 && (MailNotices.Key(a.Name).Contains(k, StringComparison.Ordinal) || MailNotices.Key(a.Institution).Contains(k, StringComparison.Ordinal)
            || (k.Length >= 5 && $"{a.Name} {a.Institution}".ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
                .Any(w => OneOff(MailNotices.Key(w), k))));

    /// <summary>Which card it is, from its Monarch account: the account, its bank, product, network and last four digits.</summary>
    public void IsAccount(MonarchAccount a)
    {
        MonarchAccountId = a.Id;
        Issuer = a.Institution.Trim();
        Last4 = LastFour(a.Name);
        Product = ProductName(a.Name);
        Network = Networks.FirstOrDefault(n => n.Words.Any(w => Regex.IsMatch(a.Name, $@"\b{w}\b", RegexOptions.IgnoreCase))).Name ?? "";
    }

    /// <summary>The last four digits in an account's name ("(...4821)"); empty when it has none.</summary>
    public static string LastFour(string monarchName) => LastDigits().Match(monarchName) is { Success: true } digits ? digits.Groups[1].Value : "";

    /// <summary>A card's name as Monarch has it, without its last digits or marks ("Market Juniper Visa (...4821)®").</summary>
    public static string ProductName(string monarchName) => LastDigits().Replace(monarchName, "").Replace("®", "").Replace("™", "").Trim();

    private static readonly (string Name, string[] Words)[] Networks =
        [("Visa", ["visa"]), ("Mastercard", ["mastercard", "master card", "mc"]), ("American Express", ["amex", "american express"]), ("Discover", ["discover"])];

    [GeneratedRegex(@"\s*\(\s*(?:\.\.\.|…|x+|\*+)\s*(\d{4})\s*\)\s*", RegexOptions.IgnoreCase)]
    private static partial Regex LastDigits();

    /// <summary>The same, or one letter added, dropped or changed.</summary>
    internal static bool OneOff(string a, string b)
    {
        if (Math.Abs(a.Length - b.Length) > 1)
        {
            return false;
        }
        int i = 0, j = 0, edits = 0;
        while (i < a.Length && j < b.Length)
        {
            if (a[i] == b[j])
            {
                i++;
                j++;
                continue;
            }
            if (++edits > 1)
            {
                return false;
            }
            if (a.Length > b.Length)
            {
                i++;
            }
            else if (b.Length > a.Length)
            {
                j++;
            }
            else
            {
                i++;
                j++;
            }
        }
        return edits + (a.Length - i) + (b.Length - j) <= 1;
    }

    /// <summary>Whether the promotion is still on.</summary>
    public bool PromoOn(DateOnly today) => PromoEnds is { } e && e >= today;
}

/// <summary>What a card's promotion is.</summary>
[JsonConverter(typeof(CamelCaseEnum<PromoKind>))]
public enum PromoKind
{
    /// <summary>An intro rate on new purchases.</summary>
    Intro,

    /// <summary>A low rate on a balance moved from another card.</summary>
    BalanceTransfer,

    /// <summary>A store card's: all the interest since the start is charged if any of it is left when it ends.</summary>
    DeferredInterest,
}

/// <summary>What the user says about a card; a field left null isn't said.</summary>
public sealed record CardChange(string Name, double? Apr = null, double? PromoApr = null, DateOnly? PromoEnds = null, PromoKind? PromoKind = null,
    double? PromoBalance = null, bool? PaidInFull = null, string? Note = null, int? DueDay = null);

/// <summary>The user's credit cards (<see cref="EngineDb.CreditCards"/>), one row per card.</summary>
public sealed partial class CreditCards(DeltaOptions options)
{
    /// <summary>Every card kept here, and those shared with the house: a shared one's terms are its owner's.</summary>
    public List<CreditCard> All()
    {
        var shared = new SharedMoney(options).Cards();
        using var db = EngineDb.Open(options);
        return [.. db.CreditCards.AsNoTracking().AsEnumerable().Where(c => shared.All(s => s.MonarchAccountId != c.MonarchAccountId)).Concat(shared).OrderBy(c => c.Name, StringComparer.Ordinal)];
    }

    /// <summary>
    /// What the user said about a card (chat): what's given replaces what was kept, the rest stays. A promotion's kind, when not
    /// given, is the one it had (if it had a promotion), else a balance transfer at 0% and an intro rate otherwise. With its
    /// Monarch account, the card is that account (found by it first), and which card it is comes from it.
    /// </summary>
    public CreditCard Tell(CardChange change, MonarchAccount? account, DateTimeOffset now)
    {
        using var db = EngineDb.Open(options);
        var card = Find(db, change.Name, account);
        var given = new List<string>();
        void Set<T>(string field, T? value, Action<T> set) where T : struct
        {
            if (value is { } v)
            {
                set(v);
                given.Add(field);
            }
        }
        Set<double>("Apr", change.Apr, v => card.Apr = v);
        Set<double>("PromoApr", change.PromoApr, v => card.PromoApr = v);
        var hadPromo = card.PromoEnds is not null;
        Set<DateOnly>("PromoEnds", change.PromoEnds, v => card.PromoEnds = v);
        if (change.PromoKind is { } kind)
        {
            card.PromoKind = kind;
            given.Add("PromoKind");
        }
        else if (change.PromoEnds is not null && !hadPromo)
        {
            card.PromoKind = card.PromoApr is 0 ? PromoKind.BalanceTransfer : PromoKind.Intro;
        }
        Set<double>("PromoBalance", change.PromoBalance, v => card.PromoBalance = v);
        Set<bool>("PaidInFull", change.PaidInFull, v => card.PaidInFull = v);
        Set<int>("DueDay", change.DueDay is >= 1 and <= 31 ? change.DueDay : null, v => card.DueDay = v);
        if (change.Note is { } note)
        {
            card.Note = note.Trim();
            given.Add("Note");
        }
        return Save(db, card, account, given, now);
    }

    /// <summary>
    /// A card's terms exactly as the user set them (the Money page's editor): its rate, its promotion (none clears it) and
    /// whether it's paid in full. Which card it is and its note stay.
    /// </summary>
    public CreditCard Replace(CardChange change, MonarchAccount? account, DateTimeOffset now)
    {
        using var db = EngineDb.Open(options);
        var card = Find(db, change.Name, account);
        card.Apr = change.Apr;
        card.PromoEnds = change.PromoEnds;
        card.PromoApr = change.PromoEnds is null ? null : change.PromoApr ?? 0;
        card.PromoKind = change.PromoKind ?? (card.PromoApr is 0 ? PromoKind.BalanceTransfer : PromoKind.Intro);
        card.PromoBalance = change.PromoEnds is null ? null : change.PromoBalance;
        card.PaidInFull = change.PaidInFull;
        if (change.Note is { } note)
        {
            card.Note = note.Trim();
        }
        // Its due day as the editor shows it: changed, it's the user's; left as learned, it stays learned.
        var dueDay = change.DueDay is >= 1 and <= 31 ? change.DueDay : null;
        var fields = new List<string> { "Apr", "PromoApr", "PromoEnds", "PromoKind", "PromoBalance", "PaidInFull" };
        if (dueDay != card.DueDay)
        {
            card.DueDay = dueDay;
            fields.Add("DueDay");
        }
        return Save(db, card, account, fields, now);
    }

    /// <summary>
    /// Each card's due day from its emails: bills, autopay, and automatic or minimum payments the bank scheduled (those fall on
    /// the due date; a payment the user scheduled is on a day they chose, and isn't counted). The day that two or more months
    /// and at least half of them fell due on (31: the month's last day, whatever its length; a card due on the 30th is due on
    /// February's last day too). Kept on the card that's that account (by its account or its name, as the cash plan finds it),
    /// else on a new card for the account; never on a card that's two accounts' ("Harbor", with two Harbor cards). A due day
    /// the user set stays theirs. Returns how many changed.
    /// </summary>
    public int LearnDueDays(IReadOnlyList<MailNotice> notices, IReadOnlyList<MonarchAccount> accounts, DateTimeOffset now)
    {
        var cards = accounts.Where(a => a.Type.Contains("credit", StringComparison.OrdinalIgnoreCase)).ToList();
        var byCard = notices
            .Where(n => n.Date is not null && (n.Kind is NoticeKind.BillDue or NoticeKind.Autopay
                || n.Kind == NoticeKind.PaymentScheduled && BankScheduled().IsMatch($"{n.Service} {n.Summary} {n.Subject}")))
            .Select(n => (Card: CashPlanner.CardOf(new CardDue(n.Payee.Length > 0 ? n.Payee : n.Service, null, n.Date!.Value, n.Summary, Card: n.Service), cards),
                Due: n.Date!.Value, Issuer: n.Payee.Length > 0 ? n.Payee : n.Service))
            .Where(x => x.Card is not null)
            .GroupBy(x => x.Card!.Id);
        using var db = EngineDb.Open(options);
        var all = db.CreditCards.ToList();
        var changed = 0;
        foreach (var card in byCard)
        {
            if (DueDayOf(card.Select(x => x.Due)) is not { } day)
            {
                continue;
            }
            var account = cards.First(a => a.Id == card.Key);
            // Its own kept card: kept for this account, else the one whose name is this card's alone ("Harbor", with two
            // Harbor cards, is neither's: this one gets a card of its own).
            var kept = all.FirstOrDefault(k => k.MonarchAccountId == account.Id)
                ?? (all.Where(k => k.MonarchAccountId is null && k.Matches(account) && cards.Count(k.Matches) == 1).ToList() switch
                {
                    [] => new CreditCard { Name = CardName(account.Name) },
                    [var one] => one,
                    _ => null,  // two kept cards say they're this one: which isn't clear
                });
            if (kept is null || kept.YourFields.Contains("DueDay") || kept.DueDay == day)
            {
                continue;
            }
            if (kept.Id == 0)
            {
                // A card Delta didn't have: learned whole from its emails. On one the user told Delta of, only its due day is
                // learned (it isn't in YourFields), and the rest stays theirs.
                kept.IsAccount(account);
                kept.Source = $"{card.First().Issuer}'s emails";
                kept.Learned = now;
                db.CreditCards.Add(kept);
                all.Add(kept);
            }
            kept.DueDay = day;
            changed++;
        }
        db.SaveChanges();
        return changed;
    }

    /// <summary>
    /// The day of the month these due dates agree on: the one that two or more months, and at least half of them, fell due on
    /// (a day past a month's end is its last day). The most months wins, then the latest. Null when they don't agree.
    /// </summary>
    public static int? DueDayOf(IEnumerable<DateOnly> dues)
    {
        var months = dues.GroupBy(d => (d.Year, d.Month)).Select(m => m.Distinct().ToList()).ToList();
        static bool On(DateOnly d, int day) => d.Day == Math.Min(day, DateTime.DaysInMonth(d.Year, d.Month));
        return months.SelectMany(m => m).Select(d => d.Day).Append(31).Distinct()
            .Select(day => (Day: day, Months: months.Where(m => m.Any(d => On(d, day))).ToList()))
            .Where(c => c.Months.Count >= 2 && c.Months.Count * 2 >= months.Count)
            .OrderByDescending(c => c.Months.Count).ThenByDescending(c => c.Months.Max(m => m.Max()))
            .Select(c => (int?)c.Day).FirstOrDefault();
    }

    /// <summary>A payment the bank set up, on the due date: automatic, or the minimum.</summary>
    [System.Text.RegularExpressions.GeneratedRegex(@"\b(automatic|autopay|auto[ -]pay|minimum)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex BankScheduled();

    /// <summary>A due day in words: "14th", "last day of the month" for 31.</summary>
    public static string DayWords(int day) => day >= 31 ? "last day of the month"
        : day + (day % 100 is 11 or 12 or 13 ? "th" : (day % 10) switch { 1 => "st", 2 => "nd", 3 => "rd", _ => "th" });

    /// <summary>A card's name as the user would say it: Monarch's, without its last digits and marks ("Market Juniper Visa").</summary>
    public static string CardName(string monarchName) =>
        System.Text.RegularExpressions.Regex.Replace(monarchName, @"\s*\(\.\.\.\d+\)\s*$", "").Replace("®", "").Replace("™", "").Trim();

    /// <summary>Forgets a card (by its name in any case, or its Monarch account).</summary>
    public bool Remove(string name)
    {
        var key = MailNotices.Key(name);
        using var db = EngineDb.Open(options);
        var gone = db.CreditCards.AsEnumerable().Where(c => MailNotices.Key(c.Name) == key || c.MonarchAccountId == name).ToList();
        db.CreditCards.RemoveRange(gone);
        db.SaveChanges();
        return gone.Count > 0;
    }

    /// <summary>The card kept for this account or name, else a new one (not yet added).</summary>
    private static CreditCard Find(EngineDb db, string name, MonarchAccount? account)
    {
        var all = db.CreditCards.ToList();
        return (account is not null ? all.FirstOrDefault(c => c.MonarchAccountId == account.Id) : null)
            ?? all.FirstOrDefault(c => MailNotices.Key(c.Name) == MailNotices.Key(name) && (account is null || c.MonarchAccountId is null))
            ?? new CreditCard { Name = name.Trim() };
    }

    private static CreditCard Save(EngineDb db, CreditCard card, MonarchAccount? account, IEnumerable<string> fields, DateTimeOffset now)
    {
        if (account is not null)
        {
            card.IsAccount(account);
        }
        card.Source = "you";
        card.Learned = now;
        card.Confirmed = true;
        card.YourFields = [.. card.YourFields.Union(fields)];
        if (card.Id == 0)
        {
            db.CreditCards.Add(card);
        }
        db.SaveChanges();
        return card;
    }
}
