using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;

namespace Delta.Agent;

/// <summary>Which daily budget a Claude call counts toward.</summary>
[JsonConverter(typeof(CamelCaseEnum<UsageKind>))]
public enum UsageKind
{
    /// <summary>Answering the user.</summary>
    Chat,

    /// <summary>Reading email, texts and bookings; briefs.</summary>
    Background,

    /// <summary>Someone at a shared device.</summary>
    Guest,
}

/// <summary>One exchange, as it happened (every process's own): the raw material for long-term memory.</summary>
[Index(nameof(At))]
public sealed class Episode
{
    public long Id { get; set; }

    public DateTimeOffset At { get; set; }

    /// <summary>What it came through: the client that asked (app, web, watch, assist…).</summary>
    public string? Source { get; set; }

    /// <summary>The conversation it was part of: a topic's id, or a conversation's from before topics.</summary>
    public string? Conversation { get; set; }

    public required string Question { get; set; }

    public string? Answer { get; set; }

    /// <summary>The tools it used, in order.</summary>
    public List<string> Tools { get; set; } = [];

    public long? InputTokens { get; set; }

    public long? OutputTokens { get; set; }

    public long? CacheReadTokens { get; set; }

    public long? ElapsedMs { get; set; }
}

/// <summary>Tokens counted for a day, for a budget's kind or a job's model: what's added up as calls are made.</summary>
public abstract class UsageCount
{
    public DateOnly Day { get; set; }

    public long Requests { get; set; }

    public long InputTokens { get; set; }

    public long OutputTokens { get; set; }

    public long CacheReadTokens { get; set; }

    public long CacheWriteTokens { get; set; }

    /// <summary>What counts against a budget: cache reads at a tenth.</summary>
    public long Counted => InputTokens + OutputTokens + CacheWriteTokens + CacheReadTokens / 10;

    public void Add(long input, long output, long cacheRead, long cacheWrite)
    {
        Requests++;
        InputTokens += input;
        OutputTokens += output;
        CacheReadTokens += cacheRead;
        CacheWriteTokens += cacheWrite;
    }
}

/// <summary>A day's Claude calls, all kinds.</summary>
[PrimaryKey(nameof(Day))]
public sealed class UsageDay : UsageCount;

/// <summary>A day's Claude calls of one kind: what its budget is checked against.</summary>
[PrimaryKey(nameof(Day), nameof(Kind))]
public sealed class UsageByKind : UsageCount
{
    public UsageKind Kind { get; set; }
}

/// <summary>
/// An hour's calls for one job on one model at one effort, local ones too (they count toward no budget): for the breakdown
/// (<see cref="UsageReport"/>).
/// </summary>
[PrimaryKey(nameof(Day), nameof(Hour), nameof(Job), nameof(Engine), nameof(Model), nameof(Effort))]
public sealed class UsageByJob : UsageCount
{
    /// <summary>The <see cref="Hour"/> of what was counted before hours were kept: only its day is known.</summary>
    public const int NoHour = -1;

    /// <summary>The hour of the day it was in (0 to 23), or <see cref="NoHour"/>.</summary>
    public int Hour { get; set; } = NoHour;

    public ModelEngine Engine { get; set; }

    public CallEffort Effort { get; set; }

    /// <summary>What the calls were for (<see cref="Store.Jobs"/>).</summary>
    public required string Job { get; set; }

    public required string Model { get; set; }

    public long ElapsedMs { get; set; }

    /// <summary>Web searches Claude made, which are billed each.</summary>
    public long Searches { get; set; }

    /// <summary>
    /// What the calls cost, in billionths of a dollar, each priced as it was made (<see cref="ModelPrices"/>: a long prompt can
    /// cost more, which the totals can't show). Null when they weren't: counted before costs were, or a model with no known price.
    /// </summary>
    public long? CostNanos { get; set; }

    /// <summary>The cost, worked out from the totals when the calls weren't priced; null when there's no price for the model.</summary>
    public long? Cost => CostNanos ?? ModelPrices.Of(Engine, Model, InputTokens, OutputTokens, CacheReadTokens, CacheWriteTokens, Searches,
        together: true);
}
