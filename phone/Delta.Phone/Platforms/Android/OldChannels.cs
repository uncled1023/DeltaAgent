using Android.App;
using Android.Content;

namespace Delta.Phone;

/// <summary>
/// The notification channels the app named in snake case before (<c>delta_alarms</c> is <c>delta-alarms</c> now): Android
/// keeps a channel until the app that made it removes it, so they're removed when the app starts.
/// </summary>
public static class OldChannels
{
    public static readonly IReadOnlyList<string> Ids = ["delta_alarms", "delta_reminders", "delta_connection"];

    public static void Remove(Context context)
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(26) || context.GetSystemService(Context.NotificationService) is not NotificationManager manager)
        {
            return;
        }
        foreach (var id in Ids)
        {
            try
            {
                manager.DeleteNotificationChannel(id);
            }
            catch (Java.Lang.SecurityException)
            {
                // still in use by a service from before the update: removed next time
            }
        }
    }
}
