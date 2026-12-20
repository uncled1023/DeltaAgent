namespace Delta.Agent;

/// <summary>
/// A turn as server-sent events: first "turn" ({id}: what to come back with), then its own events, each with its number as
/// the SSE id. A comment every few seconds while nothing happens tells the client the connection is alive, and Delta when
/// it isn't.
/// </summary>
public static class TurnStream
{
    /// <summary>Clients take three of these missed for a dead connection.</summary>
    public static readonly TimeSpan Beat = TimeSpan.FromSeconds(10);

    public static async Task WriteAsync(HttpContext http, Turns turns, long id, long after, CancellationToken ct)
    {
        http.Response.ContentType = "text/event-stream";
        http.Response.Headers.CacheControl = "no-cache";
        http.Response.Headers["X-Accel-Buffering"] = "no";
        http.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpResponseBodyFeature>()?.DisableBuffering();
        try
        {
            // At once, so proxies start passing the stream on and the client can come back if it's cut off right after.
            await WriteAsync(http, $"event: turn\ndata: {{\"id\":{id}}}\n\n", ct);
            // The events and the beat both write: one at a time.
            using var writing = new SemaphoreSlim(1, 1);
            using var ended = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var beating = BeatAsync(http, writing, ended.Token);
            try
            {
                await foreach (var e in turns.FollowAsync(id, after, ct))
                {
                    await writing.WaitAsync(ct);
                    try
                    {
                        await WriteAsync(http, $"id: {e.Seq}\nevent: {e.Kind}\ndata: {e.Data}\n\n", ct);
                    }
                    finally
                    {
                        writing.Release();
                    }
                }
            }
            finally
            {
                await ended.CancelAsync();
                await beating;
            }
        }
        catch (Exception ex) when (ct.IsCancellationRequested || ex is IOException)
        {
            // The client left. Its answer is still being written.
        }
    }

    private static async Task BeatAsync(HttpContext http, SemaphoreSlim writing, CancellationToken ct)
    {
        try
        {
            while (true)
            {
                await Task.Delay(Beat, ct);
                await writing.WaitAsync(ct);
                try
                {
                    await WriteAsync(http, ": still here\n\n", http.RequestAborted);
                }
                finally
                {
                    writing.Release();
                }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException)
        {
            // The turn ended, or the client left.
        }
    }

    private static async Task WriteAsync(HttpContext http, string text, CancellationToken ct)
    {
        await http.Response.WriteAsync(text, ct);
        await http.Response.Body.FlushAsync(ct);
    }
}
