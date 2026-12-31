using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Delta.Agent.Data;
using Microsoft.EntityFrameworkCore;

namespace Delta.Agent;

/// <summary>
/// An account someone at home shared with the house (docs/architecture/household.md, "Money"): a copy that follows theirs, kept
/// by whose it is. Their connection to Monarch stays in their own workspace.
/// </summary>
[PrimaryKey(nameof(Person), nameof(Id))]
public sealed class SharedAccount
{
    /// <summary>Who shared it, by id; "" for whoever runs the workspace.</summary>
    public string Person { get; set; } = "";

    /// <summary>What they're called, for an account that's theirs alone.</summary>
    public string PersonName { get; set; } = "";

    /// <summary>The account's id in Monarch.</summary>
    public string Id { get; set; } = "";

    public string Name { get; set; } = "";

    public string Type { get; set; } = "";

    public string Institution { get; set; } = "";

    public double Balance { get; set; }

    /// <summary>"self", "joint", or nothing when it's someone else's.</summary>
    public string Owner { get; set; } = "";

    public double? Apr { get; set; }

    /// <summary>When their own copy was last synced.</summary>
    public DateTimeOffset Synced { get; set; }

    /// <summary>A card's terms as its owner has them (<see cref="HandedTerms"/>).</summary>
    public string? Terms { get; set; }

    /// <summary>What a card has due, from its owner's emails (<see cref="HandedDue"/>): the days and amounts alone.</summary>
    public string? Dues { get; set; }
}

/// <summary>A transaction of a shared account.</summary>
[PrimaryKey(nameof(Person), nameof(Id))]
[Index(nameof(Date))]
[Index(nameof(Person), nameof(AccountId), nameof(Date))]
public sealed class SharedTransaction
{
    public string Person { get; set; } = "";

    public string Id { get; set; } = "";

    public string AccountId { get; set; } = "";

    public DateOnly Date { get; set; }

    public string Merchant { get; set; } = "";

    public string MerchantId { get; set; } = "";

    public double Amount { get; set; }

    public string Category { get; set; } = "";

    public bool Pending { get; set; }

    /// <summary>The month's stamp it came with (<see cref="SharedMoney.Stamp"/>): a month is whole when all of it has the same.</summary>
    public string Round { get; set; } = "";
}

/// <summary>A line of the budget someone shared.</summary>
[Index(nameof(Person))]
public sealed class SharedBudgetLine
{
    public long Id { get; set; }

    public string Person { get; set; } = "";

    public DateTimeOffset Synced { get; set; }

    public DateOnly Month { get; set; }

    public string Category { get; set; } = "";

    public string Group { get; set; } = "";

    public BudgetLineType? Type { get; set; }

    public double Budget { get; set; }

    public double Actual { get; set; }

    public BudgetVariability? Variability { get; set; }

    public MonarchBudgetLine ToLine() => new(Month, Category, Group, Type, Budget, Actual, Variability);
}

/// <summary>A card's terms as they're handed over: what the plan needs, not the owner's note.</summary>
public sealed record HandedTerms(string Name, double? Apr, double? PromoApr, DateOnly? PromoEnds, PromoKind PromoKind, double? PromoBalance, bool? PaidInFull, int? DueDay);

/// <summary>A card payment that's due: nothing of the email it was read in.</summary>
public sealed record HandedDue(double? Amount, DateOnly Due, bool Minimum);

/// <param name="Months">Each month it has transactions in ("2026-12"), and their stamp.</param>
public sealed record HandedAccount(string Id, string Name, string Type, string Institution, double Balance, string Owner, double? Apr, HandedTerms? Terms,
    List<HandedDue>? Dues, Dictionary<string, string> Months);

/// <summary>What one workspace has of what its user shares.</summary>
/// <param name="Ready">Whether it has Monarch's numbers now; without them, what the house has stays as it was.</param>
/// <param name="Budget">Null: not asked for.</param>
public sealed record HandedMoney(bool Ready, DateTimeOffset? Synced, List<HandedAccount> Accounts, List<MonarchBudgetLine>? Budget);

public sealed record HandedTransaction(string Id, DateOnly Date, string Merchant, string MerchantId, double Amount, string Category, bool Pending);

/// <summary>Part of an account's month.</summary>
/// <param name="Last">The month's last part: what came with an older stamp goes.</param>
public sealed record HandedMonth(string Account, string Month, string Stamp, bool Last, List<HandedTransaction> Transactions);

/// <summary>Everything someone shares, as their Delta sends it to the house.</summary>
/// <param name="Keep">Accounts that can't be read now: they stay as they are. What's in neither list goes.</param>
public sealed record SharedMoneyRequest(string? By, List<SharedAccountRequest>? Accounts, List<string>? Keep, List<MonarchBudgetLine>? Budget,
    DateTimeOffset? BudgetSynced, bool KeepBudget = false);

public sealed record SharedAccountRequest(HandedAccount Account, DateTimeOffset Synced);

/// <summary>A month the house hasn't, or has another way.</summary>
public sealed record MonthNeeded(string Account, string Month);

/// <summary>What a workspace is asked for (<see cref="MoneySource"/>).</summary>
public sealed record MoneySourceRequest(List<string>? Accounts, bool Budget = false);

public sealed record MoneyMonthRequest(string Account, string Month, int Skip = 0);

/// <summary>
/// The accounts and the budget people at home shared with the house. The house's money (<see cref="MonarchData"/>) is these and
/// its own, each account once whoever shared it.
/// </summary>
public sealed class SharedMoney(DeltaOptions options)
{
    /// <summary>Not synced for this long, what's here is too old to warn anyone by.</summary>
    public static readonly TimeSpan OldAfter = TimeSpan.FromDays(3);

    /// <summary>The most transactions one part of a month carries.</summary>
    public const int Part = 500;

    private static readonly JsonSerializerOptions Web = JsonSerializerOptions.Web;

    /// <summary>An account as the house counts it: once, by a name no other here has.</summary>
    public sealed record Kept(SharedAccount Row, string Name)
    {
        public MonarchAccount Account => new(Row.Id, Name, Row.Type, Row.Institution, Row.Balance, Row.Owner == "self" ? Row.PersonName : Row.Owner, Row.Apr);
    }

    /// <summary>The shared accounts beside the house's own, the same one shared by two people (or connected here too) counted once.</summary>
    public List<Kept> Accounts(IReadOnlyList<MonarchAccount> own)
    {
        if (!options.Engine)
        {
            return [];
        }
        using var db = EngineDb.Open(options);
        var old = DateTimeOffset.Now - OldAfter;
        var rows = db.SharedAccounts.AsNoTracking().AsEnumerable().OrderBy(a => a.Synced < old).ThenBy(a => a.Person, StringComparer.Ordinal).ThenBy(a => a.Name, StringComparer.Ordinal)
            .ThenBy(a => a.Id, StringComparer.Ordinal).ToList();
        var known = own.ToList();
        var names = own.Select(a => a.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var kept = new List<Kept>();
        foreach (var row in rows)
        {
            var account = new Kept(row, row.Name).Account;
            if (known.Any(k => Same(k, account)))
            {
                continue;
            }
            // Two people's "Checking": the second says whose it is.
            var name = new[] { row.Name }.Concat(new[] { row.PersonName, row.Institution }.Where(n => n.Length > 0).Select(n => $"{row.Name} ({n})")).Concat(Enumerable.Range(2, 1000).Select(n => $"{row.Name} {n}")).First(names.Add);
            known.Add(account);
            kept.Add(new Kept(row, name));
        }
        return kept;
    }

    /// <summary>The same account seen from two connections: Monarch's own id, else the bank and the last four digits.</summary>
    public static bool Same(MonarchAccount a, MonarchAccount b) => a.Id == b.Id
        || CreditCard.LastFour(a.Name) is { Length: > 0 } digits && digits == CreditCard.LastFour(b.Name) && a.IsCash == b.IsCash
            && MailNotices.Key(a.Institution) is { Length: > 0 } bank && bank == MailNotices.Key(b.Institution);

    public List<MonarchTransaction> Transactions(IReadOnlyList<Kept> accounts, DateOnly from)
    {
        if (accounts.Count == 0)
        {
            return [];
        }
        var names = accounts.ToDictionary(a => (a.Row.Person, a.Row.Id), a => a.Name);
        using var db = EngineDb.Open(options);
        return [.. db.SharedTransactions.AsNoTracking().Where(t => t.Date >= from).AsEnumerable().Where(t => names.ContainsKey((t.Person, t.AccountId)))
            .Select(t => new MonarchTransaction(t.Id, t.Date, t.Merchant, t.MerchantId, t.Amount, t.Category, names[(t.Person, t.AccountId)], t.Pending))];
    }

    /// <summary>Every transaction here from a day on, from whichever connection, as its owner has it.</summary>
    public static List<MonarchTransaction> Every(EngineDb db, DateOnly from)
    {
        var names = db.SharedAccounts.AsNoTracking().Select(a => new { a.Person, a.Id, a.Name }).AsEnumerable().ToDictionary(a => (a.Person, a.Id), a => a.Name);
        return [.. db.MonarchTransactions.AsNoTracking().Where(t => t.Date >= from).AsEnumerable().Select(t => t.ToTransaction()),
            .. db.SharedTransactions.AsNoTracking().Where(t => t.Date >= from).AsEnumerable()
                .Select(t => new MonarchTransaction(t.Id, t.Date, t.Merchant, t.MerchantId, t.Amount, t.Category, names.GetValueOrDefault((t.Person, t.AccountId)) ?? "", t.Pending))];
    }

    /// <summary>Everyone who shared this account, by id, when two did: each has it in their own workspace too.</summary>
    public List<string> Holders(MonarchAccount account)
    {
        using var db = EngineDb.Open(options);
        return [.. db.SharedAccounts.AsNoTracking().AsEnumerable().Where(a => Same(new Kept(a, a.Name).Account, account)).Select(a => a.Person).Distinct()];
    }

    /// <summary>The shared budget, for this month: the one synced last, when two people share theirs.</summary>
    public List<MonarchBudgetLine> Budget()
    {
        if (!options.Engine)
        {
            return [];
        }
        var month = new DateOnly(Days.Today.Year, Days.Today.Month, 1);
        using var db = EngineDb.Open(options);
        return db.SharedBudget.AsNoTracking().Where(b => b.Month >= month).OrderBy(b => b.Category).AsEnumerable().GroupBy(b => b.Person)
            .OrderByDescending(p => p.Max(b => b.Synced)).ThenBy(p => p.Key, StringComparer.Ordinal).FirstOrDefault()?.Select(b => b.ToLine()).ToList() ?? [];
    }

    /// <summary>The shared cards' terms, as their owners have them.</summary>
    public List<CreditCard> Cards()
    {
        var cards = new List<CreditCard>();
        foreach (var a in Accounts([]).Where(a => a.Row.Terms is not null))
        {
            var t = JsonSerializer.Deserialize<HandedTerms>(a.Row.Terms!, Web)!;
            var card = new CreditCard { Name = t.Name, Source = a.Row.PersonName, Learned = a.Row.Synced };
            card.IsAccount(a.Account);
            (card.Apr, card.PromoApr, card.PromoEnds, card.PromoKind, card.PromoBalance, card.PaidInFull, card.DueDay) =
                (t.Apr, t.PromoApr, t.PromoEnds, t.PromoKind, t.PromoBalance, t.PaidInFull, t.DueDay);
            cards.Add(card);
        }
        return cards;
    }

    /// <summary>What the shared cards have due.</summary>
    public static List<CardDue> Dues(IEnumerable<Kept> accounts, DateOnly today) =>
        [.. accounts.Where(a => a.Row.Dues is not null).SelectMany(a => JsonSerializer.Deserialize<List<HandedDue>>(a.Row.Dues!, Web)!
            .Where(d => d.Due >= today).Select(d => new CardDue(a.Row.Institution, d.Amount, d.Due, a.Name, d.Minimum, a.Name)))];

    /// <summary>Why a card's terms can't be changed here: they follow its owner's.</summary>
    public string? Follows(string? accountId) => accountId is { Length: > 0 } && Accounts([]).FirstOrDefault(a => a.Row.Id == accountId) is { } a
        ? $"{a.Name} is shared from {(a.Row.PersonName.Length > 0 ? $"{a.Row.PersonName}'s" : "someone's")} own accounts, so its terms are changed there." : null;

    /// <summary>
    /// Whether all the money here is what <paramref name="person"/> shared: their own workspace has it too and checks the same,
    /// so they aren't told of it twice, and chat doesn't count it twice.
    /// </summary>
    public static bool AllFrom(EngineDb db, string person) => (db.SharedAccounts.Any() || db.SharedBudget.Any()) && !db.MonarchAccounts.Any()
        && !db.SharedAccounts.Any(a => a.Person != person) && !db.SharedBudget.Any(b => b.Person != person);

    /// <summary>Whether a finding is one the money checks made from the accounts, by its key.</summary>
    public static bool IsFinding(string key) => Checks.Any(c => key.StartsWith(c, StringComparison.Ordinal));

    private static readonly string[] Checks = ["double:m:", "price-up:", "bill-high:", "budget:", "cash-plan:", "short:", "promo:"];

    // ---- what each person's Delta sends ---------------------------------------------------------------------------------------

    /// <summary>
    /// Takes what <paramref name="person"/> shares now, in place of what they shared before: what isn't in it any more goes, with
    /// its transactions. Returns the months it still needs.
    /// </summary>
    public List<MonthNeeded> Take(string person, SharedMoneyRequest request)
    {
        var given = (request.Accounts ?? []).DistinctBy(a => a.Account.Id).ToList();
        var stay = given.Select(a => a.Account.Id).Concat(request.Keep ?? []).ToHashSet(StringComparer.Ordinal);
        var by = Quarantine.Clip(request.By?.Trim() is { Length: > 0 } name && name != You.Unnamed ? name : "", 80);
        using var db = EngineDb.Open(options);
        using var tx = db.Database.BeginTransaction();
        db.SharedTransactions.Where(t => t.Person == person && !stay.Contains(t.AccountId)).ExecuteDelete();
        var rows = db.SharedAccounts.Where(a => a.Person == person).ToDictionary(a => a.Id);
        db.SharedAccounts.RemoveRange(rows.Values.Where(a => !stay.Contains(a.Id)));
        foreach (var (a, synced) in given)
        {
            var row = rows.GetValueOrDefault(a.Id) ?? db.SharedAccounts.Add(new SharedAccount { Person = person, Id = a.Id }).Entity;
            (row.PersonName, row.Name, row.Type, row.Institution) = (by, Quarantine.Clip(a.Name, 200), Quarantine.Clip(a.Type, 100), Quarantine.Clip(a.Institution, 200));
            (row.Balance, row.Owner, row.Apr, row.Synced) = (a.Balance, a.Owner is "self" or "joint" ? a.Owner : "", a.Apr, synced);
            row.Terms = a.Terms is null ? null : JsonSerializer.Serialize(a.Terms, Web);
            row.Dues = a.Dues is { Count: > 0 } ? JsonSerializer.Serialize(a.Dues, Web) : null;
        }
        if (!request.KeepBudget)
        {
            db.SharedBudget.Where(b => b.Person == person).ExecuteDelete();
            var month = new DateOnly(Days.Today.Year, Days.Today.Month, 1);
            db.SharedBudget.AddRange((request.Budget ?? []).Select(b => new SharedBudgetLine
            {
                Person = person, Synced = request.BudgetSynced ?? DateTimeOffset.Now, Month = b.Month ?? month, Category = Quarantine.Clip(b.Category, 200),
                Group = Quarantine.Clip(b.Group, 200), Type = b.Type, Budget = b.Budget, Actual = b.Actual, Variability = b.Variability,
            }));
        }
        db.SaveChanges();

        var needed = new List<MonthNeeded>();
        foreach (var (a, _) in given)
        {
            var has = db.SharedTransactions.AsNoTracking().Where(t => t.Person == person && t.AccountId == a.Id).Select(t => new { t.Date, t.Round }).AsEnumerable()
                .GroupBy(t => MonthOf(t.Date)).ToDictionary(m => m.Key, m => m.Select(t => t.Round).Distinct().ToList() is [var one] && Count(one) == m.Count() ? one : "");
            foreach (var month in has.Keys.Where(m => !a.Months.ContainsKey(m)))
            {
                InMonth(db, person, a.Id, month).ExecuteDelete();
            }
            needed.AddRange(a.Months.Where(m => has.GetValueOrDefault(m.Key) != m.Value).Select(m => new MonthNeeded(a.Id, m.Key)));
        }
        tx.Commit();
        return needed;
    }

    /// <summary>Takes part of an account's month. False when the account isn't shared (any more), or that isn't a month.</summary>
    public bool TakeMonth(string person, HandedMonth part)
    {
        using var db = EngineDb.Open(options);
        using var tx = db.Database.BeginTransaction();
        if (!Days.TryMonth(part.Month, out _) || !db.SharedAccounts.Any(a => a.Person == person && a.Id == part.Account))
        {
            return false;
        }
        var list = part.Transactions.Where(t => MonthOf(t.Date) == part.Month).DistinctBy(t => t.Id).ToList();
        var ids = list.Select(t => t.Id).ToList();
        var known = db.SharedTransactions.Where(t => t.Person == person && ids.Contains(t.Id)).ToDictionary(t => t.Id);
        foreach (var t in list)
        {
            var row = known.GetValueOrDefault(t.Id) ?? db.SharedTransactions.Add(new SharedTransaction { Person = person, Id = t.Id }).Entity;
            (row.AccountId, row.Date, row.Merchant, row.MerchantId) = (part.Account, t.Date, Quarantine.Clip(t.Merchant, 200), Quarantine.Clip(t.MerchantId, 100));
            (row.Amount, row.Category, row.Pending, row.Round) = (t.Amount, Quarantine.Clip(t.Category, 200), t.Pending, part.Stamp);
        }
        db.SaveChanges();
        if (part.Last)
        {
            InMonth(db, person, part.Account, part.Month).Where(t => t.Round != part.Stamp).ExecuteDelete();
        }
        tx.Commit();
        return true;
    }

    /// <summary>Everything someone shared goes: they stopped, or they aren't a member any more.</summary>
    public void Forget(string person)
    {
        using var db = EngineDb.Open(options);
        using var tx = db.Database.BeginTransaction();
        db.SharedTransactions.Where(t => t.Person == person).ExecuteDelete();
        db.SharedAccounts.Where(a => a.Person == person).ExecuteDelete();
        db.SharedBudget.Where(b => b.Person == person).ExecuteDelete();
        tx.Commit();
    }

    /// <summary>The same for everyone who isn't among <paramref name="members"/> (or whoever runs it).</summary>
    public void Keep(IReadOnlyCollection<string> members)
    {
        using var db = EngineDb.Open(options);
        foreach (var gone in db.SharedAccounts.Select(a => a.Person).Union(db.SharedBudget.Select(b => b.Person)).AsEnumerable()
            .Where(p => p.Length > 0 && !members.Contains(p)).ToList())
        {
            Forget(gone);
        }
    }

    private static IQueryable<SharedTransaction> InMonth(EngineDb db, string person, string account, string month)
    {
        Days.TryMonth(month, out var from);
        var until = from.AddMonths(1);
        return db.SharedTransactions.Where(t => t.Person == person && t.AccountId == account && t.Date >= from && t.Date < until);
    }

    public static string MonthOf(DateOnly day) => day.ToString("yyyy-MM", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>What a month's transactions are known by: how many, and what they say.</summary>
    public static string Stamp(IReadOnlyCollection<HandedTransaction> month) =>
        $"{month.Count}-{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(month, Web))))[..24]}";

    private static int Count(string stamp) => int.TryParse(stamp.Split('-')[0], out var n) ? n : -1;
}

/// <summary>
/// The user's own accounts, as their Delta reads them to share: only the ones it asks for. A transaction names its account, not
/// its id, so one of two accounts with the same name can't be shared: the other's would go with it.
/// </summary>
public sealed class MoneySource(MonarchData monarch, CreditCards cards, MailNotices notices)
{
    public static void Map(RouteGroupBuilder api)
    {
        // The user's own side: which accounts there are, and what's in the ones they share.
        api.MapGet("/money-source", (MoneySource source) => Results.Ok(source.List()));
        api.MapPost("/money-source", (MoneySourceRequest request, MoneySource source) => Results.Ok(source.Read(request)));
        api.MapPost("/money-source/month", (MoneyMonthRequest request, MoneySource source) => Results.Ok(source.Month(request)));

        // The house's side: whoever sends it, it's theirs, and only they replace it or take it back.
        api.MapGet("/shared-money", (SharedMoney shared) => Results.Ok(shared.Accounts([]).Select(a => new { a.Row.Id, a.Name, a.Row.Institution, by = a.Row.Person, a.Row.Synced })));
        api.MapPut("/shared-money", (SharedMoneyRequest request, SharedMoney shared) =>
            request.Accounts?.Any(a => a?.Account is not { Id.Length: > 0, Months: not null }) == true ? Results.BadRequest(new { error = "Those aren't accounts." })
            : Results.Ok(new { needed = shared.Take(Viewer.Current ?? "", request) }));
        api.MapPut("/shared-money/month", (HandedMonth part, SharedMoney shared) => part.Transactions is not null && shared.TakeMonth(Viewer.Current ?? "", part)
            ? Results.Ok(new { ok = true }) : Results.BadRequest(new { error = "That account isn't shared here." }));
        api.MapDelete("/shared-money", (SharedMoney shared) =>
        {
            shared.Forget(Viewer.Current ?? "");
            return Results.Ok(new { ok = true });
        });
    }

    /// <summary>The accounts to choose from; <c>twin</c>: another has the same name.</summary>
    public object List()
    {
        var accounts = monarch.Own ? monarch.OwnAccounts() : [];
        return new
        {
            ready = monarch.Own, synced = monarch.Synced, budget = monarch.Own && monarch.OwnBudget().Count > 0,
            accounts = accounts.Select(a => new { a.Id, a.Name, a.Type, a.Institution, a.Balance, twin = Twin(accounts, a) }),
        };
    }

    private static bool Twin(IEnumerable<MonarchAccount> accounts, MonarchAccount a) => accounts.Any(o => o.Id != a.Id && o.Name.Equals(a.Name, StringComparison.OrdinalIgnoreCase));

    public HandedMoney Read(MoneySourceRequest request)
    {
        if (!monarch.Own)
        {
            return new HandedMoney(false, null, [], null);
        }
        var all = monarch.OwnAccounts();
        var today = Days.Today;
        var known = cards.All();
        var dues = CashPlanner.FromEmails(notices.Recent(75), all, today, known);
        var transactions = monarch.OwnTransactions(From(today)).ToLookup(t => t.Account, StringComparer.OrdinalIgnoreCase);
        var list = new List<HandedAccount>();
        foreach (var a in all.Where(a => request.Accounts?.Contains(a.Id) == true))
        {
            var card = a.Type.Contains("credit", StringComparison.OrdinalIgnoreCase);
            var terms = card ? CreditCard.For(known, a) : null;
            list.Add(new HandedAccount(a.Id, a.Name, a.Type, a.Institution, a.Balance, MoneyHistory.Whose(a.Owner) switch { "" => "self", "joint" => "joint", _ => "" }, a.Apr,
                terms is null ? null : new HandedTerms(CreditCard.ProductName(a.Name), terms.Apr, terms.PromoApr, terms.PromoEnds, terms.PromoKind, terms.PromoBalance, terms.PaidInFull, terms.DueDay),
                card ? [.. dues.Where(d => CashPlanner.CardOf(d, all)?.Id == a.Id).Select(d => new HandedDue(d.Amount, d.Due, d.Minimum))] : null,
                Twin(all, a) ? [] : transactions[a.Name].GroupBy(t => SharedMoney.MonthOf(t.Date)).ToDictionary(m => m.Key, m => SharedMoney.Stamp(Handed(m)))));
        }
        return new HandedMoney(true, monarch.Synced, list, request.Budget ? monarch.OwnBudget() : null);
    }

    /// <summary>Whole months, as far back as they're kept: a month that's only partly there would never be the same twice.</summary>
    private static DateOnly From(DateOnly today) => today.AddDays(-MonarchData.HistoryDays) is var from ? new DateOnly(from.Year, from.Month, 1).AddMonths(1) : default;

    private static List<HandedTransaction> Handed(IEnumerable<MonarchTransaction> list) => [.. list.OrderBy(t => t.Date).ThenBy(t => t.Id, StringComparer.Ordinal)
        .Select(t => new HandedTransaction(t.Id, t.Date, t.Merchant, t.MerchantId, t.Amount, t.Category, t.Pending))];

    /// <summary>Part of one account's month, from the one after <c>Skip</c> on.</summary>
    public HandedMonth Month(MoneyMonthRequest request)
    {
        var all = monarch.Own ? monarch.OwnAccounts() : [];
        var month = all.FirstOrDefault(a => a.Id == request.Account) is { } account && !Twin(all, account) && Days.TryMonth(request.Month, out var from)
            ? Handed(monarch.OwnTransactions(from).Where(t => SharedMoney.MonthOf(t.Date) == request.Month && t.Account.Equals(account.Name, StringComparison.OrdinalIgnoreCase))) : [];
        var part = month.Skip(Math.Max(0, request.Skip)).Take(SharedMoney.Part).ToList();
        return new HandedMonth(request.Account, request.Month, SharedMoney.Stamp(month), Math.Max(0, request.Skip) + part.Count >= month.Count, part);
    }
}
