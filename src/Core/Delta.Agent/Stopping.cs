namespace Delta.Agent;

/// <summary>
/// Delta stops at once. The web server waits for every open request before anything else stops, and some are meant to stay
/// open: each workspace's link, the phone's wait for notifications. Nobody told them, so a stop took all of the host's 30
/// seconds, and Windows logged a crash. Now what's still going a moment after the stop is let go, through the same token as
/// when its client leaves.
/// </summary>
public static class Stopping
{
    /// <summary>For a request that's nearly done: a save, a page.</summary>
    public static readonly TimeSpan Grace = TimeSpan.FromSeconds(2);

    /// <summary>First in the pipeline, so it holds for every request.</summary>
    public static void LetRequestsGo(WebApplication app)
    {
        var over = new CancellationTokenSource();  // lives as long as the app
        app.Lifetime.ApplicationStopping.Register(() => over.CancelAfter(Grace));
        app.Use(async (http, next) =>
        {
            var left = http.RequestAborted;
            using var either = CancellationTokenSource.CreateLinkedTokenSource(left, over.Token);
            http.RequestAborted = either.Token;
            try
            {
                await next(http);
            }
            catch (OperationCanceledException) when (over.IsCancellationRequested && !left.IsCancellationRequested)
            {
                if (!http.Response.HasStarted)
                {
                    http.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;  // try again: Delta is back soon
                }
            }
            finally
            {
                http.RequestAborted = left;
            }
        });
    }
}
