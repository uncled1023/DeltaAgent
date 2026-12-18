using System.Collections.ObjectModel;
using Delta.Phone.WatchLink;

namespace Delta.Phone;

/// <summary>
/// App-wide log (newest first). A singleton, so it survives the page being
/// recreated when Android recreates the activity; pages only display it.
/// </summary>
public sealed class AppLog
{
    private const int MaxLines = 200;

    public ObservableCollection<string> Lines { get; } = new();

    public AppLog(ConnectIQBridge bridge, WatchMessageRouter router)
    {
        bridge.Log += Append;
        router.Log += Append;
        Assistant.Offline.OfflineLog.Line += Append;
    }

    public void Append(string line)
    {
        var stamped = $"{DateTime.Now:HH:mm:ss} {line}";
        Android.Util.Log.Info("Delta", line);
        MainThread.BeginInvokeOnMainThread(() =>
        {
            Lines.Insert(0, stamped);
            while (Lines.Count > MaxLines)
            {
                Lines.RemoveAt(Lines.Count - 1);
            }
        });
    }

    public void Clear() => MainThread.BeginInvokeOnMainThread(Lines.Clear);
}
