using System.Globalization;
using Microsoft.Maui.Storage;

namespace Delta.Phone.Assistant;

/// <summary>
/// The app's settings it named in snake case before, moved once to their names now (<c>delta_url</c> is <c>deltaUrl</c>),
/// each with its value as it was; and ones it no longer keeps, removed. Runs when the app starts, before anything reads
/// one; a setting already under its new name is left as it is.
/// </summary>
public static class OldSettings
{
    /// <summary>Each setting's old name, its name now, and what it holds.</summary>
    public static readonly IReadOnlyList<(string Old, string New, Type Type)> Renamed =
    [
        ("asked_battery", "askedBattery", typeof(bool)),
        ("call_reminders", "callReminders", typeof(bool)),
        ("claude_direct_budget", "claudeDirectBudget", typeof(long)),
        ("claude_direct_effort", "claudeDirectEffort", typeof(string)),
        ("claude_direct_max_tokens", "claudeDirectMaxTokens", typeof(int)),
        ("claude_direct_model", "claudeDirectModel", typeof(string)),
        ("claude_direct_used", "claudeDirectUsed", typeof(long)),
        ("claude_direct_used_day", "claudeDirectUsedDay", typeof(string)),
        ("contacts_synced_at", "contactsSyncedAt", typeof(long)),
        ("delta_device_id", "deltaDeviceId", typeof(long)),
        ("delta_device_name", "deltaDeviceName", typeof(string)),
        ("delta_remote_url", "deltaRemoteUrl", typeof(string)),
        ("delta_url", "deltaUrl", typeof(string)),
        ("delta_workspace", "deltaWorkspace", typeof(string)),
        ("events_last_id", "eventsLastId", typeof(long)),
        ("force_no_internet", "forceNoInternet", typeof(bool)),
        ("force_offline", "forceOffline", typeof(bool)),
        ("last_bridge_mode", "lastBridgeMode", typeof(int)),
        ("location_reminders", "locationReminders", typeof(bool)),
        ("mms_last_id", "mmsLastId", typeof(long)),
        ("prefer_on_device_speech", "preferOnDeviceSpeech", typeof(bool)),
        ("read_messages", "readMessages", typeof(bool)),
        ("read_sms", "readSms", typeof(bool)),
        ("room_device_id", "roomDeviceId", typeof(long)),
        ("room_name", "roomName", typeof(string)),
        ("room_timers", "roomTimers", typeof(string)),
        ("seal_owner_pub", "sealOwnerPub", typeof(string)),
        ("share_location", "shareLocation", typeof(bool)),
        ("sms_last_id", "smsLastId", typeof(long)),
        ("speak_mode", "speakMode", typeof(int)),
        ("update_key", "updateKey", typeof(string)),
        ("use_headset_mic", "useHeadsetMic", typeof(bool)),
        ("wake_word", "wakeWord", typeof(bool)),
        ("wake_word_keep_recordings", "wakeWordKeepRecordings", typeof(bool)),
        ("wake_word_model_version", "wakeWordModelVersion", typeof(int)),
        ("wake_word_only_charging", "wakeWordOnlyCharging", typeof(bool)),
        ("wake_word_sensitivity", "wakeWordSensitivity", typeof(int)),
        ("wake_word_wifi_only", "wakeWordWifiOnly", typeof(bool)),
        ("was_yours", "wasYours", typeof(bool)),
        ("weather_app", "weatherApp", typeof(string)),
        ("widget_today_fetched", "widgetTodayFetched", typeof(long)),
    ];

    /// <summary>The secrets (Android Keystore-backed storage) by their old names and their names now.</summary>
    public static readonly IReadOnlyList<(string Old, string New)> RenamedSecrets =
    [
        ("delta_token", "deltaToken"),
        ("claude_direct_key", "claudeDirectKey"),
        ("watch_keys", "watchKeys"),
    ];

    /// <summary>
    /// Settings from before the phone paired with Delta (Home Assistant's address, its agent, the lists and scripts the
    /// phone used), and its own reminders from before Home Assistant set them: Delta's now, so the phone keeps none.
    /// </summary>
    public static readonly IReadOnlyList<string> Dropped =
        ["ha_url", "ha_agent", "ha_prefer_local", "use_delta", "notes_list", "reminder_script", "reminders_v1"];

    /// <summary>The Home Assistant token the phone held before it paired with Delta.</summary>
    public static readonly IReadOnlyList<string> DroppedSecrets = ["ha_token"];

    /// <summary>A setting named for each message app (<c>read_app_com.whatsapp</c> is <c>readApp:com.whatsapp</c>).</summary>
    public static (string Old, string New) ReadApp(string package) => ($"read_app_{package}", $"readApp:{package}");

    /// <summary>The phone's own chat use on a day (<c>claude_direct_local_2026-12-18</c> is <c>claudeDirectLocal:2026-12-18</c>).</summary>
    public static (string Old, string New) LocalUse(DateTime day)
    {
        var d = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        return ($"claude_direct_local_{d}", $"claudeDirectLocal:{d}");
    }

    /// <summary>A paired watch's message counters (<c>watch_seq_in_7</c> is <c>watchSeqIn:7</c>).</summary>
    public static IEnumerable<(string Old, string New)> WatchCounters(long deviceId) =>
        [($"watch_seq_in_{deviceId}", $"watchSeqIn:{deviceId}"), ($"watch_seq_out_{deviceId}", $"watchSeqOut:{deviceId}")];

    /// <summary>
    /// Moves every old setting to its name now and removes the dropped ones. <paramref name="messageApps"/>: the apps a
    /// setting is named for. The watches' counters move once their keys are read (<see cref="WatchCounters"/>).
    /// </summary>
    public static void Move(IPreferences preferences, ISecureStorage secrets, IEnumerable<string> messageApps, DateTime today)
    {
        foreach (var (old, now, type) in Renamed)
        {
            Move(preferences, old, now, type);
        }
        foreach (var package in messageApps)
        {
            var (old, now) = ReadApp(package);
            Move(preferences, old, now, typeof(bool));
        }
        var (oldUse, nowUse) = LocalUse(today);
        Move(preferences, oldUse, nowUse, typeof(long));
        foreach (var key in Dropped)
        {
            preferences.Remove(key);
        }
        foreach (var (old, now) in RenamedSecrets)
        {
            if (secrets.GetAsync(old).GetAwaiter().GetResult() is { } value)
            {
                if (secrets.GetAsync(now).GetAwaiter().GetResult() is null)
                {
                    secrets.SetAsync(now, value).GetAwaiter().GetResult();
                }
                secrets.Remove(old);
            }
        }
        foreach (var key in DroppedSecrets)
        {
            secrets.Remove(key);
        }
    }

    /// <summary>Moves one setting with its value as it was, when it's under its old name and not yet its new one.</summary>
    public static void Move(IPreferences preferences, string old, string now, Type type)
    {
        if (!preferences.ContainsKey(old))
        {
            return;
        }
        if (!preferences.ContainsKey(now))
        {
            switch (Type.GetTypeCode(type))
            {
                case TypeCode.Boolean:
                    preferences.Set(now, preferences.Get(old, false));
                    break;
                case TypeCode.Int32:
                    preferences.Set(now, preferences.Get(old, 0));
                    break;
                case TypeCode.Int64:
                    preferences.Set(now, preferences.Get(old, 0L));
                    break;
                default:
                    preferences.Set(now, preferences.Get(old, ""));
                    break;
            }
        }
        preferences.Remove(old);
    }
}
