using Android.Content;
using Delta.Phone.Voice;

namespace Delta.Phone;

/// <summary>
/// What the "hey Delta" listener heard, for tuning. Every burst of sound (a stretch the models ran
/// on) gets one log line: its length, how loud it got and the highest wake score. With "Keep
/// recordings for tuning" on, each burst is also saved as a WAV, with 1 s before it, in the app's
/// own external files folder (<c>Android/data/com.deltaagent.phone/files/wakeword</c>, readable
/// over adb, never uploaded). The newest 300 are kept.
/// </summary>
public sealed class WakeWordBursts(Context context)
{
    private const string Tag = "DeltaWake";
    private const int PreRollFrames = 12;  // ~1 s before the sound started
    private const int MaxFrames = 125;  // 10 s
    private const int KeepFiles = 300;

    private readonly Queue<short[]> _preRoll = new();
    private List<short[]>? _burst;
    private float _peakScore;
    private float _peakDb = -120f;

    /// <summary>Folder the recordings go in (null if external storage isn't available).</summary>
    public static Java.IO.File? Folder(Context context) => context.GetExternalFilesDir("wakeword");

    /// <summary>Feeds one frame and what the detector made of it. <paramref name="woke"/> ends the burst.</summary>
    public void Add(short[] frame, bool ran, float score, bool woke, bool keep)
    {
        if (ran)
        {
            if (_burst is null)
            {
                _burst = [.. _preRoll];
                _peakScore = 0;
                _peakDb = -120f;
            }
            _burst.Add((short[])frame.Clone());
            _peakScore = Math.Max(_peakScore, score);
            _peakDb = Math.Max(_peakDb, QuietGate.LevelDb(frame));
            if (woke || _burst.Count >= MaxFrames)
            {
                Finish(woke, keep);
            }
        }
        else if (_burst is not null)
        {
            Finish(woke: false, keep);
        }

        _preRoll.Enqueue((short[])frame.Clone());
        while (_preRoll.Count > PreRollFrames)
        {
            _preRoll.Dequeue();
        }
    }

    /// <summary>Drops a burst in progress (the mic is being handed over).</summary>
    public void Clear()
    {
        _burst = null;
        _preRoll.Clear();
    }

    private void Finish(bool woke, bool keep)
    {
        var frames = _burst!;
        _burst = null;
        var seconds = frames.Count * WakeWordDetector.FrameSamples / (double)WakeWordDetector.SampleRate;
        Android.Util.Log.Info(Tag, $"sound {seconds:F1} s, peak {_peakDb:F0} dB, top score {_peakScore:F2}{(woke ? " → woke" : "")}");
        if (keep)
        {
            try
            {
                Save(frames, $"{DateTime.Now:yyyyMMdd-HHmmss}_score{_peakScore:F2}_{_peakDb:F0}dB{(woke ? "_woke" : "")}.wav");
            }
            catch (Exception ex)
            {
                Android.Util.Log.Warn(Tag, $"couldn't save the recording: {ex.Message}");
            }
        }
    }

    private void Save(List<short[]> frames, string name)
    {
        var folder = Folder(context);
        if (folder is null)
        {
            return;
        }
        folder.Mkdirs();
        WriteWav(Path.Combine(folder.AbsolutePath, name), frames.SelectMany(f => f).ToArray());
        var old = folder.ListFiles()?.Where(f => f.IsFile).OrderByDescending(f => f.Name).Skip(KeepFiles) ?? [];
        foreach (var f in old)
        {
            f.Delete();
        }
    }

    /// <summary>Writes 16 kHz mono 16-bit PCM as a WAV file.</summary>
    public static void WriteWav(string path, short[] samples)
    {
        using var file = File.Create(path);
        using var w = new BinaryWriter(file);
        w.Write("RIFF"u8);
        w.Write(36 + samples.Length * 2);
        w.Write("WAVEfmt "u8);
        w.Write(16);
        w.Write((short)1);  // PCM
        w.Write((short)1);  // mono
        w.Write(WakeWordDetector.SampleRate);
        w.Write(WakeWordDetector.SampleRate * 2);
        w.Write((short)2);
        w.Write((short)16);
        w.Write("data"u8);
        w.Write(samples.Length * 2);
        foreach (var s in samples)
        {
            w.Write(s);
        }
    }
}
