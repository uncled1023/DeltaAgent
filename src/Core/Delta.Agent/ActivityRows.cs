using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;

namespace Delta.Agent;

/// <summary>Where something in the activity log comes from.</summary>
[JsonConverter(typeof(CamelCaseEnum<ActivityStream>))]
public enum ActivityStream
{
    /// <summary>Bills, payments, receipts, renewals (mail notices, by payee).</summary>
    Money,

    /// <summary>Shipping and delivery notices.</summary>
    Delivery,

    /// <summary>One-to-one texts with contacts, both ways.</summary>
    Text,

    /// <summary>Mail from people (not bulk).</summary>
    Email,

    /// <summary>Calls, from the phone.</summary>
    Call,

    /// <summary>Something the user had Delta do in chat (an alarm, a home command, even one a workspace ran).</summary>
    Action,

    /// <summary>Who left and came home (Home Assistant's presence).</summary>
    Home,

    /// <summary>Things going on (added) and coming off (bought) the shopping list.</summary>
    List,

    /// <summary>Lights, locks and doors in Home Assistant (on/off, locked/unlocked, opened/closed).</summary>
    Device,

    /// <summary>Calendar events, by title (when each happens).</summary>
    Calendar,

    /// <summary>The user and Delta: when briefs are opened.</summary>
    Delta,
}

/// <summary>One thing that happened, as kept in the activity log (<see cref="Activity"/>, every process's own).</summary>
[Index(nameof(Stream), nameof(Ref), IsUnique = true)]
[Index(nameof(Stream), nameof(Entity), nameof(Kind), nameof(Time))]
public sealed class StoredActivity
{
    public long Id { get; set; }

    public ActivityStream Stream { get; set; }

    /// <summary>Who or what it's about (a company, a person, "alarm", a list item, a home command).</summary>
    public required string Entity { get; set; }

    /// <summary>
    /// What happened, in its stream's words: a mail notice's kind (<see cref="NoticeKind"/> by name: paymentReceived, billDue,
    /// delivered), in or out, arrived or left, on, off, locked, unlocked, opened or closed, event or allDay, added or bought,
    /// opened, or the tool the user had Delta run.
    /// </summary>
    public required string Kind { get; set; }

    public DateTimeOffset Time { get; set; }

    /// <summary>An amount, if there is one.</summary>
    public double? Value { get; set; }

    /// <summary>The date it's due by (a bill), if there is one.</summary>
    public DateOnly? Due { get; set; }

    /// <summary>What it was read from (a message id, a text's id, an entity and time): the same one again replaces it.</summary>
    public required string Ref { get; set; }

    public string Label { get; set; } = "";

    public ActivityEvent ToEvent() => new(Stream, Entity, Kind, Time, Value, Due, Ref, Label);
}

/// <summary>What a pattern says about a series.</summary>
[JsonConverter(typeof(CamelCaseEnum<PatternType>))]
public enum PatternType
{
    /// <summary>When it happens.</summary>
    Cadence,

    /// <summary>How much.</summary>
    Amount,

    /// <summary>Paying relative to the due date.</summary>
    Lag,

    /// <summary>How fast the user answers someone.</summary>
    Reply,

    /// <summary>It comes after something else, across sources.</summary>
    Follows,
}

/// <summary>A pattern as kept (<see cref="Patterns"/>, every process's own), with whether it was found last time and what the user said.</summary>
public sealed class StoredPattern
{
    /// <summary>The series and what's said of it ("money|cpl|paymentReceived|cadence"): the same pattern found again keeps it.</summary>
    [Key]
    public required string Key { get; set; }

    public ActivityStream Stream { get; set; }

    public required string Entity { get; set; }

    public required string Kind { get; set; }

    public PatternType Type { get; set; }

    public required string Text { get; set; }

    public double Confidence { get; set; }

    public int Support { get; set; }

    public DateTimeOffset Last { get; set; }

    public DateTimeOffset? Next { get; set; }

    public required PatternParams Params { get; set; }

    /// <summary>When it was last found.</summary>
    public DateTimeOffset Updated { get; set; }

    /// <summary>Found the last time patterns were looked for: one that wasn't is kept (with what the user said) but not used.</summary>
    public bool Active { get; set; } = true;

    public bool Hidden { get; set; }

    /// <summary>The user's answer to "is this right?", if they gave one.</summary>
    public bool? Right { get; set; }

    public Pattern ToPattern() => new(Key, Stream, Entity, Kind, Type, Text, Right == true ? Math.Max(0.8, Confidence) : Confidence, Support, Last, Next,
        Params, Hidden || Right == false, Right);
}
