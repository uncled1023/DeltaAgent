namespace Delta.Installing;

/// <summary>
/// Moves a program's folder once Windows lets go of it. A service counts as stopped a moment before its process is gone, and
/// a virus scanner can hold a file a little longer: until then the move is refused ("Access to the path is denied").
/// </summary>
public static class FolderSwap
{
    public static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    /// <summary>Moves a folder, trying again until it goes or <paramref name="patience"/> is over (then what Windows said is thrown).</summary>
    public static Task MoveAsync(string from, string to, TimeSpan? patience = null) => RetryAsync(() => Directory.Move(from, to), patience);

    /// <summary>Deletes a folder and what's in it, the same way. One that isn't there is fine.</summary>
    public static Task DeleteAsync(string folder, TimeSpan? patience = null) => RetryAsync(() =>
    {
        if (Directory.Exists(folder))
        {
            Directory.Delete(folder, recursive: true);
        }
    }, patience);

    /// <summary>
    /// Puts <paramref name="next"/> where <paramref name="live"/> is, which is kept at <paramref name="old"/>. When that
    /// fails, <paramref name="live"/> is back as it was before this throws.
    /// </summary>
    public static async Task SwapAsync(string live, string next, string old, TimeSpan? patience = null)
    {
        await DeleteAsync(old, patience);
        var had = Directory.Exists(live);
        if (had)
        {
            await MoveAsync(live, old, patience);
        }
        try
        {
            await MoveAsync(next, live, patience);
        }
        catch when (had && !Directory.Exists(live))
        {
            await MoveAsync(old, live, patience);
            throw;
        }
    }

    /// <summary>Copies a folder's files over another's, waiting for each one that's still in use.</summary>
    public static async Task CopyOverAsync(string from, string to, TimeSpan? patience = null)
    {
        foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(to, Path.GetRelativePath(from, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            await RetryAsync(() => File.Copy(file, target, overwrite: true), patience);
        }
    }

    /// <summary>Does it, trying again while Windows refuses because something still has the file or folder open.</summary>
    public static async Task RetryAsync(Action action, TimeSpan? patience)
    {
        var until = DateTimeOffset.UtcNow + (patience ?? Patience);
        while (true)
        {
            try
            {
                action();
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && ex is not DirectoryNotFoundException && DateTimeOffset.UtcNow < until)
            {
                await Task.Delay(250);
            }
        }
    }
}
