using System.Text.Json.Nodes;

namespace Delta.Phone.WatchLink;

/// <summary>A watch paired with this phone.</summary>
public sealed record PairedWatch(long DeviceId, string Name, DateTimeOffset Paired);

/// <summary>A watch asking to pair: the code it shows, to compare with the one on the phone.</summary>
public sealed record WatchPairRequest(long DeviceId, string DeviceName, string Code);

/// <summary>Why a message from a watch was turned down.</summary>
public enum WatchCheck
{
    Ok,
    /// <summary>The phone doesn't know this watch (never paired, or forgotten here).</summary>
    NotPaired,
    /// <summary>Signed with another key (paired with another phone, or reinstalled) or changed on the way.</summary>
    BadSignature,
    /// <summary>A message the phone already had (or an older one).</summary>
    Replayed,
}

/// <summary>
/// The watches paired with this phone (Settings → Watch). Pairing: the user opens a pairing window on
/// the phone, presses START on the unpaired watch, and confirms that both show the same code; the phone
/// then makes a random key and hands it to the watch. From then on every message both ways is signed with
/// that key (<see cref="WatchSignature"/>), and the phone ignores watches it hasn't paired. Keys live in
/// SecureStorage; the message counters in Preferences.
/// </summary>
public sealed class WatchPairing
{
    private const string StoreKey = "watchKeys";
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(2);

    private readonly Lock _gate = new();
    private Dictionary<long, (byte[] Key, PairedWatch Watch)>? _watches;
    private DateTime _pairingUntil = DateTime.MinValue;

    /// <summary>A watch asked to pair while the pairing window was open (raised on a background thread).</summary>
    public event Action<WatchPairRequest>? PairRequested;

    public bool IsPairingOpen => DateTime.UtcNow < _pairingUntil && PairRequested is not null;

    /// <summary>Opens the pairing window for two minutes (the Settings page listens meanwhile).</summary>
    public void OpenPairing() => _pairingUntil = DateTime.UtcNow + Window;

    public void ClosePairing() => _pairingUntil = DateTime.MinValue;

    /// <summary>Hands a pairing request to whoever opened the window; false if the window is closed.</summary>
    public bool OfferPairing(WatchPairRequest request)
    {
        if (!IsPairingOpen)
        {
            return false;
        }
        PairRequested?.Invoke(request);
        return true;
    }

    public async Task<IReadOnlyList<PairedWatch>> ListAsync()
    {
        await LoadAsync();
        lock (_gate)
        {
            return _watches!.Values.Select(w => w.Watch).OrderBy(w => w.Paired).ToList();
        }
    }

    public async Task<bool> IsPairedAsync(long deviceId)
    {
        await LoadAsync();
        lock (_gate)
        {
            return _watches!.ContainsKey(deviceId);
        }
    }

    /// <summary>Pairs a watch: a new key (returned as hex, for the watch), counters back to zero.</summary>
    public async Task<string> PairAsync(long deviceId, string name)
    {
        await LoadAsync();
        var hex = WatchSignature.NewKey();
        lock (_gate)
        {
            _watches![deviceId] = (Convert.FromHexString(hex), new PairedWatch(deviceId, name, DateTimeOffset.Now));
            Preferences.Set(InKey(deviceId), 0L);
            Preferences.Set(OutKey(deviceId), 0L);
        }
        await SaveAsync();
        ClosePairing();
        return hex;
    }

    public async Task ForgetAsync(long deviceId)
    {
        await LoadAsync();
        lock (_gate)
        {
            _watches!.Remove(deviceId);
            Preferences.Remove(InKey(deviceId));
            Preferences.Remove(OutKey(deviceId));
        }
        await SaveAsync();
    }

    /// <summary>Checks a message from a watch; on success the counter moves on so it can't be used again.</summary>
    public async Task<WatchCheck> CheckAsync(long deviceId, IReadOnlyDictionary<string, object?> message)
    {
        await LoadAsync();
        lock (_gate)
        {
            if (!_watches!.TryGetValue(deviceId, out var watch))
            {
                return WatchCheck.NotPaired;
            }
            if (WatchSignature.Verify(watch.Key, message) is not { } seq)
            {
                return WatchCheck.BadSignature;
            }
            if (seq <= Preferences.Get(InKey(deviceId), 0L))
            {
                return WatchCheck.Replayed;
            }
            Preferences.Set(InKey(deviceId), seq);
            return WatchCheck.Ok;
        }
    }

    /// <summary>
    /// Signs a message for a paired watch (null if it isn't paired) and hands it to <paramref name="send"/>
    /// under the same lock, so messages reach the Connect IQ SDK in counter order.
    /// </summary>
    public async Task<Task<bool>?> SignAndSendAsync(long deviceId, IReadOnlyDictionary<string, object?> message,
        Func<Dictionary<string, object?>, Task<bool>> send)
    {
        await LoadAsync();
        lock (_gate)
        {
            if (!_watches!.TryGetValue(deviceId, out var watch))
            {
                return null;
            }
            var seq = Preferences.Get(OutKey(deviceId), 0L) + 1;
            Preferences.Set(OutKey(deviceId), seq);
            return send(WatchSignature.Sign(watch.Key, message, seq));
        }
    }

    private static string InKey(long id) => $"watchSeqIn:{id}";

    private static string OutKey(long id) => $"watchSeqOut:{id}";

    private async Task LoadAsync()
    {
        if (_watches is not null)
        {
            return;
        }
        var loaded = new Dictionary<long, (byte[], PairedWatch)>();
        if (await SecureStorage.Default.GetAsync(StoreKey) is { Length: > 0 } json && JsonNode.Parse(json) is JsonArray items)
        {
            foreach (var item in items)
            {
                if ((long?)item?["id"] is { } id && (string?)item?["key"] is { Length: 64 } key)
                {
                    loaded[id] = (Convert.FromHexString(key), new PairedWatch(id, (string?)item?["name"] ?? "Watch",
                        (DateTimeOffset?)item?["paired"] ?? DateTimeOffset.Now));
                    foreach (var (old, now) in Delta.Phone.Assistant.OldSettings.WatchCounters(id))
                    {
                        Delta.Phone.Assistant.OldSettings.Move(Preferences.Default, old, now, typeof(long));  // counted under its old name before
                    }
                }
            }
        }
        lock (_gate)
        {
            _watches ??= loaded;
        }
    }

    private async Task SaveAsync()
    {
        JsonArray items;
        lock (_gate)
        {
            items = new JsonArray([.. _watches!.Values.Select(w => (JsonNode)new JsonObject
            {
                ["id"] = w.Watch.DeviceId, ["name"] = w.Watch.Name, ["paired"] = w.Watch.Paired,
                ["key"] = Convert.ToHexStringLower(w.Key),
            })]);
        }
        await SecureStorage.Default.SetAsync(StoreKey, items.ToJsonString());
    }
}
