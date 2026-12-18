using Delta.Sealing;

namespace Delta.Agent.Data.Conversion;

/// <summary>
/// The paired devices, pairing codes and the website's account, and what end-to-end encryption relays (Delta's own): the
/// owner's key, each device's keys, the workspaces and their sealed items. Signatures are carried exactly as they were made.
/// What Delta used to fix up on every start is done here, once: a computer is "Delta on" its name unless the user named
/// it, a device from before whose it was is the owner's or a guest's by its kind, and a browser that paired with a code
/// (before the website had an account) is removed.
/// </summary>
internal static class OldDevices
{
    public static StoredDevice Device(OldRow r)
    {
        var kind = r.Text("kind");
        var named = r.Has("named") ? r.InstantOrNull("named") : null;
        var name = r.Text("name");
        return new StoredDevice
        {
            Id = r.Long("id"), Kind = kind, TokenHash = r.Text("token_hash"), Paired = r.Instant("paired"), LastSeen = r.InstantOrNull("last_seen"),
            PairedBy = r.Text("paired_by"), Named = named,
            Name = kind == Devices.ComputerKind && named is null ? Devices.ComputerName(name) : name,
            Person = (r.Has("person") ? r.EnumOrNull<Who>("person") : null) ?? Devices.WhoseKind(kind),
            Revoked = r.InstantOrNull("revoked") ?? (kind == "browser" ? DateTimeOffset.UtcNow : null),
        };
    }

    public static PairingCode Code(OldRow r) => new()
    {
        CodeHash = r.Text("code_hash"), Created = r.Instant("created"), Expires = r.Instant("expires"), CreatedBy = r.Text("created_by"),
        Workspace = r.Has("workspace") ? r.TextOrNull("workspace") : null,
    };

    public static Account Account(OldRow r) => new()
    {
        Id = r.Long("id"), Username = r.Text("username"), PasswordHash = r.Text("password_hash"), Created = r.Instant("created"),
    };

    public static SealOwner Owner(OldRow r) => new() { Id = SealOwner.Only, OwnerPub = r.Text("owner_pub"), Created = r.Instant("created") };

    public static DeviceKey Key(OldRow r) => new()
    {
        KeyId = r.Text("key_id"), DeviceId = r.LongOrNull("device_id"), Name = r.Text("name"), AgreePub = r.Text("agree_pub"),
        SignPub = r.Text("sign_pub"), Registered = r.Instant("registered"), Approval = Signature(r, "approval"), Revocation = Signature(r, "revocation"),
    };

    public static SealedWorkspace Workspace(OldRow r) => new()
    {
        Name = r.Text("name"), SignPub = r.Text("sign_pub"), Approval = Signature(r, "approval"), Added = r.Instant("added"),
    };

    /// <summary>An item; its expiry was "" when it never expires.</summary>
    public static SealedItem Item(OldRow r) => new()
    {
        Ref = r.Text("ref"), Workspace = r.Text("workspace"), Created = r.Instant("created"),
        Expires = r.Text("expires") == SealFormat.Never ? null : r.Instant("expires"), Envelope = r.Text("envelope"),
    };

    /// <summary>A signature, its three parts as they were made; none when its signer is.</summary>
    internal static KeySignature? Signature(OldRow r, string prefix) => r.TextOrNull($"{prefix}_by") is { } by
        ? new KeySignature(by, r.Text($"{prefix}_at"), r.Text($"{prefix}_sig"))
        : null;
}
