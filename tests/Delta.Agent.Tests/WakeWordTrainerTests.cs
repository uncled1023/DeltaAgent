using Delta.Agent;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Delta.Agent.Tests;

/// <summary>The wake word recording uploads: only the phone's own WAVs, only under the wakeword folder.</summary>
public sealed class WakeWordTrainerTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "delta-wake-" + Guid.NewGuid().ToString("N"));
    private readonly WakeWordTrainer _trainer;

    public WakeWordTrainerTests()
    {
        Directory.CreateDirectory(_dir);
        var options = new DeltaOptions { DataDirectory = _dir, WakeWordBundledModel = Path.Combine(_dir, "bundled.onnx") };
        _trainer = new WakeWordTrainer(options, new Outbox(options), NullLogger<WakeWordTrainer>.Instance);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(_dir, recursive: true);
    }

    private static byte[] Wav(int rate = 16000, short channels = 1, int samples = 1600)
    {
        using var memory = new MemoryStream();
        using (var w = new BinaryWriter(memory, System.Text.Encoding.ASCII, leaveOpen: true))
        {
            w.Write("RIFF"u8);
            w.Write(36 + samples * 2 * channels);
            w.Write("WAVEfmt "u8);
            w.Write(16);
            w.Write((short)1);
            w.Write(channels);
            w.Write(rate);
            w.Write(rate * 2 * channels);
            w.Write((short)(2 * channels));
            w.Write((short)16);
            w.Write("data"u8);
            w.Write(samples * 2 * channels);
            w.Write(new byte[samples * 2 * channels]);
        }
        return memory.ToArray();
    }

    private Task<string?> Save(string kind, string name, byte[] body) =>
        _trainer.SaveRecordingAsync(kind, name, new MemoryStream(body), CancellationToken.None);

    [Fact]
    public async Task StoresThePhonesRecordingsAndListsThem()
    {
        Assert.Null(await Save("voice", "20261126-181844/hey_delta_normal_01.wav", Wav()));
        Assert.Null(await Save("room", "20261126-180255_score0.99_-28dB_woke.wav", Wav()));

        var listed = _trainer.Recordings();
        Assert.Equal("20261126-181844/hey_delta_normal_01.wav", (string?)listed["voice"]![0]);
        Assert.Equal("20261126-180255_score0.99_-28dB_woke.wav", (string?)listed["room"]![0]);
    }

    [Theory]
    [InlineData("voice", "../../escape.wav")]
    [InlineData("voice", "20261126-181844/../../x.wav")]
    [InlineData("voice", "hey_delta_normal_01.wav")]  // needs its session folder
    [InlineData("room", "sub/dir.wav")]
    [InlineData("room", "notes.txt")]
    [InlineData("other", "a.wav")]
    public async Task RefusesNamesOutsideItsFolders(string kind, string name) =>
        Assert.NotNull(await Save(kind, name, Wav()));

    [Fact]
    public async Task RefusesAnythingButSixteenKilohertzMonoWav()
    {
        Assert.NotNull(await Save("room", "a.wav", Wav(rate: 44100)));
        Assert.NotNull(await Save("room", "b.wav", Wav(channels: 2)));
        Assert.NotNull(await Save("room", "c.wav", "not a wav file at all, just some text"u8.ToArray()));
        Assert.NotNull(await Save("room", "d.wav", Wav(samples: 1_100_000)));  // over 2 MB
        Assert.Empty(_trainer.Recordings()["room"]!.AsArray());
    }

    [Fact]
    public void StartsFromTheModelTheAppShipsWith()
    {
        var model = _trainer.CurrentModel();
        Assert.Equal(0, model.Version);
        Assert.Equal(Path.Combine(_dir, "bundled.onnx"), _trainer.CurrentModelPath());
        Assert.Equal("idle", _trainer.Status.State);
    }
}
