using Android.App;
using Android.Content;
using AndroidX.Core.App;
using Delta.Phone.Assistant;

namespace Delta.Phone;

/// <summary>A new version from Delta is ready: a quiet notification whose Install button opens Android's installer.</summary>
public static class UpdateNotice
{
    private const int Id = 0x0de17a;
    private static bool _watching;

    public static void Watch(PhoneUpdates updates)
    {
        if (_watching)
        {
            return;
        }
        _watching = true;
        updates.Found += manifest =>
        {
            var context = Platform.AppContext;
            var install = EventPump.OpenLink(context, "delta://update", "delta-update");
            var notice = new NotificationCompat.Builder(context, EventPump.QuietChannelId)
                .SetContentTitle($"Delta {manifest.Version} is ready")!
                .SetContentText("Checked and signed by your Delta. Install it when you like.")!
                .SetSmallIcon(EventPump.SmallIcon)!
                .SetSilent(true)!
                .SetLocalOnly(true)!
                .SetAutoCancel(true)!
                .SetContentIntent(install)!
                .AddAction(new NotificationCompat.Action(0, "Install", install))!
                .Build();
            NotificationManagerCompat.From(context).Notify(Id, notice);
        };
    }
}
