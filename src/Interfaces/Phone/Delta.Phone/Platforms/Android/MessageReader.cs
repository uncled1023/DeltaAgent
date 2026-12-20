using System.Text.RegularExpressions;
using Android.App;
using Android.Content;
using Android.Service.Notification;
using AndroidX.Core.App;
using Delta.Phone.Assistant;

namespace Delta.Phone;

/// <summary>A messaging or voicemail app Delta can read notifications from.</summary>
public sealed record MessageApp(string Package, string Label, bool Voicemail);

/// <summary>
/// Reads texts and voicemail transcripts from other apps' notifications (Android "notification
/// access", which the user grants in system settings) and passes them to Delta, which turns them
/// into open loops. Notifications are the only way to see RCS chats in Google Messages, and they
/// work the same for WhatsApp, Signal and the rest. Only apps on <see cref="Apps"/> that are
/// switched on in Settings are read; verification codes never leave the phone.
/// Limits: messages you read inside the app without a notification, and replies typed in the app,
/// aren't seen (replies sent from the notification usually are).
/// </summary>
[Service(Exported = true, Label = "Delta", Permission = "android.permission.BIND_NOTIFICATION_LISTENER_SERVICE")]
[IntentFilter(["android.service.notification.NotificationListenerService"])]
public sealed partial class MessageReader : NotificationListenerService
{
    public static readonly MessageApp[] Apps =
    [
        new("com.google.android.apps.messaging", "Messages (texts, RCS)", false),
        new("com.google.android.apps.googlevoice", "Google Voice (texts, voicemail)", false),
        new("com.whatsapp", "WhatsApp", false),
        new("org.thoughtcrime.securesms", "Signal", false),
        new("org.telegram.messenger", "Telegram", false),
        new("com.facebook.orca", "Messenger", false),
        new("com.google.android.dialer", "Phone (voicemail)", true),
        new("com.att.mobile.android.vvm", "AT&T Visual Voicemail", true),
    ];

    /// <summary>Airline and travel apps whose notifications (gate changes, delays, boarding) Delta reads for flight status.</summary>
    public static readonly HashSet<string> TravelApps =
    [
        "com.southwestairlines.mobile", "com.aa.android", "com.united.mobile.android", "com.delta.mobile.android",
        "com.alaskaairlines.android", "com.jetblue.JetBlueAndroid", "com.spirit.customerapp", "com.flyfrontier.android",
        "com.hawaiianairlines.app", "com.allegiant.nativeapp", "com.suncountry.mobile", "com.flybreeze.app",
        "com.aircanada", "com.westjet", "com.ba.mobile", "com.lufthansa.android.lufthansa", "com.airfrance.android.dinamoprd",
        "com.klm.mobile.iflyklm", "com.emirates.ek.android", "com.qatarairways.android",
        "com.google.android.apps.walletnfcrel",  // boarding passes in Google Wallet (gate and boarding updates)
        "com.tripit", "com.flightaware.android.liveFlightTracker", "com.flightradar24free", "com.kayak.android",
        "com.expedia.bookings", "com.google.android.apps.travel.onthego",
    ];

    private static readonly HashSet<string> s_seen = [];

    public static bool IsEnabled(Context context) =>
        NotificationManagerCompat.GetEnabledListenerPackages(context).Contains(context.PackageName!);

    public static bool IsAppOn(string package) => Preferences.Get($"readApp:{package}", true);

    public static void SetAppOn(string package, bool on) => Preferences.Set($"readApp:{package}", on);

    public override void OnNotificationPosted(StatusBarNotification? sbn)
    {
        try
        {
            if (sbn?.Notification is { } travel && TravelApps.Contains(sbn.PackageName ?? ""))
            {
                ForwardTravel(sbn.PackageName!, travel);
                return;
            }
            if (sbn?.Notification is not { } n || Apps.FirstOrDefault(a => a.Package == sbn.PackageName) is not { } app)
            {
                return;
            }
            var settings = IPlatformApplication.Current?.Services.GetService<AssistantSettings>();
            if (settings is not { ReadMessages: true, IsPaired: true } || !IsAppOn(app.Package)
                || (n.Flags & NotificationFlags.GroupSummary) != 0)
            {
                return;
            }
            if (Parse(app, n) is { Messages.Count: > 0 } batch)
            {
                TextOutbox.Enqueue(batch);  // saved first, sent when Delta is reachable
            }
        }
        catch (Exception ex)
        {
            Android.Util.Log.Info("Delta", $"Reading a notification failed: {ex.Message}");
        }
    }

    /// <summary>A travel app's notification, to Delta (it keeps only ones about a booked flight). Codes never leave the phone.</summary>
    private static void ForwardTravel(string package, Notification n)
    {
        var settings = IPlatformApplication.Current?.Services.GetService<AssistantSettings>();
        var delta = IPlatformApplication.Current?.Services.GetService<DeltaClient>();
        if (settings is not { IsPaired: true } || delta is null || (n.Flags & NotificationFlags.GroupSummary) != 0)
        {
            return;
        }
        var extras = n.Extras;
        var title = extras?.GetCharSequence(Notification.ExtraTitle)?.ToString()?.Trim() ?? "";
        var text = (extras?.GetCharSequence(Notification.ExtraBigText) ?? extras?.GetCharSequence(Notification.ExtraText))?.ToString()?.Trim() ?? "";
        var when = n.When > 0 ? n.When : Java.Lang.JavaSystem.CurrentTimeMillis();
        if ($"{title}{text}".Length == 0 || IsSecret(text) || !Seen(package, title, title, text, when))
        {
            return;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                await delta.SendFlightNotificationAsync(package, title, text, DateTimeOffset.FromUnixTimeMilliseconds(when));
            }
            catch (Exception ex)
            {
                Android.Util.Log.Info("Delta", $"Sending a travel notification failed: {ex.Message}");
            }
        });
    }

    private static TextBatch? Parse(MessageApp app, Notification n)
    {
        var extras = n.Extras;
        var title = extras?.GetCharSequence(Notification.ExtraTitle)?.ToString()?.Trim() ?? "";
        var text = (extras?.GetCharSequence(Notification.ExtraBigText) ?? extras?.GetCharSequence(Notification.ExtraText))?.ToString()?.Trim() ?? "";

        var style = NotificationCompat.MessagingStyle.ExtractMessagingStyleFromNotification(n);
        if (style is not null && style.Messages.Count > 0)
        {
            var conversation = style.ConversationTitle?.ToString() is { Length: > 0 } t ? t : title;
            var me = style.User?.Name?.ToString();
            var messages = new List<TextIn>();
            foreach (var m in style.Messages)
            {
                var body = m.Text?.ToString()?.Trim() ?? "";
                var sender = m.Person?.Name?.ToString();
                var fromMe = m.Person is null || (me is not null && sender == me);
                if (body.Length > 0 && !IsSecret(body) && Seen(app.Package, conversation, sender, body, m.Timestamp))
                {
                    messages.Add(new TextIn(fromMe ? null : sender ?? conversation, fromMe, body,
                        DateTimeOffset.FromUnixTimeMilliseconds(m.Timestamp)));
                }
            }
            return new TextBatch(app.Package, conversation, style.IsGroupConversation, "text", messages);
        }

        // Voicemail: the notification's text is the transcript (when the carrier/app made one).
        if (app.Voicemail || $"{title} {text}".Contains("voicemail", StringComparison.OrdinalIgnoreCase))
        {
            if (!$"{title} {text}".Contains("voicemail", StringComparison.OrdinalIgnoreCase) || text.Length < 15
                || n.Category == Notification.CategoryMissedCall)
            {
                return null;  // "New voicemail" with no transcript, or a missed call
            }
            var caller = VoicemailPrefix().Replace(title, "").Trim();
            if (caller.Length == 0)
            {
                caller = "Unknown caller";
            }
            var when = n.When > 0 ? n.When : Java.Lang.JavaSystem.CurrentTimeMillis();
            return Seen(app.Package, caller, caller, text, when)
                ? new TextBatch(app.Package, caller, false, "voicemail", [new TextIn(caller, false, text, DateTimeOffset.FromUnixTimeMilliseconds(when))])
                : null;
        }

        // A messaging app without MessagingStyle: title = sender, text = message.
        if (title.Length > 0 && text.Length > 0 && !IsSecret(text) && Seen(app.Package, title, title, text, n.When))
        {
            return new TextBatch(app.Package, title, false, "text",
                [new TextIn(title, false, text, DateTimeOffset.FromUnixTimeMilliseconds(n.When > 0 ? n.When : Java.Lang.JavaSystem.CurrentTimeMillis()))]);
        }
        return null;
    }

    /// <summary>Notifications are re-posted with the whole recent history; only pass on each message once.</summary>
    private static bool Seen(string package, string conversation, string? sender, string body, long time)
    {
        var key = $"{package}|{conversation}|{sender}|{time}|{body.GetHashCode()}";
        lock (s_seen)
        {
            if (!s_seen.Add(key))
            {
                return false;
            }
            if (s_seen.Count > 2000)
            {
                s_seen.Clear();  // Delta de-duplicates too
                s_seen.Add(key);
            }
            return true;
        }
    }

    /// <summary>Verification codes and passwords stay on the phone.</summary>
    internal static bool IsSecret(string body) =>
        (CodeWords().IsMatch(body) && CodeDigits().IsMatch(body)) || body.Contains("password", StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex(@"\b(code|otp|passcode|pin|verification|verify|2fa|one[- ]time|login|sign[- ]in)\b", RegexOptions.IgnoreCase)]
    private static partial Regex CodeWords();

    [GeneratedRegex(@"\b\d{4,8}\b|\b\d{3}[- ]\d{3}\b")]
    private static partial Regex CodeDigits();

    [GeneratedRegex(@"^(new\s+)?voicemail(\s+from)?[:\s]*", RegexOptions.IgnoreCase)]
    private static partial Regex VoicemailPrefix();
}
