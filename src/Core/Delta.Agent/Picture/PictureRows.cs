using System.ComponentModel.DataAnnotations;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Delta.Agent.Compartments;
using Microsoft.EntityFrameworkCore;

namespace Delta.Agent.Picture;

/// <summary>
/// A workspace's record as Delta last took it (docs/orchestrator.md): its structure and content are the projection's JSON as
/// the workspace sent it, whose shape is its kind's. The first feed to send an id keeps it.
/// </summary>
[Index(nameof(Kind), nameof(Owner))]
[Index(nameof(Feed))]
public sealed class StoredRecord
{
    /// <summary>Its global id ("personal:loop:12").</summary>
    [Key]
    public string Id { get; set; } = "";

    public string Owner { get; set; } = "";

    /// <summary>Its kind, as the protocol names it (<see cref="RecordKinds"/>).</summary>
    public string Kind { get; set; } = "";

    public string Hash { get; set; } = "";

    public JsonObject Structure { get; set; } = [];

    /// <summary>Its content, only where Delta's model may see it (null: none).</summary>
    public JsonObject? Content { get; set; }

    /// <summary>Whose its content is (none: no content).</summary>
    public Label ContentLabel { get; set; } = Label.None;

    /// <summary>Its sealed card's ref, for the user's devices to open.</summary>
    public string? Card { get; set; }

    /// <summary>The feed that sent it.</summary>
    public string Feed { get; set; } = "";

    /// <summary>The number of the batch that last sent it.</summary>
    public long Seq { get; set; }

    public DateTimeOffset Updated { get; set; }

    public PictureRecord? ToRecord() =>
        ItemId.TryParse(Id, out var id) ? new PictureRecord(id, Structure, Content, ContentLabel, Card) : null;
}

/// <summary>A feed: the last batch Delta took from it (its number, and what it was), and when Delta last heard from it.</summary>
public sealed class StoredFeed
{
    [Key]
    public string Feed { get; set; } = "";

    public long LastSeq { get; set; }

    public DateTimeOffset? Heard { get; set; }

    /// <summary>What the last batch taken was, so the same number with something else in it is told apart.</summary>
    public string? BatchHash { get; set; }
}

/// <summary>
/// A record of a feed's Delta couldn't take: why, never which (it's remembered by a keyed hash of its id), so it's asked for
/// again once Delta could take it.
/// </summary>
[PrimaryKey(nameof(Feed), nameof(Ref))]
public sealed class SkippedRecord
{
    public string Feed { get; set; } = "";

    /// <summary>A keyed hash of its id (<see cref="PictureKey"/>).</summary>
    public string Ref { get; set; } = "";

    /// <summary>Its kind, as the feed said.</summary>
    public string Kind { get; set; } = "";

    /// <summary>Whether this Delta knew the kind then (one it didn't is asked for again once it does).</summary>
    public bool KnownKind { get; set; }

    public string Why { get; set; } = "";

    /// <summary>Whether the workspace was Open then (switched since: asked for again).</summary>
    public bool Open { get; set; }

    public DateTimeOffset At { get; set; }
}

/// <summary>The picture's key for remembering skipped records by a hash of their ids (one row, made once).</summary>
public sealed class PictureKey
{
    /// <summary>Always <see cref="Only"/>.</summary>
    public int Id { get; set; } = Only;

    public const int Only = 1;

    public byte[] RefKey { get; set; } = [];
}

/// <summary>
/// A command for a workspace's item, waiting for its poll and kept until it says how it went (docs/orchestrator.md,
/// "Commands go to the owners").
/// </summary>
[Index(nameof(Workspace), nameof(Done))]
public sealed class QueuedCommand
{
    [Key]
    public string Id { get; set; } = "";

    public string Workspace { get; set; } = "";

    public string Target { get; set; } = "";

    /// <summary>The command as it's sent.</summary>
    public required ItemCommand Command { get; set; }

    public DateTimeOffset Created { get; set; }

    /// <summary>When the workspace said how it went (null: not yet).</summary>
    public DateTimeOffset? Done { get; set; }

    public bool? Ok { get; set; }

    public string? Error { get; set; }

    /// <summary>Not before then: it couldn't be done for a passing reason.</summary>
    public DateTimeOffset? RetryAt { get; set; }

    public int Tries { get; set; }

    /// <summary>The batch of the workspace's records that carries the change.</summary>
    public long? DoneSeq { get; set; }
}

/// <summary>A command this process applied to its own items, and how it went: the first answer stands (every process's own).</summary>
public sealed class AppliedCommand
{
    [Key]
    public string Id { get; set; } = "";

    public string Target { get; set; } = "";

    public string Verb { get; set; } = "";

    public bool Ok { get; set; }

    public string? Error { get; set; }

    public DateTimeOffset At { get; set; }
}

/// <summary>How a workspace's notification was handled.</summary>
[JsonConverter(typeof(CamelCaseEnum<AttentionHow>))]
public enum AttentionHow
{
    /// <summary>It couldn't wait: interrupted the user.</summary>
    Interrupted,

    /// <summary>Through Delta's caps.</summary>
    Nudged,

    /// <summary>Into the notifications, quietly (<see cref="AttentionDone.PostedAs"/>).</summary>
    Posted,

    /// <summary>It came too late to be worth it.</summary>
    TooOld,

    /// <summary>Someone dealt with what it's about: not shown, or taken off the phone again.</summary>
    Settled,
}

/// <summary>A workspace's notification Delta has handled: never again.</summary>
public sealed class AttentionDone
{
    /// <summary>The insight's global id.</summary>
    [Key]
    public string Id { get; set; } = "";

    public DateTimeOffset At { get; set; }

    public AttentionHow How { get; set; }

    /// <summary>What it was posted as (<see cref="AttentionHow.Posted"/> only).</summary>
    public NotificationKind? PostedAs { get; set; }
}

/// <summary>A correction in one workspace that Delta has acted on across the others (re-checks sent).</summary>
public sealed class CrossRecheck
{
    [Key]
    public string Gid { get; set; } = "";

    public DateTimeOffset Done { get; set; }
}

/// <summary>Two loops in different workspaces judged one task or two: <see cref="A"/> &lt; <see cref="B"/> (ordinal), global ids.</summary>
[PrimaryKey(nameof(A), nameof(B))]
public sealed class LoopPair
{
    public string A { get; set; } = "";

    public string B { get; set; } = "";

    public bool Same { get; set; }

    public DateTimeOffset Decided { get; set; }

    /// <summary>The rule's version a model judged it under (<see cref="LoopMerge.RuleVersion"/>): judged again under a new one.</summary>
    public int Version { get; set; }

    public JudgedBy By { get; set; }

    /// <summary>The workspace that linked them (<see cref="JudgedBy.Workspace"/>).</summary>
    public string? Workspace { get; set; }
}

/// <summary>A person record's person id: the same person in every workspace has one.</summary>
public sealed class PersonIdentity
{
    [Key]
    public string Gid { get; set; } = "";

    public string Person { get; set; } = "";

    /// <summary>When the record was first given that id (the oldest id wins a join).</summary>
    public DateTimeOffset Since { get; set; }
}

/// <summary>The user's answer: two person records are one person or two (<see cref="A"/> &lt; <see cref="B"/>, ordinal).</summary>
[PrimaryKey(nameof(A), nameof(B))]
public sealed class PersonDecision
{
    public string A { get; set; } = "";

    public string B { get; set; } = "";

    public bool Same { get; set; }

    public DateTimeOffset At { get; set; }
}

/// <summary>A job's answer from a workspace (its line, its card), or why there was none; by the job's key.</summary>
public sealed class JobAnswer
{
    [Key]
    public string Key { get; set; } = "";

    public string Workspace { get; set; } = "";

    /// <summary>The job, as the protocol names it ("brief").</summary>
    public string Kind { get; set; } = "";

    public string Line { get; set; } = "";

    public string? Card { get; set; }

    public string? Problem { get; set; }

    public DateTimeOffset At { get; set; }

    public JobResult ToResult() => new(Line, Card, Problem, At);
}
