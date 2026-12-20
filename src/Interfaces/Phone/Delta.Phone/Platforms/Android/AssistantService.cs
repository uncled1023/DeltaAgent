using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using AndroidX.Core.App;
using AndroidX.Core.Content;

namespace Delta.Phone;

/// <summary>
/// Foreground service (type "microphone") that keeps the app alive in the
/// background, lets it use the microphone when the watch says "listen", and
/// runs the <see cref="EventPump"/> that shows Delta's notifications.
/// Android only allows that if the service was started while the app was on
/// screen, so it's started from MainPage after connecting.
/// </summary>
[Service(Exported = false, ForegroundServiceType = ForegroundService.TypeMicrophone)]
public sealed class AssistantService : Service
{
    private const int NotificationId = 1001;
    private const string ChannelId = "delta-connection";
    private const string ActionStop = "com.deltaagent.phone.STOP";

    public static bool IsRunning { get; private set; }

    public static void Start()
    {
        var context = Android.App.Application.Context;
        ContextCompat.StartForegroundService(context, new Intent(context, typeof(AssistantService)));
    }

    public override IBinder? OnBind(Intent? intent) => null;

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        if (intent?.Action == ActionStop)
        {
            IsRunning = false;
            EventPump.Stop();
            Geofences.Stop();
            SmsReader.Stop(this);
            CallWatcher.Stop(this);
            LocationReporter.Stop();
            WakeWordListener.Stop();
            Widget.DeltaWidgetUpdater.Stop(this);
            OnDevice.OfflineSyncLoop.Stop();
            StopForeground(StopForegroundFlags.Remove);
            StopSelf();
            return StartCommandResult.NotSticky;
        }

        CreateChannel();
        try
        {
            if (OperatingSystem.IsAndroidVersionAtLeast(29))
            {
                StartForeground(NotificationId, BuildNotification(this), ForegroundService.TypeMicrophone);
            }
            else
            {
                StartForeground(NotificationId, BuildNotification(this));
            }
            IsRunning = true;
            if (IsRoom)
            {
                // A room's device only listens: none of what follows, which is about you.
                WakeWordListener.Start(this);
                UpdateWakeModel();
                return StartCommandResult.NotSticky;
            }
            EventPump.Start(this);  // Delta's notifications (briefs, nudges)
            Geofences.Start(this);  // store geofences, when location reminders are on
            Delta.Phone.Assistant.TextOutbox.Listen();  // resend queued texts when the network returns
            SmsReader.Start(this);  // SMS/MMS store, when on
            CallWatcher.Start(this);  // person reminders during calls, when on
            LocationReporter.Start(this);  // where the phone is, for Delta
            OnDevice.OfflineSyncLoop.Start();  // the offline journal and snapshot
            WakeWordListener.Start(this);  // "hey Delta", when on
            Widget.DeltaWidgetUpdater.Start(this);  // the Today widget, when one is placed
            UpdateWakeModel();  // a retrain finished while off
        }
        catch (Exception ex)
        {
            // e.g. started from the background on Android 14+, or no mic permission.
            Android.Util.Log.Warn("Delta", $"Foreground service not started: {ex.Message}");
            IsRunning = false;
            StopSelf();
        }
        // Not sticky: Android wouldn't let a background restart use the mic anyway.
        return StartCommandResult.NotSticky;
    }

    public override void OnDestroy()
    {
        IsRunning = false;
        EventPump.Stop();
        Geofences.Stop();  // registered fences stay with Play services and still fire
        SmsReader.Stop(this);  // the bookmark stays: the next start catches up
        CallWatcher.Stop(this);
        LocationReporter.Stop();
        WakeWordListener.Stop();
        Widget.DeltaWidgetUpdater.Stop(this);
        base.OnDestroy();
    }

    private static bool IsRoom => IPlatformApplication.Current?.Services.GetService<Delta.Phone.Assistant.AssistantSettings>()?.IsRoom == true;

    /// <summary>Ends the service and the listening, as its notification's Stop does.</summary>
    public static void StopNow()
    {
        if (IsRunning)
        {
            var context = Android.App.Application.Context;
            context.StartService(new Intent(context, typeof(AssistantService)).SetAction(ActionStop));
        }
    }

    private static void UpdateWakeModel()
    {
        if (IPlatformApplication.Current?.Services.GetService<Delta.Phone.Assistant.DeltaClient>() is { } delta)
        {
            _ = WakeWordModels.UpdateAsync(delta).ContinueWith(_ => { }, TaskScheduler.Default);
        }
    }

    private void CreateChannel()
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(26))
        {
            return;
        }
        var channel = new NotificationChannel(ChannelId, "Watch connection", NotificationImportance.Low)
        {
            Description = "Shown while Delta is ready for your watch.",
        };
        ((NotificationManager)GetSystemService(NotificationService)!).CreateNotificationChannel(channel);
    }

    /// <summary>Updates the service's notification (it says when Delta is listening for "hey Delta").</summary>
    public static void RefreshNotification()
    {
        if (!IsRunning)
        {
            return;
        }
        var context = Android.App.Application.Context;
        try
        {
            NotificationManagerCompat.From(context).Notify(NotificationId, BuildNotification(context));
        }
        catch (Java.Lang.SecurityException)
        {
            // Notifications not allowed: nothing to update.
        }
    }

    private static Notification BuildNotification(Context context)
    {
        var open = PendingIntent.GetActivity(context, 0,
            new Intent(context, typeof(MainActivity)).SetFlags(ActivityFlags.SingleTop),
            PendingIntentFlags.Immutable);
        var stop = PendingIntent.GetService(context, 1,
            new Intent(context, typeof(AssistantService)).SetAction(ActionStop),
            PendingIntentFlags.Immutable);

        return new NotificationCompat.Builder(context, ChannelId)
            .SetContentTitle("Delta")!
            .SetContentText(IsRoom
                ? WakeWordListener.IsListening ? "Listening for “hey Delta” in this room." : "In room mode."
                : WakeWordListener.WaitingFor is { } until
                ? $"“Hey Delta” starts when the phone is {until}. Ready for your watch and Delta's notifications."
                : WakeWordListener.IsListening
                ? "Listening for “hey Delta”. Ready for your watch and Delta's notifications."
                : "Ready for your watch and Delta's notifications.")!
            .SetSmallIcon(global::Android.Resource.Drawable.IcButtonSpeakNow)!
            .SetOngoing(true)!
            .SetContentIntent(open)!
            .AddAction(0, "Stop", stop)!
            .Build()!;
    }
}
