namespace Delta.Phone.WatchLink;

/// <summary>
/// Reconnects to the watch with the last mode that worked, once per app
/// process, and starts the microphone foreground service (needed for the
/// watch to start voice while the app is in the background). Called when the
/// app's first page appears.
/// </summary>
public static class WatchAutoConnect
{
    public const string LastModeKey = "lastBridgeMode";

    private static bool s_tried;

    public static async Task TryAsync(ConnectIQBridge bridge, AppLog log)
    {
        if (s_tried || bridge.IsReady || !Preferences.ContainsKey(LastModeKey))
        {
            return;
        }
        s_tried = true;
        var mode = Preferences.Get(LastModeKey, 0) == 1 ? BridgeMode.Simulator : BridgeMode.Wireless;
        try
        {
            await bridge.InitializeAsync(mode);
            log.Append($"Watch connected ({mode}).");
            await StartBackgroundServiceAsync(log);
        }
        catch (Exception ex)
        {
            log.Append($"Watch auto-connect failed: {ex.Message}");
        }
    }

    public static async Task StartBackgroundServiceAsync(AppLog log)
    {
        var mic = await Permissions.RequestAsync<Permissions.Microphone>();
        if (OperatingSystem.IsAndroidVersionAtLeast(33))
        {
            await Permissions.RequestAsync<Permissions.PostNotifications>();
        }
        if (mic != PermissionStatus.Granted)
        {
            log.Append("Microphone permission denied: voice won't work.");
            return;
        }
        if (!AssistantService.IsRunning)
        {
            AssistantService.Start();
            log.Append("Background service started (notification shown).");
        }
    }
}
