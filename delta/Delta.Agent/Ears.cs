using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace Delta.Agent;

/// <summary>
/// Short speech to text while you wait for it: what you say to the desktop app. <see cref="Transcriber"/> is for
/// recordings, one at a time, and an hour of meeting can hold the GPU for half an hour; a question can't wait behind that.
/// So this keeps a small Whisper model of its own loaded (<c>scripts/listen.py</c>), started when a microphone opens and
/// ended after <see cref="IdleFor"/> without a question. It doesn't take the machine's GPU turn: it needs little memory
/// for under a second. The audio never leaves the house, and is deleted as soon as it has been read.
/// </summary>
public sealed class Ears(DeltaOptions options, ILogger<Ears> log) : IDisposable
{
    /// <summary>The most one question may be: a few minutes of compressed speech.</summary>
    public const long MaxBytes = 12 * 1024 * 1024;

    public static readonly TimeSpan IdleFor = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan Longest = TimeSpan.FromSeconds(60);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Lock _idleGate = new();
    private Process? _process;
    private Timer? _idle;
    private long _next;
    private bool _disposed;

    private string Python => options.TranscribePython.Length > 0 ? options.TranscribePython
        : Path.Combine(options.WakeWordWork, ".venv", "Scripts", "python.exe");

    private static string Script => Path.Combine(AppContext.BaseDirectory, "scripts", "listen.py");

    public bool Available => File.Exists(Python) && File.Exists(Script);

    /// <summary>A microphone just opened: have the model loaded by the time the words are said.</summary>
    public void WakeUp()
    {
        if (!Available || _disposed)
        {
            return;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                await _gate.WaitAsync();
                try
                {
                    using var limit = new CancellationTokenSource(Longest);
                    await RunningAsync(limit.Token);
                    KeepFor(IdleFor);
                }
                finally
                {
                    _gate.Release();
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or OperationCanceledException or ObjectDisposedException)
            {
                log.LogWarning("Listening couldn't start: {Error}", ex.Message);
            }
        });
    }

    /// <summary>The words in a recording, in any format PyAV reads. Empty when nothing was said.</summary>
    public async Task<string> HearAsync(Stream audio, CancellationToken ct)
    {
        if (!Available)
        {
            throw new InvalidOperationException("Speech to text isn't set up on Delta's server.");
        }
        var file = Path.Combine(Path.GetTempPath(), $"delta-heard-{Guid.NewGuid():N}");
        try
        {
            await using (var to = File.Create(file))
            {
                await audio.CopyToAsync(to, ct);
            }
            await _gate.WaitAsync(ct);
            try
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                limit.CancelAfter(Longest);
                return await AskAsync(file, limit.Token);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or JsonException)
            {
                End();  // half an answer may still be on its way: the next question starts clean
                ct.ThrowIfCancellationRequested();
                throw new InvalidOperationException("Delta's speech to text stopped. Try again.", ex);
            }
            finally
            {
                _gate.Release();
            }
        }
        finally
        {
            File.Delete(file);
        }
    }

    private async Task<string> AskAsync(string file, CancellationToken ct)
    {
        var process = await RunningAsync(ct);
        KeepFor(Timeout.InfiniteTimeSpan);
        var watch = Stopwatch.StartNew();
        var id = ++_next;
        await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new { id, audio = file }).AsMemory(), ct);
        await process.StandardInput.FlushAsync(ct);
        using var answer = await ReadAsync(process, root => root.TryGetProperty("id", out var i) && i.GetInt64() == id, ct);
        KeepFor(IdleFor);
        if (answer.RootElement.TryGetProperty("error", out var error))
        {
            log.LogWarning("Couldn't read what was said: {Error}", error.GetString());
            throw new InvalidOperationException("Delta couldn't make out that recording.");
        }
        // How long it took, never what was said.
        log.LogInformation("Heard {Seconds} s of speech in {Elapsed} ms.", answer.RootElement.GetProperty("seconds").GetDouble(), watch.ElapsedMilliseconds);
        return answer.RootElement.GetProperty("text").GetString() ?? "";
    }

    /// <summary>The listener, started if it isn't running, with its model loaded.</summary>
    private async Task<Process> RunningAsync(CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_process is { HasExited: false } running)
        {
            return running;
        }
        End();
        var start = new ProcessStartInfo(Python)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in new[] { "-u", Script, "--model", options.ListenModel, "--device", options.TranscribeDevice })
        {
            start.ArgumentList.Add(arg);
        }
        start.Environment["HF_HOME"] = options.TranscribeCachePath;
        start.Environment["KMP_DUPLICATE_LIB_OK"] = "TRUE";
        start.Environment["PYTHONIOENCODING"] = "utf-8";
        var watch = Stopwatch.StartNew();
        var process = Process.Start(start) ?? throw new InvalidOperationException("Couldn't start Python.");
        _process = process;
        process.ErrorDataReceived += (_, _) => { };  // read, so it never fills up and blocks the listener
        process.BeginErrorReadLine();
        try
        {
            using var ready = await ReadAsync(process, root => root.TryGetProperty("ready", out _), ct);
            log.LogInformation("Listening ({Model} on the {Device}), ready in {Elapsed} ms.", options.ListenModel,
                ready.RootElement.GetProperty("device").GetString(), watch.ElapsedMilliseconds);
            return process;
        }
        catch
        {
            End();
            throw;
        }
    }

    /// <summary>The next line that is the one waited for; anything else (a library's chatter) is skipped.</summary>
    private static async Task<JsonDocument> ReadAsync(Process process, Func<JsonElement, bool> wanted, CancellationToken ct)
    {
        while (await process.StandardOutput.ReadLineAsync(ct) is { } line)
        {
            if (!line.StartsWith('{'))
            {
                continue;
            }
            var doc = JsonDocument.Parse(line);
            if (wanted(doc.RootElement))
            {
                return doc;
            }
            doc.Dispose();
        }
        throw new IOException("The listener ended.");
    }

    private void KeepFor(TimeSpan time)
    {
        lock (_idleGate)
        {
            if (_disposed)
            {
                return;
            }
            _idle ??= new Timer(_ => Rest());
            _idle.Change(time, Timeout.InfiniteTimeSpan);
        }
    }

    private void Rest()
    {
        if (!_gate.Wait(0))
        {
            return;  // being used: the timer is set again after it
        }
        try
        {
            End();
        }
        finally
        {
            _gate.Release();
        }
    }

    private void End()
    {
        if (Interlocked.Exchange(ref _process, null) is not { } process)
        {
            return;
        }
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // already gone
        }
        process.Dispose();
    }

    public void Dispose()
    {
        lock (_idleGate)
        {
            _disposed = true;
            _idle?.Dispose();
        }
        End();
    }
}
