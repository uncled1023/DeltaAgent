namespace Delta.Desktop;

internal static class Program
{
    /// <summary>One Delta per signed-in person. Starting it again calls the one that's running.</summary>
    [STAThread]
    private static void Main(string[] args)
    {
        // A new version putting itself in place (Updater.Apply): not Delta itself, so it doesn't take Delta's place below.
        if (args is ["--apply-update", var target, "--after", var after, "--version", var version] && int.TryParse(after, out var pid))
        {
            Environment.Exit(Updater.ApplyUpdate(target, pid, version));
            return;
        }
        // Its administrator half, when Delta.exe's folder needs one (Windows asked you first): one copy, then it ends.
        if (args is ["--put-file", var from, var to])
        {
            Environment.Exit(Updater.PutFile(from, to));
            return;
        }
        ApplicationConfiguration.Initialize();
        if (Installer.MaybeHandle(args))
        {
            return;
        }
        using var only = new Mutex(true, @"Local\Delta.Desktop", out var first);
        using var called = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\Delta.Desktop.Called");
        if (!first)
        {
            called.Set();
            return;
        }
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => Log.Write(e.Exception);
        var updated = args is ["--updated", var v] ? v : null;
        using var app = new DesktopApp(new SettingsStore(AppFolder.Path), called, quiet: args.Contains("--start") || updated is not null, updated);
        Application.Run(app);
    }
}

/// <summary>Where the app keeps its settings and its browser data: this person's, on this computer.</summary>
internal static class AppFolder
{
    /// <summary>DELTA_DESKTOP_HOME is for trying it out beside an installed one.</summary>
    public static string Path { get; } = Environment.GetEnvironmentVariable("DELTA_DESKTOP_HOME") is { Length: > 0 } other ? other
        : System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DeltaDesktop");
}

/// <summary>What went wrong, in the app's folder (the last 200 KB). Never what was asked or answered.</summary>
internal static class Log
{
    private static readonly Lock Gate = new();

    public static void Write(Exception e) => Write(e.ToString());

    public static void Write(string line)
    {
        lock (Gate)
        {
            try
            {
                Directory.CreateDirectory(AppFolder.Path);
                var file = System.IO.Path.Combine(AppFolder.Path, "delta.log");
                if (new FileInfo(file) is { Exists: true, Length: > 200_000 })
                {
                    File.Move(file, file + ".old", overwrite: true);
                }
                File.AppendAllText(file, $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss} {line}{Environment.NewLine}");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Nowhere to say it.
            }
        }
    }
}
