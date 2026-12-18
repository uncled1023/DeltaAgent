namespace Delta.Phone.Assistant;

/// <summary>
/// The app's settings. The phone talks only to Delta, the home server, which alone holds the
/// credentials for Home Assistant and everything else. The phone's own credential is the device
/// token it got when it was paired with Delta (Settings → Connection): it lives in SecureStorage
/// (Android Keystore-backed) and is never logged. Everything else lives in Preferences.
/// </summary>
public sealed class AssistantSettings
{
    private const string TokenKey = "deltaToken";
    private const string DeviceIdKey = "deltaDeviceId";
    private const string DeviceNameKey = "deltaDeviceName";

    private const string RoomIdKey = "roomDeviceId";
    private const string RoomNameKey = "roomName";
    private const string WasYoursKey = "wasYours";

    private string? _token;

    public AssistantSettings()
    {
        if (IsPaired)
        {
            Preferences.Set(WasYoursKey, true);
        }
    }

    /// <summary>
    /// This device is a room's (docs/presence.md, "Room mode"), not yours: <see cref="IsPaired"/> is false, so nothing that's
    /// for your own phone runs on it (your messages, your location, your notifications, Delta's copies of your things).
    /// </summary>
    public bool IsRoom => Preferences.ContainsKey(RoomIdKey);

    public long RoomDeviceId => Preferences.Get(RoomIdKey, 0L);

    /// <summary>The room it's in.</summary>
    public string RoomName => Preferences.Get(RoomNameKey, "");

    /// <summary>It was paired as your own phone at some time (since the app was installed or cleared).</summary>
    public bool WasYours => Preferences.Get(WasYoursKey, false);

    /// <summary>This is your phone, paired with Delta (it has a device token). Every feature that talks to Delta about you needs it.</summary>
    public bool IsPaired => Preferences.ContainsKey(DeviceIdKey);

    /// <summary>Delta's id for this phone (to mark it in the device list).</summary>
    public long? DeviceId => Preferences.ContainsKey(DeviceIdKey) ? Preferences.Get(DeviceIdKey, 0L) : null;

    /// <summary>The name this phone was paired under.</summary>
    public string DeviceName => Preferences.Get(DeviceNameKey, "");

    /// <summary>
    /// Delta's internet address (a reverse proxy, HTTPS). Tried first; the LAN address is the fallback. Empty until you set it
    /// up (Settings → Connection): the app carries none.
    /// </summary>
    public string DeltaRemoteUrl
    {
        get => Preferences.Get("deltaRemoteUrl", "");
        set => Preferences.Set("deltaRemoteUrl", value.Trim().TrimEnd('/'));
    }

    /// <summary>Delta's address on the home network (fallback when the internet address can't be reached). Empty until set up.</summary>
    public string DeltaUrl
    {
        get => Preferences.Get("deltaUrl", "");
        set => Preferences.Set("deltaUrl", value.Trim().TrimEnd('/'));
    }

    /// <summary>
    /// Location reminders: the phone watches nearby stores (geofences) and tells Delta when it's
    /// been at one for a couple of minutes, so Delta can mention what to get there.
    /// </summary>
    public bool LocationReminders
    {
        get => Preferences.Get("locationReminders", false);
        set => Preferences.Set("locationReminders", value);
    }

    /// <summary>
    /// Pass texts and voicemail transcripts (read from notifications) to Delta so it can track what
    /// you owe or are waiting on from them. Needs Android notification access.
    /// </summary>
    public bool ReadMessages
    {
        get => Preferences.Get("readMessages", false);
        set => Preferences.Set("readMessages", value);
    }

    /// <summary>Pass SMS/MMS (received and sent) from Android's message store to Delta. Needs the SMS permission.</summary>
    public bool ReadSms
    {
        get => Preferences.Get("readSms", false);
        set => Preferences.Set("readSms", value);
    }

    /// <summary>Show "next time I talk to…" reminders when a call with that person rings or is dialed.</summary>
    public bool CallReminders
    {
        get => Preferences.Get("callReminders", false);
        set => Preferences.Set("callReminders", value);
    }

    /// <summary>Keep Delta told where the phone is (precise, in the background) for weather and context.</summary>
    public bool ShareLocation
    {
        get => Preferences.Get("shareLocation", true);
        set => Preferences.Set("shareLocation", value);
    }

    /// <summary>The weather app the Today screen's weather card opens (package name; empty = the first installed of the known ones).</summary>
    public string WeatherApp
    {
        get => Preferences.Get("weatherApp", "");
        set => Preferences.Set("weatherApp", value);
    }

    /// <summary>When to read replies aloud (default: only with headphones connected).</summary>
    public Voice.SpeakMode SpeakMode
    {
        get => (Voice.SpeakMode)Preferences.Get("speakMode", (int)Voice.SpeakMode.HeadphonesOnly);
        set => Preferences.Set("speakMode", (int)value);
    }

    /// <summary>Record from a connected Bluetooth headset's mic when there is one.</summary>
    public bool UseHeadsetMic
    {
        get => Preferences.Get("useHeadsetMic", true);
        set => Preferences.Set("useHeadsetMic", value);
    }

    /// <summary>Use Android's on-device recognizer first (private, offline).</summary>
    public bool PreferOnDeviceSpeech
    {
        get => Preferences.Get("preferOnDeviceSpeech", true);
        set => Preferences.Set("preferOnDeviceSpeech", value);
    }

    /// <summary>Listen in the background for "hey Delta" (the on-phone wake word model).</summary>
    public bool WakeWord
    {
        get => IsRoom || Preferences.Get("wakeWord", false);  // a room's device is there to listen
        set => Preferences.Set("wakeWord", value);
    }

    /// <summary>Listen for "hey Delta" only while the phone is plugged in (charging, or full on the charger).</summary>
    public bool WakeWordOnlyCharging
    {
        get => Preferences.Get("wakeWordOnlyCharging", false);
        set => Preferences.Set("wakeWordOnlyCharging", value);
    }

    /// <summary>Listen for "hey Delta" only while the phone is on Wi‑Fi (otherwise on Wi‑Fi or mobile data alike).</summary>
    public bool WakeWordWifiOnly
    {
        get => Preferences.Get("wakeWordWifiOnly", false);
        set => Preferences.Set("wakeWordWifiOnly", value);
    }

    /// <summary>Save each sound the wake word listener hears as a WAV on the phone, for tuning the model.</summary>
    public bool WakeWordKeepRecordings
    {
        get => !IsRoom && Preferences.Get("wakeWordKeepRecordings", false);  // in a room they would be guests' voices
        set => Preferences.Set("wakeWordKeepRecordings", value);
    }

    /// <summary>How readily "hey Delta" wakes it: 0 = less (fewer false wakes), 1 = normal, 2 = more.</summary>
    public int WakeWordSensitivity
    {
        get => Preferences.Get("wakeWordSensitivity", 1);
        set => Preferences.Set("wakeWordSensitivity", Math.Clamp(value, 0, 2));
    }

    /// <summary>The device token from pairing with Delta, or null before the phone is paired.</summary>
    public async Task<string?> GetTokenAsync()
    {
        if (!IsPaired && !IsRoom)
        {
            return null;
        }
        _token ??= await SecureStorage.Default.GetAsync(TokenKey);
        return _token;
    }

    /// <summary>Saves what pairing returned: the token (secure storage) and who Delta knows this phone as.</summary>
    public async Task SetPairingAsync(string token, long deviceId, string deviceName)
    {
        await SecureStorage.Default.SetAsync(TokenKey, token);
        _token = token;
        Preferences.Set(WasYoursKey, true);
        Preferences.Set(DeviceNameKey, deviceName);
        Preferences.Set(DeviceIdKey, deviceId);  // last: IsPaired turns true once the token is saved
    }

    /// <summary>Saves what pairing as a room's device returned.</summary>
    public async Task SetRoomPairingAsync(string token, long deviceId, string room)
    {
        if (IsPaired || WasYours)
        {
            throw new InvalidOperationException("This has been your own phone: clear it first.");
        }
        await SecureStorage.Default.SetAsync(TokenKey, token);
        _token = token;
        Preferences.Set(RoomNameKey, room);
        Preferences.Set(RoomIdKey, deviceId);
    }

    /// <summary>It's no longer a room's device.</summary>
    public void ClearRoom()
    {
        Preferences.Remove(RoomIdKey);
        Preferences.Remove(RoomNameKey);
        SecureStorage.Default.Remove(TokenKey);
        _token = null;
    }

    /// <summary>Forgets the pairing (after unpairing, or when Delta no longer knows this phone).</summary>
    public void ClearPairing()
    {
        Preferences.Remove(DeviceIdKey);
        Preferences.Remove(DeviceNameKey);
        SecureStorage.Default.Remove(TokenKey);
        _token = null;
    }
}
