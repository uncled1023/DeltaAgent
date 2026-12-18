using Android.Content;
using Android.OS;
using Android.Speech;

namespace Delta.Phone.Voice;

public sealed class SpeechException(string message) : SpeechProblem(message);

/// <summary>
/// One-shot speech-to-text with Android's SpeechRecognizer. Tries the
/// on-device recognizer first (private, works offline). If that fails because
/// the language model isn't available on the device, it retries once with the
/// default recognizer, which may use Google's cloud service.
/// </summary>
public sealed class SpeechListener
{
    private static readonly TimeSpan MaxListen = TimeSpan.FromSeconds(30);

    private SpeechRecognizer? _recognizer;
    private bool _recognizerIsOnDevice;
    private TaskCompletionSource<Outcome>? _pending;
    private bool _active;
    private bool _stopRequested;
    private bool _cancelRequested;
    private string _heard = "";  // said before a mid-sentence pause, while listening for the rest

    public event Action<string>? Log;

    /// <summary>Raised when the microphone is open (again after each silent restart).</summary>
    public event Action? ReadyForSpeech;

    /// <summary>The voice level while listening, 0..1 (for the orb). Raised often, on the main thread.</summary>
    public event Action<float>? Level;

    /// <summary>What's been understood so far while you're still speaking.</summary>
    public event Action<string>? Partial;

    public bool IsListening => _active;

    /// <summary>True if the last session ended because of Cancel() (BACK on the watch).</summary>
    public bool LastWasCancelled { get; private set; }

    /// <summary>
    /// Returns the transcript, or null if nothing was understood or it was cancelled.
    /// <paramref name="keepListeningOnSilence"/> is asked whenever the recognizer
    /// gives up because nobody spoke; while it returns true (e.g. the watch's
    /// "speak now" cue hasn't been shown long enough yet) the recognizer is
    /// restarted instead of returning. START (Stop) and BACK (Cancel) still end
    /// it right away, and the whole session is capped at 30 s.
    /// </summary>
    public async Task<string?> ListenAsync(bool preferOnDevice, Func<bool>? keepListeningOnSilence = null)
    {
        if (_active)
        {
            throw new InvalidOperationException("Already listening.");
        }
        _active = true;
        _stopRequested = false;
        _cancelRequested = false;
        LastWasCancelled = false;
        var deadline = DateTime.UtcNow + MaxListen;
        // The "hey Delta" listener lets go of the mic while the recognizer has it.
        using var wakeHold = await WakeWordListener.HoldAsync();

        try
        {
            var context = Android.App.Application.Context;
            var onDevice = preferOnDevice
                           && OperatingSystem.IsAndroidVersionAtLeast(31)
                           && SpeechRecognizer.IsOnDeviceRecognitionAvailable(context);

            Outcome outcome;
            var fallbackTried = false;
            _heard = "";
            while (true)
            {
                if (_cancelRequested)
                {
                    LastWasCancelled = true;
                    return null;
                }
                outcome = await RunOnceAsync(onDevice, deadline);

                // A pause mid-sentence ("…tomorrow after the"): the recognizer took it for the end. Keep listening for the
                // rest and put the two together; if nothing more comes, what was said goes as it is. Stop still ends it.
                if (outcome is { Error: null, Cancelled: false, Text: { Length: > 0 } said } && Unfinished.Sounds(said)
                    && !_stopRequested && !_cancelRequested && DateTime.UtcNow < deadline - TimeSpan.FromSeconds(3))
                {
                    _heard = Unfinished.Join(_heard, said);
                    Log?.Invoke("That sounds unfinished: listening for the rest.");
                    continue;
                }
                if (_heard.Length > 0)
                {
                    // After a pause: whatever came next (or nothing, or a hiccup) finishes what was already said.
                    outcome = outcome.Cancelled || _cancelRequested
                        ? outcome
                        : new Outcome(Unfinished.Join(_heard, outcome.Error is null ? outcome.Text ?? "" : ""), null, false);
                    break;
                }

                if (!fallbackTried && onDevice && outcome.Error is SpeechRecognizerError.LanguageNotSupported
                        or SpeechRecognizerError.LanguageUnavailable or SpeechRecognizerError.Client
                        or SpeechRecognizerError.Server or SpeechRecognizerError.CannotCheckSupport)
                {
                    Log?.Invoke($"On-device speech failed ({outcome.Error}); trying the default recognizer.");
                    fallbackTried = true;
                    onDevice = false;
                    continue;
                }

                var silent = outcome.Error is SpeechRecognizerError.NoMatch or SpeechRecognizerError.SpeechTimeout;
                if (silent && !_stopRequested && !_cancelRequested
                    && DateTime.UtcNow < deadline - TimeSpan.FromSeconds(2)
                    && keepListeningOnSilence?.Invoke() == true)
                {
                    Log?.Invoke("No speech yet, and the watch cue is recent: listening again.");
                    continue;
                }
                break;
            }

            return Interpret(outcome);
        }
        finally
        {
            _active = false;
        }
    }

    private string? Interpret(Outcome outcome)
    {
        LastWasCancelled = outcome.Cancelled || _cancelRequested;
        if (LastWasCancelled)
        {
            return null;
        }
        switch (outcome.Error)
        {
            case null:
                return outcome.Text;
            case SpeechRecognizerError.NoMatch or SpeechRecognizerError.SpeechTimeout:
                return null;
            case SpeechRecognizerError.InsufficientPermissions:
                throw new SpeechException("Microphone permission is off. Open the phone app to allow it.");
            case SpeechRecognizerError.Network or SpeechRecognizerError.NetworkTimeout or SpeechRecognizerError.ServerDisconnected:
                throw new SpeechException("Speech recognition needs the network and couldn't reach it.");
            case SpeechRecognizerError.RecognizerBusy:
                throw new SpeechException("The phone's speech recognizer is busy. Try again.");
            default:
                throw new SpeechException($"Speech recognition failed ({outcome.Error}).");
        }
    }

    /// <summary>Stop recording now and transcribe what was said so far.</summary>
    public void Stop()
    {
        _stopRequested = true;
        MainThread.BeginInvokeOnMainThread(() => _recognizer?.StopListening());
    }

    /// <summary>Abort without a result.</summary>
    public void Cancel()
    {
        _cancelRequested = true;
        _pending?.TrySetResult(new Outcome(null, null, Cancelled: true));
        MainThread.BeginInvokeOnMainThread(() => _recognizer?.Cancel());
    }

    private async Task<Outcome> RunOnceAsync(bool onDevice, DateTime deadline)
    {
        var tcs = new TaskCompletionSource<Outcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending = tcs;

        await MainThread.InvokeOnMainThreadAsync(() =>
        {
            // Reuse the recognizer between requests: creating one binds to the
            // speech service, which adds noticeable delay before the mic opens.
            if (_recognizer is null || _recognizerIsOnDevice != onDevice)
            {
                DestroyRecognizer();
                var context = Android.App.Application.Context;
                _recognizer = (onDevice && OperatingSystem.IsAndroidVersionAtLeast(31)
                    ? SpeechRecognizer.CreateOnDeviceSpeechRecognizer(context)
                    : SpeechRecognizer.CreateSpeechRecognizer(context))!;
                _recognizerIsOnDevice = onDevice;
            }
            _recognizer.SetRecognitionListener(new Listener(tcs, () => ReadyForSpeech?.Invoke(),
                rms => Level?.Invoke(Math.Clamp((rms + 2f) / 12f, 0f, 1f)), text => Partial?.Invoke(Unfinished.Join(_heard, text))));

            var intent = new Intent(RecognizerIntent.ActionRecognizeSpeech);
            intent.PutExtra(RecognizerIntent.ExtraLanguageModel, RecognizerIntent.LanguageModelFreeForm);
            intent.PutExtra(RecognizerIntent.ExtraMaxResults, 1);
            intent.PutExtra(RecognizerIntent.ExtraPartialResults, true);
            intent.PutExtra(RecognizerIntent.ExtraPreferOffline, onDevice);
            intent.PutExtra(RecognizerIntent.ExtraSpeechInputCompleteSilenceLengthMillis, 1500L);
            _recognizer.StartListening(intent);
            Log?.Invoke(onDevice ? "Listening (on-device recognizer)..." : "Listening (default recognizer)...");
        });

        // Safety net: never keep the microphone open past the session deadline.
        var remaining = deadline - DateTime.UtcNow;
        var winner = await Task.WhenAny(tcs.Task, Task.Delay(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero));
        if (winner != tcs.Task)
        {
            Stop();
            await Task.WhenAny(tcs.Task, Task.Delay(TimeSpan.FromSeconds(5)));
            tcs.TrySetResult(new Outcome(null, SpeechRecognizerError.SpeechTimeout, Cancelled: false));
        }

        var outcome = await tcs.Task;
        // Keep it for next time unless it failed in a way that can leave it unusable.
        if (outcome.Error is not (null or SpeechRecognizerError.NoMatch or SpeechRecognizerError.SpeechTimeout))
        {
            await MainThread.InvokeOnMainThreadAsync(DestroyRecognizer);
        }
        return outcome;
    }

    /// <summary>Create the recognizer ahead of the first request (call while the app is starting).</summary>
    public void Warm(bool preferOnDevice) => MainThread.BeginInvokeOnMainThread(() =>
    {
        if (_recognizer is not null)
        {
            return;
        }
        var context = Android.App.Application.Context;
        var onDevice = preferOnDevice && OperatingSystem.IsAndroidVersionAtLeast(31)
                       && SpeechRecognizer.IsOnDeviceRecognitionAvailable(context);
        _recognizer = (onDevice && OperatingSystem.IsAndroidVersionAtLeast(31)
            ? SpeechRecognizer.CreateOnDeviceSpeechRecognizer(context)
            : SpeechRecognizer.CreateSpeechRecognizer(context))!;
        _recognizerIsOnDevice = onDevice;
    });

    private void DestroyRecognizer()
    {
        _recognizer?.Destroy();
        _recognizer = null;
    }

    private sealed record Outcome(string? Text, SpeechRecognizerError? Error, bool Cancelled);

    /// <summary>
    /// The recognizer's callbacks. Logs when each step came (logcat tag DeltaSpeech: mic open, you started, each partial
    /// transcript, you stopped, the result), to see how soon your words show while you talk.
    /// </summary>
    private sealed class Listener(TaskCompletionSource<Outcome> tcs, Action onReady, Action<float> onLevel, Action<string> onPartial)
        : Java.Lang.Object, IRecognitionListener
    {
        private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
        private long _spokeAt = -1;
        private int _partials;

        private void Trace(string what) => Android.Util.Log.Info("DeltaSpeech", $"{_clock.ElapsedMilliseconds,6} ms  {what}");

        public void OnReadyForSpeech(Bundle? @params)
        {
            Trace("mic open");
            onReady();
        }

        public void OnResults(Bundle? results)
        {
            var text = results?.GetStringArrayList(SpeechRecognizer.ResultsRecognition)?.FirstOrDefault();
            Trace($"result after {_partials} partial(s): {text?.Length ?? 0} chars");
            tcs.TrySetResult(string.IsNullOrWhiteSpace(text)
                ? new Outcome(null, SpeechRecognizerError.NoMatch, false)
                : new Outcome(text.Trim(), null, false));
        }

        public void OnError(SpeechRecognizerError error)
        {
            Trace($"error {error}");
            tcs.TrySetResult(new Outcome(null, error, false));
        }

        public void OnBeginningOfSpeech()
        {
            _spokeAt = _clock.ElapsedMilliseconds;
            Trace("you started speaking");
        }

        public void OnBufferReceived(byte[]? buffer) { }
        public void OnEndOfSpeech() => Trace("you stopped speaking");
        public void OnEvent(int eventType, Bundle? @params) { }
        public void OnPartialResults(Bundle? partialResults)
        {
            if (partialResults?.GetStringArrayList(SpeechRecognizer.ResultsRecognition)?.FirstOrDefault() is { Length: > 0 } text)
            {
                _partials++;
                Trace($"partial {_partials}: {text.Length} chars" + (_partials == 1 && _spokeAt >= 0 ? $" ({_clock.ElapsedMilliseconds - _spokeAt} ms after you started)" : ""));
                onPartial(text);
            }
        }

        public void OnRmsChanged(float rmsdB) => onLevel(rmsdB);
    }
}
