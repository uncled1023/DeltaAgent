using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;

namespace Delta.Workspaces.Spoke;

/// <summary>How a question's answer crossed to Delta (or what came in): the audit log's words for it.</summary>
[JsonConverter(typeof(Delta.Agent.CamelCaseEnum<AuditOutcome>))]
public enum AuditOutcome
{
    /// <summary>Something came in from Delta (its context, a note from a device): no answer.</summary>
    CameIn,

    /// <summary>The cleaned answer passed the gate.</summary>
    Passed,

    /// <summary>It passed once cleaned again.</summary>
    PassedOnSecondClean,

    /// <summary>The gate held it: nothing crossed.</summary>
    Held,

    /// <summary>The workspace shares only that it's busy: nothing crosses.</summary>
    BusyOnly,

    /// <summary>The answer had nothing for Delta.</summary>
    NothingForDelta,

    /// <summary>A call's result, in plain: the workspace is Open.</summary>
    PlainOpen,

    /// <summary>A call's result as structure, its passages sealed for the user's devices.</summary>
    StructureSealed,

    /// <summary>A call it couldn't do.</summary>
    Refused,
}

public static class AuditOutcomes
{
    /// <summary>How the audit log says it (the user reads these words in the day's log).</summary>
    public static string Text(this AuditOutcome outcome) => outcome switch
    {
        AuditOutcome.CameIn => "came in",
        AuditOutcome.Passed => "passed",
        AuditOutcome.PassedOnSecondClean => "passed on the second clean",
        AuditOutcome.Held => "held: nothing crossed",
        AuditOutcome.BusyOnly => "busy only: nothing crosses",
        AuditOutcome.NothingForDelta => "nothing for Delta",
        AuditOutcome.PlainOpen => "plain (Open)",
        AuditOutcome.StructureSealed => "structure; passages sealed",
        AuditOutcome.Refused => "refused",
        _ => throw new ArgumentOutOfRangeException(nameof(outcome)),
    };

    /// <summary>The outcome the log's words say; null when they say none.</summary>
    public static AuditOutcome? Parse(string text) =>
        Enum.GetValues<AuditOutcome>().Cast<AuditOutcome?>().FirstOrDefault(o => o!.Value.Text() == text);
}

/// <summary>One line of the audit log: what was asked, and exactly what crossed to Delta's model.</summary>
[Index(nameof(At))]
public sealed class AuditEntry
{
    [Key]
    public long Id { get; set; }

    public DateTimeOffset At { get; set; }

    /// <summary>The question's id (none: something that came in).</summary>
    public string? AskId { get; set; }

    /// <summary>What was asked (or, for something that came in, what it was).</summary>
    public string Question { get; set; } = "";

    /// <summary>Exactly what crossed to Delta's model (or what came in).</summary>
    public string ForDelta { get; set; } = "";

    public AuditOutcome Outcome { get; set; }

    /// <summary>Why the gate held it.</summary>
    public List<string> Reasons { get; set; } = [];

    /// <summary>The full answer's sealed card, for the user's devices.</summary>
    public string? Ref { get; set; }
}

/// <summary>What a day's sealed log last was, so it's sealed again only when it changed.</summary>
public sealed class SealedAuditDay
{
    [Key]
    public DateOnly Day { get; set; }

    public string Hash { get; set; } = "";
}

/// <summary>A note the user sent (by its ref), already taken here: one sent again isn't added twice.</summary>
public sealed class ReceivedNote
{
    [Key]
    public string Ref { get; set; } = "";

    public DateTimeOffset At { get; set; }

    /// <summary>The note it became (none: it was a setup request, or added nothing).</summary>
    public long? NoteId { get; set; }
}

/// <summary>An answer not delivered yet: sent again until Delta takes it (for a day), so a dropped connection loses nothing.</summary>
public sealed class OutboxAnswer
{
    [Key]
    public string AskId { get; set; } = "";

    public required SpokeAnswer Answer { get; set; }

    public DateTimeOffset Created { get; set; }

    public int Attempts { get; set; }

    public string? LastError { get; set; }
}
