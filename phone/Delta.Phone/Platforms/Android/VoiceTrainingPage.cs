using Android.Media;
using Android.OS;

namespace Delta.Phone;

/// <summary>
/// "Teach it your voice": records you saying "hey Delta" a few ways, plus a few things that should
/// NOT wake it, so the wake word model can be retrained on your real voice and your phone's mic
/// (wakeword/README.md). Each take is 2.5 s after a buzz, saved as a WAV in the app's external files
/// folder (<c>Android/data/com.deltaagent.phone/files/wakeword-voice</c>), only on this phone.
/// The "hey Delta" listener lets go of the mic while this runs.
/// </summary>
public sealed class VoiceTrainingPage : ContentPage
{
    private const int TakeSamples = Voice.WakeWordDetector.SampleRate * 5 / 2;

    private sealed record Take(string File, string Say, string How);

    private static readonly Take[] Takes =
    [
        .. Enumerable.Range(1, 8).Select(i => new Take($"hey_delta_normal_{i:D2}", "hey Delta", "the way you'd normally say it")),
        .. Enumerable.Range(1, 4).Select(i => new Take($"hey_delta_quiet_{i:D2}", "hey Delta", "a bit quieter")),
        .. Enumerable.Range(1, 4).Select(i => new Take($"hey_delta_far_{i:D2}", "hey Delta", "with the phone at arm's length or on the table")),
        .. Enumerable.Range(1, 4).Select(i => new Take($"hey_delta_fast_{i:D2}", "hey Delta", "quickly, like you're in a hurry")),
        new("not_the_delta", "the delta", "this one should NOT wake it"),
        new("not_delta_airlines", "Delta airlines", "this one should NOT wake it"),
        new("not_hey_della", "hey Della", "this one should NOT wake it"),
        new("not_i_told_delta", "I told Delta", "this one should NOT wake it"),
        new("not_anything", "anything else", "just talk normally for a moment; this should NOT wake it"),
    ];

    private readonly Label _say = DeltaTheme.Heading("", 30);
    private readonly Label _how = DeltaTheme.Body("");
    private readonly Label _status = DeltaTheme.Secondary("");
    private readonly ProgressBar _progress = new();
    private readonly DeltaButton _start = new("Start", primary: true, icon: Icons.Mic);
    private CancellationTokenSource? _run;

    public VoiceTrainingPage()
    {
        Title = "Teach it your voice";
        this.Styled();
        _say.HorizontalTextAlignment = TextAlignment.Center;
        _how.HorizontalTextAlignment = TextAlignment.Center;
        _status.HorizontalTextAlignment = TextAlignment.Center;
        _start.Clicked += async (_, _) => await StartOrStopAsync();
        Content = new VerticalStackLayout
        {
            Padding = new Thickness(24, 32),
            Spacing = 18,
            Children =
            {
                DeltaTheme.Body($"Delta will ask for {Takes.Length} short recordings. After each buzz, say the words shown. " +
                                "Hold the phone the way you usually do unless it asks otherwise. It takes about two minutes."),
                DeltaTheme.Secondary("The recordings stay on this phone, in Delta's own folder, until they're used to retrain the wake word model."),
                _progress, _say, _how, _status, _start,
            },
        };
    }

    protected override void OnDisappearing()
    {
        _run?.Cancel();
        base.OnDisappearing();
    }

    private async Task StartOrStopAsync()
    {
        if (_run is not null)
        {
            _run.Cancel();
            return;
        }
        if (await Permissions.RequestAsync<Permissions.Microphone>() != PermissionStatus.Granted)
        {
            _status.Text = "Microphone permission is needed.";
            return;
        }
        var folder = Platform.AppContext.GetExternalFilesDir("wakeword-voice");
        if (folder is null)
        {
            _status.Text = "The phone's storage isn't available.";
            return;
        }
        folder.Mkdirs();
        var session = Path.Combine(folder.AbsolutePath, DateTime.Now.ToString("yyyyMMdd-HHmmss"));
        Directory.CreateDirectory(session);

        _run = new CancellationTokenSource();
        _start.Text = "Stop";
        try
        {
            using var hold = await WakeWordListener.HoldAsync();
            for (var i = 0; i < Takes.Length; i++)
            {
                var take = Takes[i];
                _progress.Progress = (double)i / Takes.Length;
                _say.Text = $"“{take.Say}”";
                _how.Text = take.How;
                _status.Text = $"Take {i + 1} of {Takes.Length}: get ready…";
                await Task.Delay(1200, _run.Token);
                Voice.Haptics.Buzz(80);
                _status.Text = "Now!";
                var audio = await Task.Run(() => Record(_run.Token), _run.Token);
                WakeWordBursts.WriteWav(Path.Combine(session, take.File + ".wav"), audio);
                _status.Text = "Got it.";
                await Task.Delay(500, _run.Token);
            }
            _progress.Progress = 1;
            _say.Text = "Done";
            _how.Text = $"{Takes.Length} recordings saved.";
            _status.Text = "They're ready for retraining the wake word model.";
        }
        catch (System.OperationCanceledException)
        {
            _say.Text = "";
            _how.Text = "";
            _status.Text = "Stopped. The takes so far are saved.";
        }
        catch (Exception ex)
        {
            _status.Text = $"Recording failed: {ex.Message}";
        }
        finally
        {
            _run = null;
            _start.Text = "Start again";
        }
    }

    private static short[] Record(CancellationToken cancel)
    {
        var rate = Voice.WakeWordDetector.SampleRate;
        var min = AudioRecord.GetMinBufferSize(rate, ChannelIn.Mono, Encoding.Pcm16bit);
        // The same source and format the listener uses, so the recordings match what it hears.
        using var record = new AudioRecord(AudioSource.VoiceRecognition, rate, ChannelIn.Mono, Encoding.Pcm16bit,
            Math.Max(min, TakeSamples * 2));
        if (record.State != State.Initialized)
        {
            throw new InvalidOperationException("couldn't open the microphone");
        }
        var audio = new short[TakeSamples];
        record.StartRecording();
        try
        {
            var filled = 0;
            while (filled < audio.Length && !cancel.IsCancellationRequested)
            {
                var n = record.Read(audio, filled, audio.Length - filled);
                if (n <= 0)
                {
                    throw new InvalidOperationException($"the microphone stopped ({n})");
                }
                filled += n;
            }
        }
        finally
        {
            record.Stop();
            record.Release();
        }
        cancel.ThrowIfCancellationRequested();
        return audio;
    }
}
