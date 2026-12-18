using System.Net.Http.Headers;
using Com.Google.AI.Edge.Litertlm;
using Delta.Phone.Assistant.Local;

namespace Delta.Phone.OnDevice;

/// <summary>
/// Gemma 4 E2B running in the app through LiteRT-LM, for answering offline when Gemini Nano can't:
/// in the background (the watch with the phone locked), since AICore only serves the app on screen.
/// The model is a one-time 2.6 GB download (Settings → Offline). It runs on the GPU (the Tensor G4's
/// NPU isn't supported by LiteRT), falling back to the CPU, and is unloaded after a few idle minutes.
/// </summary>
public sealed class GemmaModel : IOnDeviceModel
{
    public const string Url = "https://huggingface.co/litert-community/gemma-4-E2B-it-litert-lm/resolve/main/gemma-4-E2B-it.litertlm";
    public const long Size = 2_588_147_712;

    private static readonly TimeSpan IdleUnload = TimeSpan.FromMinutes(15);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Engine? _engine;
    private string _backend = "";
    private Timer? _idle;

    public string Name => "Gemma 4 E2B" + (_backend.Length > 0 ? $" ({_backend})" : "");

    public static string Folder => Path.Combine(FileSystem.AppDataDirectory, "models");

    public static string ModelPath => Path.Combine(Folder, "gemma-4-E2B-it.litertlm");

    private static string PartialPath => ModelPath + ".part";

    public static bool IsDownloaded => File.Exists(ModelPath) && new FileInfo(ModelPath).Length == Size;

    /// <summary>Bytes downloaded so far (for a resumed download's progress).</summary>
    public static long Downloaded => IsDownloaded ? Size : File.Exists(PartialPath) ? new FileInfo(PartialPath).Length : 0;

    public Task<bool> CanAnswerAsync(CancellationToken ct) => Task.FromResult(IsDownloaded);

    /// <summary>
    /// Loads Gemma ahead of time only when it may be needed: Delta is unreachable and Claude can't be asked
    /// directly (no internet, no key yet, or today's budget used up). With internet, Claude answers, and
    /// loading Gemma would only cost memory and battery.
    /// </summary>
    public static async Task WarmIfNeededAsync()
    {
        var delta = IPlatformApplication.Current?.Services.GetService<Assistant.DeltaClient>();
        if (delta?.Reachable != false || !IsDownloaded)
        {
            return;
        }
        var internet = Connectivity.Current.NetworkAccess == NetworkAccess.Internet && !Assistant.DeltaClient.ForceNoInternet;
        if (internet && !Assistant.Local.ClaudeDirectSettings.OverBudget && await Assistant.Local.ClaudeDirect.IsConfiguredAsync())
        {
            return;
        }
        if (IPlatformApplication.Current?.Services.GetService<GemmaModel>() is { } gemma)
        {
            await Task.Run(gemma.WarmAsync);
        }
    }

    /// <summary>
    /// Loads the model ahead of the first question (it takes half a minute), e.g. as soon as Delta can't
    /// be reached. It stays loaded while it's used and unloads after <see cref="IdleUnload"/>.
    /// </summary>
    public async Task WarmAsync()
    {
        if (!IsDownloaded || !await _gate.WaitAsync(0))
        {
            return;
        }
        try
        {
            await EngineAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            Assistant.Offline.OfflineLog.Write($"Gemma warm-up failed: {ex.Message}");
            return;
        }
        finally
        {
            _gate.Release();
        }
        _idle ??= new Timer(_ => Unload());
        _idle.Change(IdleUnload, Timeout.InfiniteTimeSpan);
    }

    public async Task<string> GenerateAsync(string system, string prompt, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var engine = await EngineAsync(ct);
            _idle?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            return await Task.Run(() =>
            {
                using var conversation = engine.CreateConversation(new ConversationConfig(
                    Contents.Shared!.Of(system)!, new List<Message>(), new List<ToolProvider>(), new SamplerConfig(40, 0.95, 0.2, 0)))!;
                using var registration = ct.Register(() => conversation.CancelProcess());
                var message = conversation.SendMessage(Contents.Shared!.Of(prompt)!)!;
                return string.Concat(message.Contents!.GetContents()!.OfType<Content.Text>().Select(t => t.GetText()));
            }, ct);
        }
        finally
        {
            _idle ??= new Timer(_ => Unload());
            _idle.Change(IdleUnload, Timeout.InfiniteTimeSpan);
            _gate.Release();
        }
    }

    /// <summary>Loads the model (seconds; GPU first). Kept while in use, unloaded when idle to give the memory back.</summary>
    private async Task<Engine> EngineAsync(CancellationToken ct)
    {
        if (_engine is { IsInitialized: true } ready)
        {
            return ready;
        }
        if (!IsDownloaded)
        {
            throw new InvalidOperationException("The offline model isn't downloaded.");
        }
        return await Task.Run(() =>
        {
            foreach (var (name, backend) in new (string, Backend)[] { ("GPU", new Backend.GPU()), ("CPU", new Backend.CPU()) })
            {
                Engine? engine = null;
                try
                {
                    engine = new Engine(new EngineConfig(ModelPath, backend));
                    engine.Initialize();
                    _engine = engine;
                    _backend = name;
                    Assistant.Offline.OfflineLog.Write($"Gemma loaded on the {name}.");
                    return engine;
                }
                catch (Exception ex)
                {
                    engine?.Close();
                    Assistant.Offline.OfflineLog.Write($"Gemma couldn't load on the {name}: {ex.Message}");
                }
            }
            throw new InvalidOperationException("The offline model couldn't be loaded.");
        }, ct);
    }

    private void Unload()
    {
        if (!_gate.Wait(0))
        {
            return;  // in use; the next idle period will try again
        }
        try
        {
            _engine?.Close();
            _engine = null;
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Delete()
    {
        Unload();
        foreach (var file in new[] { ModelPath, PartialPath })
        {
            if (File.Exists(file))
            {
                File.Delete(file);
            }
        }
    }

    // ---- download -------------------------------------------------------------------------

    private static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };
    private static Task? s_download;
    private static CancellationTokenSource? s_cancel;

    /// <summary>Raised with bytes done (and once more at the end, done = Size, or an error).</summary>
    public static event Action<long, string?>? Progress;

    public static bool IsDownloading => s_download is { IsCompleted: false };

    /// <summary>Downloads the model (resuming a partial file); runs on after the page closes.</summary>
    public static void StartDownload()
    {
        if (IsDownloading || IsDownloaded)
        {
            return;
        }
        s_cancel = new CancellationTokenSource();
        s_download = Task.Run(() => DownloadAsync(s_cancel.Token));
    }

    public static void CancelDownload() => s_cancel?.Cancel();

    private static async Task DownloadAsync(CancellationToken ct)
    {
        try
        {
            Directory.CreateDirectory(Folder);
            var have = File.Exists(PartialPath) ? new FileInfo(PartialPath).Length : 0;
            using var request = new HttpRequestMessage(HttpMethod.Get, Url);
            if (have > 0)
            {
                request.Headers.Range = new RangeHeaderValue(have, null);
            }
            using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            response.EnsureSuccessStatusCode();
            if (have > 0 && response.StatusCode != System.Net.HttpStatusCode.PartialContent)
            {
                have = 0;  // the server sent the whole file: start over
            }
            await using (var input = await response.Content.ReadAsStreamAsync(ct))
            await using (var output = new FileStream(PartialPath, have > 0 ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
            {
                var buffer = new byte[1 << 20];
                var done = have;
                var reported = DateTime.MinValue;
                int read;
                while ((read = await input.ReadAsync(buffer, ct)) > 0)
                {
                    await output.WriteAsync(buffer.AsMemory(0, read), ct);
                    done += read;
                    if ((DateTime.UtcNow - reported).TotalMilliseconds > 500)
                    {
                        reported = DateTime.UtcNow;
                        Progress?.Invoke(done, null);
                    }
                }
            }
            if (new FileInfo(PartialPath).Length != Size)
            {
                throw new IOException($"The download ended early ({new FileInfo(PartialPath).Length / 1_000_000} of {Size / 1_000_000} MB); try again to resume.");
            }
            File.Move(PartialPath, ModelPath, overwrite: true);
            Assistant.Offline.OfflineLog.Write("Offline model downloaded.");
            Progress?.Invoke(Size, null);
        }
        catch (OperationCanceledException)
        {
            Progress?.Invoke(Downloaded, "Paused");
        }
        catch (Exception ex)
        {
            Assistant.Offline.OfflineLog.Write($"Offline model download failed: {ex.Message}");
            Progress?.Invoke(Downloaded, ex.Message);
        }
    }
}
