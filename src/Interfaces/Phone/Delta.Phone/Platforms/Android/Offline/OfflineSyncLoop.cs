using Delta.Phone.Assistant;

namespace Delta.Phone.OnDevice;

/// <summary>
/// Keeps the phone ready to work without Delta, from the background service: sends the change
/// journal when the network comes back, and every half hour syncs and refreshes the offline
/// snapshot (Notebook, loops, schedule, lists, people) and the Claude settings.
/// </summary>
public static class OfflineSyncLoop
{
    private static CancellationTokenSource? s_cts;

    public static void Start()
    {
        if (s_cts is not null)
        {
            return;
        }
        s_cts = new CancellationTokenSource();
        Connectivity.ConnectivityChanged += OnConnectivityChanged;
        ResumeModelDownload();
        _ = RunAsync(s_cts.Token);
    }

    public static void Stop()
    {
        Connectivity.ConnectivityChanged -= OnConnectivityChanged;
        s_cts?.Cancel();
        s_cts = null;
    }

    private static DeltaClient? Delta => IPlatformApplication.Current?.Services.GetService<DeltaClient>();

    /// <summary>A Gemma download that was under way (the app restarted, or the network dropped) picks up again on Wi-Fi.</summary>
    private static void ResumeModelDownload()
    {
        if (GemmaModel.Downloaded > 0 && !GemmaModel.IsDownloaded && !GemmaModel.IsDownloading
            && Connectivity.Current.ConnectionProfiles.Contains(ConnectionProfile.WiFi))
        {
            Assistant.Offline.OfflineLog.Write($"Resuming the offline model download ({GemmaModel.Downloaded / 1_000_000:N0} MB done).");
            GemmaModel.StartDownload();
        }
    }

    private static void OnConnectivityChanged(object? sender, ConnectivityChangedEventArgs e)
    {
        ResumeModelDownload();
        if (Delta is not { } delta)
        {
            return;
        }
        delta.NetworkChanged();
        // Find out now whether Delta is still there (signal lost, back on Wi-Fi, a LAN without internet), rather
        // than when the next question fails: unreachable, and Gemma gets loaded if it'll be the one answering;
        // reachable, and what's waiting syncs.
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(e.NetworkAccess == NetworkAccess.None ? 0 : 3));  // let a new network settle
            if (await delta.CheckReachableAsync())
            {
                if (await delta.SyncAsync())
                {
                    await delta.RefreshOfflineDataAsync();
                }
            }
            else
            {
                await GemmaModel.WarmIfNeededAsync();  // also when Delta was already unreachable and now the internet's gone too
            }
        });
    }

    private static async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (Delta is { } delta && Connectivity.Current.NetworkAccess == NetworkAccess.Internet && await delta.SyncAsync(ct))
                {
                    await delta.RefreshOfflineDataAsync(ct);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Assistant.Offline.OfflineLog.Write($"Offline sync: {ex.Message}");
            }
            try
            {
                await Task.Delay(TimeSpan.FromMinutes(30), ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }
}
