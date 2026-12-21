using System.Text.Json.Serialization;
using Delta.Agent.Data;
using Microsoft.EntityFrameworkCore;

namespace Delta.Agent;

/// <summary>Who made a change.</summary>
[JsonConverter(typeof(CamelCaseEnum<ChangeBy>))]
public enum ChangeBy
{
    /// <summary>Delta by itself: one of its jobs.</summary>
    Delta,

    /// <summary>The user, on a page or in the app.</summary>
    You,

    /// <summary>Delta, because the user asked it to in chat.</summary>
    Asked,

    /// <summary>Delta, for a guest at a shared device.</summary>
    Guest,
}

[JsonConverter(typeof(CamelCaseEnum<ChangeAction>))]
public enum ChangeAction
{
    Created,
    Changed,
    Deleted,

    /// <summary>Erased for good, with its history: only that something was, never what.</summary>
    Erased,
}

/// <summary>
/// One change to one item (<see cref="LocalDb.Changes"/>), written by the triggers (<see cref="ChangeTriggers"/>) in the same
/// transaction as the change. Never edited afterwards: putting something back is a new change. Kept until the user erases it.
/// </summary>
[Index(nameof(Kind), nameof(ItemId))]
[Index(nameof(ParentKind), nameof(ParentId))]
[Index(nameof(Group))]
[Index(nameof(At))]
[Index(nameof(Undoes))]
public sealed class StoredChange
{
    public long Id { get; set; }

    public DateTimeOffset At { get; set; }

    /// <summary>Shared by everything one request, chat turn or pass of a job changed, in every database it changed.</summary>
    public string Group { get; set; } = "";

    public ChangeBy By { get; set; }

    /// <summary>Where from: "web", "phone", "chat", or the job's name ("Curation").</summary>
    public string Via { get; set; } = "";

    /// <summary>The device's name, when it was made on one.</summary>
    public string Device { get; set; } = "";

    /// <summary>Why, in Delta's words, when a job said. A chat's words aren't copied here (<see cref="ChangeReason"/>).</summary>
    public string Why { get; set; } = "";

    /// <summary>What kind of item (<see cref="LoggedAttribute.Kind"/>).</summary>
    public string Kind { get; set; } = "";

    /// <summary>Its key as text (a JSON array when it has more than one).</summary>
    public string ItemId { get; set; } = "";

    public string? ParentKind { get; set; }

    public string? ParentId { get; set; }

    /// <summary>What it was called at the time.</summary>
    public string Name { get; set; } = "";

    public ChangeAction Action { get; set; }

    /// <summary>The columns that changed as they were (JSON, as stored): all of them for a deleted item, none for a new one.</summary>
    public string? Before { get; set; }

    public string? After { get; set; }

    /// <summary>The change this one put back.</summary>
    public long? Undoes { get; set; }

    /// <summary>The item's own label when it has one, so it's withheld with the item (<see cref="Compartments.Withholding"/>).</summary>
    public string? Label { get; set; }
}

/// <summary>
/// Which chat message a turn's changes came from (<see cref="DeltaDb.ChangeReasons"/>): Delta's reply, whose question is why.
/// The message itself stays in the conversation, so the words are gone from here when they're gone from there.
/// </summary>
[PrimaryKey(nameof(Group))]
public sealed class ChangeReason
{
    public string Group { get; set; } = "";

    public long MessageId { get; set; }
}
