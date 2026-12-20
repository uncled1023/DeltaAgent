using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace Delta.Phone.Voice;

/// <summary>
/// Streaming "hey delta" detector: openWakeWord's pipeline, ported from its Python
/// <c>AudioFeatures</c>/<c>Model.predict</c> so the trained model sees exactly the features it was
/// trained on. Feed it 16 kHz mono 16-bit audio in 80 ms frames (1280 samples); each frame returns
/// the wake word's score, 0..1.
///
/// Per frame: a mel spectrogram of the newest 1280 samples plus 480 of context (8 new frames of 32
/// bins, scaled x/10+2) → the last 76 mel frames go through Google's speech-embedding model (one
/// 96-value embedding) → the last 16 embeddings (1.28 s) go through the wake word model.
/// Platform-independent (plain ONNX Runtime) so it's unit-tested on the desktop against Python's
/// output.
/// </summary>
public sealed class WakeWordDetector : IDisposable
{
    public const int SampleRate = 16000;
    public const int FrameSamples = 1280;
    private const int MelContext = 480;  // 3 × 160-sample hops
    private const int MelBins = 32;
    private const int EmbeddingWindow = 76;
    private const int EmbeddingSize = 96;
    private const int WakeWindow = 16;
    private const int WarmupFrames = 5;  // openWakeWord reports 0 for the first 5 predictions

    private readonly InferenceSession _mel;
    private readonly InferenceSession _embedding;
    private readonly InferenceSession _wake;
    private readonly string _melInput;
    private readonly string _embeddingInput;
    private readonly string _wakeInput;

    private readonly float[] _raw = new float[FrameSamples + MelContext];
    private int _rawCount;
    private readonly List<float[]> _melFrames = [];
    private readonly List<float[]> _embeddings = [];
    private int _predictions;

    public WakeWordDetector(byte[] melModel, byte[] embeddingModel, byte[] wakeModel)
    {
        var options = new SessionOptions
        {
            IntraOpNumThreads = 1,  // tiny models: one thread costs the least battery
            InterOpNumThreads = 1,
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
        };
        _mel = new InferenceSession(melModel, options);
        _embedding = new InferenceSession(embeddingModel, options);
        _wake = new InferenceSession(wakeModel, options);
        _melInput = _mel.InputMetadata.Keys.First();
        _embeddingInput = _embedding.InputMetadata.Keys.First();
        _wakeInput = _wake.InputMetadata.Keys.First();
        Reset();
    }

    /// <summary>Clears the audio history (after the mic was paused, so old audio can't trigger it).</summary>
    public void Reset()
    {
        _rawCount = 0;
        _predictions = 0;
        _recent.Clear();
        _gate.Reset();
        _caughtUp = false;
        _melFrames.Clear();
        for (var i = 0; i < EmbeddingWindow; i++)
        {
            _melFrames.Add(Enumerable.Repeat(1f, MelBins).ToArray());
        }
        // Like openWakeWord: start the embedding history from 4 s of quiet noise, not zeros.
        _embeddings.Clear();
        var rng = new Random(0);
        var noise = new float[SampleRate * 4];
        for (var i = 0; i < noise.Length; i++)
        {
            noise[i] = rng.Next(-1000, 1000);
        }
        var noiseMel = Melspectrogram(noise);
        for (var start = 0; start + EmbeddingWindow <= noiseMel.Count; start += 8)
        {
            _embeddings.Add(Embed(noiseMel, start));
        }
    }

    /// <summary>Takes exactly <see cref="FrameSamples"/> samples; returns the wake word score for this frame.</summary>
    public float Process(ReadOnlySpan<short> frame)
    {
        CheckLength(frame);
        Advance(frame, embed: true);
        return Score();
    }

    // ---- skipping quiet audio --------------------------------------------------------------------

    /// <summary>
    /// Frames replayed when sound starts after a quiet stretch. A score looks at 16 embeddings, and
    /// each embedding at the last 76 mel frames (~10 audio frames), so 26 frames rebuild every
    /// buffer from real audio: from then on the scores are exactly what non-stop processing gives.
    /// </summary>
    public const int ReplayFrames = WakeWindow + 10;

    private readonly QuietGate _gate = new();
    private readonly Queue<short[]> _recent = new();
    private bool _caughtUp;

    /// <summary>Frames the models actually ran on, and frames seen (for the battery report).</summary>
    public long FramesRun { get; private set; }

    public long FramesSeen { get; private set; }

    /// <summary>Whether the models ran on the last frame given to <see cref="ProcessSkippingQuiet"/> (it wasn't quiet).</summary>
    public bool LastFrameRan { get; private set; }

    /// <summary>
    /// Like <see cref="Process"/>, but skips the models while the audio is quiet (returns 0). Quiet
    /// is near-silence, or no louder than the background noise level it tracks (a fan, a car). On the
    /// first louder frame it replays the last <see cref="ReplayFrames"/> frames, so a phrase that starts
    /// after silence scores exactly as it would have.
    /// </summary>
    public float ProcessSkippingQuiet(ReadOnlySpan<short> frame)
    {
        CheckLength(frame);
        FramesSeen++;
        var copy = frame.ToArray();
        _recent.Enqueue(copy);
        while (_recent.Count > ReplayFrames)
        {
            _recent.Dequeue();
        }

        LastFrameRan = _gate.Open(copy);
        if (!LastFrameRan)
        {
            _caughtUp = false;
            return 0f;
        }
        if (!_caughtUp)
        {
            // Sound just started: rebuild the history from the buffered audio (the current frame is last).
            var frames = _recent.ToArray();
            for (var i = 0; i < frames.Length - 1; i++)
            {
                // The oldest frames only feed the mel history; embeddings from them would fall outside the window.
                Advance(frames[i], embed: i >= frames.Length - WakeWindow);
            }
            FramesRun += frames.Length - 1;
            _caughtUp = true;
        }
        FramesRun++;
        Advance(copy, embed: true);
        return Score();
    }

    private static void CheckLength(ReadOnlySpan<short> frame)
    {
        if (frame.Length != FrameSamples)
        {
            throw new ArgumentException($"Expected {FrameSamples} samples, got {frame.Length}.", nameof(frame));
        }
    }

    private void Advance(ReadOnlySpan<short> frame, bool embed)
    {
        // Keep the newest 1280 + 480 samples (fewer on the very first frame, as openWakeWord does).
        var keep = Math.Min(_rawCount, MelContext);
        Array.Copy(_raw, _rawCount - keep, _raw, 0, keep);
        for (var i = 0; i < frame.Length; i++)
        {
            _raw[keep + i] = frame[i];
        }
        _rawCount = keep + frame.Length;

        _melFrames.AddRange(Melspectrogram(_raw.AsSpan(0, _rawCount).ToArray()));
        if (_melFrames.Count > EmbeddingWindow)
        {
            _melFrames.RemoveRange(0, _melFrames.Count - EmbeddingWindow);
        }

        if (embed)
        {
            _embeddings.Add(Embed(_melFrames, 0));
            if (_embeddings.Count > WakeWindow)
            {
                _embeddings.RemoveRange(0, _embeddings.Count - WakeWindow);
            }
        }
    }

    private float Score()
    {
        var score = Predict();
        _predictions++;
        return _predictions <= WarmupFrames ? 0f : score;
    }

    private List<float[]> Melspectrogram(float[] samples)
    {
        var input = new DenseTensor<float>(samples, [1, samples.Length]);
        using var results = _mel.Run([NamedOnnxValue.CreateFromTensor(_melInput, input)]);
        var output = results.First().AsTensor<float>();  // [1, 1, frames, 32]
        var frames = output.Dimensions[2];
        var mel = new List<float[]>(frames);
        for (var f = 0; f < frames; f++)
        {
            var row = new float[MelBins];
            for (var b = 0; b < MelBins; b++)
            {
                row[b] = output[0, 0, f, b] / 10f + 2f;
            }
            mel.Add(row);
        }
        return mel;
    }

    private float[] Embed(List<float[]> mel, int start)
    {
        var window = new float[EmbeddingWindow * MelBins];
        for (var f = 0; f < EmbeddingWindow; f++)
        {
            Array.Copy(mel[start + f], 0, window, f * MelBins, MelBins);
        }
        var input = new DenseTensor<float>(window, [1, EmbeddingWindow, MelBins, 1]);
        using var results = _embedding.Run([NamedOnnxValue.CreateFromTensor(_embeddingInput, input)]);
        return results.First().AsTensor<float>().ToArray();  // [1, 1, 1, 96]
    }

    private float Predict()
    {
        var features = new float[WakeWindow * EmbeddingSize];
        var first = _embeddings.Count - WakeWindow;
        for (var i = 0; i < WakeWindow; i++)
        {
            Array.Copy(_embeddings[first + i], 0, features, i * EmbeddingSize, EmbeddingSize);
        }
        var input = new DenseTensor<float>(features, [1, WakeWindow, EmbeddingSize]);
        using var results = _wake.Run([NamedOnnxValue.CreateFromTensor(_wakeInput, input)]);
        return results.First().AsTensor<float>().First();
    }

    public void Dispose()
    {
        _mel.Dispose();
        _embedding.Dispose();
        _wake.Dispose();
    }
}

/// <summary>
/// Decides whether an 80 ms frame is worth running the wake word models on. It tracks the background
/// noise level (it follows quieter frames at once and climbs toward louder ones at about 3 dB a
/// second, so steady noise becomes the new floor within seconds while speech, which dips between
/// words, keeps pulling it back down) and opens on frames clearly above it. It stays
/// open for 1.5 s after the last such frame, so the end of a phrase is never cut off. Near-silence
/// never opens it.
/// </summary>
public sealed class QuietGate
{
    /// <summary>Frames this far above the noise floor count as sound.</summary>
    public const float MarginDb = 6f;

    /// <summary>Below this level (dB relative to full scale) a frame is silence whatever the floor.</summary>
    public const float SilenceDb = -62f;

    private const float RisePerFrameDb = 0.25f;
    private const int HoldFrames = 19;  // 1.5 s

    private float? _floorDb;
    private int _hold;

    public void Reset()
    {
        _floorDb = null;
        _hold = 0;
    }

    public static float LevelDb(ReadOnlySpan<short> frame)
    {
        double sum = 0;
        foreach (var s in frame)
        {
            sum += (double)s * s;
        }
        var rms = Math.Sqrt(sum / Math.Max(1, frame.Length)) / 32768.0;
        return (float)(20 * Math.Log10(Math.Max(rms, 1e-7)));
    }

    public bool Open(ReadOnlySpan<short> frame)
    {
        var level = LevelDb(frame);
        var floor = _floorDb ?? level;
        var loud = level > SilenceDb && level > floor + MarginDb;
        _floorDb = level < floor ? level : floor + RisePerFrameDb;
        if (loud)
        {
            _hold = HoldFrames;
            return true;
        }
        if (_hold > 0)
        {
            _hold--;
            return true;
        }
        return false;
    }
}
