using Delta.Phone.Assistant;
using Delta.Phone.WatchLink;

namespace Delta.Phone.Voice;

public enum SpeakMode
{
    Never = 0,
    HeadphonesOnly = 1,
    Always = 2,
}

/// <summary>Reads the full reply aloud with Android text-to-speech.</summary>
public sealed class ReplySpeaker
{
    private readonly AssistantSettings _settings;
    private CancellationTokenSource? _current;

    public event Action<string>? Log;

    /// <summary>True while a reply is being read aloud (the orb shows Speaking).</summary>
    public event Action<bool>? SpeakingChanged;

    public ReplySpeaker(AssistantSettings settings)
    {
        _settings = settings;
    }

    public bool ShouldSpeak() => _settings.SpeakMode switch
    {
        SpeakMode.Always => true,
        SpeakMode.HeadphonesOnly => AudioRouting.HeadphonesConnected(),
        _ => false,
    };

    public Task SpeakIfWantedAsync(string text) => ShouldSpeak() ? SpeakAsync(text) : Task.CompletedTask;

    /// <summary>Reads the text aloud regardless of the setting (a hands-free turn asked by voice).</summary>
    public async Task SpeakAsync(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        Stop();
        var cts = new CancellationTokenSource();
        _current = cts;
        try
        {
            SpeakingChanged?.Invoke(true);
            // Workspace content is never spoken, only "a work item" (docs/sealing.md).
            await TextToSpeech.Default.SpeakAsync(ReplyChunker.ToPlainText(Sealing.Sealed.ForSpeech(text)), cancelToken: cts.Token);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Log?.Invoke($"Text-to-speech failed: {ex.Message}");
        }
        finally
        {
            if (_current == cts)
            {
                SpeakingChanged?.Invoke(false);
            }
        }
    }

    public void Stop()
    {
        if (_current is null)
        {
            return;
        }
        _current.Cancel();
        _current = null;
        SpeakingChanged?.Invoke(false);
    }
}
