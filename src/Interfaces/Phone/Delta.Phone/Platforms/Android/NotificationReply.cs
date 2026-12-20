using Android.App;
using Android.Content;
using AndroidX.Core.App;
using AndroidX.Core.Graphics.Drawable;
using Delta.Phone.Assistant;
using Person = AndroidX.Core.App.Person;
using RemoteInput = AndroidX.Core.App.RemoteInput;

namespace Delta.Phone;

/// <summary>
/// Reply on a Delta notification: what you type goes to Delta like a chat message (source "notification"), and the
/// notification becomes the exchange: what it said, your words, then Delta's answer, with Reply again to keep going.
/// The first reply also tells Delta what the notification said, so "move that to Friday" has its "that". The chat
/// shows the exchange too.
/// </summary>
[BroadcastReceiver(Exported = false)]
public sealed class NotificationReply : BroadcastReceiver
{
    private const string Key = "deltaReply";

    /// <summary>The same, on a notification shown before the app named it in camel case.</summary>
    private const string OldKey = "delta_reply";

    /// <param name="shown">What the notification said, sent with the first reply; null on a conversation already going.</param>
    /// <param name="eventId">The outbox id of the notification, so the first reply is reported to Delta as feedback.</param>
    public static NotificationCompat.Action Action(Context context, string tag, string title, string? shown, long eventId = 0)
    {
        var intent = new Intent(context, typeof(NotificationReply)).PutExtra("tag", tag).PutExtra("title", title)
            .PutExtra(NotificationFeedback.ExtraEvent, eventId);
        if (shown is not null)
        {
            intent.PutExtra("shown", shown);
        }
        // Mutable: Android adds the typed text to it.
        var pending = PendingIntent.GetBroadcast(context, $"{tag}:reply".GetHashCode(), intent,
            PendingIntentFlags.Mutable | PendingIntentFlags.UpdateCurrent)!;
        return new NotificationCompat.Action.Builder(0, "Reply", pending)
            .AddRemoteInput(new RemoteInput.Builder(Key).SetLabel("Reply to Delta")!.Build())!
            .SetSemanticAction(NotificationCompat.Action.SemanticActionReply)!
            .SetAllowGeneratedReplies(false)!
            .SetShowsUserInterface(false)!
            .Build()!;
    }

    public override void OnReceive(Context? context, Intent? intent)
    {
        var text = intent is null ? null : RemoteInput.GetResultsFromIntent(intent) is { } results
            ? (results.GetCharSequence(Key) ?? results.GetCharSequence(OldKey))?.ToString()?.Trim() : null;
        if (context is null || intent is null || string.IsNullOrEmpty(text))
        {
            return;
        }
        var app = context.ApplicationContext!;
        NotificationFeedback.Report(NotificationFeedback.EventOf(intent), "replied");
        var tag = intent.GetStringExtra("tag") ?? "delta";
        var title = intent.GetStringExtra("title") ?? "Delta";
        var shown = intent.GetStringExtra("shown");
        var style = Conversation(app, tag, title, shown);
        style.AddMessage(text, Now(), (Person?)null);  // null: the user
        // Shows what was sent at once (Android's spinner on the reply field waits for this), without a buzz.
        Post(app, tag, title, style, silent: true);
        // The answer can take a while; the foreground service keeps the app running meanwhile.
        _ = Task.Run(async () =>
        {
            string answer;
            try
            {
                var delta = IPlatformApplication.Current?.Services.GetService<DeltaClient>()
                    ?? throw new InvalidOperationException("Delta isn't set up");
                var attachments = shown is { Length: > 0 } ? new[] { new AskAttachment("notification", null, null, shown, title) } : null;
                var reply = await delta.AskAsync(text, "notification", attachments: attachments);  // Delta gives up on it after 10 minutes
                answer = reply.Text.Length > 0 ? reply.Text : "(no answer)";
                ChatPage.NotifyChangedElsewhere();
            }
            catch (Exception ex) when (ex is AnswerPendingException or TurnEndedException)  // Delta has it: nothing to send again
            {
                answer = ex.Message;
                ChatPage.NotifyChangedElsewhere();
            }
            catch (Exception ex)
            {
                Android.Util.Log.Info("Delta", $"Notification reply failed: {ex.Message}");
                answer = $"That didn't reach me ({ex.Message}). Open the chat to try again.";
            }
            style.AddMessage(answer, Now(), DeltaPerson(app));
            Post(app, tag, title, style, silent: false);
        });
    }

    /// <summary>The exchange so far: carried on from the notification if it already is one, else started from what it said.</summary>
    private static NotificationCompat.MessagingStyle Conversation(Context context, string tag, string title, string? shown)
    {
        var manager = (NotificationManager)context.GetSystemService(Context.NotificationService)!;
        var active = manager.GetActiveNotifications()?.FirstOrDefault(n => n.Tag == tag && n.Id == EventPump.NotificationId)?.Notification;
        if (active is not null && NotificationCompat.MessagingStyle.ExtractMessagingStyleFromNotification(active) is { } going)
        {
            return going;
        }
        var style = new NotificationCompat.MessagingStyle(new Person.Builder().SetName("You")!.Build()!);
        // A "group" conversation shows the title (the brief's, the reminder's) over the messages, each with who said it.
        style.SetConversationTitle(title);
        style.SetGroupConversation(true);
        if (shown is { Length: > 0 })
        {
            style.AddMessage(shown, Now(), DeltaPerson(context));
        }
        return style;
    }

    private static void Post(Context context, string tag, string title, NotificationCompat.MessagingStyle style, bool silent)
    {
        var notification = new NotificationCompat.Builder(context, EventPump.ChannelId)
            .SetSmallIcon(EventPump.SmallIcon)!
            .SetStyle(style)!
            .SetCategory(NotificationCompat.CategoryMessage)!
            .SetContentIntent(EventPump.OpenIntent(context, "chat", tag))!
            .AddAction(Action(context, tag, title, shown: null))!
            .SetSilent(silent)!
            .SetAutoCancel(true)!
            .Build()!;
        NotificationManagerCompat.From(context)!.Notify(tag, EventPump.NotificationId, notification);
    }

    private static Person DeltaPerson(Context context) => new Person.Builder()
        .SetName("Delta")!
        .SetKey("delta")!
        .SetIcon(IconCompat.CreateWithResource(context, Resource.Mipmap.appicon_round))!
        .Build()!;

    private static long Now() => DateTimeOffset.Now.ToUnixTimeMilliseconds();
}
