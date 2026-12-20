using Android.App;
using Android.Content;
using AndroidX.Core.App;
using Delta.Phone.Assistant;

namespace Delta.Phone;

/// <summary>
/// A button on a Delta notification that settles it from the shade: Done, Not a thing, Asked it, Drop it. Tells Delta
/// (POST /api/act, which also counts it as the notification's engagement) and takes the notification away. If Delta
/// can't be reached, the notification stays and says so. Later… isn't here: it opens the app to pick when
/// (<see cref="LaterSheet"/>).
/// </summary>
[BroadcastReceiver(Exported = false)]
public sealed class NotificationAction : BroadcastReceiver
{
    private const string ExtraSubject = "subject";
    private const string ExtraAction = "action";
    private const string ExtraTag = "tag";

    public static PendingIntent Intent(Context context, string tag, long eventId, NoticeAction action) =>
        PendingIntent.GetBroadcast(context, $"{tag}:act:{action.Id}".GetHashCode(),
            new Intent(context, typeof(NotificationAction)).PutExtra(ExtraSubject, action.Subject).PutExtra(ExtraAction, action.Id)
                .PutExtra(ExtraTag, tag).PutExtra(NotificationFeedback.ExtraEvent, eventId),
            PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent)!;

    public override void OnReceive(Context? context, Intent? intent)
    {
        if (context is null || intent?.GetStringExtra(ExtraSubject) is not { Length: > 0 } subject
            || intent.GetStringExtra(ExtraAction) is not { Length: > 0 } action)
        {
            return;
        }
        var app = context.ApplicationContext!;
        var tag = intent.GetStringExtra(ExtraTag) ?? "";
        var eventId = NotificationFeedback.EventOf(intent);
        var pending = GoAsync();
        _ = Task.Run(async () =>
        {
            try
            {
                var delta = IPlatformApplication.Current?.Services.GetService<DeltaClient>()
                    ?? throw new InvalidOperationException("Delta isn't set up");
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                await delta.ActAsync(subject, action, null, eventId, "notification", cts.Token);
                NotificationManagerCompat.From(app)!.Cancel(tag, EventPump.NotificationId);
                _ = Widget.DeltaWidgetUpdater.RefreshAsync(app);
            }
            catch (Exception ex)
            {
                Android.Util.Log.Info("Delta", $"Notification action {action} on {subject} failed: {ex.Message}");
                EventPump.ShowLocal(app, "Couldn't reach Delta", $"That wasn't saved ({ex.Message}). Open Delta to try again.",
                    $"{tag}-failed", quiet: true);
            }
            finally
            {
                pending?.Finish();
            }
        });
    }
}
