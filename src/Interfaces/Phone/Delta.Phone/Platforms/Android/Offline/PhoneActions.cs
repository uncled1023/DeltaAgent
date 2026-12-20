using System.Globalization;
using Android.App;
using Android.Content;
using Android.Media;
using Android.OS;
using Android.Provider;
using AndroidX.Core.App;
using Delta.Phone.Assistant.Local;

namespace Delta.Phone.OnDevice;

/// <summary>
/// Alarms, timers and reminders without Home Assistant (whose phone_* scripts reach the phone
/// through HA's companion app, so they need the home network).
/// <list type="bullet">
/// <item>With the app on screen: the Clock app's own alarm or timer (AlarmClock intents), as when
/// Delta sets them through Home Assistant.</item>
/// <item>In the background (Android won't let an app open the Clock app then): Delta rings itself,
/// an exact AlarmManager alarm clock (shown in the status bar) whose notification plays the alarm
/// sound until dismissed. Garmin Connect mirrors it to the watch.</item>
/// <item>Reminders more than a day out: a notification at that time (Home Assistant would use the
/// calendar; Delta adds it to the Reminders list when the phone syncs).</item>
/// </list>
/// </summary>
public sealed class PhoneActions : IPhoneActions
{
    private static Context Context => Android.App.Application.Context;

    public Task SetAlarmAsync(TimeOnly time, string label)
    {
        if (AppForeground.IsForeground && Platform.CurrentActivity is { } activity)
        {
            var intent = new Intent(AlarmClock.ActionSetAlarm)
                .PutExtra(AlarmClock.ExtraHour, time.Hour)
                .PutExtra(AlarmClock.ExtraMinutes, time.Minute)
                .PutExtra(AlarmClock.ExtraMessage, string.IsNullOrWhiteSpace(label) ? "Delta" : label)
                .PutExtra(AlarmClock.ExtraSkipUi, true);
            if (TryStart(activity, intent))
            {
                return Task.CompletedTask;
            }
        }
        var at = DateTime.Today.Add(time.ToTimeSpan());
        if (at <= DateTime.Now)
        {
            at = at.AddDays(1);
        }
        Schedule(at, string.IsNullOrWhiteSpace(label) ? "Alarm" : label, $"Alarm for {at.ToString("h:mm tt", CultureInfo.CurrentCulture)}", ReminderReceiver.Alarm);
        return Task.CompletedTask;
    }

    public Task SetTimerAsync(TimeSpan length, string label)
    {
        if (AppForeground.IsForeground && Platform.CurrentActivity is { } activity)
        {
            var intent = new Intent(AlarmClock.ActionSetTimer)
                .PutExtra(AlarmClock.ExtraLength, (int)Math.Round(length.TotalSeconds))
                .PutExtra(AlarmClock.ExtraMessage, string.IsNullOrWhiteSpace(label) ? "Delta" : label)
                .PutExtra(AlarmClock.ExtraSkipUi, true);
            if (TryStart(activity, intent))
            {
                return Task.CompletedTask;
            }
        }
        Schedule(DateTime.Now.Add(length), string.IsNullOrWhiteSpace(label) ? "Timer" : label, "Time's up.", ReminderReceiver.Alarm);
        return Task.CompletedTask;
    }

    public Task<string> ScheduleReminderAsync(string task, DateTime when)
    {
        // As Home Assistant's phone_remind: within 23 hours it's an alarm that rings; later, a reminder notification.
        if (when - DateTime.Now <= TimeSpan.FromHours(23))
        {
            if (AppForeground.IsForeground && Platform.CurrentActivity is { } activity && when.Date <= DateTime.Today.AddDays(1))
            {
                var intent = new Intent(AlarmClock.ActionSetAlarm)
                    .PutExtra(AlarmClock.ExtraHour, when.Hour)
                    .PutExtra(AlarmClock.ExtraMinutes, when.Minute)
                    .PutExtra(AlarmClock.ExtraMessage, task)
                    .PutExtra(AlarmClock.ExtraSkipUi, true);
                if (TryStart(activity, intent))
                {
                    return Task.FromResult("alarm");
                }
            }
            Schedule(when, task, "Reminder", ReminderReceiver.Alarm);
            return Task.FromResult("alarm");
        }
        Schedule(when, task, "Reminder", ReminderReceiver.Reminder);
        return Task.FromResult("notification");
    }

    private static bool TryStart(Activity activity, Intent intent)
    {
        try
        {
            activity.StartActivity(intent);
            return true;
        }
        catch (Exception ex) when (ex is ActivityNotFoundException or Java.Lang.SecurityException)
        {
            Assistant.Offline.OfflineLog.Write($"Clock app not available ({ex.Message}); Delta will ring itself.");
            return false;
        }
    }

    /// <summary>An exact alarm that fires <see cref="ReminderReceiver"/> at <paramref name="at"/>.</summary>
    private static void Schedule(DateTime at, string title, string text, string kind)
    {
        var id = (int)(DateTime.UtcNow.Ticks % int.MaxValue);
        var fire = new Intent(Context, typeof(ReminderReceiver))
            .PutExtra(ReminderReceiver.ExtraTitle, title)
            .PutExtra(ReminderReceiver.ExtraText, text)
            .PutExtra(ReminderReceiver.ExtraKind, kind)
            .PutExtra(ReminderReceiver.ExtraId, id);
        var pending = PendingIntent.GetBroadcast(Context, id, fire, PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent)!;
        var show = PendingIntent.GetActivity(Context, id, new Intent(Context, typeof(MainActivity)), PendingIntentFlags.Immutable)!;
        var alarms = (AlarmManager)Context.GetSystemService(Context.AlarmService)!;
        var utcMillis = new DateTimeOffset(at).ToUnixTimeMilliseconds();
        if (OperatingSystem.IsAndroidVersionAtLeast(31) && !alarms.CanScheduleExactAlarms())
        {
            alarms.SetAndAllowWhileIdle(AlarmType.RtcWakeup, utcMillis, pending);  // close enough if exact alarms are off
        }
        else
        {
            alarms.SetAlarmClock(new AlarmManager.AlarmClockInfo(utcMillis, show), pending);
        }
    }
}

/// <summary>Shows an alarm, timer or reminder Delta scheduled on the phone (see <see cref="PhoneActions"/>).</summary>
[BroadcastReceiver(Exported = false)]
public sealed class ReminderReceiver : BroadcastReceiver
{
    public const string ExtraTitle = "title";
    public const string ExtraText = "text";
    public const string ExtraKind = "kind";
    public const string ExtraId = "id";
    public const string Alarm = "alarm";
    public const string Reminder = "reminder";
    public const string ActionDismiss = "com.deltaagent.phone.DISMISS_ALARM";

    private const string AlarmChannel = "delta-alarms";
    private const string ReminderChannel = "delta-reminders";

    public override void OnReceive(Context? context, Intent? intent)
    {
        if (context is null || intent is null)
        {
            return;
        }
        var id = intent.GetIntExtra(ExtraId, 1);
        var manager = NotificationManagerCompat.From(context);
        if (intent.Action == ActionDismiss)
        {
            manager.Cancel(id);
            return;
        }
        var alarm = intent.GetStringExtra(ExtraKind) == Alarm;
        CreateChannels(context);
        var open = PendingIntent.GetActivity(context, id, new Intent(context, typeof(MainActivity)), PendingIntentFlags.Immutable);
        var dismiss = PendingIntent.GetBroadcast(context, id,
            new Intent(context, typeof(ReminderReceiver)).SetAction(ActionDismiss).PutExtra(ExtraId, id), PendingIntentFlags.Immutable);
        var builder = new NotificationCompat.Builder(context, alarm ? AlarmChannel : ReminderChannel)
            .SetSmallIcon(Resource.Mipmap.appicon)
            .SetContentTitle(intent.GetStringExtra(ExtraTitle) ?? "Delta")
            .SetContentText(intent.GetStringExtra(ExtraText) ?? "")
            .SetPriority(NotificationCompat.PriorityMax)
            .SetCategory(alarm ? NotificationCompat.CategoryAlarm : NotificationCompat.CategoryReminder)
            .SetContentIntent(open)
            .SetAutoCancel(true)
            .AddAction(0, "Dismiss", dismiss);
        if (alarm)
        {
            builder.SetFullScreenIntent(open, true);
        }
        var notification = builder.Build();
        if (alarm)
        {
            notification.Flags |= NotificationFlags.Insistent;  // rings until dismissed, like an alarm
        }
        try
        {
            manager.Notify(id, notification);
        }
        catch (Java.Lang.SecurityException)
        {
            // Notifications turned off for the app; nothing else to do.
        }
    }

    private static void CreateChannels(Context context)
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(26))
        {
            return;
        }
        var manager = (NotificationManager)context.GetSystemService(Context.NotificationService)!;
        var alarm = new NotificationChannel(AlarmChannel, "Alarms and timers (offline)", NotificationImportance.High)
        {
            Description = "Alarms, timers and reminders the phone sets itself when Delta can't be reached.",
        };
        alarm.SetSound(RingtoneManager.GetDefaultUri(RingtoneType.Alarm),
            new AudioAttributes.Builder().SetUsage(AudioUsageKind.Alarm)!.SetContentType(AudioContentType.Sonification)!.Build());
        alarm.EnableVibration(true);
        manager.CreateNotificationChannel(alarm);
        manager.CreateNotificationChannel(new NotificationChannel(ReminderChannel, "Reminders (offline)", NotificationImportance.High)
        {
            Description = "Reminders the phone schedules itself when Delta can't be reached.",
        });
    }
}
