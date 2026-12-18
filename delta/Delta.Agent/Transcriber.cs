using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

namespace Delta.Agent;

/// <summary>
/// Speech to text on this machine (faster-whisper, <c>scripts/transcribe.py</c>, in the Python that the wake-word training
/// already set up): voice notes, in-person conversations and meeting audio. The audio never leaves the house. On the GPU an
/// hour takes about half an hour with the default model (large-v3-turbo); one recording at a time.
/// </summary>
public sealed class Transcriber(DeltaOptions options, ILogger<Transcriber> log)
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    public sealed record Result(List<Segment> Segments, double Duration, string Device);

    /// <summary>Whether it can run here (the Python and the script are where they should be).</summary>
    public bool Available => File.Exists(Python) && File.Exists(Script);

    private string Python => options.TranscribePython.Length > 0 ? options.TranscribePython
        : Path.Combine(options.WakeWordWork, ".venv", "Scripts", "python.exe");

    private static string Script => Path.Combine(AppContext.BaseDirectory, "scripts", "transcribe.py");

    /// <summary>
    /// The recording's words, with times (no speakers: Whisper doesn't tell voices apart). <paramref name="progress"/> gets
    /// (seconds done, seconds in all) as it goes.
    /// </summary>
    public async Task<Result> TranscribeAsync(string audioPath, Action<double, double>? progress, CancellationToken ct)
    {
        if (!Available)
        {
            throw new InvalidOperationException($"Transcribing isn't set up here: {Python} or {Script} is missing.");
        }
        await _gate.WaitAsync(ct);
        IDisposable? turn = null;
        var output = Path.Combine(Path.GetTempPath(), $"delta-transcript-{Guid.NewGuid():N}.json");
        try
        {
            // One at a time on the machine, whichever process (Delta or a workspace) asks: they share the GPU.
            turn = await MachineQueue.TakeAsync(options.MachinePath, MachineQueue.Gpu, ct,
                () => log.LogInformation("Waiting for the GPU: another process on this machine is using it."));
            var start = new ProcessStartInfo(Python)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var arg in new[] { "-u", Script, "--audio", audioPath, "--out", output, "--model", options.TranscribeModel, "--device", options.TranscribeDevice })
            {
                start.ArgumentList.Add(arg);
            }
            // Models download to the process's own cache (TranscribeCachePath), not the service account's profile.
            start.Environment["HF_HOME"] = options.TranscribeCachePath;
            start.Environment["KMP_DUPLICATE_LIB_OK"] = "TRUE";
            start.Environment["PYTHONIOENCODING"] = "utf-8";

            var watch = Stopwatch.StartNew();
            using var process = Process.Start(start) ?? throw new InvalidOperationException("Couldn't start Python.");
            using var kill = ct.Register(() =>
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException)
                {
                    // already gone
                }
            });
            var errors = new Queue<string>();
            var stderr = Task.Run(async () =>
            {
                while (await process.StandardError.ReadLineAsync(CancellationToken.None) is { } line)
                {
                    lock (errors)
                    {
                        errors.Enqueue(line);
                        while (errors.Count > 15)
                        {
                            errors.Dequeue();
                        }
                    }
                }
            }, CancellationToken.None);
            while (await process.StandardOutput.ReadLineAsync(CancellationToken.None) is { } line)
            {
                var parts = line.Split(' ');
                if (parts is ["PROGRESS", var done, var total]
                    && double.TryParse(done, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)
                    && double.TryParse(total, NumberStyles.Float, CultureInfo.InvariantCulture, out var t))
                {
                    progress?.Invoke(d, t);
                }
                else if (line.Length > 0)
                {
                    log.LogInformation("Transcriber: {Line}", line);
                }
            }
            await process.WaitForExitAsync(CancellationToken.None);
            await stderr;
            ct.ThrowIfCancellationRequested();
            if (process.ExitCode != 0 || !File.Exists(output))
            {
                string tail;
                lock (errors)
                {
                    tail = string.Join(" | ", errors.Where(e => e.Trim().Length > 0).TakeLast(3));
                }
                throw new InvalidOperationException($"Transcribing failed (exit {process.ExitCode}): {tail}");
            }
            using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(output, CancellationToken.None));
            var root = doc.RootElement;
            var segments = root.GetProperty("segments").EnumerateArray()
                .Select(s => new Segment(null, s.GetProperty("start").GetDouble(), s.GetProperty("text").GetString() ?? ""))
                .Where(s => s.Text.Length > 0).ToList();
            var duration = root.GetProperty("duration").GetDouble();
            var device = root.GetProperty("device").GetString() ?? "";
            log.LogInformation("Transcribed {Minutes:0.0} min of audio in {Elapsed:0.0} min on the {Device} ({Segments} segments).",
                duration / 60, watch.Elapsed.TotalMinutes, device, segments.Count);
            return new Result(segments, duration, device);
        }
        finally
        {
            turn?.Dispose();
            _gate.Release();
            try
            {
                File.Delete(output);
            }
            catch (IOException)
            {
                // a temp file
            }
        }
    }
}
