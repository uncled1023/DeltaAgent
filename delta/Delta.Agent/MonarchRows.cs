using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;

namespace Delta.Agent;

/// <summary>What a budget line is for, as Monarch files it ("expense"). Null: a group's or the whole budget's line, or one it named otherwise.</summary>
[JsonConverter(typeof(CamelCaseEnum<BudgetLineType>))]
public enum BudgetLineType
{
    Expense,
    Income,
    Transfer,
}

/// <summary>How a budget line's spending moves, as Monarch says it ("non_monthly"). Null when it doesn't say.</summary>
[JsonConverter(typeof(CamelCaseEnum<BudgetVariability>))]
public enum BudgetVariability
{
    /// <summary>The same every month: rent, insurance.</summary>
    Fixed,

    Flexible,

    NonMonthly,
}

/// <summary>An account as the last sync left it (<see cref="MonarchAccount"/>).</summary>
public sealed class StoredMonarchAccount
{
    [Key]
    public required string Id { get; set; }

    public string Name { get; set; } = "";

    /// <summary>As Monarch names it ("Checking", "Credit Card", "Brokerage (Taxable)").</summary>
    public string Type { get; set; } = "";

    public string Institution { get; set; } = "";

    public double Balance { get; set; }

    public string Owner { get; set; } = "";

    public double? Apr { get; set; }

    public MonarchAccount ToAccount() => new(Id, Name, Type, Institution, Balance, Owner, Apr);
}

/// <summary>A transaction from Monarch (<see cref="MonarchTransaction"/>).</summary>
[Index(nameof(Date))]
public sealed class StoredMonarchTransaction
{
    [Key]
    public required string Id { get; set; }

    public DateOnly Date { get; set; }

    public string Merchant { get; set; } = "";

    public string MerchantId { get; set; } = "";

    public double Amount { get; set; }

    public string Category { get; set; } = "";

    /// <summary>The account's name.</summary>
    public string Account { get; set; } = "";

    public bool Pending { get; set; }

    public MonarchTransaction ToTransaction() => new(Id, Date, Merchant, MerchantId, Amount, Category, Account, Pending);
}

/// <summary>A line of this month's budget (<see cref="MonarchBudgetLine"/>).</summary>
public sealed class StoredMonarchBudgetLine
{
    public long Id { get; set; }

    /// <summary>The month's first day.</summary>
    public DateOnly Month { get; set; }

    public string Category { get; set; } = "";

    public string Group { get; set; } = "";

    public BudgetLineType? Type { get; set; }

    public double Budget { get; set; }

    public double Actual { get; set; }

    public BudgetVariability? Variability { get; set; }

    public MonarchBudgetLine ToLine() => new(Month, Category, Group, Type, Budget, Actual, Variability);
}

/// <summary>Where syncing with Monarch is up to. One row.</summary>
public sealed class MonarchState
{
    [Key]
    [DatabaseGenerated(DatabaseGeneratedOption.None)]
    public int Id { get; set; } = 1;

    /// <summary>When it last synced.</summary>
    public DateTimeOffset? Synced { get; set; }

    /// <summary>The accounts chosen when the transactions were read (their ids, sorted, joined by commas; "all" for every one).</summary>
    public string? Accounts { get; set; }

    /// <summary>How far back the history was read; null when it must be read again.</summary>
    public DateOnly? HistoryFrom { get; set; }

    /// <summary>The day transactions were last read through.</summary>
    public DateOnly? TransactionsThrough { get; set; }
}
