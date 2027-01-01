using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Delta.Agent.Data;
using Delta.Door;
using Delta.Sealing;
using Fido2NetLib;
using Fido2NetLib.Objects;
using Microsoft.EntityFrameworkCore;

namespace Delta.Agent;

/// <summary>
/// Signing in to the website with a fingerprint, face or PIN (docs/architecture/passkeys.md), beside the password. Delta keeps
/// only public keys. A passkey is good at the address it was made at and nowhere else: that address is kept with it, never
/// taken from what a call says its host is.
/// </summary>
public sealed class Passkeys(DeltaOptions options, Accounts accounts, Outbox outbox, ILogger<Passkeys> log, TimeProvider? time = null)
{
    public static readonly TimeSpan ChallengeLifetime = TimeSpan.FromMinutes(5);
    private const int MaxNameLength = 60;

    /// <summary>What nearly every authenticator makes: ES256, and RS256 (Windows Hello on older machines).</summary>
    private static readonly COSE.Algorithm[] Algorithms = [COSE.Algorithm.ES256, COSE.Algorithm.RS256];

    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <summary>
    /// What the challenges here are made with. Behind the front door every Delta makes the same one from the door's key: a
    /// challenge is given out before anyone knows whose passkey will answer it.
    /// </summary>
    private readonly byte[] _challengeKey = DoorPlan.Load(options.InstallDirectory) is null ? RandomNumberGenerator.GetBytes(32)
        : HMACSHA256.HashData(Encoding.UTF8.GetBytes(DoorPlan.Key(options.InstallDirectory)), "delta-passkey-challenge-v1"u8);

    /// <summary>The challenges answered here. In memory, so none from before this started is taken: it might be a used one.</summary>
    private readonly ConcurrentDictionary<string, DateTimeOffset> _used = new();
    private readonly long _started = (time ?? TimeProvider.System).GetUtcNow().ToUnixTimeMilliseconds();

    /// <summary>Passkeys being made, by the browser session making them (its latest only).</summary>
    private readonly ConcurrentDictionary<long, Making> _making = new();

    private sealed record Making(string Username, byte[] Challenge, byte[] UserHandle, DateTimeOffset Expires);

    private DeltaDb Db() => DeltaDb.Open(options);

    // ---- making one --------------------------------------------------------------------------------------------------

    /// <summary>What the browser needs to make one, once the current password is right.</summary>
    public (PasskeyToMake? Make, string? Problem) Start(long session, string username, string password)
    {
        if (accounts.Verify(username, password) is not { } user)
        {
            return (null, "The current password isn't right.");
        }
        var mine = Of(user);
        // One user id for all of a person's passkeys, random: browsers and password managers keep it.
        var handle = mine.FirstOrDefault()?.UserHandle ?? RandomNumberGenerator.GetBytes(32);
        var challenge = RandomNumberGenerator.GetBytes(32);
        var now = _time.GetUtcNow();
        foreach (var (old, making) in _making)
        {
            if (making.Expires < now)
            {
                _making.TryRemove(old, out _);
            }
        }
        _making[session] = new Making(user, challenge, handle, now + ChallengeLifetime);
        return (new PasskeyToMake(SealFormat.B64u(challenge), SealFormat.B64u(handle), user, [.. Algorithms.Select(a => (int)a)],
            [.. mine.Select(p => SealFormat.B64u(p.CredentialId))], (int)ChallengeLifetime.TotalMilliseconds), null);
    }

    /// <summary>Keeps the passkey the browser made; null when it's done, else why not.</summary>
    public async Task<string?> FinishAsync(long session, PasskeyMade made, CancellationToken ct = default)
    {
        if (!_making.TryRemove(session, out var making) || making.Expires < _time.GetUtcNow())
        {
            return "That took too long. Try again.";
        }
        RegisteredPublicKeyCredential credential;
        string origin, domain;
        try
        {
            var client = SealFormat.FromB64u(made.ClientData ?? "");
            origin = Said(client, "origin");
            if (DomainOf(origin) is not { } found)
            {
                return "Passkeys need Delta's HTTPS address, with a domain name.";
            }
            domain = found;
            credential = await At(origin, domain).MakeNewCredentialAsync(new MakeNewCredentialParams
            {
                AttestationResponse = new AuthenticatorAttestationRawResponse
                {
                    Id = made.Id, RawId = SealFormat.FromB64u(made.Id ?? ""), Type = PublicKeyCredentialType.PublicKey,
                    Response = new() { AttestationObject = SealFormat.FromB64u(made.Attestation ?? ""), ClientDataJson = client },
                },
                OriginalOptions = new CredentialCreateOptions
                {
                    Rp = new PublicKeyCredentialRpEntity(domain, "Delta", null),
                    User = new Fido2User { Id = making.UserHandle, Name = making.Username, DisplayName = making.Username },
                    Challenge = making.Challenge,
                    PubKeyCredParams = [.. Algorithms.Select(a => new PubKeyCredParam(a, PublicKeyCredentialType.PublicKey))],
                    Attestation = AttestationConveyancePreference.None,
                    AuthenticatorSelection = new AuthenticatorSelection
                    {
                        ResidentKey = ResidentKeyRequirement.Required, UserVerification = UserVerificationRequirement.Required,
                    },
                },
                IsCredentialIdUniqueToUserCallback = async (asked, token) =>
                {
                    using var here = Db();
                    return !await here.Passkeys.AnyAsync(p => p.CredentialId == asked.CredentialId, token);
                },
            }, ct);
        }
        catch (Exception ex) when (IsBad(ex))
        {
            log.LogWarning("A new passkey didn't check out: {Problem}", ex.Message);
            return "That passkey didn't check out, so it wasn't added. Try again.";
        }
        var name = Named(made.Name) ?? "Passkey";
        using (var db = Db())
        {
            var account = await db.Accounts.Where(a => a.Username == making.Username).Select(a => a.Id).FirstAsync(ct);
            db.Passkeys.Add(new Passkey
            {
                AccountId = account, CredentialId = credential.Id, PublicKey = credential.PublicKey, UserHandle = making.UserHandle, Name = name,
                Origin = origin, Domain = domain, Counter = credential.SignCount, Synced = credential.IsBackedUp, Created = _time.GetUtcNow(),
            });
            await db.SaveChangesAsync(ct);
        }
        log.LogInformation("{User} added a passkey, \"{Name}\", for {Domain}.", making.Username, name, domain);
        outbox.Add(NotificationKind.Alert, "A passkey was added to your Delta account", $"\"{name}\" can now sign in to Delta's website as you. "
            + "If that wasn't you, remove it on the website (Settings → Devices and security) and change your password.", "delta-passkey");
        return null;
    }

    // ---- signing in --------------------------------------------------------------------------------------------------

    /// <summary>A challenge for signing in: when it was made and random bytes, with a code only this install's Deltas can make.</summary>
    public string Challenge()
    {
        var challenge = new byte[56];
        BitConverter.TryWriteBytes(challenge, _time.GetUtcNow().ToUnixTimeMilliseconds());
        RandomNumberGenerator.Fill(challenge.AsSpan(8, 16));
        HMACSHA256.HashData(_challengeKey, challenge.AsSpan(0, 24), challenge.AsSpan(24));
        return SealFormat.B64u(challenge);
    }

    /// <summary>Whether it's a challenge from here, new enough, and not used before; from now on it's used.</summary>
    private bool Take(byte[] challenge)
    {
        if (challenge.Length != 56 || !CryptographicOperations.FixedTimeEquals(HMACSHA256.HashData(_challengeKey, challenge.AsSpan(0, 24)), challenge.AsSpan(24)))
        {
            return false;
        }
        var now = _time.GetUtcNow();
        var made = BitConverter.ToInt64(challenge);
        var expires = DateTimeOffset.FromUnixTimeMilliseconds(made) + ChallengeLifetime;
        foreach (var (old, until) in _used)
        {
            if (until < now)
            {
                _used.TryRemove(old, out _);
            }
        }
        return made >= _started && expires >= now && _used.TryAdd(SealFormat.B64u(challenge), expires);
    }

    /// <summary>The username the passkey signs in as, or null when it doesn't.</summary>
    public async Task<string?> SignInAsync(PasskeyAnswer answer, CancellationToken ct = default)
    {
        try
        {
            var client = SealFormat.FromB64u(answer.ClientData ?? "");
            var challenge = SealFormat.FromB64u(Said(client, "challenge"));
            if (!Take(challenge))
            {
                return null;
            }
            var id = SealFormat.FromB64u(answer.Id ?? "");
            var handle = SealFormat.FromB64u(answer.UserHandle ?? "");
            using var db = Db();
            if (await db.Passkeys.FirstOrDefaultAsync(p => p.CredentialId == id, ct) is not { } passkey
                || !CryptographicOperations.FixedTimeEquals(handle, passkey.UserHandle))
            {
                return null;
            }
            var result = await At(passkey.Origin, passkey.Domain).MakeAssertionAsync(new MakeAssertionParams
            {
                AssertionResponse = new AuthenticatorAssertionRawResponse
                {
                    Id = answer.Id, RawId = id, Type = PublicKeyCredentialType.PublicKey,
                    Response = new()
                    {
                        AuthenticatorData = SealFormat.FromB64u(answer.AuthenticatorData ?? ""), ClientDataJson = client,
                        Signature = SealFormat.FromB64u(answer.Signature ?? ""), UserHandle = handle,
                    },
                },
                OriginalOptions = new AssertionOptions { Challenge = challenge, RpId = passkey.Domain, UserVerification = UserVerificationRequirement.Required },
                StoredPublicKey = passkey.PublicKey,
                StoredSignatureCounter = 0,  // looked at below: a synced passkey's count is often 0, or another device's
                IsUserHandleOwnerOfCredentialIdCallback = (_, _) => Task.FromResult(true),  // checked above
            }, ct);
            if (passkey.Counter > 0 && result.SignCount <= passkey.Counter)
            {
                log.LogWarning("Passkey \"{Name}\" counted {Now} after {Before}: it may have been copied.", passkey.Name, result.SignCount, passkey.Counter);
            }
            (passkey.Counter, passkey.Synced, passkey.LastUsed) = (result.SignCount, result.IsBackedUp, _time.GetUtcNow());
            await db.SaveChangesAsync(ct);
            return await db.Accounts.Where(a => a.Id == passkey.AccountId).Select(a => a.Username).FirstOrDefaultAsync(ct);
        }
        catch (Exception ex) when (IsBad(ex))
        {
            log.LogWarning("A passkey sign-in didn't check out: {Problem}", ex.Message);
            return null;
        }
    }

    // ---- looking after them ------------------------------------------------------------------------------------------

    /// <summary>Whether it's one of the passkeys here, by its id: what the front door asks to know whose sign-in it is.</summary>
    public bool Has(string? id)
    {
        try
        {
            var asked = SealFormat.FromB64u(id ?? "");
            using var db = Db();
            return db.Passkeys.Any(p => p.CredentialId == asked);
        }
        catch (FormatException)
        {
            return false;
        }
    }

    public IReadOnlyList<Passkey> Of(string username)
    {
        using var db = Db();
        return [.. Theirs(db, username).AsNoTracking().OrderBy(p => p.Id)];
    }

    /// <summary>False when it isn't theirs.</summary>
    public bool Rename(string username, long id, string? name, out string? problem)
    {
        var named = Named(name);
        problem = named is null ? $"A name of 1 to {MaxNameLength} characters." : null;
        using var db = Db();
        var it = Theirs(db, username).Where(p => p.Id == id);
        return named is null ? it.Any() : it.ExecuteUpdate(s => s.SetProperty(p => p.Name, named)) == 1;
    }

    /// <summary>It stops signing in at once. False when it isn't theirs.</summary>
    public bool Remove(string username, long id)
    {
        using var db = Db();
        return Theirs(db, username).Where(p => p.Id == id).ExecuteDelete() == 1;
    }

    // ---- helpers -----------------------------------------------------------------------------------------------------

    private static IQueryable<Passkey> Theirs(DeltaDb db, string username) =>
        db.Passkeys.Where(p => db.Accounts.Any(a => a.Id == p.AccountId && a.Username == username));

    private static string? Named(string? name) => name?.Trim() is { Length: > 0 and <= MaxNameLength } named ? named : null;

    /// <summary>What the browser signed over says (its client data): the page's origin, or the challenge.</summary>
    private static string Said(byte[] clientData, string what)
    {
        using var json = JsonDocument.Parse(clientData);
        return json.RootElement.GetProperty(what).GetString() ?? "";
    }

    /// <summary>The domain a passkey made at this address is for; null where browsers don't allow one.</summary>
    private static string? DomainOf(string origin) =>
        Uri.TryCreate(origin, UriKind.Absolute, out var uri) && uri.HostNameType == UriHostNameType.Dns
        && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp && uri.Host == "localhost") ? uri.Host : null;

    private static Fido2 At(string origin, string domain) =>
        new(new Fido2Configuration { RPID = domain, RPName = "Delta", Origins = new HashSet<string> { origin } }, null);

    /// <summary>What a passkey that's wrong, or isn't one, throws.</summary>
    private static bool IsBad(Exception ex) => ex is Fido2VerificationException or JsonException or FormatException or KeyNotFoundException
        or InvalidOperationException or ArgumentException or CryptographicException or System.Formats.Cbor.CborContentException or IndexOutOfRangeException;
}

/// <summary>What the browser makes a passkey from (navigator.credentials.create). Bytes are base64url.</summary>
public sealed record PasskeyToMake(string Challenge, string UserHandle, string Username, int[] Algorithms, string[] Have, int Timeout);

/// <summary>A passkey the browser made.</summary>
public sealed record PasskeyMade(string? Id, string? ClientData, string? Attestation, string? Name);

/// <summary>A challenge signed with a passkey.</summary>
public sealed record PasskeyAnswer(string? Id, string? ClientData, string? AuthenticatorData, string? Signature, string? UserHandle, string? Browser);
