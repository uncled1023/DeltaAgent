using Delta.Sealing;

namespace Delta.Agent;

/// <summary>
/// A forgotten password (docs/architecture/household.md, "Limits people should be told"). It's reset from the person's own
/// paired phone, so whoever runs the server isn't needed and isn't let in. Once encryption is set up the phone's approved key
/// signs it, so its token alone can't take the account. The server's console is the last resort. Either way every browser is
/// signed out, and the person's devices are told.
/// </summary>
public sealed class PasswordReset(Accounts accounts, Devices devices, KeyDirectory keys, Passkeys passkeys, Outbox outbox, ILogger<PasswordReset> log)
{
    /// <summary>How far the signature's time may be from Delta's clock.</summary>
    private static readonly TimeSpan Skew = TimeSpan.FromMinutes(10);

    /// <summary>Only what one person carries: not a browser (that's what's locked out), a computer, or a shared device.</summary>
    public static bool May(PairedDevice device) => device.Kind is "phone" or "tablet" && device.Who == Who.Owner;

    /// <summary>The account's username, or why the password wasn't changed.</summary>
    public (string? Username, string? Problem) FromPhone(PairedDevice device, string password, KeySignature? signature)
    {
        if (!May(device))
        {
            return (null, "A password is reset in the Delta app on your own phone.");
        }
        if (accounts.Usernames() is not [var username, ..])
        {
            return (null, "There's no account yet. Open Delta's website to create it.");
        }
        if ((Unsigned(device, password, signature) ?? accounts.SetPassword(username, password)) is { } problem)
        {
            return (null, problem);
        }
        Changed(username, $"It was reset on {device.Name}, and every browser was signed out. If that wasn't you, remove {device.Name} "
            + "under Settings → Devices and security and reset it again from your own phone.");
        return (username, null);
    }

    /// <summary>From the server's console, by an administrator; null when it's done.</summary>
    public string? OnServer(string username, string password)
    {
        if (accounts.SetPassword(username, password) is { } problem)
        {
            return problem;
        }
        Changed(username, "It was reset on the server, and every browser was signed out. If you didn't ask for that, ask whoever runs the server, "
            + "and set your own under Settings → Reset your password in the app.");
        return null;
    }

    /// <summary>With encryption set up: why this isn't signed by the phone's own approved key (null: it is, or needn't be).</summary>
    private string? Unsigned(PairedDevice device, string password, KeySignature? signature)
    {
        if (keys.OwnerPub is null)
        {
            return null;
        }
        if (keys.KeyOf(device.Id) is not { } key || keys.ValidKeys().All(k => k.KeyId != key.KeyId))
        {
            return "This phone isn't approved yet. Approve it under Settings → Devices and security, or reset the password from a phone that is.";
        }
        if (signature is null || signature.By != key.KeyId
            || !SealFormat.Verify(key.SignPub, SealFormat.PasswordStatement(password, device.Id, signature.At, signature.By), signature.Sig))
        {
            return "The new password isn't signed by this phone's key. Update the Delta app and try again.";
        }
        return DateTimeOffset.TryParse(signature.At, out var at) && (DateTimeOffset.UtcNow - at).Duration() <= Skew
            ? null : "The phone's time is off. Check its clock and try again.";
    }

    private void Changed(string username, string message)
    {
        var ended = devices.EndSessions();
        log.LogWarning("The password for {User} was reset; {Count} browsers signed out.", username, ended);
        // Forgetting a password says nothing about them, so they stay; but the person should know they're there.
        var kept = passkeys.Of(username).Count;
        outbox.Add(NotificationKind.Alert, "Your Delta password was changed", kept == 0 ? message
            : $"{message} {(kept == 1 ? "Your passkey still works" : $"Your {kept} passkeys still work")}: see Settings → Devices and security on the website.", "delta-password");
    }
}
