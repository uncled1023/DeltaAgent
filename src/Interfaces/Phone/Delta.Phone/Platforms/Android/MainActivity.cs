using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;

namespace Delta.Phone;

/// <summary>
/// The app's one activity. Besides the launcher it handles:
/// - ACTION_ASSIST: makes Delta selectable as the phone's digital assistant (Settings → Apps →
///   Default apps → Digital assistant app), so long-pressing the power button opens Delta listening.
/// - ACTION_SEND (text): "Share → Delta" from any app; the text is attached to your next message.
/// - ACTION_SEND / ACTION_SEND_MULTIPLE (files): save them to Notes or ask about them in Chat (NoteShare).
/// </summary>
[Activity(
    Theme = "@style/Maui.SplashTheme",
    MainLauncher = true,
    Exported = true,
    // SingleTask: an already-open Delta always receives the assistant gesture / a share (OnNewIntent);
    // with SingleTop, Android just brought the task forward and dropped the request.
    LaunchMode = LaunchMode.SingleTask,
    ConfigurationChanges = ConfigChanges.ScreenSize | ConfigChanges.Orientation | ConfigChanges.UiMode |
                           ConfigChanges.ScreenLayout | ConfigChanges.SmallestScreenSize | ConfigChanges.Density)]
[IntentFilter([Intent.ActionAssist], Categories = [Intent.CategoryDefault])]
[IntentFilter(["com.deltaagent.phone.OPEN_CHAT"], Categories = [Intent.CategoryDefault])]
[IntentFilter([Intent.ActionSend], Categories = [Intent.CategoryDefault], DataMimeType = "text/plain", Label = "Delta")]
// Files shared to Delta: Notes or Chat (NoteShare): transcripts, documents, pictures, recordings.
[IntentFilter([Intent.ActionSend, Intent.ActionSendMultiple], Categories = [Intent.CategoryDefault], Label = "Delta",
    DataMimeTypes = ["image/*", "audio/*", "video/*", "application/pdf", "text/vtt", "text/*", "application/x-subrip",
        "application/vnd.openxmlformats-officedocument.wordprocessingml.document", "application/octet-stream"])]
public class MainActivity : MauiAppCompatActivity
{
    /// <summary>Open a tab (extra "tab": "today", "chat"...). Only sent by the app's own notifications, so no intent filter.</summary>
    public const string OpenTabAction = "com.deltaagent.phone.OPEN_TAB";

    /// <summary>Open one of Delta's links (extra "link": delta://today, delta://packages...). From the Today widget, so no intent filter.</summary>
    public const string OpenLinkAction = "com.deltaagent.phone.OPEN_LINK";
    public const string ExtraLink = "link";

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        // Midnight to the edges: the status bar over the page's top colour, the navigation bar over the tabs.
        Window?.SetStatusBarColor(Android.Graphics.Color.ParseColor("#0C1024"));
        Window?.SetNavigationBarColor(Android.Graphics.Color.ParseColor("#1B2148"));
        if (savedInstanceState is null)
        {
            Handle(Intent);
        }
    }

    protected override void OnNewIntent(Intent? intent)
    {
        base.OnNewIntent(intent);
        Handle(intent);
    }

    protected override void OnActivityResult(int requestCode, Result resultCode, Intent? data)
    {
        base.OnActivityResult(requestCode, resultCode, data);
        ScreenLock.Answered(requestCode, resultCode);
    }

    private static void Handle(Intent? intent)
    {
        if (intent?.Action is Intent.ActionAssist or Intent.ActionSend or Intent.ActionSendMultiple)
        {
            Android.Util.Log.Info("Delta", $"Launch request: {intent.Action}");
        }
        if (IPlatformApplication.Current?.Services is { } services && services.GetService<Assistant.AssistantSettings>() is { IsRoom: true })
        {
            if (intent?.Action == Intent.ActionAssist)
            {
                MainThread.BeginInvokeOnMainThread(() => _ = services.GetRequiredService<RoomDevice>().PokeAsync(tapped: false));
            }
            return;  // a room's device has only its own screen
        }
        switch (intent?.Action)
        {
            case Intent.ActionAssist:
                LaunchRequests.Post(new LaunchRequest.Assist());
                break;
            case "com.deltaagent.phone.OPEN_CHAT":
                LaunchRequests.Post(new LaunchRequest.OpenChat());
                break;
            case OpenTabAction when intent.GetStringExtra("tab") is { Length: > 0 } tab:
                // From a Delta notification (EventPump): the chat (reloaded, so a reply sent from the notification shows) or a tab.
                NotificationFeedback.Report(NotificationFeedback.EventOf(intent), "opened");
                if (tab == "chat")
                {
                    LaunchRequests.Post(new LaunchRequest.OpenChat());
                }
                else
                {
                    MainThread.BeginInvokeOnMainThread(() => _ = AppShell.GoToTabAsync(tab));
                }
                break;
            case OpenLinkAction when intent.GetStringExtra(ExtraLink) is { Length: > 0 } link:
                // From a notification (the review, Later…): reported as opened. The widget's links carry no id.
                NotificationFeedback.Report(NotificationFeedback.EventOf(intent), "opened");
                MainThread.BeginInvokeOnMainThread(async () =>
                {
                    // On a cold start the shell isn't up yet: wait for it (a few seconds at most).
                    for (var i = 0; i < 50 && Shell.Current is null; i++)
                    {
                        await Task.Delay(100);
                    }
                    await SourceLinks.OpenAsync(link);
                });
                break;
            case Intent.ActionSend or Intent.ActionSendMultiple when intent.HasExtra(Intent.ExtraStream):
                MainThread.BeginInvokeOnMainThread(() => _ = NoteShare.HandleAsync(intent));
                break;
            case Intent.ActionSend when intent.GetStringExtra(Intent.ExtraText) is { Length: > 0 } text:
                LaunchRequests.Post(new LaunchRequest.Share(text, intent.GetStringExtra(Intent.ExtraSubject)));
                break;
        }
    }
}
