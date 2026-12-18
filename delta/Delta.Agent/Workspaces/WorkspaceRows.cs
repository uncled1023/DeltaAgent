using System.ComponentModel.DataAnnotations;
using Delta.Sealing;
using Microsoft.EntityFrameworkCore;

namespace Delta.Workspaces;

/// <summary>A workspace's link to Delta (Delta's own): the paired device it connects as, and the settings the user signed for it.</summary>
public sealed class StoredWorkspaceLink
{
    [Key]
    public string Name { get; set; } = "";

    public long DeviceId { get; set; }

    public DateTimeOffset Registered { get; set; }

    public DateTimeOffset? LastSeen { get; set; }

    /// <summary>Its settings, the exact text a device signed (null: the defaults, unsigned).</summary>
    public string? Settings { get; set; }

    public KeySignature? SettingsSignature { get; set; }

    /// <summary>Its receiving key, and its identity key's signature of it (null: it hasn't sent one).</summary>
    public string? AgreePub { get; set; }

    public string? AgreeSig { get; set; }

    /// <summary>The id of the match key it has, so a device can send it the current one.</summary>
    public string? MatchKeyId { get; set; }

    public WorkspaceLink ToLink() => new(Name, DeviceId, Registered, LastSeen, Settings, SettingsSignature, AgreePub, AgreeSig, MatchKeyId);
}

/// <summary>A note sealed for a workspace, waiting for it to collect (its encrypted file, if any, is beside the database).</summary>
[Index(nameof(Workspace))]
[Index(nameof(Created))]
public sealed class InboundNote
{
    [Key]
    public string Id { get; set; } = "";

    public string Workspace { get; set; } = "";

    /// <summary>The envelope as the device sealed and signed it.</summary>
    public string Envelope { get; set; } = "";

    /// <summary>Its encrypted file's size (0: none).</summary>
    public long Size { get; set; }

    public DateTimeOffset Created { get; set; }
}

/// <summary>
/// Something wrong with a workspace's link that the user has to know about, until it's fine again: by kind ("version", or
/// "signin:&lt;connector&gt;" and "update:&lt;what&gt;" as the workspace says), the same kind again replacing it.
/// </summary>
[PrimaryKey(nameof(Workspace), nameof(Kind))]
public sealed class LinkProblem
{
    public string Workspace { get; set; } = "";

    public string Kind { get; set; } = "";

    public string Title { get; set; } = "";

    public string? Note { get; set; }

    public DateTimeOffset Since { get; set; }
}

/// <summary>A command the user gave that a workspace won't do, shown on Today for a day (kept a week), by the command's id.</summary>
[Index(nameof(At))]
public sealed class FailedCommand
{
    [Key]
    public string Id { get; set; } = "";

    public string Workspace { get; set; } = "";

    public string Title { get; set; } = "";

    public string? Note { get; set; }

    public DateTimeOffset At { get; set; }
}
