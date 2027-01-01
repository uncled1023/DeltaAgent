namespace Delta.Agent;

/// <summary>A shared body (docs/presence.md): a voice device, or whoever is using Home Assistant's own app.</summary>
/// <param name="Key">The paired device it comes through, and its own id there ("5:assist_satellite.kitchen").</param>
/// <param name="Claimable">False when it didn't say which one it is: claiming it would claim them all.</param>
/// <param name="LastAsked">Null: not since Delta started.</param>
/// <param name="Yours">Why whoever asks there is you: "mine" (it always is), "claimed", or "alone" (you're the only one home). Null: they're a guest.</param>
/// <param name="InRoom">It's a voice device in a room of the house, so whoever speaks to it is home.</param>
/// <param name="Claimed">When you said it's you there.</param>
/// <param name="Taken">Someone else at home was using it when it was last asked something.</param>
/// <param name="AlwaysOf">Who else has it as always theirs.</param>
public sealed record SharedBody(string Key, string Name, DateTimeOffset? LastAsked, DateTimeOffset? ClaimedUntil, bool Claimable, string? Yours = null,
    bool InRoom = false, DateTimeOffset? Claimed = null, bool Taken = false, string? AlwaysOf = null);

/// <summary>
/// The shared bodies heard from since Delta started, and which of them you've claimed. A shared body is nobody's: whoever
/// speaks to it is a guest, until you say "it's me" from a device of your own (its notification's button, or the website).
/// The claim ends when the conversation does: <see cref="QuietFor"/> without a question. Claims are kept in memory only: a
/// restart ends them.
/// <para>Without a tap, one is yours when you made it always yours (a private room), or while you're the only one home
/// (<see cref="AtHome"/>; only voice devices in a room, and the app's room devices on the home network, since Home Assistant's
/// app may be used from anywhere).</para>
/// <para>When others at home have a Delta of their own, each Delta keeps this for its own person, and hears from the front
/// door of every question asked at one (<see cref="Delta.Door.Rooms"/>).</para>
/// </summary>
public sealed class Bodies(Outbox outbox, ILogger<Bodies> log, TimeProvider? time = null, DeltaOptions? options = null, DeltaSettings? settings = null,
    AtHome? home = null)
{
    public const string Mine = "mine", Claimed = "claimed", Alone = "alone";

    /// <summary>Home Assistant's voice devices are these entities; its app and other callers aren't.</summary>
    private const string VoiceDevice = "assist_satellite.";

    /// <summary>The notification button that claims one, and what its subject starts with.</summary>
    public const string ClaimAction = "claim";
    public const string SubjectPrefix = "body:";

    /// <summary>A claim ends after this long without a question there.</summary>
    public static readonly TimeSpan QuietFor = TimeSpan.FromMinutes(5);

    /// <summary>Your phone is asked about the same body at most this often, and this many times a day in all: a guest can't fill it.</summary>
    public static readonly TimeSpan AskAgainAfter = TimeSpan.FromMinutes(10);
    public const int MostAsksADay = 10;

    private const int MostKept = 50;

    private sealed class Entry
    {
        public required string Key { get; init; }
        public required string Name { get; set; }
        public required bool Claimable { get; init; }
        public bool InRoom { get; set; }
        public DateTimeOffset LastAsked { get; set; }
        public DateTimeOffset? ClaimedUntil { get; set; }
        public DateTimeOffset? Claimed { get; set; }
        public DateTimeOffset? TakenUntil { get; set; }
        public string? AlwaysOf { get; set; }
        public DateTimeOffset? OwnerAsked { get; set; }
    }

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Dictionary<string, Entry> _known = new(StringComparer.Ordinal);
    private readonly List<DateTimeOffset> _asks = [];
    private readonly Lock _gate = new();

    /// <summary>Someone asked something there: which body it is, and whether they're you (<see cref="SharedBody.Yours"/>).</summary>
    /// <param name="fromHome">The call came from the home network (<see cref="DeviceAuth.IsFromHome"/>).</param>
    public async Task<SharedBody> AskedAsync(PairedDevice device, string? id, string? name, string? area, CancellationToken ct, bool fromHome = false)
    {
        var body = Heard(device, id, name, area, fromHome);
        return body is { Yours: null, InRoom: true } && options is { OnlyMeHome: true, GuestsOver: false } && home is not null
            && (await home.NowAsync(ct)).Alone ? body with { Yours = Alone } : body;
    }

    /// <summary>Someone asked something there. While it's claimed, that keeps the claim going.</summary>
    /// <param name="id">Which body it is, as the paired device says (a satellite's entity id).</param>
    /// <param name="name">What to call it; else its room, else the paired device's name.</param>
    public SharedBody Heard(PairedDevice device, string? id, string? name, string? area, bool fromHome = false)
    {
        var isRoom = device.Kind == Devices.RoomKind;
        if (isRoom)
        {
            (name, area) = (device.Name, device.Name);  // one device, one room: the one it was paired for
        }
        var own = Own(device, id, area);
        var key = $"{device.Id}:{own}";
        var shown = Quarantine.Clip(area, 60) is { Length: > 0 } room ? room : Quarantine.Clip(name, 60) is { Length: > 0 } n ? n : device.Name;
        var now = _time.GetUtcNow();
        lock (_gate)
        {
            if (!_known.TryGetValue(key, out var body))
            {
                if (_known.Count >= MostKept)
                {
                    _known.Remove(_known.Values.MinBy(b => b.LastAsked)!.Key);
                }
                body = _known[key] = new Entry { Key = key, Name = shown, Claimable = own.Length > 0 };
            }
            body.Name = shown;
            body.LastAsked = now;
            (body.TakenUntil, body.AlwaysOf) = (null, null);  // said again when it still is
            body.InRoom = isRoom ? fromHome : own.StartsWith(VoiceDevice, StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(area);
            if (body.ClaimedUntil is { } until)
            {
                body.ClaimedUntil = until > now ? now + QuietFor : null;
            }
            return Shown(body, now);
        }
    }

    /// <summary>Its key (<see cref="SharedBody.Key"/>).</summary>
    public static string KeyOf(PairedDevice device, string? id, string? area) => $"{device.Id}:{Own(device, id, area)}";

    /// <summary>Which one it is behind its paired device. With no id of its own, its room tells it apart from the others.</summary>
    private static string Own(PairedDevice device, string? id, string? area) =>
        device.Kind == Devices.RoomKind ? Devices.RoomKind : Clean(id is { Length: > 0 } ? id : area);

    /// <summary>It's you there. False when it isn't known (any more), or can't be told from the others.</summary>
    public bool Claim(string key)
    {
        lock (_gate)
        {
            if (!_known.TryGetValue(key, out var body) || !body.Claimable)
            {
                return false;
            }
            body.Claimed = _time.GetUtcNow();
            body.ClaimedUntil = body.Claimed + QuietFor;
            (body.TakenUntil, body.OwnerAsked) = (null, null);
            log.LogInformation("{Body} is claimed until it's quiet for {Minutes} minutes.", body.Name, QuietFor.TotalMinutes);
            return true;
        }
    }

    /// <summary>The same from a notification's button, whose subject is "body:" and the key.</summary>
    public bool ClaimSubject(string? subject) =>
        subject is not null && subject.StartsWith(SubjectPrefix, StringComparison.Ordinal) && Claim(subject[SubjectPrefix.Length..]);

    /// <summary>Someone else at home is asking there, so it isn't you.</summary>
    /// <param name="alwaysOf">Whose it always is, when that's why.</param>
    public void Taken(string key, string? alwaysOf)
    {
        lock (_gate)
        {
            if (_known.TryGetValue(key, out var body))
            {
                (body.ClaimedUntil, body.TakenUntil, body.AlwaysOf) = (null, _time.GetUtcNow() + QuietFor, alwaysOf);
            }
        }
    }

    /// <summary>Who else has it as always theirs, if anyone.</summary>
    public string? AlwaysOf(string key)
    {
        lock (_gate)
        {
            return _known.GetValueOrDefault(key)?.AlwaysOf;
        }
    }

    public bool Claimable(string key)
    {
        lock (_gate)
        {
            return _known.GetValueOrDefault(key)?.Claimable == true;
        }
    }

    /// <summary>It's nobody's again.</summary>
    public bool Release(string key)
    {
        lock (_gate)
        {
            if (!_known.TryGetValue(key, out var body) || body.ClaimedUntil is null)
            {
                return false;
            }
            body.ClaimedUntil = null;
            return true;
        }
    }

    /// <summary>It's always yours from now on, or no more. False when it isn't known, or can't be told from the others.</summary>
    public bool SetMine(string key, bool on)
    {
        if (settings is null)
        {
            return false;
        }
        if (!on)
        {
            var was = options?.MyBodies.ContainsKey(key) == true;
            settings.SetMyBody(key, null);
            return was;
        }
        string name;
        lock (_gate)
        {
            if (!_known.TryGetValue(key, out var body) || !body.Claimable)
            {
                return false;
            }
            name = body.Name;
        }
        settings.SetMyBody(key, name);
        log.LogInformation("{Body} is always the user's from now on.", name);
        return true;
    }

    /// <summary>Every one heard from since Delta started, the latest first, then the rest of those that are always yours.</summary>
    public IReadOnlyList<SharedBody> Known()
    {
        var now = _time.GetUtcNow();
        lock (_gate)
        {
            return [.. _known.Values.OrderByDescending(b => b.LastAsked).Select(b => Shown(b, now)),
                .. (options?.MyBodies ?? new Dictionary<string, string>()).Where(m => !_known.ContainsKey(m.Key))
                    .Select(m => new SharedBody(m.Key, m.Value, null, null, true, Mine))];
        }
    }

    /// <summary>
    /// Asks your phone whether it's you there: a quiet notification (it answers something just said to Delta, so it isn't one
    /// of the day's interruptions) with "It's me". Returns what the model is told.
    /// </summary>
    public string AskOwner(string key) => Ask(key).Say;

    /// <summary>The same, and whether the phone was asked (now, or a moment ago).</summary>
    public (bool Asked, string Say) Ask(string key)
    {
        string name;
        var now = _time.GetUtcNow();
        lock (_gate)
        {
            if (!_known.TryGetValue(key, out var body) || !body.Claimable)
            {
                return (false, "This device can't be claimed: they have to ask on their own phone instead.");
            }
            if (body.OwnerAsked is { } last && now - last < AskAgainAfter)
            {
                return (true, "The owner's phone was asked a moment ago. If it's them, they tap \"It's me\" there and ask again.");
            }
            _asks.RemoveAll(a => now - a > TimeSpan.FromDays(1));
            if (_asks.Count >= MostAsksADay)
            {
                return (false, "The owner's phone has been asked too often today. If it's them, they can claim this device on Delta's website, under Settings, Devices and security.");
            }
            _asks.Add(now);
            body.OwnerAsked = now;
            name = body.Name;
        }
        var subject = SubjectPrefix + key;
        outbox.Add(NotificationKind.Alert, $"Is that you? ({name})",
            "Someone there asked for something only you can have. Tap It's me, then ask again.",
            $"delta-{subject}", subject: subject, actions: [new NoticeAction(ClaimAction, "It's me", subject)]);
        return (true, "The owner's phone was asked. If it's them, they tap \"It's me\" there and ask again.");
    }

    private SharedBody Shown(Entry b, DateTimeOffset now)
    {
        var claimed = b.ClaimedUntil > now ? b.ClaimedUntil : null;
        return new(b.Key, b.Name, b.LastAsked, claimed, b.Claimable,
            options?.MyBodies.ContainsKey(b.Key) == true ? Mine : claimed is not null ? Claimed : null, b.InRoom,
            claimed is not null ? b.Claimed : null, b.TakenUntil > now, b.AlwaysOf);
    }

    /// <summary>An id that's safe in a key and a button's subject (subjects are joined with commas).</summary>
    private static string Clean(string? id) =>
        new([.. (id ?? "").Trim().ToLowerInvariant().Take(80).Select(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' ? c : '_')]);
}
