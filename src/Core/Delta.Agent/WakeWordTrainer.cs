using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Delta.Agent;

/// <summary>
/// Retrains the phone's "hey Delta" wake word on your own voice.
///
/// The phone uploads its recordings: "Teach it your voice" takes (<c>voice/&lt;session&gt;/*.wav</c>)
/// and what the listener kept (<c>room/*.wav</c>). "Retrain with my voice" then starts a job that
/// runs <c>wakeword/retrain.py</c> on this machine's GPU (about an hour). The script trains a new
/// model and judges it against the current one on held-out audio; only a model that's better is
/// kept (<c>models/hey_delta_vN.onnx</c>). Either way the result goes to the phone as a
/// notification (kind "wakeword"), and the phone downloads a new model from
/// <c>GET /api/wakeword/model</c>. Everything lives under <c>DataDirectory\wakeword</c>.
/// </summary>
public sealed partial class WakeWordTrainer
{
    private const long MaxRecordingBytes = 2_000_000;  // a 10 s, 16 kHz, 16-bit WAV is 320 KB

    private readonly DeltaOptions _options;
    private readonly Outbox _outbox;
    private readonly ILogger<WakeWordTrainer> _log;
    private readonly Lock _gate = new();
    private WakeWordStatus _status;

    public WakeWordTrainer(DeltaOptions options, Outbox outbox, ILogger<WakeWordTrainer> log)
    {
        _options = options;
        _outbox = outbox;
        _log = log;
        foreach (var dir in new[] { VoiceDir, RoomDir, ModelsDir, JobsDir })
        {
            Directory.CreateDirectory(dir);
        }
        _status = Load<WakeWordStatus>(StatusFile) ?? WakeWordStatus.Idle;
        if (_status.State == "running")
        {
            // The service stopped mid-job; the training process went with it.
            _status = _status with { State = "failed", Step = "", Finished = DateTimeOffset.Now, Result = "Interrupted: Delta restarted while training." };
            Save(StatusFile, _status);
        }
    }

    private string Root => _options.DataPath("wakeword");
    private string VoiceDir => Path.Combine(Root, "voice");
    private string RoomDir => Path.Combine(Root, "room");
    private string ModelsDir => Path.Combine(Root, "models");
    private string JobsDir => Path.Combine(Root, "jobs");
    private string StatusFile => Path.Combine(Root, "status.json");
    private string CurrentFile => Path.Combine(ModelsDir, "current.json");

    public WakeWordStatus Status
    {
        get
        {
            lock (_gate)
            {
                return _status with { Model = CurrentModel() };
            }
        }
    }

    // ---- recordings ------------------------------------------------------------------------------

    /// <summary>What's already uploaded, so the phone only sends what's new.</summary>
    public JsonObject Recordings() => new()
    {
        ["voice"] = new JsonArray([.. Directory.EnumerateFiles(VoiceDir, "*.wav", SearchOption.AllDirectories)
            .Select(f => JsonValue.Create(Path.GetRelativePath(VoiceDir, f).Replace('\\', '/')))]),
        ["room"] = new JsonArray([.. Directory.EnumerateFiles(RoomDir, "*.wav").Select(f => JsonValue.Create(Path.GetFileName(f)))]),
    };

    /// <summary>Stores one recording. <paramref name="kind"/> is "voice" (name "session/take.wav") or "room" (name "file.wav").</summary>
    public async Task<string?> SaveRecordingAsync(string kind, string name, Stream body, CancellationToken ct)
    {
        var dir = kind switch { "voice" => VoiceDir, "room" => RoomDir, _ => null };
        if (dir is null)
        {
            return "kind must be voice or room";
        }
        if (!(kind == "voice" ? VoiceName() : RoomName()).IsMatch(name))
        {
            return "bad file name";
        }
        using var memory = new MemoryStream();
        await body.CopyToAsync(memory, ct);
        if (memory.Length > MaxRecordingBytes)
        {
            return "recording too large";
        }
        var bytes = memory.ToArray();
        if (!IsPhoneWav(bytes))
        {
            return "not a 16 kHz mono 16-bit WAV";
        }
        var path = Path.Combine(dir, name.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllBytesAsync(path + ".part", bytes, ct);
        File.Move(path + ".part", path, overwrite: true);
        return null;
    }

    [GeneratedRegex(@"^\d{8}-\d{6}/[A-Za-z0-9_]{1,60}\.wav$")]
    private static partial Regex VoiceName();

    [GeneratedRegex(@"^[A-Za-z0-9_.\-]{1,100}\.wav$")]
    private static partial Regex RoomName();

    private static bool IsPhoneWav(byte[] b) =>
        b.Length > 44
        && b.AsSpan(0, 4).SequenceEqual("RIFF"u8) && b.AsSpan(8, 8).SequenceEqual("WAVEfmt "u8)
        && BitConverter.ToInt16(b, 20) == 1  // PCM
        && BitConverter.ToInt16(b, 22) == 1  // mono
        && BitConverter.ToInt32(b, 24) == 16000
        && BitConverter.ToInt16(b, 34) == 16;

    // ---- the current model -----------------------------------------------------------------------

    /// <summary>The model the phone should run: the latest accepted retrain, else the one the app ships with.</summary>
    public WakeWordModel CurrentModel()
    {
        if (Load<WakeWordModel>(CurrentFile) is { } current && File.Exists(Path.Combine(ModelsDir, current.File)))
        {
            return current;
        }
        return new WakeWordModel(0, "", "", null, "The model the app came with.");
    }

    public string CurrentModelPath()
    {
        var current = CurrentModel();
        return current.Version > 0 ? Path.Combine(ModelsDir, current.File) : _options.WakeWordBundledModel;
    }

    // ---- retraining ------------------------------------------------------------------------------

    /// <summary>Starts a retrain in the background. False if one is already running.</summary>
    public bool Start()
    {
        lock (_gate)
        {
            if (_status.State == "running")
            {
                return false;
            }
            _status = new WakeWordStatus("running", "starting", DateTimeOffset.Now, null, null, null, null);
            Save(StatusFile, _status);
        }
        _ = Task.Run(RunAsync);
        return true;
    }

    private async Task RunAsync()
    {
        var job = Path.Combine(JobsDir, DateTime.Now.ToString("yyyyMMdd-HHmmss"));
        Directory.CreateDirectory(job);
        var python = Path.Combine(_options.WakeWordWork, ".venv", "Scripts", "python.exe");
        var start = new ProcessStartInfo(python)
        {
            WorkingDirectory = _options.WakeWordWork,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in new[]
        {
            "-u", Path.Combine(_options.WakeWordScripts, "retrain.py"),
            "--work", _options.WakeWordWork, "--voice", VoiceDir, "--room", RoomDir,
            "--current", CurrentModelPath(), "--out", job,
        })
        {
            start.ArgumentList.Add(arg);
        }
        // Model downloads (Whisper) go to Delta's cache in the work folder, not the service account's profile.
        start.Environment["HF_HOME"] = _options.TranscribeCachePath;
        start.Environment["KMP_DUPLICATE_LIB_OK"] = "TRUE";
        start.Environment["PYTHONUNBUFFERED"] = "1";
        start.Environment["PYTHONIOENCODING"] = "utf-8";

        string? failure = null;
        IDisposable? turn = null;
        try
        {
            // Speech to text in any process on the machine uses the same GPU: one at a time.
            turn = await MachineQueue.TakeAsync(_options.MachinePath, MachineQueue.Gpu, CancellationToken.None);
            using var process = Process.Start(start) ?? throw new InvalidOperationException("couldn't start Python");
            await using var log = File.CreateText(Path.Combine(job, "log.txt"));
            var stderrTail = new Queue<string>();
            var stderr = Task.Run(async () =>
            {
                while (await process.StandardError.ReadLineAsync() is { } line)
                {
                    lock (stderrTail)
                    {
                        stderrTail.Enqueue(line);
                        while (stderrTail.Count > 20)
                        {
                            stderrTail.Dequeue();
                        }
                    }
                    lock (log)
                    {
                        log.WriteLine(line);
                    }
                }
            });
            while (await process.StandardOutput.ReadLineAsync() is { } line)
            {
                lock (log)
                {
                    log.WriteLine(line);
                }
                if (line.StartsWith("STEP ", StringComparison.Ordinal))
                {
                    var step = line[5..];
                    lock (_gate)
                    {
                        _status = _status with { Step = step };
                        Save(StatusFile, _status);
                    }
                }
            }
            await process.WaitForExitAsync();
            await stderr;
            if (process.ExitCode != 0)
            {
                lock (stderrTail)
                {
                    failure = $"Training failed (exit {process.ExitCode}): {stderrTail.LastOrDefault(l => l.Trim().Length > 0)}";
                }
            }
        }
        catch (Exception ex)
        {
            failure = $"Training couldn't run: {ex.Message}";
        }
        finally
        {
            turn?.Dispose();
        }

        var resultFile = Path.Combine(job, "result.json");
        if (failure is null && !File.Exists(resultFile))
        {
            failure = "Training finished without a result.";
        }
        if (failure is not null)
        {
            _log.LogWarning("Wake word retrain failed: {Failure}", failure);
            Finish("failed", failure, accepted: null);
            _outbox.Add(NotificationKind.Wakeword, "Hey Delta retraining failed", failure, "wakeword");
            return;
        }

        var result = JsonNode.Parse(await File.ReadAllTextAsync(resultFile))!;
        var accepted = (bool?)result["accepted"] == true;
        var reason = (string?)result["reason"] ?? "";
        if (accepted)
        {
            var version = CurrentModel().Version + 1;
            var file = $"hey_delta_v{version}.onnx";
            File.Copy(Path.Combine(job, "candidate.onnx"), Path.Combine(ModelsDir, file), overwrite: true);
            var sha = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(Path.Combine(ModelsDir, file))));
            Save(CurrentFile, new WakeWordModel(version, file, sha, DateTimeOffset.Now, reason));
        }
        _log.LogInformation("Wake word retrain done (accepted {Accepted}): {Reason}", accepted, reason);
        Finish("done", reason, accepted);
        _outbox.Add(NotificationKind.Wakeword, accepted ? "Hey Delta learned your voice" : "Hey Delta: kept the current model",
            accepted ? $"New wake word model. {reason} Your phone switches to it now." : reason, "wakeword");
    }

    private void Finish(string state, string result, bool? accepted)
    {
        lock (_gate)
        {
            _status = _status with { State = state, Step = "", Finished = DateTimeOffset.Now, Result = result, Accepted = accepted };
            Save(StatusFile, _status);
        }
    }

    private static T? Load<T>(string path) where T : class
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(path)) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static void Save<T>(string path, T value)
    {
        File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(value));
        File.Move(path + ".tmp", path, overwrite: true);
    }
}

/// <summary>A wake word model: version 0 is the one the app ships with.</summary>
public sealed record WakeWordModel(int Version, string File, string Sha256, DateTimeOffset? Trained, string Notes);

/// <summary>State: idle, running (Step says what it's on), done (Accepted, Result) or failed (Result).</summary>
public sealed record WakeWordStatus(string State, string Step, DateTimeOffset? Started, DateTimeOffset? Finished,
    string? Result, bool? Accepted, WakeWordModel? Model)
{
    public static readonly WakeWordStatus Idle = new("idle", "", null, null, null, null, null);
}
