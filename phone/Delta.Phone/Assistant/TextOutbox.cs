using System.Net;
using System.Text.Json.Nodes;

namespace Delta.Phone.Assistant;

/// <summary>
/// Texts on their way to Delta (from the SMS/MMS store and other apps' notifications). Each batch
/// is written to a file first, so nothing is lost while the phone can't reach the server (no
/// signal, server restarting) or if Android kills the app; the queue is sent in order as soon as
/// Delta is reachable again: on every new message, when the network comes back, and every few
/// minutes from the background service.
/// </summary>
public static class TextOutbox
{
    private const int MaxQueued = 5000;
    private static readonly SemaphoreSlim s_gate = new(1, 1);
    private static bool s_listening;

    private static string Folder => Path.Combine(FileSystem.AppDataDirectory, "text-outbox");

    public static int Count => Directory.Exists(Folder) ? Directory.GetFiles(Folder, "*.json").Length : 0;

    public static void Enqueue(TextBatch batch)
    {
        if (batch.Messages.Count == 0)
        {
            return;
        }
        Directory.CreateDirectory(Folder);
        var name = $"{DateTime.UtcNow.Ticks:D20}-{Guid.NewGuid():N}.json";
        var tmp = Path.Combine(Folder, name + ".tmp");
        File.WriteAllText(tmp, batch.ToJson().ToJsonString());
        File.Move(tmp, Path.Combine(Folder, name));
        Trim();
        _ = FlushAsync();
    }

    /// <summary>Flush when connectivity returns (call once from the background service).</summary>
    public static void Listen()
    {
        if (s_listening)
        {
            return;
        }
        s_listening = true;
        Connectivity.ConnectivityChanged += (_, e) =>
        {
            if (e.NetworkAccess == NetworkAccess.Internet)
            {
                _ = FlushAsync();
            }
        };
    }

    /// <summary>Sends queued batches oldest first; stops at the first one Delta can't take right now.</summary>
    public static async Task FlushAsync()
    {
        if (!await s_gate.WaitAsync(0))
        {
            return;  // already flushing
        }
        try
        {
            var delta = IPlatformApplication.Current?.Services.GetService<DeltaClient>();
            if (delta is null || !Directory.Exists(Folder))
            {
                return;
            }
            foreach (var file in Directory.GetFiles(Folder, "*.json").Order(StringComparer.Ordinal))
            {
                TextBatch batch;
                try
                {
                    batch = TextBatch.FromJson(JsonNode.Parse(await File.ReadAllTextAsync(file)));
                }
                catch (Exception)
                {
                    File.Delete(file);  // unreadable: drop it
                    continue;
                }
                try
                {
                    await delta.SendTextsAsync(batch);
                    File.Delete(file);
                }
                catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity)
                {
                    File.Delete(file);  // Delta rejects this batch for good: don't block the rest behind it
                }
                catch (Exception ex)
                {
                    Android.Util.Log.Info("Delta", $"Text queue paused ({Count} waiting): {ex.Message}");
                    return;  // offline / server down: try again later, in order
                }
            }
        }
        finally
        {
            s_gate.Release();
        }
    }

    private static void Trim()
    {
        var files = Directory.GetFiles(Folder, "*.json").Order(StringComparer.Ordinal).ToList();
        foreach (var old in files.Take(Math.Max(0, files.Count - MaxQueued)))
        {
            File.Delete(old);
        }
    }
}
