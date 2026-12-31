using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Delta.Agent.Data;
using Microsoft.EntityFrameworkCore;

namespace Delta.Agent;

/// <summary>A device paired with Delta (the phone app, a tablet...). Kind: "phone" or another client type.</summary>
/// <param name="Who">Whose it is: yours, or (Guest) a shared one, where whoever asks is a guest until you claim it (<see cref="Bodies"/>).</param>
public sealed record PairedDevice(long Id, string Name, string Kind, DateTimeOffset Paired, DateTimeOffset? LastSeen, string PairedBy,
    Who Who = Who.Guest);

/// <summary>Why a pairing attempt failed, or the new device's token (shown to the device once, stored only as a hash).</summary>
public sealed record PairResult(PairedDevice? Device, string? Token, string? Error);

/// <summary>
/// The devices allowed to use Delta. A device (the phone app...) pairs once with a short-lived code and gets
/// its own random token; Delta keeps only the token's hash. Codes come only from Delta's website, signed in
/// with the admin account (Settings → Pair a new device; a workspace: Settings → Workspaces → Add a workspace). The website's own sign-ins are kept here too, as
/// <see cref="SessionKind"/> devices: they're what may pair, see and remove devices. Removing a device stops
/// its token at once. Delta is the only thing that talks to Home Assistant and the other services: devices
/// never hold those credentials.
/// </summary>
public sealed class Devices
{
    public const string TokenPrefix = Door.PersonId.TokenPrefix;
    public static readonly TimeSpan CodeLifetime = TimeSpan.FromMinutes(10);

    /// <summary>A browser signed in to Delta's website with the admin account.</summary>
    public const string SessionKind = "session";

    /// <summary>A workspace (docs/workspaces.md): it may call only the /api/spoke endpoints.</summary>
    public const string WorkspaceKind = "workspace";

    /// <summary>
    /// An old phone or tablet left in a room, running the app in room mode (docs/presence.md). Its name is the room's. Shared,
    /// like a voice device: whoever asks there is a guest until you claim it.
    /// </summary>
    public const string RoomKind = "room";

    /// <summary>A computer running the desktop app (desktop/): one person's, like a phone.</summary>
    public const string ComputerKind = "pc";

    private const string ComputerPrefix = "Delta on ";

    /// <summary>What a computer is called when it pairs: Delta, on that computer ("Delta on WORK-LAPTOP").</summary>
    public static string ComputerName(string name) => name.StartsWith(ComputerPrefix, StringComparison.OrdinalIgnoreCase) ? name : ComputerPrefix + name;

    /// <summary>Whether a device of this kind is one person's own (the user's): it may see and manage the others.</summary>
    public static bool Own(string kind) => OwnKinds.Contains(kind);

    /// <summary>The kinds that are one person's, so whoever uses one is you. Any other kind is shared: guests until claimed.</summary>
    private static readonly HashSet<string> OwnKinds = new(StringComparer.Ordinal) { "phone", "tablet", ComputerKind, SessionKind };

    /// <summary>Whose a device of this kind is when it pairs.</summary>
    public static Who WhoseKind(string kind) => OwnKinds.Contains(kind) ? Who.Owner : Who.Guest;

    /// <summary>What a workspace's pairing is called: set by Delta from the code, so it says which workspace the pairing may be.</summary>
    public static string WorkspaceDeviceName(string workspace) => $"Workspace {workspace}";

    /// <summary>A website sign-in ends after this long unused (signing in again starts a new one).</summary>
    public static readonly TimeSpan SessionIdle = TimeSpan.FromDays(30);

    /// <summary>Wrong codes (from anywhere) before every outstanding code is cancelled.</summary>
    private const int MaxWrongCodes = 10;

    private static readonly TimeSpan SeenEvery = TimeSpan.FromMinutes(1);

    private readonly DeltaOptions _options;
    private readonly Lock _gate = new();
    private readonly ILogger<Devices> _log;
    private readonly ConcurrentDictionary<string, PairedDevice> _byHash = new();
    private readonly ConcurrentDictionary<long, DateTimeOffset> _seenWritten = new();
    private int _wrongCodes;

    public Devices(DeltaOptions options, ILogger<Devices> log)
    {
        _options = options;
        _log = log;
        using var db = Db();
        foreach (var device in db.Devices.AsNoTracking().Where(d => d.Revoked == null))
        {
            _byHash[device.TokenHash] = device.ToDevice();
        }
    }

    private DeltaDb Db() => DeltaDb.Open(_options);

    /// <summary>The paired device this token belongs to, or null (unknown, removed, or not a device token).</summary>
    public PairedDevice? Authenticate(string token)
    {
        if (!token.StartsWith(TokenPrefix, StringComparison.Ordinal) || !_byHash.TryGetValue(Hash(token), out var device))
        {
            return null;
        }
        var now = DateTimeOffset.UtcNow;
        if (device.Kind == SessionKind && now - (_seenWritten.TryGetValue(device.Id, out var seen) ? seen : device.LastSeen ?? device.Paired) > SessionIdle)
        {
            Revoke(device.Id);  // a website sign-in left unused for a month
            return null;
        }
        if (!_seenWritten.TryGetValue(device.Id, out var written) || now - written > SeenEvery)
        {
            _seenWritten[device.Id] = now;
            using var db = Db();
            if (db.Devices.Where(d => d.Id == device.Id && d.Revoked == null).ExecuteUpdate(s => s.SetProperty(d => d.LastSeen, now)) == 0)
            {
                _byHash.TryRemove(Hash(token), out _);  // removed by another process (reset-password on the server's console)
                return null;
            }
        }
        return device;
    }

    /// <summary>A new six-digit code, valid for <see cref="CodeLifetime"/> and good for one device, or for one workspace.</summary>
    /// <param name="createdBy">Who asked for it: "server" or the name of the paired device.</param>
    /// <param name="workspace">For a workspace (Settings → Workspaces): only that workspace can pair with it, and only it.</param>
    public (string Code, DateTimeOffset Expires) NewCode(string createdBy, string? workspace = null)
    {
        var code = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6", CultureInfo.InvariantCulture);
        var now = DateTimeOffset.UtcNow;
        var expires = now + CodeLifetime;
        var hash = Hash(Normalize(code));
        lock (_gate)
        {
            using var db = Db();
            db.PairingCodes.Where(c => c.Expires < now || c.CodeHash == hash).ExecuteDelete();
            db.PairingCodes.Add(new PairingCode { CodeHash = hash, Created = now, Expires = expires, CreatedBy = createdBy, Workspace = workspace });
            db.SaveChanges();
        }
        _log.LogInformation("Pairing code made by {By}{For}, valid until {Expires:t}.", createdBy, workspace is null ? "" : $" for the {workspace} workspace",
            expires.ToLocalTime());
        return (code, expires);
    }

    /// <summary>
    /// Trades a code for a token. The code is used up either way it goes well; after
    /// <see cref="MaxWrongCodes"/> wrong ones every outstanding code is cancelled, so guessing doesn't pay.
    /// </summary>
    public PairResult Pair(string code, string name, string kind)
    {
        name = string.IsNullOrWhiteSpace(name) ? "Device" : name.Trim()[..Math.Min(name.Trim().Length, 60)];
        kind = string.IsNullOrWhiteSpace(kind) ? "phone" : kind.Trim().ToLowerInvariant()[..Math.Min(kind.Trim().Length, 20)];
        if (kind is SessionKind or "browser")
        {
            return new PairResult(null, null, "Browsers sign in to Delta's website with the account instead.");
        }
        var now = DateTimeOffset.UtcNow;
        var hash = Hash(Normalize(code));
        lock (_gate)
        {
            using var db = Db();
            if (db.PairingCodes.AsNoTracking().FirstOrDefault(c => c.CodeHash == hash && c.Expires >= now) is not { } found)
            {
                if (++_wrongCodes >= MaxWrongCodes)
                {
                    _wrongCodes = 0;
                    db.PairingCodes.ExecuteDelete();
                    _log.LogWarning("{Count} wrong pairing codes: cancelled every outstanding code. Make a new one.", MaxWrongCodes);
                }
                return new PairResult(null, null, "That code isn't valid (wrong, used or expired). Make a new one.");
            }
            _wrongCodes = 0;
            var workspace = found.Workspace;
            // A workspace pairs only with a code made for it by name, and a device only with a device's code (the code stays usable).
            if (workspace is null && kind == WorkspaceKind)
            {
                return new PairResult(null, null, "That's a code for a device. Make one for the workspace: Settings → Add a workspace.");
            }
            if (workspace is not null)
            {
                if (kind != WorkspaceKind)
                {
                    return new PairResult(null, null, $"That code is for the {workspace} workspace. Make one for a device: Settings → Devices and encryption → Pair a new device.");
                }
                if (name != workspace && name != WorkspaceDeviceName(workspace))
                {
                    return new PairResult(null, null, $"That code is for the {workspace} workspace, not this one. Make one for this workspace by its name.");
                }
                name = WorkspaceDeviceName(workspace);
            }
            // A shared device is the house's: it's paired once, with the Delta that answers guests (docs/architecture/household.md).
            if (kind != WorkspaceKind && WhoseKind(kind) != Who.Owner && !_options.RunsInstall)
            {
                return new PairResult(null, null, "A device everyone at home uses is paired by whoever runs Delta here. Ask them for a code.");
            }
            db.PairingCodes.Where(c => c.CodeHash == hash).ExecuteDelete();
            if (kind == ComputerKind)
            {
                name = ComputerName(name)[..Math.Min(ComputerName(name).Length, 60)];
            }
            var (device, token) = Add(db, name, kind, found.CreatedBy);
            _log.LogInformation("Paired {Kind} \"{Name}\" (device {Id}, code from {By}).", kind, name, device.Id, found.CreatedBy);
            return new PairResult(device, token, null);
        }
    }

    /// <summary>A website sign-in with the admin account: its own token, for the browser's cookie.</summary>
    public (PairedDevice Device, string Token) CreateSession(string browser, string username)
    {
        var name = string.IsNullOrWhiteSpace(browser) ? "Browser" : browser.Trim()[..Math.Min(browser.Trim().Length, 60)];
        lock (_gate)
        {
            using var db = Db();
            var session = Add(db, name, SessionKind, username);
            _log.LogInformation("{User} signed in to the website from {Browser} (session {Id}).", username, name, session.Device.Id);
            return session;
        }
    }

    private (PairedDevice Device, string Token) Add(DeltaDb db, string name, string kind, string pairedBy)
    {
        var token = TokenPrefix + Door.PersonId.Prefix(_options.Person) + Base64Url(RandomNumberGenerator.GetBytes(32));
        var stored = new StoredDevice
        {
            Name = name, Kind = kind, TokenHash = Hash(token), Paired = DateTimeOffset.UtcNow, PairedBy = pairedBy, Person = WhoseKind(kind),
        };
        db.Devices.Add(stored);
        db.SaveChanges();
        var device = stored.ToDevice();
        _byHash[stored.TokenHash] = device;
        return (device, token);
    }

    /// <summary>Every paired device (not removed ones), oldest first.</summary>
    public IReadOnlyList<PairedDevice> List()
    {
        using var db = Db();
        return [.. db.Devices.AsNoTracking().Where(d => d.Revoked == null).OrderBy(d => d.Id).AsEnumerable().Select(d => d.ToDevice())];
    }

    /// <summary>
    /// Names a device as the user wants it (1 to 60 characters); kept from then on, also over the names Delta gives. Null when
    /// it's not there (removed, or a workspace: its pairing is named after it), else the problem with the name or none.
    /// </summary>
    public string? Rename(long id, string? name, out bool found)
    {
        found = false;
        var named = (name ?? "").Trim();
        if (named.Length is 0 or > 60)
        {
            found = List().Any(d => d.Id == id && d.Kind != WorkspaceKind);
            return "A name of 1 to 60 characters.";
        }
        lock (_gate)
        {
            using (var db = Db())
            {
                var now = DateTimeOffset.UtcNow;
                found = db.Devices.Where(d => d.Id == id && d.Revoked == null && d.Kind != WorkspaceKind)
                    .ExecuteUpdate(s => s.SetProperty(d => d.Name, named).SetProperty(d => d.Named, now)) > 0;
            }
            if (found)
            {
                foreach (var (hash, device) in _byHash)
                {
                    if (device.Id == id)
                    {
                        _byHash[hash] = device with { Name = named };
                    }
                }
                _log.LogInformation("Device {Id} renamed \"{Name}\".", id, named);
            }
            return null;
        }
    }

    /// <summary>Unpairs a device: its token stops working at once.</summary>
    public bool Revoke(long id)
    {
        lock (_gate)
        {
            using var db = Db();
            var now = DateTimeOffset.UtcNow;
            if (db.Devices.Where(d => d.Id == id && d.Revoked == null).ExecuteUpdate(s => s.SetProperty(d => d.Revoked, now)) == 0)
            {
                return false;
            }
            foreach (var (hash, device) in _byHash)
            {
                if (device.Id == id)
                {
                    _byHash.TryRemove(hash, out _);
                }
            }
        }
        _log.LogInformation("Device {Id} unpaired.", id);
        return true;
    }

    /// <summary>Signs every browser out; how many there were.</summary>
    public int EndSessions() => List().Count(d => d.Kind == SessionKind && Revoke(d.Id));

    // ---- helpers --------------------------------------------------------------------------

    /// <summary>Codes may be typed with spaces or a dash ("123 456").</summary>
    private static string Normalize(string code) => new(code.Where(char.IsAsciiDigit).ToArray());

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
