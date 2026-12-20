using Android.Content;
using Android.Content.PM;
using Android.Media;
using Android.OS;
using AndroidX.Core.Content;
using Delta.Phone.Assist;
using Delta.Phone.Assistant;
using Delta.Phone.Voice;
using Delta.Phone.WatchLink;

namespace Delta.Phone;

/// <summary>
/// "Hey Delta": keeps the microphone open in the background service and runs the wake word model
/// (<see cref="WakeWordDetector"/>) on every 80 ms of audio. When it hears the phrase it beeps and
/// starts a turn: Delta's overlay if the screen is on and Delta is the phone's assistant, otherwise
/// hands-free (listen, answer aloud, reply on the watch too), like START on the watch.
///
/// Android lets a third-party app do this only with the CPU (the low-power hotword chip is for
/// built-in assistants), so it costs some battery, and Android shows its mic-in-use dot. To keep
/// that down, the models skip quiet audio (<see cref="WakeWordDetector.ProcessSkippingQuiet"/>). The mic
/// is let go whenever something else in Delta needs it (speech recognition, reading a reply aloud),
/// and while another app records Android hands this one silence.
/// </summary>
public static class WakeWordListener
{
    private const string Tag = "DeltaWake";
    private static readonly TimeSpan AfterWake = TimeSpan.FromSeconds(3);

    private static readonly object s_lock = new();
    private static Thread? s_thread;
    private static volatile bool s_running;
    private static int s_holds;
    private static bool s_speaking;
    private static DateTime s_quietUntil;
    private static string s_state = "Off.";

    /// <summary>What it's doing, for Settings ("Listening for “hey Delta”.", "Paused: Delta is using the mic.").</summary>
    public static string State
    {
        get => s_state;
        private set
        {
            if (s_state == value)
            {
                return;
            }
            s_state = value;
            MainThread.BeginInvokeOnMainThread(() => StateChanged?.Invoke(value));
        }
    }

    public static event Action<string>? StateChanged;

    public static bool IsRunning => s_running;

    /// <summary>
    /// When it wakes, by the Sensitivity setting (0 = less, 1 = normal, 2 = more): the score has to
    /// reach the threshold on <c>Frames</c> 80 ms frames in a row. Two frames in a row halves false
    /// wakes for a few points of recall (wakeword/evaluate.py measures both).
    /// </summary>
    public static (float Threshold, int Frames) Trigger(int sensitivity) => sensitivity switch
    {
        0 => (0.7f, 2),
        2 => (0.3f, 1),
        _ => (0.5f, 2),
    };

    public static bool HasPermission(Context context) =>
        ContextCompat.CheckSelfPermission(context, Android.Manifest.Permission.RecordAudio) == Permission.Granted;

    /// <summary>Starts listening if "Hey Delta" is on (called by the background service and by Settings).</summary>
    public static void Start(Context context)
    {
        var services = IPlatformApplication.Current?.Services;
        var settings = services?.GetService<AssistantSettings>();
        if (settings is not { WakeWord: true })
        {
            State = "Off.";
            return;
        }
        if (!HasPermission(context))
        {
            State = "Needs microphone permission.";
            return;
        }
        if (!AssistantService.IsRunning)
        {
            State = "Waiting for Delta's background service (open the app once).";
            return;
        }
        lock (s_lock)
        {
            if (s_running)
            {
                return;
            }
            s_thread?.Join(1000);  // a just-stopped loop lets go of the mic within one read
            s_running = true;
            var speaker = services!.GetService<ReplySpeaker>();
            if (speaker is not null)
            {
                speaker.SpeakingChanged -= OnSpeaking;
                speaker.SpeakingChanged += OnSpeaking;
            }
            s_thread = new Thread(() => Loop(context.ApplicationContext!, settings)) { IsBackground = true, Name = "hey-delta" };
            s_thread.Start();
        }
        AssistantService.RefreshNotification();
    }

    public static void Stop()
    {
        lock (s_lock)
        {
            s_running = false;
        }
        State = "Off.";
        AssistantService.RefreshNotification();
    }

    /// <summary>
    /// Lets go of the microphone until the returned handle is disposed (speech recognition needs it to
    /// itself). Returns once the mic is released, so the caller can open it straight away.
    /// </summary>
    public static async Task<IDisposable> HoldAsync()
    {
        Interlocked.Increment(ref s_holds);
        // The loop notices within one 80 ms read.
        for (var i = 0; i < 10 && s_recording; i++)
        {
            await Task.Delay(30);
        }
        return new Release();
    }

    private sealed class Release : IDisposable
    {
        private int _done;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) == 0)
            {
                Interlocked.Decrement(ref s_holds);
            }
        }
    }

    private static volatile bool s_recording;

    private static void OnSpeaking(bool speaking) => s_speaking = speaking;  // don't wake on Delta's own voice

    private static bool Paused => s_holds > 0 || s_speaking || DateTime.UtcNow < s_quietUntil;

    // "Only while charging" / "Only on Wi‑Fi": what the phone is waiting for ("charging", "on Wi‑Fi"),
    // or null when it may listen. Checked every few seconds, and at once after the settings change.
    private static volatile string? s_waitingFor;
    private static volatile bool s_recheck = true;
    private static readonly TimeSpan CheckWhileListening = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan CheckWhileWaiting = TimeSpan.FromSeconds(2);

    /// <summary>What it waits for before listening ("charging and on Wi‑Fi"), or null when it may listen.</summary>
    public static string? WaitingFor => s_running ? s_waitingFor : null;

    /// <summary>Listening right now, or about to (on, and not waiting for the charger or Wi‑Fi).</summary>
    public static bool IsListening => s_running && s_waitingFor is null;

    /// <summary>The charging or Wi‑Fi setting changed: check them again straight away.</summary>
    public static void ConditionsChanged() => s_recheck = true;

    private static string? Unmet(Context context, AssistantSettings settings)
    {
        var unmet = new List<string>(2);
        if (settings.WakeWordOnlyCharging && !IsPluggedIn(context))
        {
            unmet.Add("charging");
        }
        if (settings.WakeWordWifiOnly && !Connectivity.Current.ConnectionProfiles.Contains(ConnectionProfile.WiFi))
        {
            unmet.Add("on Wi‑Fi");
        }
        return unmet.Count == 0 ? null : string.Join(" and ", unmet);
    }

    /// <summary>On a charger (AC, USB or wireless), charging or already full.</summary>
    private static bool IsPluggedIn(Context context)
    {
        // The battery broadcast is sticky: registering with no receiver just returns the latest one.
        using var filter = new IntentFilter(Intent.ActionBatteryChanged);
        using var battery = context.RegisterReceiver(null, filter);
        return battery?.GetIntExtra(BatteryManager.ExtraPlugged, 0) > 0;
    }

    private static void Loop(Context context, AssistantSettings settings)
    {
        WakeWordDetector? detector = null;
        AudioRecord? record = null;
        try
        {
            detector = new WakeWordDetector(Asset(context, "wakeword/melspectrogram.onnx"),
                Asset(context, "wakeword/embedding_model.onnx"), WakeWordModels.Load(context));
            var frame = new short[WakeWordDetector.FrameSamples];
            var lastReport = DateTime.UtcNow;
            var above = 0;  // frames in a row at or over the threshold
            var bursts = new WakeWordBursts(context);
            var nextCheck = DateTime.MinValue;
            s_recheck = true;
            while (s_running)
            {
                if (s_recheck || DateTime.UtcNow >= nextCheck)
                {
                    s_recheck = false;
                    var waiting = Unmet(context, settings);
                    nextCheck = DateTime.UtcNow + (waiting is null ? CheckWhileListening : CheckWhileWaiting);
                    if (waiting != s_waitingFor)
                    {
                        s_waitingFor = waiting;
                        Android.Util.Log.Info(Tag, waiting is null ? "conditions met: listening" : $"waiting until the phone is {waiting}");
                        AssistantService.RefreshNotification();
                    }
                }
                if (s_waitingFor is { } until)
                {
                    Close(ref record);
                    State = $"Paused until the phone is {until}.";
                    Thread.Sleep(250);
                    continue;
                }
                if (Paused)
                {
                    if (record is not null)
                    {
                        Close(ref record);
                        State = "Paused: Delta is using the microphone.";
                    }
                    Thread.Sleep(100);
                    continue;
                }
                if (record is null)
                {
                    record = Open();
                    if (record is null)
                    {
                        State = "Couldn't open the microphone; retrying.";
                        Thread.Sleep(5000);
                        continue;
                    }
                    detector.Reset();  // nothing from before the pause counts
                    bursts.Clear();
                    above = 0;
                    State = Listening(detector);
                }

                if (!ReadFrame(record, frame))
                {
                    Close(ref record);
                    Thread.Sleep(500);
                    continue;
                }
                // The models only run when there's sound; quiet stretches cost just the mic read.
                var score = detector.ProcessSkippingQuiet(frame);
                if (DateTime.UtcNow - lastReport > TimeSpan.FromMinutes(1))
                {
                    lastReport = DateTime.UtcNow;
                    State = Listening(detector);
                }
                var (threshold, frames) = Trigger(settings.WakeWordSensitivity);
                above = score >= threshold ? above + 1 : 0;
                var woke = above >= frames;
                bursts.Add(frame, detector.LastFrameRan, score, woke, settings.WakeWordKeepRecordings);
                if (woke)
                {
                    above = 0;
                    Android.Util.Log.Info(Tag, $"heard “hey delta” ({score:F2})");
                    s_quietUntil = DateTime.UtcNow + AfterWake;  // until the turn takes the mic
                    Close(ref record);
                    Wake(context, score);
                }
            }
        }
        catch (Exception ex)
        {
            Android.Util.Log.Error(Tag, $"wake word stopped: {ex}");
            State = $"Stopped: {ex.Message}";
            s_running = false;
        }
        finally
        {
            Close(ref record);
            detector?.Dispose();
        }
    }

    private static string Listening(WakeWordDetector detector) =>
        (detector.FramesSeen < 750  // the first minute
            ? "Listening for “hey Delta”."
            : $"Listening for “hey Delta”. The model ran on {100.0 * detector.FramesRun / detector.FramesSeen:F0}% of the audio; the rest was quiet.")
        + (Room is not null || IsAssistant(Android.App.Application.Context)
            ? ""
            : " To have it open Delta's panel, make Delta the phone's assistant: Android settings → Apps → Default apps → Digital assistant app. Until then it answers hands-free.");

    /// <summary>This device as a room's, if it is one.</summary>
    private static RoomDevice? Room => IPlatformApplication.Current?.Services is { } services
        && services.GetService<AssistantSettings>() is { IsRoom: true } ? services.GetService<RoomDevice>() : null;

    private static AudioRecord? Open()
    {
        var min = AudioRecord.GetMinBufferSize(WakeWordDetector.SampleRate, ChannelIn.Mono, Encoding.Pcm16bit);
        var record = new AudioRecord(AudioSource.VoiceRecognition, WakeWordDetector.SampleRate, ChannelIn.Mono,
            Encoding.Pcm16bit, Math.Max(min, WakeWordDetector.FrameSamples * 2 * 4));
        if (record.State != Android.Media.State.Initialized)
        {
            record.Release();
            return null;
        }
        record.StartRecording();
        s_recording = true;
        return record;
    }

    private static bool ReadFrame(AudioRecord record, short[] frame)
    {
        var filled = 0;
        while (filled < frame.Length)
        {
            var n = record.Read(frame, filled, frame.Length - filled);
            if (n <= 0)
            {
                Android.Util.Log.Warn(Tag, $"mic read failed ({n})");
                return false;
            }
            filled += n;
        }
        return true;
    }

    private static void Close(ref AudioRecord? record)
    {
        if (record is null)
        {
            return;
        }
        try
        {
            record.Stop();
        }
        catch (Exception)
        {
        }
        record.Release();
        record = null;
        s_recording = false;
    }

    private static byte[] Asset(Context context, string path)
    {
        using var stream = context.Assets!.Open(path);
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }

    /// <summary>True when Delta is the phone's digital assistant, so it can open its panel from anywhere.</summary>
    public static bool IsAssistant(Context context) =>
        OperatingSystem.IsAndroidVersionAtLeast(29)
        && context.GetSystemService(Java.Lang.Class.FromType(typeof(Android.App.Roles.RoleManager))) is Android.App.Roles.RoleManager roles
        && roles.IsRoleHeld(Android.App.Roles.RoleManager.RoleAssistant);

    /// <summary>
    /// Heard it: a buzz and a beep, then Delta's panel, listening. With the screen off it turns the
    /// screen on first, and the panel shows over the lock screen. Android only lets the phone's
    /// assistant open that panel from the background; if Delta isn't the assistant, the turn runs
    /// hands-free instead (answer out loud and on the watch).
    /// </summary>
    private static void Wake(Context context, float score)
    {
        IPlatformApplication.Current?.Services.GetService<AppLog>()?.Append($"Heard “hey Delta” ({score:F2}).");
        if (Room is { } room)
        {
            // In room mode there's no panel and no watch: its own screen, and the answer aloud.
            MainThread.BeginInvokeOnMainThread(() =>
            {
                TurnScreenOn(context);
                _ = room.PokeAsync(tapped: false);
            });
            return;
        }
        Haptics.Buzz();
        Earcon.Ready();
        MainThread.BeginInvokeOnMainThread(async () =>
        {
            try
            {
                if (DeltaVoiceService.Current is { } assistant)
                {
                    TurnScreenOn(context);
                    assistant.Reopen();  // the panel, over whatever's on screen (or the lock screen); it starts listening
                    return;
                }
                Android.Util.Log.Info(Tag, "Delta isn't the phone's assistant: answering hands-free");
                var router = IPlatformApplication.Current?.Services.GetService<WatchMessageRouter>();
                if (router is not null)
                {
                    await router.TalkFromPhoneAsync(aloud: true);
                }
            }
            catch (Exception ex)
            {
                Android.Util.Log.Warn(Tag, $"wake turn failed: {ex.Message}");
            }
        });
    }

    private static void TurnScreenOn(Context context)
    {
        var power = (PowerManager)context.GetSystemService(Context.PowerService)!;
        if (power.IsInteractive)
        {
            return;
        }
        // The only way for a service to light the screen; the panel then keeps it on while it's open.
#pragma warning disable CA1422, CS0618
        s_screenWake ??= power.NewWakeLock(WakeLockFlags.ScreenBright | WakeLockFlags.AcquireCausesWakeup, "Delta:hey-delta");
#pragma warning restore CA1422, CS0618
        s_screenWake.Acquire(3000);  // released on its own after 3 s
    }

    private static PowerManager.WakeLock? s_screenWake;
}
