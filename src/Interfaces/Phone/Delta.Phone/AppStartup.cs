using Delta.Phone.Assistant;
using Delta.Phone.WatchLink;

namespace Delta.Phone;

/// <summary>
/// What the app does every time it comes to the foreground, whichever tab is showing: reconnect the
/// watch, keep Delta's background service running (notifications, SMS, geofences, calls), ask once
/// for the battery-optimization exemption, and the daily contacts upload.
/// </summary>
public static class AppStartup
{
    public static async Task RunAsync(IServiceProvider services)
    {
        var settings = services.GetRequiredService<AssistantSettings>();
        var log = services.GetRequiredService<AppLog>();
        _ = WatchAutoConnect.TryAsync(services.GetRequiredService<ConnectIQBridge>(), log);
        if (!settings.IsPaired)
        {
            return;
        }
        await EnsureBackgroundAsync(log);
        _ = ShareMatchKeyAsync(log);
        NoteRecorder.SendLeftovers();  // recordings that couldn't be sent before
        UpdateNotice.Watch(services.GetRequiredService<PhoneUpdates>());
        _ = services.GetRequiredService<PhoneUpdates>().MaybeCheckAsync();  // a newer build from Delta (docs/updates.md)
        try
        {
            if (await ContactSync.SyncAsync(services.GetRequiredService<DeltaClient>(), force: false) is { } count)
            {
                log.Append($"Contacts synced to Delta: {count}.");
            }
        }
        catch (Exception ex)
        {
            log.Append($"Contacts sync: {ex.Message}");
        }
    }

    /// <summary>The match key reaches every workspace (quietly, on an approved phone).</summary>
    private static async Task ShareMatchKeyAsync(AppLog log)
    {
        try
        {
            await Delta.Phone.Sealing.Sealed.ShareMatchKeyAsync();
        }
        catch (Exception ex)
        {
            log.Append($"Match key: {ex.Message}");
        }
    }

    public static async Task EnsureBackgroundAsync(AppLog log)
    {
        try
        {
            if (!AssistantService.IsRunning)
            {
                await WatchAutoConnect.StartBackgroundServiceAsync(log);
            }
            var context = Android.App.Application.Context;
            var power = (Android.OS.PowerManager?)context.GetSystemService(Android.Content.Context.PowerService);
            if (power?.IsIgnoringBatteryOptimizations(context.PackageName) == false && !Preferences.Get("askedBattery", false))
            {
                Preferences.Set("askedBattery", true);
                var intent = new Android.Content.Intent(Android.Provider.Settings.ActionRequestIgnoreBatteryOptimizations,
                    Android.Net.Uri.Parse("package:" + context.PackageName));
                intent.AddFlags(Android.Content.ActivityFlags.NewTask);
                context.StartActivity(intent);
            }
        }
        catch (Exception ex)
        {
            log.Append($"Background service: {ex.Message}");
        }
    }
}
