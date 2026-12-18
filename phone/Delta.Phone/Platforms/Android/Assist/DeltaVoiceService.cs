using Android.App;
using Android.Content;
using Android.OS;
using Android.Service.Voice;
using Android.Speech;

namespace Delta.Phone.Assist;

/// <summary>
/// Delta as Android's assistant. When it's the default digital assistant, the assistant gesture
/// (long-press power) opens a <see cref="DeltaSession"/>: Delta's overlay over whatever app is open,
/// with that screen's text and a screenshot available to it.
/// </summary>
[Service(Name = "com.deltaagent.phone.DeltaVoiceService", Exported = true, Label = "Delta",
    Permission = "android.permission.BIND_VOICE_INTERACTION")]
[IntentFilter(["android.service.voice.VoiceInteractionService"])]
[MetaData("android.voice_interaction", Resource = "@xml/voice_interaction")]
public sealed class DeltaVoiceService : VoiceInteractionService
{
    /// <summary>The running service, so the attach helper can bring the overlay back.</summary>
    public static DeltaVoiceService? Current { get; private set; }

    public override void OnReady()
    {
        base.OnReady();
        Android.Util.Log.Info("DeltaAssist", "assistant service ready");
        Current = this;
    }

    public override void OnShutdown()
    {
        Current = null;
        base.OnShutdown();
    }

    /// <summary>Shows the overlay again (after taking a photo or picking a file for it).</summary>
    public void Reopen() => ShowSession(new Bundle(), 0);
}

[Service(Name = "com.deltaagent.phone.DeltaSessionService", Exported = true,
    Permission = "android.permission.BIND_VOICE_INTERACTION")]
public sealed class DeltaSessionService : VoiceInteractionSessionService
{
    public override VoiceInteractionSession OnNewSession(Bundle? args)
    {
        Android.Util.Log.Info("DeltaAssist", "new session");
        return new DeltaSession(this);
    }
}

/// <summary>
/// Android requires an assistant to name a recognition service; Delta uses the phone's own
/// recogniser, so this one only says it's busy.
/// </summary>
[Service(Name = "com.deltaagent.phone.DeltaRecognitionService", Exported = true,
    Permission = "android.permission.BIND_VOICE_INTERACTION")]
[IntentFilter([RecognitionService.ServiceInterface])]
public sealed class DeltaRecognitionService : RecognitionService
{
    protected override void OnStartListening(Intent? recognizerIntent, Callback? listener) =>
        listener?.Error(SpeechRecognizerError.RecognizerBusy);

    protected override void OnCancel(Callback? listener) { }

    protected override void OnStopListening(Callback? listener) { }
}
