using Android.Content;
using Android.Media;
using Delta.Phone.Assistant;
using Delta.Phone.Voice;

namespace Delta.Phone;

/// <summary>
/// This phone or tablet as a room's device (docs/presence.md, "Room mode"): it answers "hey Delta" aloud and keeps its own
/// timers. It lives with the app, not with the screen, so a timer rings whatever is showing.
/// </summary>
public sealed class RoomDevice
{
    private const string TimersKey = "roomTimers";
    private static readonly TimeSpan RingsFor = TimeSpan.FromMinutes(2);

    private readonly ReplySpeaker _speaker;
    private System.Threading.Timer? _tick;
    private CancellationTokenSource? _ringing;

    public RoomDevice(AssistantSettings settings, DeltaClient delta, SpeechListener speech, ReplySpeaker speaker)
    {
        _speaker = speaker;
        Timers = new RoomTimers(Preferences.Get(TimersKey, ""), saved => Preferences.Set(TimersKey, saved));
        Talk = new RoomTalk(() =>
        {
            Earcon.Ready();
            return speech.ListenAsync(settings.PreferOnDeviceSpeech);
        }, speech.Cancel, delta.AskInRoomAsync, text => speaker.SpeakAsync(text), speaker.Stop, Timers);
        Talk.Changed += OnChanged;
    }

    public RoomTalk Talk { get; }
    public RoomTimers Timers { get; }

    /// <summary>The timer that's ringing, or null.</summary>
    public RoomTimer? Ringing { get; private set; }

    /// <summary>What's on the screen changed (on the main thread).</summary>
    public event Action? Changed;

    /// <summary>Watches its timers (while the app runs as a room's device).</summary>
    public void Start() => _tick ??= new System.Threading.Timer(_ => CheckTimers(), null, TimeSpan.Zero, TimeSpan.FromMilliseconds(500));

    public void Stop()
    {
        _tick?.Dispose();
        _tick = null;
        StopRinging();
    }

    /// <summary>"Hey Delta", or a tap: quiets a ringing timer first; else talks (or stops).</summary>
    public Task PokeAsync(bool tapped)
    {
        if (StopRinging())
        {
            return Task.CompletedTask;
        }
        return tapped ? Talk.TapAsync() : Talk.StartAsync();
    }

    private bool StopRinging()
    {
        if (Interlocked.Exchange(ref _ringing, null) is not { } ringing)
        {
            return false;
        }
        ringing.Cancel();
        if (Talk.State == RoomState.Idle)
        {
            _speaker.Stop();  // "The 10 minute timer is done"
        }
        Ringing = null;
        OnChanged();
        return true;
    }

    private void OnChanged() => MainThread.BeginInvokeOnMainThread(() => Changed?.Invoke());

    private void CheckTimers()
    {
        foreach (var due in Timers.TakeDue(DateTimeOffset.Now))
        {
            StopRinging();
            var stop = new CancellationTokenSource();
            Ringing = due;
            _ringing = stop;
            OnChanged();
            _ = RingAsync(due, stop);
        }
    }

    /// <summary>Rings in bursts, so "hey Delta" can be heard in between, until it's stopped or two minutes are up.</summary>
    private async Task RingAsync(RoomTimer timer, CancellationTokenSource stop)
    {
        Ringtone? tone = null;
        try
        {
            while (Talk.State != RoomState.Idle)
            {
                await Task.Delay(300, stop.Token);  // not over a conversation
            }
            var until = DateTime.UtcNow + RingsFor;
            if ((RingtoneManager.GetDefaultUri(RingtoneType.Alarm) ?? RingtoneManager.GetDefaultUri(RingtoneType.Notification)) is { } uri)
            {
                tone = RingtoneManager.GetRingtone(Android.App.Application.Context, uri);
                if (tone is not null)
                {
                    tone.AudioAttributes = new AudioAttributes.Builder().SetUsage(AudioUsageKind.Alarm)!.SetContentType(AudioContentType.Sonification)!.Build();
                }
            }
            await _speaker.SpeakAsync($"The {timer.Name} timer is done.");
            while (DateTime.UtcNow < until && !stop.IsCancellationRequested)
            {
                tone?.Play();
                await Task.Delay(TimeSpan.FromSeconds(4), stop.Token);
                tone?.Stop();
                await Task.Delay(TimeSpan.FromSeconds(3), stop.Token);
            }
        }
        catch (System.OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Android.Util.Log.Warn("Delta", $"timer ring: {ex.Message}");
        }
        finally
        {
            tone?.Stop();
            if (Interlocked.CompareExchange(ref _ringing, null, stop) == stop)
            {
                Ringing = null;
                OnChanged();
            }
        }
    }

    /// <summary>
    /// The room's screen shows over the lock screen and can light the display (there's nothing of yours on it); your own
    /// phone's never does.
    /// </summary>
    public static void ShowOverLockScreen(bool on)
    {
        if (Platform.CurrentActivity is { } activity && OperatingSystem.IsAndroidVersionAtLeast(27))
        {
            activity.SetShowWhenLocked(on);
            activity.SetTurnScreenOn(on);
        }
    }

    /// <summary>The screen's brightness for this app: 0 to 1, or null for the phone's own.</summary>
    public static void SetBrightness(float? level)
    {
        if (Platform.CurrentActivity?.Window is { Attributes: { } attributes } window)
        {
            attributes.ScreenBrightness = level ?? -1f;  // BRIGHTNESS_OVERRIDE_NONE
            window.Attributes = attributes;
        }
    }

    /// <summary>
    /// Something of yours may be on this phone: it's paired as yours, was once, or has Delta's copies from then. It can't be
    /// left in a room like that.
    /// </summary>
    public static bool HasTracesOfYou(AssistantSettings settings)
    {
        if (settings.WasYours)
        {
            return true;
        }
        var offline = Path.Combine(FileSystem.AppDataDirectory, "offline");
        return Directory.Exists(offline) && Directory.EnumerateFiles(offline, "*", SearchOption.AllDirectories).Any(f => Path.GetFileName(f) != "log.txt");
    }

    /// <summary>
    /// Android's "clear storage" for this app: every file, key, setting, alarm, geofence and permission. Android closes the
    /// app; opened again, it's as if just installed. False if Android wouldn't.
    /// </summary>
    public static bool ClearEverything() =>
        (Android.App.Application.Context.GetSystemService(Context.ActivityService) as Android.App.ActivityManager)?.ClearApplicationUserData() == true;
}
