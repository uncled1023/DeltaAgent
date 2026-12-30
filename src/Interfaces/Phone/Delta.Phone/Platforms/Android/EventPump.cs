using Android.App;
using Android.Content;
using Android.Content.Res;
using Android.Graphics;
using Android.Text;
using Android.Widget;
using Android.Text.Style;
using AndroidX.Core.App;
using Microsoft.Maui.Platform;
using Delta.Phone.Assistant;

namespace Delta.Phone;

/// <summary>
/// Runs inside the foreground service: long-polls Delta's outbox (GET /api/events, via
/// delta.example.com or the LAN) and shows each item as a Delta notification. Two channels: interruptions (kind nudge:
/// sound, and the Garmin mirrors them to the watch) and quiet (the evening review, notes, system messages: in the shade
/// only, kept off the watch). Buttons settle the thing from the shade (<see cref="NotificationAction"/>) or open Delta to
/// finish it (Later…: pick when). A brief opens Today, the review the review, others the chat.
/// </summary>
public static class EventPump
{
    public const string ChannelId = "delta";
    public const string QuietChannelId = "delta-quiet";
    private const string LastIdKey = "eventsLastId";

    private static CancellationTokenSource? s_cts;

    public static void Start(Context context)
    {
        if (s_cts is not null)
        {
            return;
        }
        CreateChannel(context);
        var cts = s_cts = new CancellationTokenSource();
        _ = Task.Run(() => RunAsync(context, cts.Token));
    }

    public static void Stop()
    {
        s_cts?.Cancel();
        s_cts = null;
    }

    private static async Task RunAsync(Context context, CancellationToken ct)
    {
        var delay = TimeSpan.FromSeconds(5);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var services = IPlatformApplication.Current?.Services;
                var delta = services?.GetService<DeltaClient>();
                var settings = services?.GetService<AssistantSettings>();
                if (delta is null || settings is null || !settings.IsPaired)
                {
                    await Task.Delay(TimeSpan.FromMinutes(1), ct);
                    continue;
                }
                var after = Preferences.Get(LastIdKey, -1L);
                var (items, lastId) = await delta.GetEventsAsync(after, ct);
                for (var at = 0; at < items.Count; at++)
                {
                    var item = items[at];
                    if (Withdrawn.Tag(item.Kind, item.Title, item.Message) is { } over)
                    {
                        NotificationManagerCompat.From(context)!.Cancel(over, NotificationId);
                        continue;
                    }
                    if (item.Kind != "command" && items.Skip(at + 1).Any(later => Withdrawn.Tag(later.Kind, later.Title, later.Message) == item.Tag))
                    {
                        continue;  // dealt with while the phone was out of touch: it needn't buzz first
                    }
                    if (item.Kind == "command")
                    {
                        // Delta asks the phone to do something (an alarm, do not disturb...): do it and answer, no notification.
                        _ = PhoneCommandRunner.RunAsync(context, delta, item, ct);
                        continue;
                    }
                    // A Sealed workspace's: opened here first (an interrupt goes to the watch too: only what may be spoken there).
                    Show(context, await Delta.Phone.Sealing.Sealed.ExpandAsync(item, forWatch: item.Kind == "nudge"));
                    if (item.Kind == "wakeword")
                    {
                        // A "hey Delta" retrain finished: fetch its model if Delta kept one.
                        _ = WakeWordModels.UpdateAsync(delta, ct).ContinueWith(t => Android.Util.Log.Info("DeltaWake",
                            $"model update: {(t.IsFaulted ? t.Exception!.GetBaseException().Message : t.Result ? "installed" : "none")}"), TaskScheduler.Default);
                    }
                }
                Preferences.Set(LastIdKey, lastId);
                if (items.Any(i => i.Kind != "command"))
                {
                    _ = Widget.DeltaWidgetUpdater.RefreshAsync(context);  // something new: the Today widget may show it
                }
                delay = TimeSpan.FromSeconds(5);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                // Offline / Delta down: back off up to 5 minutes.
                Android.Util.Log.Info("Delta", $"Event poll failed: {ex.Message}");
                await Task.Delay(delay, ct).ContinueWith(_ => { }, TaskScheduler.Default);
                delay = TimeSpan.FromSeconds(Math.Min(300, delay.TotalSeconds * 2));
            }
        }
    }

    /// <summary>A Delta notification raised on the phone itself (e.g. person reminders during a call); quiet: not on the watch.</summary>
    public static void ShowLocal(Context context, string title, string message, string tag, IReadOnlyList<NoticeItem>? items = null,
        bool quiet = false)
    {
        CreateChannel(context);
        Show(context, new DeltaEvent(0, quiet ? "note" : "nudge", title, message, tag, Items: items));
    }

    /// <summary>Every Delta notification uses this id; the tag tells them apart (and a reused tag replaces).</summary>
    internal const int NotificationId = 2000;

    internal static int SmallIcon => global::Android.Resource.Drawable.IcDialogInfo;

    /// <summary>
    /// Laid out when it has items (bold titles, a coloured marker per kind, when in grey), else its text. Its buttons first
    /// (Android shows three at most), then Reply if there's room: it sends an answer to Delta from the shade (see
    /// NotificationReply). A brief opens Today and has "Open chat"; the review opens the review; anything else the chat.
    /// </summary>
    /// <remarks>
    /// The layout is our own view in the expanded notification (DecoratedCustomViewStyle: the system still draws the
    /// header, the collapsed line and the buttons). Big text can't carry it: since Android 16 the system strips all
    /// styling from it and collapses blank lines (Notification.BigTextStyle, Flags.cleanUpSpansAndNewLines), while a
    /// custom view is shown as given. The plain text still goes in the big-text extra, for the watch.
    /// </remarks>
    private static void Show(Context context, DeltaEvent item)
    {
        var tag = item.Tag.Length > 0 ? item.Tag : $"delta-{item.Id}";
        var brief = item.Kind == "brief";
        var review = item.Kind == "review";
        var interrupt = item.Kind == "nudge";
        var builder = new NotificationCompat.Builder(context, interrupt ? ChannelId : QuietChannelId)
            .SetContentTitle(item.Title)!
            .SetContentText(item.Lead.Length > 0 ? item.Lead : item.Message)!
            .SetSmallIcon(SmallIcon)!
            .SetAutoCancel(true)!
            .SetCategory(brief || review ? NotificationCompat.CategoryRecommendation : NotificationCompat.CategoryReminder)!
            .SetContentIntent(tag.StartsWith("delta-note-", StringComparison.Ordinal) ? OpenLink(context, $"delta://notes/{tag["delta-note-".Length..]}", tag)
                : review ? OpenLink(context, "delta://review", tag, item.Id)
                : OpenIntent(context, brief ? "today" : "chat", tag, item.Id))!
            .SetDeleteIntent(NotificationFeedback.DismissIntent(context, tag, item.Id))!;
        if (!interrupt)
        {
            builder.SetSilent(true)!.SetLocalOnly(true);  // no sound or buzz, and not bridged to the watch
        }
        var buttons = 0;
        foreach (var action in (item.Actions ?? []).Take(3))
        {
            var intent = action.Id == "review" ? OpenLink(context, "delta://review", $"{tag}:review", item.Id)
                : action.Opens ? OpenLink(context, LaterLink(action.Subject, item.Id, tag, item.Title), $"{tag}:{action.Id}", item.Id)
                : NotificationAction.Intent(context, tag, item.Id, action);
            builder.AddAction(new NotificationCompat.Action(0, action.Label, intent));
            buttons++;
        }
        if (buttons < 3 && !review)
        {
            builder.AddAction(NotificationReply.Action(context, tag, item.Title, item.Message, item.Id));
            buttons++;
        }
        if (brief && buttons < 3)
        {
            builder.AddAction(new NotificationCompat.Action(0, "Open chat", OpenIntent(context, "chat", tag, item.Id)));
        }
        if (item.Items is { Count: > 0 } items)
        {
            var view = new RemoteViews(context.PackageName, Resource.Layout.delta_notification);
            view.SetTextViewText(Resource.Id.delta_title, item.Title);
            view.SetTextViewText(Resource.Id.delta_body, Body(item.Lead, items));
            var extras = new Android.OS.Bundle();
            extras.PutString(NotificationCompat.ExtraBigText, item.Message);  // what the watch and other readers show
            builder.SetStyle(new NotificationCompat.DecoratedCustomViewStyle())!
                .SetCustomBigContentView(view)!
                .AddExtras(extras);
        }
        else
        {
            builder.SetStyle(new NotificationCompat.BigTextStyle().BigText(item.Message));
        }
        // Same tag (e.g. today's brief) replaces the previous notification.
        NotificationManagerCompat.From(context)!.Notify(tag, NotificationId, builder.Build()!);
    }

    /// <summary>
    /// Opens one of Delta's screens (delta://notes/12: a note Delta finished reading). With the outbox id, opening it is
    /// reported to Delta (<see cref="NotificationFeedback"/>).
    /// </summary>
    internal static PendingIntent OpenLink(Context context, string link, string tag, long eventId = 0) =>
        PendingIntent.GetActivity(context, $"{tag}:link".GetHashCode(),
            new Intent(context, typeof(MainActivity)).SetAction(MainActivity.OpenLinkAction).PutExtra(MainActivity.ExtraLink, link)
                .PutExtra(NotificationFeedback.ExtraEvent, eventId)
                .SetFlags(ActivityFlags.SingleTop | ActivityFlags.NewTask),
            PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent)!;

    /// <summary>delta://later?…: the app asks when to bring it back, then takes the notification away.</summary>
    private static string LaterLink(string subject, long eventId, string tag, string title) =>
        $"delta://later?subject={Uri.EscapeDataString(subject)}&event={eventId}&tag={Uri.EscapeDataString(tag)}&title={Uri.EscapeDataString(title)}";

    /// <summary>
    /// Opens the app on a tab ("today", "chat"); one pending intent per notification and tab. With the outbox id, opening
    /// it is reported to Delta (<see cref="NotificationFeedback"/>).
    /// </summary>
    internal static PendingIntent OpenIntent(Context context, string tab, string tag, long eventId = 0) =>
        PendingIntent.GetActivity(context, $"{tag}:{tab}".GetHashCode(),
            new Intent(context, typeof(MainActivity)).SetAction(MainActivity.OpenTabAction).PutExtra("tab", tab)
                .PutExtra(NotificationFeedback.ExtraEvent, eventId)
                .SetFlags(ActivityFlags.SingleTop | ActivityFlags.NewTask),
            PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent)!;

    /// <summary>
    /// The expanded text: the lead, a half-line gap, then a line per item: a marker in its kind's colour (as on
    /// Today), the title in bold, the detail, and when in grey.
    /// </summary>
    private static Java.Lang.ICharSequence Body(string lead, IReadOnlyList<NoticeItem> items)
    {
        // The shade follows the system's dark mode, not the app's (MAUI keeps the app on Midnight), so ask the system.
        var night = (Resources.System!.Configuration!.UiMode & UiMode.NightMask) == UiMode.NightYes;
        Android.Graphics.Color Pick((Microsoft.Maui.Graphics.Color Light, Microsoft.Maui.Graphics.Color Dark) c) =>
            (night ? c.Dark : c.Light).ToPlatform();
        var text = new SpannableStringBuilder();
        if (lead.Length > 0)
        {
            text.Append(lead);
            text.Append("\n");
            Append(text, "\n", new RelativeSizeSpan(0.5f));
        }
        for (var i = 0; i < items.Count; i++)
        {
            var entry = items[i];
            if (i > 0)
            {
                text.Append("\n");
            }
            Append(text, "●  ", new ForegroundColorSpan(Pick(TodayPage.BriefStyle(entry.Category).Tone.Strong)));
            Append(text, entry.Title, new StyleSpan(TypefaceStyle.Bold));
            if (entry.Detail.Length > 0)
            {
                text.Append(": " + entry.Detail);
            }
            if (entry.When.Length > 0)
            {
                Append(text, "  · " + entry.When, new ForegroundColorSpan(Pick(DeltaTheme.TextMuted)));
            }
        }
        return text;
    }

    private static void Append(SpannableStringBuilder text, string part, Java.Lang.Object span)
    {
        var start = text.Length();
        text.Append(part);
        text.SetSpan(span, start, text.Length(), SpanTypes.ExclusiveExclusive);
    }

    private static void CreateChannel(Context context)
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(26))
        {
            return;
        }
        var manager = (NotificationManager)context.GetSystemService(Context.NotificationService)!;
        manager.CreateNotificationChannel(new NotificationChannel(ChannelId, "Delta", NotificationImportance.High)
        {
            Description = "When Delta interrupts: time to leave, you're at the store, reminders you set (also on the watch).",
        });
        manager.CreateNotificationChannel(new NotificationChannel(QuietChannelId, "Delta: quiet", NotificationImportance.Low)
        {
            Description = "The evening review, notes Delta read and system messages: in the shade, no sound, not on the watch.",
        });
    }
}
