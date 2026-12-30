using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;

namespace Delta.Agent;

/// <summary>What the phone changes offline and Delta merges (<see cref="Sync"/>): an "About you" fact, a memory, a loop, a shopping item.</summary>
[JsonConverter(typeof(CamelCaseEnum<SyncEntity>))]
public enum SyncEntity
{
    Fact,
    Memory,
    Loop,
    Shopping,
}

/// <summary>How one of the phone's changes went (<see cref="SyncResult"/>).</summary>
[JsonConverter(typeof(CamelCaseEnum<SyncStatus>))]
public enum SyncStatus
{
    /// <summary>Done as the phone asked.</summary>
    Applied,

    /// <summary>Both sides' changes kept.</summary>
    Merged,

    /// <summary>The server's later change won.</summary>
    KeptServer,

    /// <summary>Already so.</summary>
    Duplicate,

    /// <summary>Deleted on the server.</summary>
    Gone,

    /// <summary>Not a change Delta can make.</summary>
    Invalid,

    /// <summary>Not now: the phone keeps it and sends it again.</summary>
    Failed,

    /// <summary>
    /// What it's about is in another workspace now (<see cref="SyncResult.Note"/>, under <see cref="SyncResult.ServerId"/>). Only
    /// between a workspace and Delta, which sends it on: a phone never sees it.
    /// </summary>
    Moved,
}

/// <summary>
/// The fields of an entity the phone can change, each kept with the time it last changed (<see cref="FieldChange"/>) by the
/// triggers each context's migration makes (<see cref="Data.SyncTriggers"/>), whichever code changed it, bulk updates too.
/// </summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class SyncsAttribute(SyncEntity entity, params string[] fields) : Attribute
{
    public SyncEntity Entity { get; } = entity;

    /// <summary>Properties of the entity, by name (each its own column).</summary>
    public IReadOnlyList<string> Fields { get; } = fields;

    /// <summary>Each synced entity's fields, from the entities that declare them.</summary>
    public static IReadOnlyDictionary<SyncEntity, IReadOnlyList<string>> All { get; } = typeof(SyncsAttribute).Assembly.GetTypes()
        .Select(t => t.GetCustomAttributes(typeof(SyncsAttribute), false).OfType<SyncsAttribute>().FirstOrDefault())
        .OfType<SyncsAttribute>()
        .ToDictionary(s => s.Entity, s => s.Fields);

    /// <exception cref="ArgumentException">Not a field the phone changes on <paramref name="entity"/>: its clock is never kept.</exception>
    public static void Check(SyncEntity entity, string field)
    {
        if (!All.TryGetValue(entity, out var fields) || !fields.Contains(field))
        {
            throw new ArgumentException($"{field} isn't a field the phone changes on a {entity}.", nameof(field));
        }
    }
}

/// <summary>When a field the phone can change last changed: on the server, or as the user made it on the phone.</summary>
[PrimaryKey(nameof(Entity), nameof(ItemId), nameof(Field))]
public sealed class FieldChange
{
    public SyncEntity Entity { get; set; }

    public long ItemId { get; set; }

    /// <summary>The property's name (<see cref="SyncsAttribute.Fields"/>).</summary>
    public string Field { get; set; } = "";

    public DateTimeOffset Modified { get; set; }
}

/// <summary>A change from the phone as it was applied, so one sent twice gets its first result back.</summary>
public sealed class SyncedOp
{
    [System.ComponentModel.DataAnnotations.Key]
    public string OpId { get; set; } = "";

    public string Device { get; set; } = "";

    /// <summary>What it was, as the phone said ("loop.status").</summary>
    public string Kind { get; set; } = "";

    /// <summary>When the user made it.</summary>
    public DateTimeOffset At { get; set; }

    public DateTimeOffset Applied { get; set; }

    public SyncStatus Status { get; set; }

    public string? Note { get; set; }

    public long? ServerId { get; set; }

    public SyncResult ToResult() => new(OpId, Status, Note, ServerId);
}

/// <summary>An item the phone made offline ("local:…"), and the id it got here.</summary>
public sealed class SyncRef
{
    [System.ComponentModel.DataAnnotations.Key]
    public string Ref { get; set; } = "";

    public SyncEntity Entity { get; set; }

    public long ServerId { get; set; }
}
