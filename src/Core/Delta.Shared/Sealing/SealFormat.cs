using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace Delta.Sealing;

// Shared by Delta (the hub), the workspaces and the phone app (linked into Delta.Phone): the one definition of how sealed
// content, device keys and their approvals are written. The website has the same format in wwwroot/js/seal-core.js. See
// docs/sealing.md. Change nothing here without changing seal-core.js and bumping the version in the statements.

/// <summary>An approval: who signed that a key may see sealed content, when, and the signature.</summary>
public sealed record KeySignature(string By, string At, string Sig);

/// <summary>
/// A device's sealing keys as the directory lists them: one to receive sealed content (ECDH P-256) and one to sign approvals
/// (ECDSA P-256), both SubjectPublicKeyInfo, base64url. <see cref="Approval"/> is null while it waits to be approved.
/// </summary>
public sealed record DirectoryKey(string KeyId, string Name, string AgreePub, string SignPub, KeySignature? Approval,
    KeySignature? Revocation);

/// <summary>The owner's identity (the recovery key's public half) and every device key.</summary>
public sealed record KeyDirectoryView(string? OwnerPub, IReadOnlyList<DirectoryKey> Keys);

/// <summary>The content key, wrapped for one device key.</summary>
public sealed record SealedWrap(
    [property: JsonPropertyName("key")] string Key,
    [property: JsonPropertyName("eph")] string Eph,
    [property: JsonPropertyName("nonce")] string Nonce,
    [property: JsonPropertyName("wrapped")] string Wrapped);

/// <summary>
/// A sealed item: the ciphertext of its content, signed by the workspace that made it, and its content key wrapped for each
/// approved device. Delta stores and relays it, and can't read it.
/// </summary>
public sealed record SealedEnvelope(
    [property: JsonPropertyName("v")] int V,
    [property: JsonPropertyName("ref")] string Ref,
    [property: JsonPropertyName("workspace")] string Workspace,
    [property: JsonPropertyName("created")] string Created,
    [property: JsonPropertyName("expires")] string Expires,
    [property: JsonPropertyName("nonce")] string Nonce,
    [property: JsonPropertyName("ciphertext")] string Ciphertext,
    [property: JsonPropertyName("commit")] string Commit,
    [property: JsonPropertyName("signature")] string Signature,
    [property: JsonPropertyName("wraps")] IReadOnlyList<SealedWrap> Wraps);

/// <summary>
/// Something a device sends to one workspace (a note to read there), sealed so only that workspace can open it: Delta relays
/// it and can't read it. Signed by the device (<see cref="By"/>, its key id), so the workspace knows it came from one of the
/// user's approved devices. A file goes separately, encrypted with a key that is inside the sealed content.
/// </summary>
public sealed record InboundEnvelope(
    [property: JsonPropertyName("v")] int V,
    [property: JsonPropertyName("ref")] string Ref,
    [property: JsonPropertyName("workspace")] string Workspace,
    [property: JsonPropertyName("created")] string Created,
    [property: JsonPropertyName("by")] string By,
    [property: JsonPropertyName("nonce")] string Nonce,
    [property: JsonPropertyName("ciphertext")] string Ciphertext,
    [property: JsonPropertyName("commit")] string Commit,
    [property: JsonPropertyName("wrap")] SealedWrap Wrap,
    [property: JsonPropertyName("signature")] string Signature);

/// <summary>A private key that never leaves its device (Android Keystore, the browser, a workspace's DPAPI file).</summary>
public interface IDeviceKey
{
    string KeyId { get; }

    /// <summary>The raw ECDH secret (the shared point's x, 32 bytes) with another P-256 public key (SPKI).</summary>
    byte[] Agree(byte[] peerSpki);

    /// <summary>ECDSA P-256 over SHA-256, IEEE P1363 (r‖s, 64 bytes).</summary>
    byte[] Sign(byte[] data);
}

/// <summary>The sealing format, version 1. Every algorithm is P-256, SHA-256, HKDF and AES-256-GCM, which the browser
/// (WebCrypto), Android's Keystore and .NET all have.</summary>
public static class SealFormat
{
    public const int Version = 1;

    /// <summary>The owner (the recovery key) as an approver.</summary>
    public const string Owner = "owner";

    private static readonly byte[] CommitLabel = Encoding.UTF8.GetBytes("delta-key-commit-v1");

    // ---- encoding ----------------------------------------------------------------------------------------------

    public static string B64u(ReadOnlySpan<byte> bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static byte[] FromB64u(string text)
    {
        var s = text.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(s.PadRight(s.Length + (4 - s.Length % 4) % 4, '='));
    }

    /// <summary>A device key's id: the hash of both its public keys (22 base64url characters, 132 bits).</summary>
    public static string KeyId(string agreePub, string signPub) =>
        B64u(SHA256.HashData(Encoding.UTF8.GetBytes($"delta-key-v1\n{agreePub}\n{signPub}")))[..22];

    /// <summary>What people compare between two screens before approving: 20 hex digits in fives ("3f9a2 c07b1 …").</summary>
    public static string Fingerprint(string agreePub, string signPub) =>
        Groups(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"delta-key-v1\n{agreePub}\n{signPub}")))[..20].ToLowerInvariant());

    /// <summary>The owner's identity as people compare it (the same on every device and workspace).</summary>
    public static string OwnerFingerprint(string ownerPub) =>
        Groups(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"delta-owner-v1\n{ownerPub}")))[..20].ToLowerInvariant());

    /// <summary>A workspace's identity as people compare it: on its own machine (`workspace status`) and on the device approving it.</summary>
    public static string WorkspaceFingerprint(string name, string signPub) =>
        Groups(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"delta-workspace-key-v1\n{name}\n{signPub}")))[..20].ToLowerInvariant());

    private static string Groups(string hex) => string.Join(' ', Enumerable.Range(0, hex.Length / 5).Select(i => hex.Substring(i * 5, 5)));

    // ---- what gets signed ----------------------------------------------------------------------------------------

    /// <summary>An approval: this key may see sealed content. Signed by the owner or an approved device.</summary>
    public static byte[] EnrollStatement(string keyId, string agreePub, string signPub, string name, string at, string by) =>
        Encoding.UTF8.GetBytes($"delta-enroll-v1\n{keyId}\n{agreePub}\n{signPub}\n{name}\n{at}\n{by}");

    /// <summary>A revocation: this key may no longer see sealed content.</summary>
    public static byte[] RevokeStatement(string keyId, string at, string by) =>
        Encoding.UTF8.GetBytes($"delta-revoke-v1\n{keyId}\n{at}\n{by}");

    /// <summary>
    /// A workspace may seal content for the user: its name and signing key, approved by the owner or an approved device when
    /// it's paired. Devices trust a sealed item only from a workspace with a valid approval.
    /// </summary>
    public static byte[] WorkspaceStatement(string name, string signPub, string at, string by) =>
        Encoding.UTF8.GetBytes($"delta-workspace-v1\n{name}\n{signPub}\n{at}\n{by}");

    /// <summary>True when the workspace's approval is signed by the owner or one of <paramref name="validKeys"/>.</summary>
    public static bool WorkspaceApproved(string name, string signPub, KeySignature? approval, IReadOnlyList<DirectoryKey> validKeys,
        string ownerPub) =>
        approval is { } a
        && (a.By == Owner ? ownerPub : validKeys.FirstOrDefault(k => k.KeyId == a.By)?.SignPub) is { } pub
        && Verify(pub, WorkspaceStatement(name, signPub, a.At, a.By), a.Sig);

    /// <summary>A device shows it holds the key it registers (signed by that key).</summary>
    public static byte[] RegisterStatement(string keyId, long deviceId, string at) =>
        Encoding.UTF8.GetBytes($"delta-register-v1\n{keyId}\n{deviceId}\n{at}");

    /// <summary>
    /// A message from a workspace to Delta (registering, an answer): its kind, its id and a hash of its body, signed with the
    /// workspace's key. The pairing token only opens the connection; this says the workspace itself sent it.
    /// </summary>
    public static byte[] SpokeStatement(string workspace, string kind, string id, string at, string body) =>
        Encoding.UTF8.GetBytes($"delta-spoke-v1\n{workspace}\n{kind}\n{id}\n{at}\n{B64u(SHA256.HashData(Encoding.UTF8.GetBytes(body)))}");

    /// <summary>
    /// A workspace's settings as the user set them, signed by an approved device (or the owner). The workspace takes a setting
    /// that lets more reach Delta's model only with this signature: the server alone can only tighten.
    /// </summary>
    public static byte[] SettingsStatement(string workspace, string settingsJson, string at, string by) =>
        Encoding.UTF8.GetBytes($"delta-ws-settings-v1\n{workspace}\n{B64u(SHA256.HashData(Encoding.UTF8.GetBytes(settingsJson)))}\n{at}\n{by}");

    /// <summary>
    /// A phone setting a new password for its person's account: a hash of the password (only what's signed over; it isn't
    /// kept), and the paired device it's sent from. A stolen token alone can't make one.
    /// </summary>
    public static byte[] PasswordStatement(string password, long deviceId, string at, string by) =>
        Encoding.UTF8.GetBytes($"delta-password-v1\n{B64u(SHA256.HashData(Encoding.UTF8.GetBytes(password)))}\n{deviceId}\n{at}\n{by}");

    /// <summary>What a device signs to have Delta Host act on the server's workspaces (seal-core.js hostStatement).</summary>
    public static byte[] HostStatement(string requestJson, string at, string by) =>
        Encoding.UTF8.GetBytes($"delta-host-v1\n{B64u(SHA256.HashData(Encoding.UTF8.GetBytes(requestJson)))}\n{at}\n{by}");

    /// <summary>True when the settings are signed by the owner or one of <paramref name="validKeys"/>.</summary>
    public static bool SettingsSigned(string workspace, string settingsJson, KeySignature? signature, IReadOnlyList<DirectoryKey> validKeys,
        string ownerPub) =>
        signature is { } a
        && (a.By == Owner ? ownerPub : validKeys.FirstOrDefault(k => k.KeyId == a.By)?.SignPub) is { } pub
        && Verify(pub, SettingsStatement(workspace, settingsJson, a.At, a.By), a.Sig);

    /// <summary>
    /// The version a device gives the settings it signs (their <c>version</c>, inside the signed JSON): one more than the
    /// settings it changed, or the time now in seconds when that's more. A workspace takes signed settings only when they're
    /// newer than the ones it took last, so old ones the user once signed can't be sent again to undo a later change; the
    /// time keeps the next version ahead even when the settings a device was shown were out of date (seal-core.js
    /// nextSettingsVersion).
    /// </summary>
    public static long NextSettingsVersion(long current, DateTimeOffset now) => Math.Max(Math.Max(current, 0) + 1, now.ToUnixTimeSeconds());

    /// <summary>
    /// The approvals a signature by <paramref name="by"/> rests on: that key and every key that approved it in turn, up to the
    /// owner, as <paramref name="valid"/> has them. Kept with what it signed, so the signature can be checked again later
    /// without the directory.
    /// </summary>
    public static List<DirectoryKey> ChainOf(string by, IReadOnlyList<DirectoryKey> valid)
    {
        var chain = new List<DirectoryKey>();
        var next = by;
        while (next != Owner && valid.FirstOrDefault(k => k.KeyId == next) is { } key && chain.All(k => k.KeyId != key.KeyId))
        {
            chain.Add(key);
            next = key.Approval?.By ?? Owner;
        }
        return chain;
    }

    // ---- the owner check (pairing a workspace) ---------------------------------------------------------------------

    /// <summary>
    /// How many rounds of PBKDF2 the owner check takes: each guess at a key whose check matches costs as much, so the ten
    /// characters people type hold against someone making key after key to find one (2^50 checks of 600,000 rounds each).
    /// </summary>
    public const int OwnerCheckRounds = 600_000;

    /// <summary>The owner check's length: 10 characters of <see cref="Base32Alphabet"/>, 50 bits.</summary>
    public const int OwnerCheckLength = 10;

    /// <summary>
    /// What a device adds to the pairing code it makes for a workspace (seal-core.js ownerCheck), from the owner key the device
    /// itself trusts: the workspace pins the owner key Delta shows it only when that key gives the same check. So a Delta that
    /// was taken over before the workspace was paired can't hand it an owner key of its own. Bound to the workspace's name, so
    /// one check can't be used for another. Grouped "ABCDE-FGHJK".
    /// </summary>
    public static string OwnerCheck(string ownerPub, string workspace)
    {
        var bits = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes($"delta-owner-check-v1\n{ownerPub}"),
            Encoding.UTF8.GetBytes($"delta-owner-check-v1\n{workspace}"), OwnerCheckRounds, HashAlgorithmName.SHA256, 7);
        var text = Base32(bits)[..OwnerCheckLength];
        return $"{text[..5]}-{text[5..]}";
    }

    /// <summary>An owner check as typed (any case, spaces or dashes), as <see cref="OwnerCheck"/> writes it; null when it isn't one.</summary>
    public static string? NormalOwnerCheck(string? typed)
    {
        var text = new string([.. (typed ?? "").ToUpperInvariant().Where(c => !char.IsWhiteSpace(c) && c != '-')]);
        return text.Length == OwnerCheckLength && text.All(c => Base32Alphabet.Contains(c)) ? $"{text[..5]}-{text[5..]}" : null;
    }

    /// <summary>
    /// What's typed at pairing, split: the code Delta made ("123456", its digits) and the owner check the device added after it
    /// ("123456-ABCDE-FGHJK"); the check is null when there's none or it isn't one.
    /// </summary>
    public static (string Code, string? Check) SplitPairingCode(string typed)
    {
        var text = new string([.. (typed ?? "").Where(c => !char.IsWhiteSpace(c) && c != '-')]);
        // Six digits at most (Devices.NewCode): an owner check may start with digits of its own ("23ABC-DEFGH").
        var digits = new string([.. text.TakeWhile(char.IsAsciiDigit).Take(6)]);
        var rest = text[digits.Length..];
        return (digits, rest.Length == 0 ? null : NormalOwnerCheck(rest));
    }

    /// <summary>Bytes as <see cref="Base32Alphabet"/> characters, five bits each, the first bit first.</summary>
    private static string Base32(byte[] data)
    {
        var text = new StringBuilder();
        int buffer = 0, count = 0;
        foreach (var b in data)
        {
            buffer = (buffer << 8) | b;
            count += 8;
            while (count >= 5)
            {
                text.Append(Base32Alphabet[(buffer >> (count - 5)) & 31]);
                count -= 5;
            }
        }
        if (count > 0)
        {
            text.Append(Base32Alphabet[(buffer << (5 - count)) & 31]);
        }
        return text.ToString();
    }

    // ---- sealed for a workspace (a device sends it; only the workspace opens it) -------------------------------------

    /// <summary>The id a workspace's receiving key goes by in a wrap.</summary>
    public static string WorkspaceKeyId(string workspace) => $"workspace:{workspace}";

    /// <summary>A fresh ref for a note sent to a workspace (seal-core.js inboundRef).</summary>
    public static string InboundRef(string workspace) => $"{workspace}:in-{B64u(RandomNumberGenerator.GetBytes(9))}";

    /// <summary>Where a workspace puts its answer to a setup request from a device (sealed for the user's devices).</summary>
    public static string ReplyRef(string workspace) => $"{workspace}:re-{B64u(RandomNumberGenerator.GetBytes(9))}";

    /// <summary>The workspace's receiving key, when its identity key signed it; else null.</summary>
    public static string? WorkspaceAgreeKey(string workspace, string signPub, string? agreePub, string? agreeSig) =>
        agreePub is not null && agreeSig is not null && Verify(signPub, WorkspaceAgreeStatement(workspace, agreePub), agreeSig) ? agreePub : null;

    /// <summary>What a workspace signs, with its approved identity key, for its receiving key (ECDH P-256).</summary>
    public static byte[] WorkspaceAgreeStatement(string workspace, string agreePub) =>
        Encoding.UTF8.GetBytes($"delta-workspace-agree-v1\n{workspace}\n{agreePub}");

    /// <summary>What the device signs for something it seals for a workspace: everything, the wrap included.</summary>
    public static byte[] InboundStatement(InboundEnvelope e) =>
        Encoding.UTF8.GetBytes($"delta-inbound-v1\n{e.Ref}\n{e.Workspace}\n{e.Created}\n{e.By}\n{e.Nonce}\n{e.Ciphertext}\n{e.Commit}\n"
            + $"{e.Wrap.Key}\n{e.Wrap.Eph}\n{e.Wrap.Nonce}\n{e.Wrap.Wrapped}");

    private static byte[] InboundAad(string @ref, string workspace) => Encoding.UTF8.GetBytes($"delta-inbound-v1\n{@ref}\n{workspace}");

    private static byte[] InboundFileAad(string @ref) => Encoding.UTF8.GetBytes($"delta-inbound-file-v1\n{@ref}");

    /// <summary>Seals <paramref name="plaintext"/> for one workspace's receiving key, signed by the sending device.</summary>
    public static InboundEnvelope SealInbound(string @ref, string workspace, string agreePub, string by, DateTimeOffset created,
        byte[] plaintext, Func<byte[], byte[]> deviceSign)
    {
        var contentKey = RandomNumberGenerator.GetBytes(32);
        try
        {
            var nonce = RandomNumberGenerator.GetBytes(12);
            var ciphertext = Encrypt(contentKey, nonce, plaintext, InboundAad(@ref, workspace));
            var wrap = Wrap(contentKey, WorkspaceKeyId(workspace), agreePub, @ref);
            var unsigned = new InboundEnvelope(Version, @ref, workspace, created.UtcDateTime.ToString("o"), by, B64u(nonce), B64u(ciphertext),
                B64u(Commitment(contentKey)), wrap, "");
            return unsigned with { Signature = B64u(deviceSign(InboundStatement(unsigned))) };
        }
        finally
        {
            CryptographicOperations.ZeroMemory(contentKey);
        }
    }

    /// <summary>
    /// Opens what a device sealed for this workspace, after checking the device's signature (<paramref name="senderSignPub"/>:
    /// the workspace looks the device up among the approved keys itself). Null when anything is off.
    /// </summary>
    public static byte[]? OpenInbound(InboundEnvelope envelope, string senderSignPub, IDeviceKey workspaceKey)
    {
        if (envelope.V != Version || envelope.Wrap.Key != workspaceKey.KeyId || envelope.Wrap.Key != WorkspaceKeyId(envelope.Workspace)
            || !Verify(senderSignPub, InboundStatement(envelope), envelope.Signature))
        {
            return null;
        }
        byte[]? contentKey = null;
        try
        {
            var ephSpki = FromB64u(envelope.Wrap.Eph);
            var shared = workspaceKey.Agree(ephSpki);
            var kek = HKDF.DeriveKey(HashAlgorithmName.SHA256, shared, 32, ephSpki, WrapInfo(workspaceKey.KeyId, envelope.Ref));
            CryptographicOperations.ZeroMemory(shared);
            contentKey = Decrypt(kek, FromB64u(envelope.Wrap.Nonce), FromB64u(envelope.Wrap.Wrapped), []);
            CryptographicOperations.ZeroMemory(kek);
            if (contentKey is not { Length: 32 } || !CryptographicOperations.FixedTimeEquals(Commitment(contentKey), FromB64u(envelope.Commit)))
            {
                return null;
            }
            return Decrypt(contentKey, FromB64u(envelope.Nonce), FromB64u(envelope.Ciphertext), InboundAad(envelope.Ref, envelope.Workspace));
        }
        catch (Exception e) when (e is CryptographicException or FormatException or ArgumentException)
        {
            return null;
        }
        finally
        {
            if (contentKey is not null)
            {
                CryptographicOperations.ZeroMemory(contentKey);
            }
        }
    }

    /// <summary>A file sent with something sealed for a workspace: its own key and nonce go inside the sealed content.</summary>
    public static (byte[] Key, byte[] Nonce, byte[] Encrypted) EncryptInboundFile(string @ref, byte[] file)
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var nonce = RandomNumberGenerator.GetBytes(12);
        return (key, nonce, Encrypt(key, nonce, file, InboundFileAad(@ref)));
    }

    /// <summary>The file back, or null when it was changed or isn't this item's.</summary>
    public static byte[]? DecryptInboundFile(string @ref, byte[] key, byte[] nonce, byte[] encrypted) =>
        key.Length == 32 ? Decrypt(key, nonce, encrypted, InboundFileAad(@ref)) : null;

    // ---- the match key (made on a device; docs/orchestrator.md, "Structure crosses") -------------------------------------

    /// <summary>Where the match key is kept on Delta, sealed by a device for every approved device.</summary>
    public const string MatchKeyRef = "delta:match-key";

    /// <summary>The match key's id: which key, nothing of it (seal-core.js matchKeyId).</summary>
    public static string MatchKeyId(byte[] key) => B64u(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes("delta-match-key-id-v1"))[..12]);

    /// <summary>What the workspace signs for a sealed item: everything but the wraps (each device sees only its own).</summary>
    public static byte[] SealedStatement(string @ref, string workspace, string created, string expires, string nonce, string ciphertext,
        string commit) =>
        Encoding.UTF8.GetBytes($"delta-sealed-v1\n{@ref}\n{workspace}\n{created}\n{expires}\n{nonce}\n{ciphertext}\n{commit}");

    /// <summary>Bound to the ciphertext as associated data, so it can't be moved to another ref.</summary>
    private static byte[] ContentAad(string @ref, string workspace) => Encoding.UTF8.GetBytes($"delta-sealed-v1\n{@ref}\n{workspace}");

    private static byte[] WrapInfo(string keyId, string @ref) => Encoding.UTF8.GetBytes($"delta-wrap-v1\n{keyId}\n{@ref}");

    // ---- signatures ------------------------------------------------------------------------------------------------

    public static bool Verify(string signPub, byte[] data, string signature)
    {
        try
        {
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(FromB64u(signPub), out _);
            var sig = FromB64u(signature);
            return sig.Length == 64 && key.VerifyData(data, sig, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        }
        catch (Exception e) when (e is CryptographicException or FormatException or ArgumentException)
        {
            return false;
        }
    }

    // ---- sealing (a workspace) and opening (a device) ----------------------------------------------------------------

    /// <summary>A sealed item's <see cref="SealedEnvelope.Expires"/> when it never expires (its workspace keeps with no limit).</summary>
    public const string Never = "";

    /// <summary>
    /// Seals <paramref name="plaintext"/> for the given device keys (<paramref name="expires"/> null: never expires): a fresh content key encrypts it (AES-256-GCM), and is
    /// wrapped for each device with a fresh ephemeral ECDH key (HKDF-SHA256 → AES-256-GCM). The workspace signs it.
    /// </summary>
    public static SealedEnvelope Seal(string @ref, string workspace, DateTimeOffset created, DateTimeOffset? expires, byte[] plaintext,
        IEnumerable<(string KeyId, string AgreePub)> recipients, Func<byte[], byte[]> workspaceSign)
    {
        var contentKey = RandomNumberGenerator.GetBytes(32);
        try
        {
            var nonce = RandomNumberGenerator.GetBytes(12);
            var ciphertext = Encrypt(contentKey, nonce, plaintext, ContentAad(@ref, workspace));
            var commit = B64u(Commitment(contentKey));
            var (c, e) = (created.UtcDateTime.ToString("o"), expires?.UtcDateTime.ToString("o") ?? Never);
            var wraps = recipients.Select(r => Wrap(contentKey, r.KeyId, r.AgreePub, @ref)).ToList();
            var signature = workspaceSign(SealedStatement(@ref, workspace, c, e, B64u(nonce), B64u(ciphertext), commit));
            return new SealedEnvelope(Version, @ref, workspace, c, e, B64u(nonce), B64u(ciphertext), commit, B64u(signature), wraps);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(contentKey);
        }
    }

    private static SealedWrap Wrap(byte[] contentKey, string keyId, string agreePub, string @ref)
    {
        using var ephemeral = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        using var peer = ECDiffieHellman.Create();
        peer.ImportSubjectPublicKeyInfo(FromB64u(agreePub), out _);
        var ephSpki = ephemeral.ExportSubjectPublicKeyInfo();
        var shared = ephemeral.DeriveRawSecretAgreement(peer.PublicKey);
        var kek = HKDF.DeriveKey(HashAlgorithmName.SHA256, shared, 32, ephSpki, WrapInfo(keyId, @ref));
        CryptographicOperations.ZeroMemory(shared);
        var nonce = RandomNumberGenerator.GetBytes(12);
        var wrapped = Encrypt(kek, nonce, contentKey, []);
        CryptographicOperations.ZeroMemory(kek);
        return new SealedWrap(keyId, B64u(ephSpki), B64u(nonce), B64u(wrapped));
    }

    /// <summary>
    /// Opens a sealed item with this device's key, after checking the workspace's signature. Null when it isn't for this key,
    /// the signature or the key commitment is wrong, or it was changed.
    /// </summary>
    public static byte[]? Open(SealedEnvelope envelope, string workspaceSignPub, IDeviceKey key)
    {
        if (envelope.V != Version
            || !Verify(workspaceSignPub, SealedStatement(envelope.Ref, envelope.Workspace, envelope.Created, envelope.Expires, envelope.Nonce,
                envelope.Ciphertext, envelope.Commit), envelope.Signature)
            || envelope.Wraps.FirstOrDefault(w => w.Key == key.KeyId) is not { } wrap)
        {
            return null;
        }
        byte[]? contentKey = null;
        try
        {
            var ephSpki = FromB64u(wrap.Eph);
            var shared = key.Agree(ephSpki);
            var kek = HKDF.DeriveKey(HashAlgorithmName.SHA256, shared, 32, ephSpki, WrapInfo(key.KeyId, envelope.Ref));
            CryptographicOperations.ZeroMemory(shared);
            contentKey = Decrypt(kek, FromB64u(wrap.Nonce), FromB64u(wrap.Wrapped), []);
            CryptographicOperations.ZeroMemory(kek);
            if (contentKey is not { Length: 32 } || !CryptographicOperations.FixedTimeEquals(Commitment(contentKey), FromB64u(envelope.Commit)))
            {
                return null;
            }
            return Decrypt(contentKey, FromB64u(envelope.Nonce), FromB64u(envelope.Ciphertext), ContentAad(envelope.Ref, envelope.Workspace));
        }
        catch (Exception e) when (e is CryptographicException or FormatException or ArgumentException)
        {
            return null;
        }
        finally
        {
            if (contentKey is not null)
            {
                CryptographicOperations.ZeroMemory(contentKey);
            }
        }
    }

    private static byte[] Commitment(byte[] contentKey) => HMACSHA256.HashData(contentKey, CommitLabel);

    /// <summary>AES-256-GCM: ciphertext then the 16-byte tag, as WebCrypto writes it.</summary>
    private static byte[] Encrypt(byte[] key, byte[] nonce, byte[] plaintext, byte[] aad)
    {
        using var aes = new AesGcm(key, 16);
        var output = new byte[plaintext.Length + 16];
        aes.Encrypt(nonce, plaintext, output.AsSpan(0, plaintext.Length), output.AsSpan(plaintext.Length), aad);
        return output;
    }

    private static byte[]? Decrypt(byte[] key, byte[] nonce, byte[] sealedBytes, byte[] aad)
    {
        if (sealedBytes.Length < 16 || nonce.Length != 12)
        {
            return null;
        }
        using var aes = new AesGcm(key, 16);
        var plaintext = new byte[sealedBytes.Length - 16];
        try
        {
            aes.Decrypt(nonce, sealedBytes.AsSpan(0, plaintext.Length), sealedBytes.AsSpan(plaintext.Length), plaintext, aad);
            return plaintext;
        }
        catch (AuthenticationTagMismatchException)
        {
            return null;
        }
    }

    // ---- the chain of approvals ------------------------------------------------------------------------------------

    /// <summary>
    /// The keys that may see sealed content: approved by the owner, or by a key that is itself approved, with a correct
    /// signature, and not revoked. A revocation counts when the owner or an approved key signed it. The owner's key is the one
    /// each workspace pinned when it was paired, never whatever the directory says: <paramref name="ownerPub"/>.
    /// </summary>
    public static IReadOnlyList<DirectoryKey> ValidKeys(IReadOnlyList<DirectoryKey> keys, string ownerPub)
    {
        var byId = keys.Where(k => KeyId(k.AgreePub, k.SignPub) == k.KeyId).GroupBy(k => k.KeyId).ToDictionary(g => g.Key, g => g.First());
        var approved = new Dictionary<string, bool>();
        var working = new HashSet<string>();  // a chain that comes back to itself approves nothing

        bool Approved(string id)
        {
            if (approved.TryGetValue(id, out var known))
            {
                return known;
            }
            if (!byId.TryGetValue(id, out var k) || k.Approval is not { } a || !working.Add(id))
            {
                return false;
            }
            // Revoking a key doesn't undo the approvals it gave before (a new phone approved by the old one keeps working when
            // the old one is revoked). Revoking a lost device lists the keys it approved, to revoke those too.
            var signerPub = a.By == Owner ? ownerPub
                : byId.TryGetValue(a.By, out var signer) && Approved(a.By) ? signer.SignPub
                : null;
            var ok = signerPub is not null && Verify(signerPub, EnrollStatement(k.KeyId, k.AgreePub, k.SignPub, k.Name, a.At, a.By), a.Sig);
            working.Remove(id);
            return approved[id] = ok;
        }

        // A revocation counts when the owner or an approved key signed it, even one revoked itself: two keys revoking each
        // other both end, and the recovery key approves a device again.
        bool Revoked(DirectoryKey k) => k.Revocation is { } r
            && (r.By == Owner ? ownerPub : byId.TryGetValue(r.By, out var by) && Approved(r.By) ? by.SignPub : null) is { } pub
            && Verify(pub, RevokeStatement(k.KeyId, r.At, r.By), r.Sig);

        return byId.Values.Where(k => Approved(k.KeyId) && !Revoked(k)).ToList();
    }

    // ---- the owner key (the recovery key) --------------------------------------------------------------------------

    private const string Base32Alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";  // no 0/O, 1/I: it's written down by hand

    /// <summary>
    /// A new owner key. Its private half is shown once as the recovery key and never kept: it signs the first device's
    /// approval now, and later only when every device is lost.
    /// </summary>
    public static (string OwnerPub, string RecoveryKey, ECDsa Key) NewOwner()
    {
        var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var d = key.ExportParameters(true).D!;
        return (B64u(key.ExportSubjectPublicKeyInfo()), RecoveryText(d), key);
    }

    /// <summary>The 32-byte private scalar and a 2-byte check, in groups of five ("ABCDE FGHJK …").</summary>
    public static string RecoveryText(byte[] d)
    {
        var data = d.Concat(SHA256.HashData(d)[..2]).ToArray();
        var bits = new StringBuilder();
        int buffer = 0, count = 0;
        foreach (var b in data)
        {
            buffer = (buffer << 8) | b;
            count += 8;
            while (count >= 5)
            {
                bits.Append(Base32Alphabet[(buffer >> (count - 5)) & 31]);
                count -= 5;
            }
        }
        if (count > 0)
        {
            bits.Append(Base32Alphabet[(buffer << (5 - count)) & 31]);
        }
        var text = bits.ToString();
        return string.Join(' ', Enumerable.Range(0, (text.Length + 4) / 5).Select(i => text.Substring(i * 5, Math.Min(5, text.Length - i * 5))));
    }

    /// <summary>The owner key from its recovery key, checked against the owner's public key. Null when it's mistyped or not
    /// this owner's.</summary>
    public static ECDsa? FromRecovery(string recoveryKey, string ownerPub)
    {
        var text = new string(recoveryKey.ToUpperInvariant().Where(c => !char.IsWhiteSpace(c) && c != '-').ToArray())
            .Replace('0', 'O').Replace('1', 'I');
        var data = new List<byte>();
        int buffer = 0, count = 0;
        foreach (var c in text)
        {
            var v = Base32Alphabet.IndexOf(c);
            if (v < 0)
            {
                return null;
            }
            buffer = (buffer << 5) | v;
            count += 5;
            if (count >= 8)
            {
                data.Add((byte)(buffer >> (count - 8)));
                count -= 8;
            }
        }
        if (data.Count < 34)
        {
            return null;
        }
        var d = data.Take(32).ToArray();
        if (!SHA256.HashData(d)[..2].AsSpan().SequenceEqual(data.Skip(32).Take(2).ToArray()))
        {
            return null;
        }
        try
        {
            using var pub = ECDsa.Create();
            pub.ImportSubjectPublicKeyInfo(FromB64u(ownerPub), out _);
            var q = pub.ExportParameters(false).Q;
            var key = ECDsa.Create(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, D = d, Q = q });
            // Prove it: a signature that the owner's public key accepts.
            var probe = RandomNumberGenerator.GetBytes(32);
            if (!pub.VerifyData(probe, key.SignData(probe, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation),
                    HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
            {
                key.Dispose();
                return null;
            }
            return key;
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    /// <summary>An ECDSA signature in the format every statement uses (P1363, base64url).</summary>
    public static string SignWith(ECDsa key, byte[] data) =>
        B64u(key.SignData(data, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));

    /// <summary>An ECDSA signature written as DER (SEQUENCE of r and s, as Android's Keystore signs) as r‖s, 32 bytes each.</summary>
    public static byte[] DerToP1363(byte[] der)
    {
        var sequence = new System.Formats.Asn1.AsnReader(der, System.Formats.Asn1.AsnEncodingRules.DER).ReadSequence();
        var output = new byte[64];
        Fixed(sequence.ReadIntegerBytes().Span).CopyTo(output.AsSpan(0, 32));
        Fixed(sequence.ReadIntegerBytes().Span).CopyTo(output.AsSpan(32, 32));
        return output;

        static byte[] Fixed(ReadOnlySpan<byte> integer)
        {
            var trimmed = integer.TrimStart((byte)0);
            if (trimmed.Length > 32)
            {
                throw new CryptographicException("Not a P-256 signature.");
            }
            var bytes = new byte[32];
            trimmed.CopyTo(bytes.AsSpan(32 - trimmed.Length));
            return bytes;
        }
    }

    /// <summary>The time format in statements (UTC, round-trip).</summary>
    public static string Now() => DateTimeOffset.UtcNow.UtcDateTime.ToString("o");
}

/// <summary>
/// Sealed refs in text a model wrote: <c>[[work:T12]]</c>. Clients put the decrypted title there for the screen, and a
/// placeholder wherever text is spoken or goes to the watch (unless the workspace's settings allow it).
/// </summary>
public static partial class SealedRefs
{
    [System.Text.RegularExpressions.GeneratedRegex(@"\[\[([a-z0-9][a-z0-9-]{0,31}):([A-Za-z0-9_-]{1,64})\]\]")]
    public static partial System.Text.RegularExpressions.Regex Pattern();

    /// <summary>Every ref in the text ("work:T12").</summary>
    public static IEnumerable<string> In(string text) => Pattern().Matches(text).Select(m => $"{m.Groups[1].Value}:{m.Groups[2].Value}").Distinct();

    /// <summary>Each ref replaced by <paramref name="shown"/>(ref, workspace).</summary>
    public static string Replace(string text, Func<string, string, string> shown) =>
        Pattern().Replace(text, m => shown($"{m.Groups[1].Value}:{m.Groups[2].Value}", m.Groups[1].Value));

    /// <summary>"a work item": for speech and the watch.</summary>
    public static string Placeholder(string workspace) => $"a {workspace} item";
}
