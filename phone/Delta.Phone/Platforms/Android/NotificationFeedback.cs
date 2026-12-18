using Android.App;
using Android.Content;
using Delta.Phone.Assistant;

namespace Delta.Phone;

/// <summary>
/// What the user did with a Delta notification, sent back to Delta so it can learn which ones are worth sending:
/// opened (tapped, or a button that opens the app), replied, or dismissed (swiped away). Goes through the change
/// journal, so a reaction while Delta is unreachable is sent later. Only notifications from Delta's outbox are
/// reported (those made on the phone itself have no id there).
/// </summary>
[BroadcastReceiver(Exported = false)]
public sealed class NotificationFeedback : BroadcastReceiver
{
    public const string ExtraEvent = "deltaEvent";

    /// <summary>The same, on a notification shown before the app named it in camel case.</summary>
    private const string OldExtraEvent = "delta_event";

    /// <summary>The outbox id of the notification an intent came from; 0 for none.</summary>
    public static long EventOf(Intent? intent) =>
        intent?.GetLongExtra(ExtraEvent, 0) is > 0 and var id ? id : intent?.GetLongExtra(OldExtraEvent, 0) ?? 0;

    /// <summary>Fires when the notification is swiped away or cleared (not when it's tapped: that's "opened").</summary>
    public static PendingIntent DismissIntent(Context context, string tag, long eventId) =>
        PendingIntent.GetBroadcast(context, $"{tag}:dismiss".GetHashCode(),
            new Intent(context, typeof(NotificationFeedback)).PutExtra(ExtraEvent, eventId),
            PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent)!;

    public override void OnReceive(Context? context, Intent? intent) => Report(EventOf(intent), "dismissed");

    public static void Report(long eventId, string signal)
    {
        if (eventId <= 0 || IPlatformApplication.Current?.Services.GetService<DeltaClient>() is not { } delta)
        {
            return;
        }
        _ = delta.RecordFeedbackAsync("notification", eventId.ToString(System.Globalization.CultureInfo.InvariantCulture), signal);
    }
}
