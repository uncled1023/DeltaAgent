using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Delta.Agent.Data;
using Microsoft.EntityFrameworkCore;

namespace Delta.Agent;

/// <summary>An account in Monarch and its balance (a card or loan's is negative).</summary>
/// <param name="Apr">A card's or loan's interest rate (percent), when Monarch has it.</param>
public sealed record MonarchAccount(string Id, string Name, string Type, string Institution, double Balance, string Owner, double? Apr = null)
{
    /// <summary>Cash that bills are paid from: checking, savings, cash.</summary>
    public bool IsCash => Type.Contains("check", StringComparison.OrdinalIgnoreCase) || Type.Contains("saving", StringComparison.OrdinalIgnoreCase)
        || Type.Contains("cash", StringComparison.OrdinalIgnoreCase) || Type.Contains("depository", StringComparison.OrdinalIgnoreCase);
}

/// <summary>A transaction in Monarch (a charge is negative).</summary>
public sealed record MonarchTransaction(string Id, DateOnly Date, string Merchant, string MerchantId, double Amount, string Category, string Account,
    bool Pending);

/// <summary>One budget line for a month: what was planned and what's been spent.</summary>
/// <param name="Month">The month's first day, as Monarch says it; null when it doesn't (the month asked for).</param>
public sealed record MonarchBudgetLine(DateOnly? Month, string Category, string Group, BudgetLineType? Type, double Budget, double Actual,
    BudgetVariability? Variability);

/// <summary>Something Monarch sees coming regularly: a paycheck (positive) or a bill or subscription (negative).</summary>
/// <param name="Kind">income, expense, credit_card, or transfer.</param>
/// <param name="Frequency">As Monarch says it: weekly, biweekly, semimonthly, monthly, quarterly, yearly...</param>
/// <param name="Account">The account it's paid into or from, by name.</param>
public sealed record MonarchStream(string Id, string Kind, string Name, string Merchant, string Frequency, DateOnly? Next, DateOnly? LastPaid,
    string Account, string Category, double Amount, string Status)
{
    /// <summary>What it comes to a month, from how often it comes.</summary>
    public double Monthly => Math.Abs(Amount) / MonthsBetween(Frequency);

    /// <summary>
    /// How many months between payments for a frequency as Monarch says it ("monthly" 1, "four_month" 4, "yearly" 12, "weekly"
    /// 12/52). Unknown ones count as monthly.
    /// </summary>
    public static double MonthsBetween(string frequency) => frequency.ToLowerInvariant() switch
    {
        "weekly" => 12 / 52.0,
        "biweekly" => 12 / 26.0,
        "semimonthly" or "twice_a_month" => 0.5,
        "monthly" => 1,
        "bimonthly" or "two_month" => 2,
        "quarterly" or "three_month" => 3,
        "four_month" => 4,
        "semiyearly" or "biannually" or "six_month" => 6,
        "yearly" or "annually" => 12,
        _ => 1,
    };
}

/// <summary>
/// What Delta keeps from Monarch (<see cref="Monarch"/>): the accounts and their balances, and what's recurring (paychecks,
/// bills, subscriptions), synced once a day so Monarch's weekly usage limit isn't spent on chat (and hourly on payday until the
/// paycheck shows, <see cref="AwaitingPaycheck"/>). Used for spending (Monarch's
/// recurring charges instead of guesses from emails), the watchtower (an account that may run short before its bills), and
/// chat (with live reads for anything else). Read-only: nothing is ever changed in Monarch. An engine's: Delta's process keeps
/// none (Monarch is a workspace's connector).
/// </summary>
public sealed class MonarchData(DeltaOptions options, Monarch monarch, ILogger<MonarchData> log)
{
    /// <summary>How often Delta copies the accounts, transactions and budget (a few calls: the connector has a weekly usage limit).</summary>
    public static readonly TimeSpan SyncEvery = TimeSpan.FromHours(20);

    /// <summary>
    /// How often it looks again while a paycheck is due and Monarch hasn't shown it (the accounts and new transactions: two
    /// calls): otherwise the morning's deposit wasn't seen until the next day, and the cash plan warned of a shortfall it covers.
    /// </summary>
    public static readonly TimeSpan PaydayEvery = TimeSpan.FromHours(1);

    private readonly SharedMoney _shared = new(options);

    private EngineDb Db() => EngineDb.Open(options);

    /// <summary>What a read finds: the engine's, or <paramref name="none"/> in Delta's process.</summary>
    private T Read<T>(Func<EngineDb, T> read, T none)
    {
        if (!options.Engine)  // read now: Delta's process is told it isn't one as it starts
        {
            return none;
        }
        using var db = Db();
        return read(db);
    }

    private MonarchState? State() => Read(db => db.MonarchStates.AsNoTracking().FirstOrDefault(), null);

    /// <summary>Changes the one row of where syncing is up to.</summary>
    private void SetState(Action<MonarchState> change)
    {
        using var db = Db();
        var state = db.MonarchStates.Find(1) ?? db.MonarchStates.Add(new MonarchState()).Entity;
        change(state);
        db.SaveChanges();
    }

    /// <summary>When Monarch was last synced here; null if never.</summary>
    public DateTimeOffset? Synced => State()?.Synced;

    /// <summary>Whether Monarch is connected here itself, and has synced at least once.</summary>
    public bool Own => monarch.Connected && Synced is not null;

    /// <summary>
    /// Whether there are numbers to go by: Monarch's own, or accounts people at home shared with the house
    /// (<see cref="SharedMoney"/>). Everything below counts both.
    /// </summary>
    public bool Ready => Own || Shared().Count > 0;

    /// <summary>How old the numbers are: the oldest of what they're made of.</summary>
    public DateTimeOffset? LastSync => Shared().Select(a => (DateTimeOffset?)a.Row.Synced).Append(Own ? Synced : null).Min();

    /// <summary>Whether they're recent enough to warn by. Its own always are: a sync that fails says so itself.</summary>
    public bool Current => Own || LastSync > DateTimeOffset.Now - SharedMoney.OldAfter;

    /// <summary>The accounts shared with the house, each once, beside its own.</summary>
    public List<SharedMoney.Kept> Shared() => _shared.Accounts(Own ? OwnAccounts() : []);

    /// <summary>
    /// Syncs if connected and it's been <see cref="SyncEvery"/> (or <paramref name="force"/>); on payday, until the paycheck
    /// shows, every <see cref="PaydayEvery"/> (without the budget). Returns whether it did.
    /// </summary>
    public async Task<bool> SyncIfDueAsync(CancellationToken ct, bool force = false)
    {
        var age = Synced is { } last ? DateTimeOffset.Now - last : TimeSpan.MaxValue;
        var payday = !force && age >= PaydayEvery && age < SyncEvery && AwaitingPaycheck(DateTime.Now);
        if (!monarch.Connected || (!force && age < SyncEvery && !payday))
        {
            return false;
        }
        var accounts = ParseAccounts(await monarch.CallAsync("GetAccounts", new JsonObject { ["intent"] = "cash_flow_planning" }, ct));
        // A transaction names its account, not its id. One that another account, not chosen, has the same name as can't be told
        // from it: none of either's are kept.
        var others = options.MonarchAccounts is { } chosen ? accounts.Where(a => !chosen.Contains(a.Id)).Select(a => a.Name).ToHashSet(StringComparer.OrdinalIgnoreCase) : [];
        if (options.MonarchAccounts is { } picked)
        {
            accounts = [.. accounts.Where(a => picked.Contains(a.Id))];
        }
        // For the same reason, an account that's called something else now, or by a name another one had: the history is read again.
        var renamed = Renamed(OwnAccounts(), accounts) || others.Count > 0 && OwnTransactions(DateOnly.MinValue).Any(t => others.Contains(t.Account));
        // A different choice of accounts: their history is fetched again, and what's no longer chosen goes.
        var choice = options.MonarchAccounts is { } ids ? string.Join(",", ids.Order(StringComparer.Ordinal)) : "all";
        if (renamed || (State()?.Accounts ?? "all") != choice)  // never set: everything was read
        {
            using (var db = Db())
            {
                db.MonarchTransactions.ExecuteDelete();
                db.MonarchBudget.ExecuteDelete();
            }
            SetState(s => (s.HistoryFrom, s.Accounts) = (null, choice));
        }
        _accountNames = options.MonarchAccounts is null ? null : [.. accounts.Select(a => a.Name).Where(n => !others.Contains(n))];
        // Not Monarch's recurring list (it misses transfers, autopay minimums and bills it hasn't matched): what recurs is
        // worked out from the transactions (RecurringFinder).
        Save(accounts);
        var today = DateOnly.FromDateTime(DateTime.Today);
        var transactions = await SyncTransactionsAsync(today, ct);
        if (payday)
        {
            log.LogInformation("Monarch (payday, looking for the paycheck): {Accounts} accounts, {Transactions} transactions", accounts.Count, transactions);
            return true;
        }
        if (options.MonarchAccounts is not null)
        {
            log.LogInformation("Monarch: {Accounts} chosen accounts, {Transactions} transactions (the household's budget isn't read)", accounts.Count, transactions);
            return true;
        }
        var month = new DateOnly(today.Year, today.Month, 1);
        var budget = ParseBudget(await monarch.CallAsync("GetBudget", new JsonObject
        {
            ["intent"] = "budgeting", ["start_date"] = month.Iso(), ["end_date"] = month.AddMonths(1).AddDays(-1).Iso(), ["include_actuals"] = true,
        }, ct));
        SaveBudget(month, budget);
        log.LogInformation("Monarch: {Accounts} accounts, {Transactions} transactions, {Budget} budget lines", accounts.Count, transactions, budget.Count);
        return true;
    }

    /// <summary>Whether a name says another account than it did: one has a new name, or a new one has the name of one that's gone.</summary>
    public static bool Renamed(IReadOnlyList<MonarchAccount> before, IReadOnlyList<MonarchAccount> now)
    {
        static bool Called(MonarchAccount a, MonarchAccount b) => a.Name.Equals(b.Name, StringComparison.OrdinalIgnoreCase);
        return now.Any(a => before.FirstOrDefault(b => b.Id == a.Id) is { } same ? !Called(a, same)
            : before.Any(b => Called(a, b) && !now.Any(n => n.Id == b.Id && Called(n, b))));
    }

    /// <summary>How far back transactions are kept: a year and a bit, so what comes yearly or every few months is seen recurring.</summary>
    public const int HistoryDays = 400;

    /// <summary>
    /// Transactions since the last sync (a few days back, for ones that posted late); and, once, the history back to
    /// <see cref="HistoryDays"/> (the first sync, or one from before history went that far).
    /// </summary>
    private async Task<int> SyncTransactionsAsync(DateOnly today, CancellationToken ct)
    {
        var count = 0;
        var oldest = today.AddDays(-HistoryDays);
        if (State()?.HistoryFrom is not { } hadFrom || hadFrom > oldest)
        {
            count += await FetchAsync(oldest, today, ct);
            SetState(s => s.HistoryFrom = oldest);
        }
        else
        {
            var from = State()?.TransactionsThrough is { } last ? last.AddDays(-5) : oldest;
            count += await FetchAsync(from, today, ct);
        }
        SetState(s => s.TransactionsThrough = today);
        return count;
    }

    private async Task<int> FetchAsync(DateOnly from, DateOnly until, CancellationToken ct)
    {
        var count = 0;
        for (var offset = 0; offset < 10000;)
        {
            var root = JsonNode.Parse(await monarch.CallAsync("GetTransactions", new JsonObject
            {
                ["intent"] = "spending_analysis", ["start_date"] = from.Iso(), ["end_date"] = until.Iso(), ["limit"] = 200, ["offset"] = offset,
            }, ct));
            var page = ParseTransactions(root);
            var kept = _accountNames is { } names ? [.. page.Where(t => names.Contains(t.Account))] : page;
            SaveTransactions(kept);
            count += kept.Count;
            if (root?["truncated"]?.GetValue<bool>() != true || root["next_offset"] is not { } next || page.Count == 0)
            {
                break;
            }
            offset = next.GetValue<int>();
        }
        return count;
    }

    /// <summary>The chosen accounts' names, while a sync runs (transactions name their account); null: all.</summary>
    private HashSet<string>? _accountNames;

    /// <summary>GetTransactions' answer: {"transactions": [{id, date, pending, merchant, merchant_id, amount, category, account}], ...}.</summary>
    public static List<MonarchTransaction> ParseTransactions(JsonNode? root) =>
        [.. (root?["transactions"] as JsonArray ?? []).OfType<JsonObject>()
            .Select(t => (t, date: Date(t["date"])))
            .Where(x => x.date is not null && Text(x.t["id"]).Length > 0)
            .Select(x => new MonarchTransaction(Text(x.t["id"]), x.date!.Value, Text(x.t["merchant"]), Text(x.t["merchant_id"]), Number(x.t["amount"]) ?? 0,
                Text(x.t["category"]), Text(x.t["account"]), Text(x.t["pending"]).Equals("true", StringComparison.OrdinalIgnoreCase)))];

    /// <summary>GetBudget's answer: {"data": [{category, category_group, category_type, month, budget_amount, actual_amount, variability}], ...}.</summary>
    public static List<MonarchBudgetLine> ParseBudget(string json) =>
        [.. (JsonNode.Parse(json)?["data"] as JsonArray ?? []).OfType<JsonObject>()
            .Select(b => new MonarchBudgetLine(Date(b["month"]), Text(b["category"]), Text(b["category_group"]),
                EnumText.Parse<BudgetLineType>(Text(b["category_type"])), Number(b["budget_amount"]) ?? 0, Number(b["actual_amount"]) ?? 0,
                EnumText.Parse<BudgetVariability>(Text(b["variability"]))))];

    /// <summary>Transactions from <paramref name="from"/> on, oldest first, without those hidden from whoever is asking (<see cref="Viewer"/>).</summary>
    public List<MonarchTransaction> Transactions(DateOnly from) =>
        Hidden() is { Count: > 0 } hidden ? [.. AllTransactions(from).Where(t => !hidden.Any(h => h.Is(t)))] : AllTransactions(from);

    /// <summary>The transactions hidden from whoever is asking; none when the workspace itself is at work.</summary>
    private List<HiddenThing> Hidden() => Viewer.Current is not { } who ? []
        : Read(db => Hiding.Now(db).Where(h => h.Kind == Picture.RecordKinds.Transaction && h.HidesFrom(who)).ToList(), []);

    private List<MonarchTransaction> HiddenOnes(DateOnly from) => Hidden() is { Count: > 0 } hidden ? [.. AllTransactions(from).Where(t => hidden.Any(h => h.Is(t)))] : [];

    /// <summary>Whether something is missing from the numbers for whoever is asking: said with them, but never how much.</summary>
    public bool SomeHidden => HiddenOnes(Days.Today.AddDays(-HistoryDays)).Count > 0;

    /// <summary>Who has this account in their own workspace, by id: nothing in it can be hidden from them.</summary>
    public List<string> Holders(string account) => Accounts().FirstOrDefault(a => a.Name.Equals(account, StringComparison.OrdinalIgnoreCase)) is { } a ? _shared.Holders(a) : [];

    private List<MonarchTransaction> AllTransactions(DateOnly from) => Shared() is { Count: > 0 } shared
        ? [.. (Own ? OwnTransactions(from) : []).Concat(_shared.Transactions(shared, from)).OrderBy(t => t.Date)] : OwnTransactions(from);

    /// <summary>The same of the accounts connected here, without what's shared with the house.</summary>
    public List<MonarchTransaction> OwnTransactions(DateOnly from) =>
        Read(db => db.MonarchTransactions.AsNoTracking().Where(t => t.Date >= from).OrderBy(t => t.Date).AsEnumerable().Select(t => t.ToTransaction()).ToList(), []);

    /// <summary>This month's budget lines (from the last sync): its own, else the one someone shared. What's hidden from whoever is asking isn't counted.</summary>
    public List<MonarchBudgetLine> Budget() => Without(AllBudget(), HiddenOnes(new DateOnly(Days.Today.Year, Days.Today.Month, 1)));

    /// <summary>
    /// The budget as it would be without some transactions: less in their category, its group, and the flexible total. A total
    /// that can't be told to be without one is left out: it would say how much.
    /// </summary>
    public static List<MonarchBudgetLine> Without(List<MonarchBudgetLine> lines, IReadOnlyList<MonarchTransaction> hidden)
    {
        foreach (var t in hidden.Where(t => !MoneyHistory.Moving(t)))
        {
            var line = lines.FirstOrDefault(b => b.Category.Length > 0 && b.Category.Equals(t.Category, StringComparison.OrdinalIgnoreCase));
            lines = line is null ? [.. lines.Where(b => b.Category.Length > 0)] : [.. lines.Select(b =>
                b == line || b.Category.Length == 0 && (b.Group.Length > 0 ? b.Group == line.Group : line.Variability == BudgetVariability.Flexible)
                    ? b with { Actual = Math.Max(0, Math.Round(b.Actual + (line.Type == BudgetLineType.Income ? -t.Amount : t.Amount), 2)) } : b)];
        }
        return lines;
    }

    private List<MonarchBudgetLine> AllBudget() => OwnBudget() is { Count: > 0 } own && Own ? own : _shared.Budget() is { Count: > 0 } shared ? shared : OwnBudget();

    public List<MonarchBudgetLine> OwnBudget() =>
        Read(db => db.MonarchBudget.AsNoTracking().OrderBy(b => b.Category).AsEnumerable().Select(b => b.ToLine()).ToList(), []);

    /// <summary>Whether transactions have been synced (so the checks below can replace the ones from emails).</summary>
    public bool HasTransactions => Own && State()?.TransactionsThrough is not null || Shared().Count > 0;

    /// <summary>The accounts from the last sync, by balance.</summary>
    public List<MonarchAccount> Accounts() => Shared() is { Count: > 0 } shared
        ? [.. (Own ? OwnAccounts() : []).Concat(shared.Select(a => a.Account)).OrderByDescending(a => a.Balance)] : OwnAccounts();

    public List<MonarchAccount> OwnAccounts() =>
        Read(db => db.MonarchAccounts.AsNoTracking().OrderByDescending(a => a.Balance).AsEnumerable().Select(a => a.ToAccount()).ToList(), []);

    /// <summary>
    /// What recurs (paychecks, bills, transfers, card minimums), worked out from the synced transactions by
    /// <see cref="RecurringFinder"/> (not Monarch's own recurring list), soonest first.
    /// </summary>
    /// <summary>
    /// A paycheck (weekly, every 2 weeks, twice a month, or one Monarch files as a paycheck) was due today or yesterday and
    /// isn't in the transactions yet. Only in the day (5 AM to 11 PM): deposits land in the morning.
    /// </summary>
    public bool AwaitingPaycheck(DateTime now)
    {
        if (now.Hour is < 5 or >= 23)
        {
            return false;
        }
        var today = DateOnly.FromDateTime(now);
        var posted = Transactions(today.AddDays(-10));
        return Recurring().Any(s => s.Amount > 0 && s.Next is { } next
            && (s.Frequency.ToLowerInvariant() is "weekly" or "biweekly" or "semimonthly" or "twice_a_month"
                || s.Category.Contains("paycheck", StringComparison.OrdinalIgnoreCase))
            && CashPlanner.Occurrences(next, s.Frequency, today.AddDays(-7), today.AddDays(3)).Select(d => CashPlanner.PayDay(s, d))
                .Any(d => d >= today.AddDays(-1) && d <= today && !Arrived(s, d)));

        // Any deposit from the payer counts (a bigger check than usual, with a bonus, is still the paycheck).
        bool Arrived(MonarchStream s, DateOnly due) => posted.Any(t => t.Amount > 0 && t.Date >= due.AddDays(-5)
            && t.Account.Equals(s.Account, StringComparison.OrdinalIgnoreCase)
            && MailNotices.Key(t.Merchant) == MailNotices.Key(s.Merchant.Length > 0 ? s.Merchant : s.Name));
    }

    public List<MonarchStream> Recurring()
    {
        var today = DateOnly.FromDateTime(DateTime.Today);
        return RecurringFinder.Find(Transactions(today.AddDays(-HistoryDays)), today, [.. Accounts().Select(a => a.Institution).Where(i => i.Length > 0).Distinct()]);
    }

    // ---- reading Monarch's answers -------------------------------------------------------------------------------------

    /// <summary>GetAccounts' answer: {"accounts": [{id, name, type, balance, owner, institution}, ...], ...}.</summary>
    public static List<MonarchAccount> ParseAccounts(string json)
    {
        var root = JsonNode.Parse(json);
        return [.. (root?["accounts"] as JsonArray ?? []).OfType<JsonObject>()
            .Select(a => new MonarchAccount(Text(a["id"]), Text(a["name"]), Text(a["type"]), Text(a["institution"]), Number(a["balance"]) ?? 0, Text(a["owner"]),
                Number(a["apr"]) ?? Number(a["interest_rate"])))
            .Where(a => a.Id.Length > 0)];
    }

    /// <summary>
    /// GetRecurring's answer: {"recurring_income_streams": {"recurring_transaction_streams": [...]}, "recurring_expense_streams": ...,
    /// "recurring_credit_card_streams": ..., "recurring_transfer_streams": ...}, each stream {stream_id, name, merchant, frequency,
    /// next_forecasted_date, last_paid_date, account, category, amount, status}.
    /// </summary>
    public static List<MonarchStream> ParseRecurring(string json)
    {
        var root = JsonNode.Parse(json) as JsonObject;
        var list = new List<MonarchStream>();
        foreach (var (key, group) in root ?? [])
        {
            if (!key.StartsWith("recurring_", StringComparison.Ordinal) || group?["recurring_transaction_streams"] is not JsonArray streams)
            {
                continue;
            }
            var kind = key["recurring_".Length..].Replace("_streams", "", StringComparison.Ordinal);
            foreach (var s in streams.OfType<JsonObject>())
            {
                list.Add(new MonarchStream(Text(s["stream_id"]), kind, Text(s["name"]), Text(s["merchant"]), Text(s["frequency"]),
                    Date(s["next_forecasted_date"]), Date(s["last_paid_date"]), Text(s["account"]), Text(s["category"]), Number(s["amount"]) ?? 0,
                    Text(s["status"])));
            }
        }
        return list;
    }

    private static string Text(JsonNode? n) => n is JsonValue v ? v.ToString() : "";

    private static double? Number(JsonNode? n) =>
        n is JsonValue v && double.TryParse(v.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null;

    private static DateOnly? Date(JsonNode? n) =>
        DateOnly.TryParse(Text(n).Length >= 10 ? Text(n)[..10] : "", CultureInfo.InvariantCulture, out var d) ? d : null;

    // ---- what it means ---------------------------------------------------------------------------------------------------


    /// <summary>Categories that aren't purchases (money moving between the user's own accounts, paying a card).</summary>
    private static bool NotACharge(string category) =>
        category.Contains("transfer", StringComparison.OrdinalIgnoreCase) || category.Contains("credit card payment", StringComparison.OrdinalIgnoreCase)
        || category.Contains("balance adjustment", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Possibly charged twice: the same merchant, amount (at least $5) and account within 2 days, in the last 30 days. A pending
    /// charge and its posted copy aren't two charges.
    /// </summary>
    public static List<Insight> DoubleCharges(IReadOnlyList<MonarchTransaction> transactions, DateTimeOffset now)
    {
        var found = new List<Insight>();
        var today = DateOnly.FromDateTime(now.Date);
        var charges = transactions.Where(t => t.Amount <= -5 && !t.Pending && !NotACharge(t.Category) && t.Date >= today.AddDays(-30))
            .OrderBy(t => t.Date).ToList();
        var paired = new HashSet<string>();
        for (var i = 0; i < charges.Count; i++)
        {
            var a = charges[i];
            if (paired.Contains(a.Id))
            {
                continue;
            }
            var b = charges.Skip(i + 1).FirstOrDefault(o => !paired.Contains(o.Id) && o.Amount == a.Amount && o.Account == a.Account
                && (a.MerchantId.Length > 0 ? o.MerchantId == a.MerchantId : o.Merchant == a.Merchant) && o.Date.DayNumber - a.Date.DayNumber <= 2);
            if (b is null)
            {
                continue;
            }
            paired.Add(a.Id);
            paired.Add(b.Id);
            found.Add(new Insight($"double:m:{a.Id}|{b.Id}", InsightKind.Money, InsightSeverity.Soon, $"{a.Merchant}: charged {Dollars(-a.Amount)} twice?",
                $"Two charges of {Dollars(-a.Amount)} on {a.Account}, {a.Date:MMM d} and {b.Date:MMM d}. Worth checking it isn't a double charge.",
                b.Date.ToString("MMM d", CultureInfo.InvariantCulture)));
        }
        return found;
    }

    /// <summary>
    /// A card's latest balance transfer, from its transactions: the day the transfers posted (several sent the same week count
    /// as one, each to its own card) and how much moved, fees left out (they're charged at the regular rate). Null when there's
    /// none in the history.
    /// </summary>
    public static (DateOnly Day, double Amount)? LatestBalanceTransfer(IEnumerable<MonarchTransaction> transactions, string account)
    {
        var moved = transactions.Where(t => t.Account == account && t.Amount < 0 && !t.Merchant.Contains("fee", StringComparison.OrdinalIgnoreCase)
                && !t.Category.Contains("fee", StringComparison.OrdinalIgnoreCase)
                && (t.Category.Contains("balance transfer", StringComparison.OrdinalIgnoreCase) || t.Merchant.Contains("balance transfer", StringComparison.OrdinalIgnoreCase)))
            .OrderBy(t => t.Date).ToList();
        if (moved.Count == 0)
        {
            return null;
        }
        var first = moved.First(t => t.Date >= moved[^1].Date.AddDays(-7)).Date;
        return (first, Math.Round(-moved.Where(t => t.Date >= first).Sum(t => t.Amount), 2));
    }

    /// <summary>
    /// What costs more now, from the transactions of what recurs (<see cref="RecurringFinder"/>):
    /// <list type="bullet">
    /// <item>a set price that went up in the last 30 days (a subscription, insurance, a phone plan, a membership): its latest
    /// charge at least 3% (and $1) over the one before, which matched the one before that, with what it comes to a year. A bill
    /// in a category that usually varies counts too when its last two matched (insurance billed the same each month);</item>
    /// <item>a bill that varies with use (electric, gas, water) that came in well above its usual: at least 40% (and $25) over
    /// the median of its year.</item>
    /// </list>
    /// Transfers and card payments aren't prices.
    /// </summary>
    public static List<Insight> PriceIncreases(IReadOnlyList<MonarchStream> streams, IReadOnlyList<MonarchTransaction> transactions, DateTimeOffset now)
    {
        var found = new List<Insight>();
        var today = DateOnly.FromDateTime(now.Date);
        var priced = streams.Where(s => s.Amount < 0 && !s.Category.Contains("transfer", StringComparison.OrdinalIgnoreCase)
            && !s.Category.Contains("credit card", StringComparison.OrdinalIgnoreCase)).DistinctBy(s => (s.Account, MailNotices.Key(s.Merchant))).ToList();
        foreach (var s in priced)
        {
            var key = MailNotices.Key(s.Merchant.Length > 0 ? s.Merchant : s.Name);
            var charges = transactions.Where(t => t.Amount < 0 && !t.Pending && MailNotices.Key(t.Merchant) == key && t.Account == s.Account)
                .OrderBy(t => t.Date).ToList();
            if (charges.Count < 3 || charges[^1].Date < today.AddDays(-30))
            {
                continue;
            }
            var latest = -charges[^1].Amount;
            // A set price that went up: the charges before it matched (two in a row; three for a category that usually varies,
            // like insurance billed the same each month, so two months of the same electric bill aren't a "price").
            var varies = RecurringFinder.Varies(s.Category);
            var steady = charges.SkipLast(1).TakeLast(varies ? 3 : 2).Select(t => -t.Amount).ToList();
            var before = steady[^1];
            if (steady.Count == (varies ? 3 : 2) && steady.Max() - steady.Min() <= 0.01 && latest - before >= Math.Max(1, before * 0.03))
            {
                var perYear = (latest - before) * 12 / MonarchStream.MonthsBetween(s.Frequency);
                found.Add(new Insight($"price-up:{key}:{charges[^1].Date:yyyyMMdd}", InsightKind.Money, InsightSeverity.Soon,
                    $"{charges[^1].Merchant} went up: {Dollars(before)} → {Dollars(latest)}",
                    $"Charged {Dollars(latest)} on {charges[^1].Date:MMM d}, up from {Dollars(before)}. That's {Dollars(perYear)} more a year.",
                    charges[^1].Date.ToString("MMM d", CultureInfo.InvariantCulture)));
                continue;
            }
            // A bill that swings with use, well over its usual.
            if (!RecurringFinder.Varies(s.Category) || charges.Count < 4)
            {
                continue;
            }
            var past = charges.SkipLast(1).TakeLast(12).Select(t => -t.Amount).Order().ToList();
            var usual = past[past.Count / 2];
            if (latest >= usual * 1.4 && latest - usual >= 25)
            {
                found.Add(new Insight($"bill-high:{key}:{charges[^1].Date:yyyyMMdd}", InsightKind.Money, InsightSeverity.Fyi,
                    $"{charges[^1].Merchant} came in higher than usual: {Dollars(latest)}",
                    $"Charged {Dollars(latest)} on {charges[^1].Date:MMM d}; it's usually about {Dollars(usual)} ({Dollars(latest - usual)} more).",
                    charges[^1].Date.ToString("MMM d", CultureInfo.InvariantCulture)));
            }
        }
        return found;
    }

    /// <summary>
    /// This month's budget, said once each way rather than a note per category:
    /// <list type="bullet">
    /// <item>over: expense lines past their budget by at least $5 and 5% (cents over on the mortgage aren't news), most over
    /// first;</item>
    /// <item>on pace (a week or more in): flexible lines, half spent already, heading 15% or more over by the month's end.</item>
    /// </list>
    /// A line with no category is a group's budget ("Shopping, all of it") or the whole flexible budget. Each insight's key
    /// counts its lines, so one more category going over says it again.
    /// </summary>
    public static List<Insight> BudgetWarnings(IReadOnlyList<MonarchBudgetLine> lines, DateTimeOffset now)
    {
        var found = new List<Insight>();
        var today = DateOnly.FromDateTime(now.Date);
        var days = DateTime.DaysInMonth(today.Year, today.Month);
        var through = (double)today.Day / days;
        var month = today.ToString("yyyy-MM", CultureInfo.InvariantCulture);
        var expires = new DateTimeOffset(today.AddDays(days - today.Day + 1).ToDateTime(TimeOnly.MinValue), now.Offset);
        var spent = lines.Where(b => b.Type == BudgetLineType.Expense && b.Budget > 0 && b.Actual > 0).ToList();

        var over = spent.Where(b => b.Actual - b.Budget >= Math.Max(5, b.Budget * 0.05)).OrderByDescending(b => b.Actual - b.Budget).ToList();
        if (over.Count > 0)
        {
            found.Add(new Insight($"budget:{month}:over:{over.Count}", InsightKind.Budget, InsightSeverity.Soon,
                over.Count == 1 ? $"{Name(over[0])} is over budget" : $"{over.Count} budget categories are over",
                string.Join("; ", over.Take(6).Select(b => $"{Name(b)} {Dollars(b.Actual)} of {Dollars(b.Budget)} ({Dollars(b.Actual - b.Budget)} over)"))
                    + (over.Count > 6 ? $"; and {over.Count - 6} more." : "."),
                "this month", Expires: expires));
        }
        var pace = today.Day < 7 ? [] : spent.Except(over)
            .Where(b => b.Variability != BudgetVariability.Fixed && b.Actual < b.Budget && b.Actual >= b.Budget * 0.5 && b.Actual / through >= b.Budget * 1.15)
            .OrderByDescending(b => b.Actual / through - b.Budget).ToList();
        if (pace.Count > 0)
        {
            found.Add(new Insight($"budget:{month}:pace:{pace.Count}", InsightKind.Budget, InsightSeverity.Fyi,
                pace.Count == 1 ? $"{Name(pace[0])} is on pace to go over" : $"{pace.Count} budget categories are on pace to go over",
                $"With {days - today.Day} days left: " +
                string.Join("; ", pace.Take(6).Select(b => $"{Name(b)} {Dollars(b.Actual)} of {Dollars(b.Budget)}, about {Dollars(b.Actual / through)} at this rate")) + ".",
                "this month", Expires: expires));
        }
        return found;

        static string Name(MonarchBudgetLine b) =>
            b.Category.Length > 0 ? b.Category : b.Group.Length > 0 ? $"{b.Group} (all of it)" : "Flexible spending overall";
    }

    /// <summary>An exact amount: "$4,100.00", "-$215.04".</summary>
    public static string Dollars(double amount) =>
        (amount < 0 ? "-" : "") + Math.Abs(amount).ToString("$#,##0.00", CultureInfo.InvariantCulture);

    // ---- storage ---------------------------------------------------------------------------------------------------------

    /// <summary>The accounts as they are now (the ones no longer there go), and when.</summary>
    private void Save(List<MonarchAccount> accounts)
    {
        using var db = Db();
        using var tx = db.Database.BeginTransaction();
        db.MonarchAccounts.ExecuteDelete();
        db.MonarchAccounts.AddRange(accounts.DistinctBy(a => a.Id).Select(a => new StoredMonarchAccount
        {
            Id = a.Id, Name = a.Name, Type = a.Type, Institution = a.Institution, Balance = a.Balance, Owner = a.Owner, Apr = a.Apr,
        }));
        var state = db.MonarchStates.Find(1) ?? db.MonarchStates.Add(new MonarchState()).Entity;
        state.Synced = DateTimeOffset.Now;
        db.SaveChanges();
        tx.Commit();
    }

    private void SaveTransactions(List<MonarchTransaction> list)
    {
        using var db = Db();
        using var tx = db.Database.BeginTransaction();
        var page = list.DistinctBy(t => t.Id).ToList();
        var ids = page.Select(t => t.Id).ToList();
        var known = db.MonarchTransactions.Where(t => ids.Contains(t.Id)).ToDictionary(t => t.Id);
        foreach (var t in page)
        {
            var row = known.GetValueOrDefault(t.Id) ?? db.MonarchTransactions.Add(new StoredMonarchTransaction { Id = t.Id }).Entity;
            (row.Date, row.Merchant, row.MerchantId, row.Amount, row.Category, row.Account, row.Pending) =
                (t.Date, t.Merchant, t.MerchantId, t.Amount, t.Category, t.Account, t.Pending);
        }
        db.SaveChanges();
        // A pending charge that posted comes back with a new id: the pending copy goes once it's older than 10 days.
        var old = DateOnly.FromDateTime(DateTime.Today).AddDays(-10);
        db.MonarchTransactions.Where(t => t.Pending && t.Date < old).ExecuteDelete();
        tx.Commit();
    }

    private void SaveBudget(DateOnly month, List<MonarchBudgetLine> lines)
    {
        using var db = Db();
        using var tx = db.Database.BeginTransaction();
        db.MonarchBudget.ExecuteDelete();
        db.MonarchBudget.AddRange(lines.Select(b => new StoredMonarchBudgetLine
        {
            Month = b.Month ?? month, Category = b.Category, Group = b.Group, Type = b.Type, Budget = b.Budget, Actual = b.Actual, Variability = b.Variability,
        }));
        db.SaveChanges();
        tx.Commit();
    }
}
