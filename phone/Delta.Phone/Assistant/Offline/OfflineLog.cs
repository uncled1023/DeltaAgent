namespace Delta.Phone.Assistant.Offline;

/// <summary>Log lines from the offline parts (no UI dependency); the app's log shows them (see AppLog).</summary>
public static class OfflineLog
{
    private const long MaxBytes = 128 * 1024;
    private static readonly Lock Gate = new();

    public static event Action<string>? Line;

    /// <summary>
    /// Also kept in this file (newest last), so what happened offline can be read later in Settings;
    /// Android's own log rolls over within minutes.
    /// </summary>
    public static string? FilePath { get; set; }

    public static void Write(string line)
    {
        Line?.Invoke(line);
        if (FilePath is not { } path)
        {
            return;
        }
        try
        {
            lock (Gate)
            {
                if (File.Exists(path) && new FileInfo(path).Length > MaxBytes)
                {
                    var keep = File.ReadAllLines(path);
                    File.WriteAllLines(path, keep[(keep.Length / 2)..]);
                }
                File.AppendAllText(path, $"{DateTime.Now:MM-dd HH:mm:ss} {line}{Environment.NewLine}");
            }
        }
        catch (IOException)
        {
        }
    }

    /// <summary>The last <paramref name="count"/> lines of the file.</summary>
    public static string[] Recent(int count)
    {
        try
        {
            return FilePath is { } path && File.Exists(path) ? File.ReadAllLines(path).TakeLast(count).ToArray() : [];
        }
        catch (IOException)
        {
            return [];
        }
    }
}
