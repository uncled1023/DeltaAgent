using Android.Media;

namespace Delta.Phone.Voice;

/// <summary>Short beep in the headphones when the mic opens.</summary>
public static class Earcon
{
    public static void Ready()
    {
        try
        {
            var tone = new ToneGenerator(Android.Media.Stream.Music, 60);
            tone.StartTone(Tone.PropBeep, 120);
            // Release after the tone has played.
            _ = Task.Delay(400).ContinueWith(_ => tone.Release());
        }
        catch (Exception)
        {
            // A missing tone is not worth failing the request for.
        }
    }
}
