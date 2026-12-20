using System.Security.Cryptography;
using Delta.Sealing;
using Delta.Agent.Data;
using Microsoft.EntityFrameworkCore;

namespace Delta.Agent;

/// <summary>
/// The public half of end-to-end encryption, as Delta relays it: the owner's identity (the recovery key's public key), each
/// device's sealing keys, and who approved or revoked them. Delta stores and serves this; it can't approve anything itself.
/// Every approval is a signature by the owner or an approved device, checked here and checked again by each workspace and
/// device against the owner key it pinned, so a key Delta added on its own never gets sealed content. See docs/sealing.md.
/// </summary>
public sealed class KeyDirectory
{
    /// <summary>How far a registration's time may be from Delta's clock.</summary>
    private static readonly TimeSpan Skew = TimeSpan.FromMinutes(10);

    private readonly DeltaOptions _options;
    private readonly Lock _gate = new();
    private readonly ILogger<KeyDirectory> _log;

    public KeyDirectory(DeltaOptions options, ILogger<KeyDirectory> log)
    {
        _options = options;
        _log = log;
    }

    private DeltaDb Db() => DeltaDb.Open(_options);

    /// <summary>The owner's public key; null until encryption is set up.</summary>
    public string? OwnerPub
    {
        get
        {
            using var db = Db();
            return db.SealOwners.Where(o => o.Id == SealOwner.Only).Select(o => o.OwnerPub).FirstOrDefault();
        }
    }

    /// <summary>Every key, with the device each is used by now (null when none).</summary>
    public IReadOnlyList<(DirectoryKey Key, long? DeviceId)> All()
    {
        using var db = Db();
        return [.. db.DeviceKeys.AsNoTracking().OrderBy(k => k.Registered).AsEnumerable().Select(k => (k.ToKey(), k.DeviceId))];
    }

    public KeyDirectoryView View() => new(OwnerPub, All().Select(k => k.Key).ToList());

    /// <summary>The keys that may see sealed content, by Delta's own reckoning (workspaces and devices check for themselves).</summary>
    public IReadOnlyList<DirectoryKey> ValidKeys() => OwnerPub is { } owner ? SealFormat.ValidKeys(All().Select(k => k.Key).ToList(), owner) : [];

    /// <summary>The key a device uses now, if it registered one.</summary>
    public DirectoryKey? KeyOf(long deviceId) => All().Where(k => k.DeviceId == deviceId).Select(k => k.Key).LastOrDefault();

    /// <summary>
    /// A device's keys, proven by a signature of its own over the registration (so no one registers a key they don't hold).
    /// A key already known is moved to this device: a browser keeps its keys across sign-ins, each a new session. It waits
    /// for approval unless it has one.
    /// </summary>
    public (string? KeyId, string? Error) Register(long deviceId, string name, string agreePub, string signPub, string at, string proof)
    {
        if (CheckPublic(agreePub, ecdh: true) is not null || CheckPublic(signPub, ecdh: false) is not null)
        {
            return (null, "Those aren't P-256 public keys.");
        }
        name = string.IsNullOrWhiteSpace(name) ? "Device" : name.Trim()[..Math.Min(name.Trim().Length, 60)].Replace('\n', ' ');
        if (!DateTimeOffset.TryParse(at, out var when) || (DateTimeOffset.UtcNow - when).Duration() > Skew)
        {
            return (null, "The registration's time is off. Check the device's clock.");
        }
        var keyId = SealFormat.KeyId(agreePub, signPub);
        if (!SealFormat.Verify(signPub, SealFormat.RegisterStatement(keyId, deviceId, at), proof))
        {
            return (null, "The registration isn't signed by the key it registers.");
        }
        lock (_gate)
        {
            using var db = Db();
            using var tx = db.Database.BeginTransaction();
            db.DeviceKeys.Where(k => k.DeviceId == deviceId && k.KeyId != keyId).ExecuteUpdate(s => s.SetProperty(k => k.DeviceId, (long?)null));
            if (db.DeviceKeys.Find(keyId) is { } known)
            {
                known.DeviceId = deviceId;
            }
            else
            {
                db.DeviceKeys.Add(new DeviceKey
                {
                    KeyId = keyId, DeviceId = deviceId, Name = name, AgreePub = agreePub, SignPub = signPub, Registered = DateTimeOffset.UtcNow,
                });
            }
            db.SaveChanges();
            tx.Commit();
        }
        _log.LogInformation("Device {Device} registered sealing key {Key}.", deviceId, keyId);
        return (keyId, null);
    }

    /// <summary>
    /// Sets up encryption: the owner's public key, and the first device's key approved by it. Only when there's no owner yet
    /// (<c>reset-encryption</c> on the server starts over).
    /// </summary>
    public string? Setup(string ownerPub, string keyId, KeySignature approval)
    {
        if (CheckPublic(ownerPub, ecdh: false) is not null)
        {
            return "That isn't a P-256 public key.";
        }
        lock (_gate)
        {
            if (OwnerPub is not null)
            {
                return "Encryption is already set up. Approve this device from one that has it, or use the recovery key.";
            }
            if (Find(keyId) is not { } key)
            {
                return "Register this device's key first.";
            }
            if (approval.By != SealFormat.Owner
                || !SealFormat.Verify(ownerPub, SealFormat.EnrollStatement(key.KeyId, key.AgreePub, key.SignPub, key.Name, approval.At, approval.By), approval.Sig))
            {
                return "The approval isn't signed by the new recovery key.";
            }
            using (var db = Db())
            {
                db.SealOwners.Add(new SealOwner { OwnerPub = ownerPub, Created = DateTimeOffset.UtcNow });
                db.SaveChanges();
            }
            SetApproval(keyId, approval);
        }
        _log.LogInformation("Encryption set up; first key {Key}.", keyId);
        return null;
    }

    /// <summary>An approval signed by the owner (the recovery key) or an approved device. Replaces any earlier one.</summary>
    public string? Approve(string keyId, KeySignature approval)
    {
        lock (_gate)
        {
            if (OwnerPub is not { } owner)
            {
                return "Encryption isn't set up yet.";
            }
            if (Find(keyId) is not { } key)
            {
                return "No such key.";
            }
            if (SignerPub(approval.By, owner) is not { } signer
                || !SealFormat.Verify(signer, SealFormat.EnrollStatement(key.KeyId, key.AgreePub, key.SignPub, key.Name, approval.At, approval.By), approval.Sig))
            {
                return "The approval isn't signed by the recovery key or an approved device.";
            }
            SetApproval(keyId, approval);
        }
        _log.LogInformation("Sealing key {Key} approved by {By}.", keyId, approval.By);
        return null;
    }

    /// <summary>A revocation signed by the owner or an approved device: the key gets no more sealed content.</summary>
    public string? Revoke(string keyId, KeySignature revocation)
    {
        lock (_gate)
        {
            if (OwnerPub is not { } owner)
            {
                return "Encryption isn't set up yet.";
            }
            if (Find(keyId) is null)
            {
                return "No such key.";
            }
            if (SignerPub(revocation.By, owner) is not { } signer
                || !SealFormat.Verify(signer, SealFormat.RevokeStatement(keyId, revocation.At, revocation.By), revocation.Sig))
            {
                return "The revocation isn't signed by the recovery key or an approved device.";
            }
            using var db = Db();
            db.DeviceKeys.Find(keyId)!.Revocation = revocation;
            db.SaveChanges();
        }
        _log.LogInformation("Sealing key {Key} revoked by {By}.", keyId, revocation.By);
        return null;
    }

    /// <summary>A device was removed: its key isn't used by anything until it registers again.</summary>
    public void Unbind(long deviceId)
    {
        using var db = Db();
        db.DeviceKeys.Where(k => k.DeviceId == deviceId).ExecuteUpdate(s => s.SetProperty(k => k.DeviceId, (long?)null));
    }

    /// <summary>Starts over: no owner, no keys. Everything sealed so far can't be read by anyone afterwards.</summary>
    public void Reset()
    {
        lock (_gate)
        {
            using var db = Db();
            using var tx = db.Database.BeginTransaction();
            db.SealOwners.ExecuteDelete();
            db.DeviceKeys.ExecuteDelete();
            tx.Commit();
        }
        _log.LogWarning("Encryption reset: owner and every device key removed.");
    }

    /// <summary>The public key that may sign as <paramref name="by"/>: the owner, or a key that is approved (revoked or not:
    /// see <see cref="SealFormat.ValidKeys"/>).</summary>
    public string? SignerPub(string by, string owner)
    {
        if (by == SealFormat.Owner)
        {
            return owner;
        }
        var keys = All().Select(k => k.Key).ToList();
        var valid = SealFormat.ValidKeys(keys, owner);
        return valid.FirstOrDefault(k => k.KeyId == by)?.SignPub;
    }

    private DirectoryKey? Find(string keyId) => All().Select(k => k.Key).FirstOrDefault(k => k.KeyId == keyId);

    private void SetApproval(string keyId, KeySignature approval)
    {
        using var db = Db();
        db.DeviceKeys.Find(keyId)!.Approval = approval;
        db.SaveChanges();
    }

    /// <summary>Null when it's a P-256 SubjectPublicKeyInfo.</summary>
    private static string? CheckPublic(string spki, bool ecdh)
    {
        try
        {
            using AsymmetricAlgorithm key = ecdh ? ECDiffieHellman.Create() : ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(SealFormat.FromB64u(spki), out _);
            var curve = key is ECDiffieHellman dh ? dh.ExportParameters(false).Curve : ((ECDsa)key).ExportParameters(false).Curve;
            return curve.Oid.Value == "1.2.840.10045.3.1.7" || curve.Oid.FriendlyName is "nistP256" or "ECDSA_P256" or "ECDH_P256" or "secp256r1"
                ? null : "not P-256";
        }
        catch (Exception e) when (e is CryptographicException or FormatException)
        {
            return e.Message;
        }
    }
}
