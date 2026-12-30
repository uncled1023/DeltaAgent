using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Delta.Agent;

/// <summary>A device paired with Delta, as kept (<see cref="Devices"/>, Delta's own). Removed ones stay, revoked.</summary>
[Index(nameof(TokenHash), IsUnique = true)]
[Logged("device", "Device", nameof(Name), Quiet = [nameof(LastSeen)], Omit = [nameof(TokenHash)], Erasable = false,
    Fixed = "Pair or remove a device in Settings.")]
public sealed class StoredDevice
{
    public long Id { get; set; }

    public string Name { get; set; } = "";

    /// <summary>
    /// What it is, as the client said when it paired: "phone", "tablet", "pc", "room", "workspace", a website sign-in
    /// ("session"), or a client of its own ("homeassistant"). Open: a new kind of client pairs as itself.
    /// </summary>
    public string Kind { get; set; } = "";

    /// <summary>The SHA-256 of its token: the token itself is shown to the device once and never kept.</summary>
    public string TokenHash { get; set; } = "";

    public DateTimeOffset Paired { get; set; }

    public DateTimeOffset? LastSeen { get; set; }

    /// <summary>Who made the code it paired with ("server" or a device's name), or the account a sign-in is for.</summary>
    public string PairedBy { get; set; } = "";

    /// <summary>When it was removed: its token stopped working then.</summary>
    public DateTimeOffset? Revoked { get; set; }

    /// <summary>Whose it is: yours, or a shared one's guests.</summary>
    public Who Person { get; set; }

    /// <summary>When the user named it (Rename); null: the name it paired with, or one Delta gave it.</summary>
    public DateTimeOffset? Named { get; set; }

    public PairedDevice ToDevice() => new(Id, Name, Kind, Paired, LastSeen, PairedBy, Person);
}

/// <summary>A pairing code, kept only as its hash until it's used or expires.</summary>
public sealed class PairingCode
{
    [System.ComponentModel.DataAnnotations.Key]
    public string CodeHash { get; set; } = "";

    public DateTimeOffset Created { get; set; }

    public DateTimeOffset Expires { get; set; }

    public string CreatedBy { get; set; } = "";

    /// <summary>A code made for one workspace: only it can pair with it.</summary>
    public string? Workspace { get; set; }
}

/// <summary>The website's account (<see cref="Accounts"/>): its name, matched without regard to case, and its password's hash.</summary>
[EntityTypeConfiguration(typeof(AccountConfiguration))]
public sealed class Account
{
    public long Id { get; set; }

    public string Username { get; set; } = "";

    /// <summary>"pbkdf2-sha256$iterations$salt$hash" (<see cref="Accounts.HashPassword"/>).</summary>
    public string PasswordHash { get; set; } = "";

    public DateTimeOffset Created { get; set; }
}

/// <summary>A passkey that signs in to the website as an account (<see cref="Passkeys"/>): its public half only.</summary>
[Index(nameof(CredentialId), IsUnique = true)]
public sealed class Passkey
{
    public long Id { get; set; }

    public long AccountId { get; set; }

    /// <summary>What the browser knows it by.</summary>
    public byte[] CredentialId { get; set; } = [];

    /// <summary>Its public key, as COSE.</summary>
    public byte[] PublicKey { get; set; } = [];

    /// <summary>The user id it was made with: random, the same for all of an account's.</summary>
    public byte[] UserHandle { get; set; } = [];

    public string Name { get; set; } = "";

    /// <summary>The address it was made at ("https://delta.example.com"), the only one it signs in at.</summary>
    public string Origin { get; set; } = "";

    /// <summary>That address's domain, which the passkey is for.</summary>
    public string Domain { get; set; } = "";

    /// <summary>How many times it has signed, by its own count (0 when it doesn't count).</summary>
    public uint Counter { get; set; }

    /// <summary>Copied between the person's devices by whatever keeps it (Google Password Manager, iCloud Keychain).</summary>
    public bool Synced { get; set; }

    public DateTimeOffset Created { get; set; }

    public DateTimeOffset? LastUsed { get; set; }
}

internal sealed class AccountConfiguration : IEntityTypeConfiguration<Account>
{
    public void Configure(EntityTypeBuilder<Account> account)
    {
        account.Property(a => a.Username).UseCollation("NOCASE");
        account.HasIndex(a => a.Username).IsUnique();
    }
}
