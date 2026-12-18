using System.Globalization;

namespace Delta.Agent.Data.Conversion;

/// <summary>
/// The money area's old tables (an engine's): what the last Monarch sync left (accounts, transactions, this month's budget) and
/// where syncing was up to. The budget's words are Monarch's ("non_monthly"), read as values the way a sync reads them: one
/// Delta doesn't know, or none, is no value. Monarch's own recurring list is no longer kept (what recurs is worked out from the
/// transactions), so nothing in it is carried.
/// </summary>
internal static class OldMonarch
{
    public static StoredMonarchAccount Account(OldRow r) => new()
    {
        Id = r.Text("id"), Name = r.TextOrNull("name") ?? "", Type = r.TextOrNull("type") ?? "", Institution = r.TextOrNull("institution") ?? "",
        Balance = r.Double("balance"), Owner = r.TextOrNull("owner") ?? "", Apr = r.Has("apr") ? r.DoubleOrNull("apr") : null,
    };

    public static StoredMonarchTransaction Transaction(OldRow r) => new()
    {
        Id = r.Text("id"), Date = r.Date("date"), Merchant = r.TextOrNull("merchant") ?? "", MerchantId = r.TextOrNull("merchant_id") ?? "",
        Amount = r.Double("amount"), Category = r.TextOrNull("category") ?? "", Account = r.TextOrNull("account") ?? "", Pending = r.Bool("pending"),
    };

    public static StoredMonarchBudgetLine BudgetLine(OldRow r) => new()
    {
        Month = Month(r), Category = r.TextOrNull("category") ?? "", Group = r.TextOrNull("grp") ?? "",
        Type = EnumText.Parse<BudgetLineType>(r.TextOrNull("type")), Budget = r.Double("budget"), Actual = r.Double("actual"),
        Variability = EnumText.Parse<BudgetVariability>(r.TextOrNull("variability")),
    };

    /// <summary>The month's first day: written as the day ("2026-12-01"), or as Monarch said it ("2026-12").</summary>
    private static DateOnly Month(OldRow r)
    {
        var text = r.Text("month");
        return DateOnly.TryParseExact(text.Length >= 7 ? text[..7] + "-01" : text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
            ? day
            : throw new ConversionException("monarch_budget", "month", $"not a month: {text}");
    }

    /// <summary>
    /// <c>monarch_state</c>'s keys, as one row: when it synced, the accounts chosen, how far back the history was read ("": read
    /// it again) and the day the transactions were read through.
    /// </summary>
    public static IEnumerable<MonarchState> State(IReadOnlyList<OldRow> rows)
    {
        var values = rows.ToDictionary(r => r.Text("key"), r => r);
        foreach (var key in values.Keys.Where(k => k is not ("synced" or "accounts" or "history" or "transactions")))
        {
            throw new ConversionException("monarch_state", "key", $"not one Delta kept: {key}");
        }
        if (values.Count == 0)
        {
            yield break;
        }
        yield return new MonarchState
        {
            Synced = values.GetValueOrDefault("synced")?.InstantOrNull("value"),
            Accounts = values.GetValueOrDefault("accounts")?.TextOrNull("value"),
            HistoryFrom = values.GetValueOrDefault("history")?.DateOrNull("value"),
            TransactionsThrough = values.GetValueOrDefault("transactions")?.DateOrNull("value"),
        };
    }
}
