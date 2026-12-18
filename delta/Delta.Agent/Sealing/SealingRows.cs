using Delta.Sealing;
using Microsoft.EntityFrameworkCore;

namespace Delta.Agent;

/// <summary>
/// The owner's identity: the recovery key's public half, set once when encryption is set up (<see cref="KeyDirectory"/>).
/// There is at most one.
/// </summary>
public sealed class SealOwner
{
    /// <summary>Always <see cref="Only"/>.</summary>
    public int Id { get; set; } = Only;

    public const int Only = 1;

    public string OwnerPub { get; set; } = "";

    public DateTimeOffset Created { get; set; }
}

/// <summary>
/// A device's sealing keys and who approved or revoked them. The signatures are kept exactly as they were made (their times
/// are part of what was signed).
/// </summary>
[Index(nameof(DeviceId))]
public sealed class DeviceKey
{
    [System.ComponentModel.DataAnnotations.Key]
    public string KeyId { get; set; } = "";

    /// <summary>The device that uses it now; none after it's removed, until it registers again.</summary>
    public long? DeviceId { get; set; }

    public string Name { get; set; } = "";

    public string AgreePub { get; set; } = "";

    public string SignPub { get; set; } = "";

    public DateTimeOffset Registered { get; set; }

    public KeySignature? Approval { get; set; }

    public KeySignature? Revocation { get; set; }

    public DirectoryKey ToKey() => new(KeyId, Name, AgreePub, SignPub, Approval, Revocation);
}

/// <summary>A workspace Delta relays sealed content for (<see cref="SealedStore"/>): its signing key and the user's approval.</summary>
public sealed class SealedWorkspace
{
    [System.ComponentModel.DataAnnotations.Key]
    public string Name { get; set; } = "";

    public string SignPub { get; set; } = "";

    public KeySignature? Approval { get; set; }

    public DateTimeOffset Added { get; set; }

    public WorkspaceEntry ToEntry() => new(Name, SignPub, Approval, Added);
}

/// <summary>
/// A sealed item as Delta keeps it: the workspace's signed envelope (ciphertext, a wrap per device key), as it came. Its
/// times are read from the envelope, for finding and purging.
/// </summary>
[Index(nameof(Workspace))]
[Index(nameof(Expires))]
public sealed class SealedItem
{
    [System.ComponentModel.DataAnnotations.Key]
    public string Ref { get; set; } = "";

    public string Workspace { get; set; } = "";

    public DateTimeOffset Created { get; set; }

    /// <summary>When it goes; null: never.</summary>
    public DateTimeOffset? Expires { get; set; }

    /// <summary>The <see cref="SealedEnvelope"/>, as JSON.</summary>
    public string Envelope { get; set; } = "";
}
