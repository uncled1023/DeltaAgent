using Delta.Agent.Picture;
using Delta.Sealing;

namespace Delta.Workspaces.Spoke;

/// <summary>
/// Seals a Sealed workspace's record cards for the user's approved devices as they're sent to Delta
/// (<see cref="SealedCards"/>). Its HubLink tells it who those devices are each time it reads Delta's key directory (pinned
/// to the owner key, as for answers); until then, or while something's wrong, cards aren't sent at all. When the devices
/// change, every card is sealed again (<see cref="RecipientsChanged"/>).
/// </summary>
public sealed class CardSealer(WorkspaceInstance instance, WorkspaceIdentity identity)
{
    private readonly Lock _gate = new();
    private SealTrust _trust = SealTrust.None("the key directory hasn't been read yet");

    /// <summary>The devices to seal for changed (and there are some): the publisher sends everything again.</summary>
    public event Action? RecipientsChanged;

    /// <summary>Who to seal for now (from HubLink's reading of the key directory).</summary>
    public void Trust(SealTrust trust)
    {
        bool changed;
        lock (_gate)
        {
            changed = trust.Problem is null && !Keys(trust).SetEquals(Keys(_trust));
            _trust = trust;
        }
        if (changed)
        {
            RecipientsChanged?.Invoke();
        }
    }

    private static HashSet<string> Keys(SealTrust trust) => trust.Problem is null ? [.. trust.Recipients.Select(k => k.KeyId)] : [];

    /// <summary>Who it seals for now, as one string (changes when the devices do); null when it can't seal.</summary>
    public string? Recipients
    {
        get
        {
            lock (_gate)
            {
                return _trust.Problem is null && _trust.Recipients.Count > 0 ? string.Join(",", Keys(_trust).Order(StringComparer.Ordinal)) : null;
            }
        }
    }

    /// <summary>Anything else for the user's devices (the audit log), sealed under <paramref name="ref"/>; null when it can't seal.</summary>
    public SealedEnvelope? Seal(string @ref, byte[] plaintext)
    {
        SealTrust trust;
        lock (_gate)
        {
            trust = _trust;
        }
        if (trust.Problem is not null || trust.Recipients.Count == 0)
        {
            return null;
        }
        var now = DateTimeOffset.UtcNow;
        return SealFormat.Seal(@ref, instance.Name, now, instance.Settings.ExpiresFrom(now), plaintext,
            trust.Recipients.Select(k => (k.KeyId, k.AgreePub)).ToList(), identity.SignBytes);
    }

    /// <summary>
    /// The record as it may go: its plain card sealed (the record names it by ref, and the envelope goes first), or dropped
    /// when there's no one to seal for. A record without a plain card is unchanged.
    /// </summary>
    public (PictureRecord Record, SealedEnvelope? Envelope) Seal(PictureRecord record)
    {
        if (SealedCards.Plaintext(record.Card) is not { } plaintext)
        {
            return (record.Card is null ? record : record with { Card = null }, null);
        }
        SealTrust trust;
        lock (_gate)
        {
            trust = _trust;
        }
        if (trust.Problem is not null || trust.Recipients.Count == 0)
        {
            return (record with { Card = null }, null);
        }
        var @ref = SealedCards.Ref(instance.Name, record.Id);
        var now = DateTimeOffset.UtcNow;
        var envelope = SealFormat.Seal(@ref, instance.Name, now, instance.Settings.ExpiresFrom(now), plaintext,
            trust.Recipients.Select(k => (k.KeyId, k.AgreePub)).ToList(), identity.SignBytes);
        return (record with { Card = @ref }, envelope);
    }
}
