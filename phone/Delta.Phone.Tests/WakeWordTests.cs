using System.Text.Json;
using Delta.Phone.Voice;
using Xunit;

namespace Delta.Phone.Tests;

/// <summary>
/// The phone's C# port of openWakeWord has to compute what the Python training code computed, or the
/// trained model sees different features than it learned on. The fixture clip ("hey delta" in a
/// synthetic voice, with silence and noise around it) was scored by openWakeWord's own streaming
/// code (wakeword/reference_scores.py); the port must match it frame by frame.
/// </summary>
public class WakeWordTests
{
    private static readonly string Dir = Path.Combine(AppContext.BaseDirectory, "wakeword");

    private static WakeWordDetector Detector() => new(
        File.ReadAllBytes(Path.Combine(Dir, "melspectrogram.onnx")),
        File.ReadAllBytes(Path.Combine(Dir, "embedding_model.onnx")),
        File.ReadAllBytes(Path.Combine(Dir, "hey_delta.onnx")));

    private static short[] ReadWav(string path)
    {
        var bytes = File.ReadAllBytes(path);
        // Find the "data" chunk (16 kHz mono 16-bit PCM).
        var at = 12;
        while (at + 8 <= bytes.Length)
        {
            var id = System.Text.Encoding.ASCII.GetString(bytes, at, 4);
            var size = BitConverter.ToInt32(bytes, at + 4);
            if (id == "data")
            {
                var samples = new short[size / 2];
                Buffer.BlockCopy(bytes, at + 8, samples, 0, size);
                return samples;
            }
            at += 8 + size + (size & 1);
        }
        throw new InvalidDataException("no data chunk");
    }

    private static List<float> Score(WakeWordDetector detector, short[] audio)
    {
        var scores = new List<float>();
        for (var start = 0; start + WakeWordDetector.FrameSamples <= audio.Length; start += WakeWordDetector.FrameSamples)
        {
            scores.Add(detector.Process(audio.AsSpan(start, WakeWordDetector.FrameSamples)));
        }
        return scores;
    }

    [Fact]
    public void MatchesOpenWakeWordFrameByFrame()
    {
        var expected = JsonDocument.Parse(File.ReadAllText(Path.Combine(Dir, "hey_delta_clip.json")))
            .RootElement.GetProperty("scores").EnumerateArray().Select(e => e.GetSingle()).ToList();
        using var detector = Detector();
        var actual = Score(detector, ReadWav(Path.Combine(Dir, "hey_delta_clip.wav")));

        Assert.Equal(expected.Count, actual.Count);
        // The first 16 frames still see the random noise both sides seed the history with.
        for (var i = 16; i < expected.Count; i++)
        {
            Assert.True(Math.Abs(expected[i] - actual[i]) < 0.01, $"frame {i}: python {expected[i]:F4}, C# {actual[i]:F4}");
        }
        Assert.True(actual.Max() > 0.5, $"the phrase should wake it (max {actual.Max():F3})");
    }

    [Fact]
    public void SilenceDoesNotWake()
    {
        using var detector = Detector();
        var rng = new Random(3);
        var quiet = new short[WakeWordDetector.SampleRate * 10];
        for (var i = 0; i < quiet.Length; i++)
        {
            quiet[i] = (short)rng.Next(-200, 200);
        }
        Assert.True(Score(detector, quiet).Max() < 0.1);
    }

    private static short[] Noise(int seconds, int amplitude, int seed)
    {
        var rng = new Random(seed);
        var audio = new short[WakeWordDetector.SampleRate * seconds];
        for (var i = 0; i < audio.Length; i++)
        {
            audio[i] = (short)rng.Next(-amplitude, amplitude);
        }
        return audio;
    }

    private static List<float> ScoreSkippingQuiet(WakeWordDetector detector, short[] audio)
    {
        var scores = new List<float>();
        for (var start = 0; start + WakeWordDetector.FrameSamples <= audio.Length; start += WakeWordDetector.FrameSamples)
        {
            scores.Add(detector.ProcessSkippingQuiet(audio.AsSpan(start, WakeWordDetector.FrameSamples)));
        }
        return scores;
    }

    [Fact]
    public void SkippingQuietScoresThePhraseExactlyAsNonStop()
    {
        // 10 s of quiet room first, so the phrase arrives after a long skipped stretch.
        var audio = Noise(10, 150, 5).Concat(ReadWav(Path.Combine(Dir, "hey_delta_clip.wav"))).ToArray();
        using var nonStop = Detector();
        using var gated = Detector();
        var expected = Score(nonStop, audio);
        var actual = ScoreSkippingQuiet(gated, audio);

        Assert.Equal(expected.Max(), actual.Max(), 4);
        // Wherever the phrase registers at all, the gated detector computed the same score.
        for (var i = 16; i < expected.Count; i++)
        {
            if (expected[i] > 0.05f)
            {
                Assert.True(Math.Abs(expected[i] - actual[i]) < 1e-4, $"frame {i}: non-stop {expected[i]:F4}, gated {actual[i]:F4}");
            }
        }
        Assert.True(gated.FramesRun < gated.FramesSeen / 2, $"ran on {gated.FramesRun} of {gated.FramesSeen} frames");
    }

    [Fact]
    public void QuietAudioRunsNoModels()
    {
        using var detector = Detector();
        foreach (var (seconds, amplitude) in new[] { (20, 30), (20, 400) })  // near-silence, then a steady fan
        {
            ScoreSkippingQuiet(detector, Noise(seconds, amplitude, amplitude));
        }
        // Near-silence runs nothing. The fan coming on (~23 dB up) opens it while the floor climbs (~66 frames),
        // plus the 1.5 s hold and the 26-frame replay; after that the fan is the floor and nothing runs.
        Assert.True(detector.FramesRun < 120, $"ran on {detector.FramesRun} of {detector.FramesSeen} frames");
    }

    [Fact]
    public void GateOpensForSoundAboveTheNoiseAndHoldsBriefly()
    {
        var gate = new QuietGate();
        var quiet = Noise(1, 200, 1);
        var loud = Noise(1, 4000, 2);
        bool Frame(short[] audio, int i) => gate.Open(audio.AsSpan(i * 1280 % (audio.Length - 1280), 1280));

        for (var i = 0; i < 30; i++)
        {
            Assert.False(Frame(quiet, i));
        }
        Assert.True(Frame(loud, 0));
        var held = 0;
        while (Frame(quiet, held))
        {
            held++;
        }
        Assert.Equal(19, held);  // 1.5 s after the last loud frame
    }

    [Fact]
    public void ResetForgetsWhatCameBefore()
    {
        using var detector = Detector();
        var audio = ReadWav(Path.Combine(Dir, "hey_delta_clip.wav"));
        var first = Score(detector, audio);
        detector.Reset();
        var again = Score(detector, audio);
        for (var i = 16; i < first.Count; i++)
        {
            Assert.True(Math.Abs(first[i] - again[i]) < 1e-4, $"frame {i}");
        }
    }
}
