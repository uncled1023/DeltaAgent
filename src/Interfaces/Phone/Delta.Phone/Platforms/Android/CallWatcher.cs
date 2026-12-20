using Android;
using Android.Content;
using Android.Content.PM;
using Android.Telephony;
using AndroidX.Core.Content;
using Delta.Phone.Assistant;

namespace Delta.Phone;

/// <summary>
/// Person reminders during calls: when a call rings (incoming) or you dial (outgoing), asks Delta
/// for that person's "next time I talk to…" reminders and shows them right away as a Delta
/// notification (mirrored to the watch). Registered by the background service while the setting
/// is on. Needs phone-state and call-log permissions (the call log permission is what lets Android
/// include the caller's number).
/// </summary>
public sealed class CallWatcher : BroadcastReceiver
{
    private static CallWatcher? s_instance;
    private static readonly Dictionary<string, DateTime> s_recent = [];

    public static readonly string[] Permissions =
        [Manifest.Permission.ReadPhoneState, Manifest.Permission.ReadCallLog, Manifest.Permission.ProcessOutgoingCalls];

    public static bool HasPermission(Context context) =>
        ContextCompat.CheckSelfPermission(context, Manifest.Permission.ReadPhoneState) == Permission.Granted
        && ContextCompat.CheckSelfPermission(context, Manifest.Permission.ReadCallLog) == Permission.Granted;

    public static void Start(Context context)
    {
        var settings = IPlatformApplication.Current?.Services.GetService<AssistantSettings>();
        if (s_instance is not null || settings is not { CallReminders: true, IsPaired: true } || !HasPermission(context))
        {
            return;
        }
        var filter = new IntentFilter(TelephonyManager.ActionPhoneStateChanged);
        filter.AddAction(Intent.ActionNewOutgoingCall);  // deprecated, but still delivers the dialed number
        s_instance = new CallWatcher();
        // Both are protected system broadcasts: only Android can send them.
        ContextCompat.RegisterReceiver(context.ApplicationContext!, s_instance, filter, ContextCompat.ReceiverExported);
    }

    public static void Stop(Context context)
    {
        if (s_instance is null)
        {
            return;
        }
        try
        {
            context.ApplicationContext!.UnregisterReceiver(s_instance);
        }
        catch (Java.Lang.IllegalArgumentException)
        {
            // wasn't registered
        }
        s_instance = null;
    }

    public override void OnReceive(Context? context, Intent? intent)
    {
        if (context is null || intent is null)
        {
            return;
        }
        var number = intent.Action switch
        {
            Intent.ActionNewOutgoingCall => intent.GetStringExtra(Intent.ExtraPhoneNumber),
            _ when intent.GetStringExtra(TelephonyManager.ExtraState) == TelephonyManager.ExtraStateRinging
                => intent.GetStringExtra(TelephonyManager.ExtraIncomingNumber),
            _ => null,
        };
        if (string.IsNullOrWhiteSpace(number) || !FirstInAWhile(number))
        {
            return;  // no number (permission), or Android sent the same call twice
        }
        var app = context.ApplicationContext!;
        var pending = GoAsync();
        _ = Task.Run(async () =>
        {
            try
            {
                var delta = IPlatformApplication.Current?.Services.GetService<DeltaClient>();
                if (delta is null)
                {
                    return;
                }
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                var (person, reminders) = await delta.PresenceAsync(number, "call", cts.Token);
                if (person is not null && reminders.Count > 0)
                {
                    EventPump.ShowLocal(app, $"On the phone with {person}", string.Join("\n", reminders.Select(r => "• " + r.Title)),
                        $"delta-person-{person.ToLowerInvariant()}", reminders);
                }
            }
            catch (Exception ex)
            {
                Android.Util.Log.Info("Delta", $"Call reminder lookup failed: {ex.Message}");
            }
            finally
            {
                pending?.Finish();
            }
        });
    }

    private static bool FirstInAWhile(string number)
    {
        lock (s_recent)
        {
            var now = DateTime.UtcNow;
            if (s_recent.TryGetValue(number, out var last) && now - last < TimeSpan.FromMinutes(1))
            {
                return false;
            }
            s_recent[number] = now;
            return true;
        }
    }
}
