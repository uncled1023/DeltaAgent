using Com.Google.Mlkit.Genai.Common;
using Com.Google.Mlkit.Genai.Prompt;
using Com.Google.Mlkit.Genai.Prompt.Futures;
using Google.Common.Util.Concurrent;
using Java.Util.Concurrent;
using Delta.Phone.Assistant.Local;

namespace Delta.Phone.OnDevice;

/// <summary>Guava ListenableFuture → Task (the ML Kit GenAI Java API returns futures).</summary>
internal static class JavaFutures
{
    private static readonly IExecutor Executor = Executors.NewCachedThreadPool()!;

    public static Task<Java.Lang.Object?> AsTask(this IListenableFuture future, CancellationToken ct = default)
    {
        var tcs = new TaskCompletionSource<Java.Lang.Object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        future.AddListener(new Java.Lang.Runnable(() =>
        {
            try
            {
                tcs.TrySetResult(future.Get());
            }
            catch (ExecutionException ex)
            {
                tcs.TrySetException(ex.Cause is { } cause ? new Java.Lang.Exception(cause.Message, cause) : ex);
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        }), Executor);
        if (ct.CanBeCanceled)
        {
            ct.Register(() =>
            {
                future.Cancel(true);
                tcs.TrySetCanceled(ct);
            });
        }
        return tcs.Task;
    }
}

/// <summary>
/// Gemini Nano through Android's AICore (ML Kit GenAI Prompt API): the system keeps the model on
/// the device and runs it on the Tensor TPU, so the app downloads nothing. On a Pixel 9 it's
/// Nano v3 (no native tool calling; see <see cref="OnDeviceAgent"/>'s JSON protocol), with about
/// 4,000 tokens of input. AICore only serves the app that's on screen.
/// </summary>
public sealed class GeminiNano : IOnDeviceModel
{
    private readonly Lazy<GenerativeModelFutures> _model = new(() => GenerativeModelFutures.From(Generation.Instance!.Client!)!);
    private bool _warm;

    public string Name => "Gemini Nano";

    /// <summary>AICore's status: Available, Downloadable, Downloading, Unavailable (or an error), and the model's name.</summary>
    public async Task<(string Status, string? Model)> StatusAsync(CancellationToken ct = default)
    {
        try
        {
            var status = (int)((Java.Lang.Integer?)await _model.Value.CheckStatus()!.AsTask(ct))!;
            string? name = null;
            if (status == FeatureStatus.Available)
            {
                name = (await _model.Value.BaseModelName!.AsTask(ct))?.ToString();
            }
            return (status switch
            {
                FeatureStatus.Available => "Available",
                FeatureStatus.Downloadable => "Downloadable",
                FeatureStatus.Downloading => "Downloading",
                _ => "Unavailable",
            }, name);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ("Unavailable: " + ex.Message, null);
        }
    }

    /// <summary>
    /// Asks AICore to fetch the model (needs a connection; AICore may wait for Wi-Fi). Completes when
    /// it's downloaded or failed; <paramref name="progress"/> gets readable updates along the way.
    /// </summary>
    public async Task DownloadAsync(Action<string> progress, CancellationToken ct = default)
    {
        var callback = new DownloadReporter(progress);
        try
        {
            progress("Asking Android to download Gemini Nano.");
            await _model.Value.Download(callback)!.AsTask(ct);
            progress("Downloaded.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var message = callback.Failure ?? Describe(ex);
            Assistant.Offline.OfflineLog.Write($"Gemini Nano download failed: {message}");
            progress($"Download failed: {message}");
        }
    }

    /// <summary>A GenAiException's error code and message (the inner Java exception, if wrapped).</summary>
    private static string Describe(Exception ex)
    {
        for (Exception? e = ex; e is not null; e = e.InnerException)
        {
            if (e is GenAiException genAi)
            {
                return $"{genAi.Message} (code {genAi.ErrorCode})";
            }
            if (e is Java.Lang.Throwable { Cause: GenAiException cause })
            {
                return $"{cause.Message} (code {cause.ErrorCode})";
            }
        }
        return ex.Message;
    }

    public async Task<bool> CanAnswerAsync(CancellationToken ct)
    {
        if (!AppForeground.IsForeground)
        {
            Assistant.Offline.OfflineLog.Write("Gemini Nano skipped: the app isn't on screen (Android only lets the app on screen use it).");
            return false;
        }
        var (status, model) = await StatusAsync(ct);
        if (status != "Available")
        {
            Assistant.Offline.OfflineLog.Write($"Gemini Nano skipped: AICore says {status}.");
            return false;
        }
        return true;
    }

    public async Task<string> GenerateAsync(string system, string prompt, CancellationToken ct)
    {
        if (!_warm)
        {
            await _model.Value.Warmup()!.AsTask(ct);
            _warm = true;
        }
        var builder = new GenerateContentRequest.Builder(new SystemInstruction(system), new TextPart(prompt))
        {
            Temperature = Java.Lang.Float.ValueOf(0.2f),
            TopK = Java.Lang.Integer.ValueOf(10),
            MaxOutputTokens = Java.Lang.Integer.ValueOf(320),
        };
        var response = (GenerateContentResponse?)await _model.Value.GenerateContent(builder.Build())!.AsTask(ct);
        return response?.Candidates?.FirstOrDefault()?.Text ?? "";
    }

    private sealed class DownloadReporter(Action<string> progress) : Java.Lang.Object, IDownloadCallback
    {
        private long _total;

        public string? Failure { get; private set; }

        public void OnDownloadStarted(long bytesToDownload)
        {
            _total = bytesToDownload;
            progress($"Downloading ({bytesToDownload / 1_000_000:N0} MB).");
            Assistant.Offline.OfflineLog.Write($"Gemini Nano downloading ({bytesToDownload / 1_000_000:N0} MB).");
        }

        public void OnDownloadProgress(long totalBytesDownloaded) =>
            progress(_total > 0
                ? $"Downloading: {totalBytesDownloaded / 1_000_000:N0} of {_total / 1_000_000:N0} MB."
                : $"Downloading: {totalBytesDownloaded / 1_000_000:N0} MB.");

        public void OnDownloadCompleted()
        {
            progress("Downloaded.");
            Assistant.Offline.OfflineLog.Write("Gemini Nano downloaded.");
        }

        public void OnDownloadFailed(GenAiException? e)
        {
            Failure = e is null ? "unknown error" : $"{e.Message} (code {e.ErrorCode})";
            progress($"Download failed: {Failure}");
        }
    }
}
