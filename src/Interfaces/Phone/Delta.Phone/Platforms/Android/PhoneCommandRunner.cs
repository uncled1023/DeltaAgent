using System.Globalization;
using System.Text.Json.Nodes;
using Android.App;
using Android.Content;
using Android.Hardware.Camera2;
using Android.Media;
using AndroidX.Core.App;
using Delta.Phone.Assistant;

namespace Delta.Phone;

/// <summary>
/// Does what Delta asks of the phone (a "command" event from its outbox): alarms, timers and reminders (the same
/// <see cref="OnDevice.PhoneActions"/> the app uses offline), do not disturb, ringer mode and the flashlight, then answers
/// Delta with what it did. Commands older than two minutes are ignored (the app was offline: an alarm set late is worse
/// than none, and Delta has already done it through Home Assistant).
/// </summary>
public static class PhoneCommandRunner
{
    private static readonly TimeSpan Stale = TimeSpan.FromMinutes(2);

    public static async Task RunAsync(Context context, DeltaClient delta, DeltaEvent command, CancellationToken ct)
    {
        if (DateTimeOffset.Now - command.Created > Stale)
        {
            return;
        }
        bool ok;
        string text;
        try
        {
            var args = JsonNode.Parse(command.Message) as JsonObject ?? [];
            (ok, text) = await DoAsync(context, command.Title, args);
        }
        catch (Exception ex)
        {
            (ok, text) = (false, ex.Message);
        }
        try
        {
            await delta.AnswerCommandAsync(command.Id, ok, text, ct);
        }
        catch (Exception ex)
        {
            Android.Util.Log.Info("Delta", $"Couldn't answer command {command.Id}: {ex.Message}");
        }
    }

    private static async Task<(bool Ok, string Text)> DoAsync(Context context, string action, JsonObject args)
    {
        var phone = IPlatformApplication.Current?.Services.GetService<OnDevice.PhoneActions>() ?? new OnDevice.PhoneActions();
        string Str(string name) => (string?)args[name] ?? "";
        switch (action)
        {
            case "alarm" when TimeOnly.TryParse(Str("time"), CultureInfo.InvariantCulture, out var time):
                await phone.SetAlarmAsync(time, Str("label"));
                return (true, $"alarm set for {time.ToString("h:mm tt", CultureInfo.InvariantCulture)}" + (Str("label") is { Length: > 0 } l ? $" ({l})" : ""));
            case "timer" when (int?)args["seconds"] is > 0 and var seconds:
                await phone.SetTimerAsync(TimeSpan.FromSeconds(seconds), Str("label"));
                return (true, $"timer set for {Length(TimeSpan.FromSeconds(seconds))}");
            case "reminder" when DateTime.TryParseExact(Str("when"), "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var when):
                var how = await phone.ScheduleReminderAsync(Str("task"), when);
                return (true, $"{(how == "alarm" ? "an alarm" : "a reminder notification")} at {when.ToString("ddd MMM d h:mm tt", CultureInfo.InvariantCulture)}");
            case "dnd":
                return DoNotDisturb(context, Str("value") is "on" or "true");
            case "ringer":
                return Ringer(context, Str("value"));
            case "flashlight":
                return Flashlight(context, Str("value") is "on" or "true");
            default:
                return (false, $"the app doesn't know how to do '{action}' with those details");
        }
    }

    private static string Length(TimeSpan t) =>
        t.TotalHours >= 1 ? $"{(int)t.TotalHours} h {t.Minutes} min" : t.TotalMinutes >= 1 ? $"{(int)t.TotalMinutes} min{(t.Seconds > 0 ? $" {t.Seconds} s" : "")}" : $"{t.Seconds} s";

    private static (bool, string) DoNotDisturb(Context context, bool on)
    {
        var manager = (NotificationManager)context.GetSystemService(Context.NotificationService)!;
        if (!manager.IsNotificationPolicyAccessGranted)
        {
            AskForPolicyAccess(context);
            return (false, "Delta doesn't have Do Not Disturb access yet (a notification on the phone opens the setting)");
        }
        manager.SetInterruptionFilter(on ? InterruptionFilter.Priority : InterruptionFilter.All);
        return (true, on ? "do not disturb on (priority only)" : "do not disturb off");
    }

    private static (bool, string) Ringer(Context context, string mode)
    {
        var audio = (AudioManager)context.GetSystemService(Context.AudioService)!;
        var manager = (NotificationManager)context.GetSystemService(Context.NotificationService)!;
        var target = mode switch { "silent" => RingerMode.Silent, "vibrate" => RingerMode.Vibrate, "normal" => RingerMode.Normal, _ => (RingerMode?)null };
        if (target is not { } ringer)
        {
            return (false, $"unknown ringer mode '{mode}'");
        }
        // Silent (and leaving it) counts as a do-not-disturb change on Android.
        if (!manager.IsNotificationPolicyAccessGranted && (ringer == RingerMode.Silent || audio.RingerMode == RingerMode.Silent))
        {
            AskForPolicyAccess(context);
            return (false, "Delta doesn't have Do Not Disturb access yet (a notification on the phone opens the setting)");
        }
        audio.RingerMode = ringer;
        return (true, $"ringer {mode}");
    }

    private static (bool, string) Flashlight(Context context, bool on)
    {
        var camera = (CameraManager)context.GetSystemService(Context.CameraService)!;
        var id = camera.GetCameraIdList().FirstOrDefault(c =>
            camera.GetCameraCharacteristics(c).Get(CameraCharacteristics.FlashInfoAvailable) is Java.Lang.Boolean { } flash && flash.BooleanValue());
        if (id is null)
        {
            return (false, "this phone has no flashlight");
        }
        camera.SetTorchMode(id, on);
        return (true, on ? "flashlight on" : "flashlight off");
    }

    /// <summary>A notification that opens Android's Do Not Disturb access screen, where the user allows Delta once.</summary>
    private static void AskForPolicyAccess(Context context)
    {
        var intent = new Intent(Android.Provider.Settings.ActionNotificationPolicyAccessSettings).SetFlags(ActivityFlags.NewTask);
        var pending = PendingIntent.GetActivity(context, "dnd-access".GetHashCode(), intent, PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent);
        var notification = new NotificationCompat.Builder(context, EventPump.ChannelId)
            .SetSmallIcon(EventPump.SmallIcon)!
            .SetContentTitle("Let Delta change Do Not Disturb")!
            .SetContentText("Tap, then turn on Delta, so it can switch Do Not Disturb and silent mode when you ask.")!
            .SetContentIntent(pending)!
            .SetAutoCancel(true)!
            .Build()!;
        NotificationManagerCompat.From(context)!.Notify("dnd-access", EventPump.NotificationId, notification);
    }
}
