using System.Text.Json.Nodes;

namespace Delta.Phone;

/// <summary>
/// A change on its way to another workspace shows as "saving…" (the item's <c>pending</c>) until that workspace has it, a
/// second or so later, or once it's back online. While any item shown is pending, the page loads again: soon, then less often
/// (1, 2, 4, 8 s, then every 30 s). It stops once nothing is pending, or when the page goes (its OnDisappearing calls
/// <see cref="Stop"/>; showing it again loads it afresh). A load the user caused (another tap) starts again from 1 s. As the
/// website's whileSaving.
/// </summary>
public sealed class SavingLook
{
    private CancellationTokenSource? _wait;
    private int _tries;
    private bool _looked;

    /// <summary>After a load: looks again later if any of these is still pending.</summary>
    public void After(IEnumerable<JsonNode?> items, Func<Task> reload)
    {
        _wait?.Cancel();
        if (!items.Any(i => (bool?)i?["pending"] == true))
        {
            (_tries, _looked) = (0, false);
            return;
        }
        _tries = _looked ? _tries + 1 : 1;
        _looked = false;
        var wait = _wait = new CancellationTokenSource();
        var delay = TimeSpan.FromMilliseconds(Math.Min(1000 * Math.Pow(2, Math.Min(_tries - 1, 10)), 30000));
        _ = Task.Delay(delay, wait.Token).ContinueWith(_ => MainThread.BeginInvokeOnMainThread(async () =>
        {
            if (wait.IsCancellationRequested)
            {
                return;
            }
            _looked = true;
            await reload();
        }), wait.Token, TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);
    }

    /// <summary>The page is gone: no more looks until it's shown again.</summary>
    public void Stop()
    {
        _wait?.Cancel();
        _wait = null;
        (_tries, _looked) = (0, false);
    }
}
