using System.Diagnostics;
using System.Runtime.InteropServices;
using Delta.Installing;
using Microsoft.Win32;

namespace Delta.Setup;

/// <summary>
/// Installs the desktop app (<c>Delta.exe</c>) and the workspace for another computer (<c>DeltaWorkspace.exe</c>) for the person
/// running Setup: in the folder they choose (each one's own, in %LocalAppData% to start with), recorded in Windows' list of
/// installed programs (<see cref="InstallRecord"/>), which is what makes it installed. A folder only an administrator can
/// change (Program Files, say) has Windows ask first: Setup copies itself there as administrator (<see cref="Elevated"/>)
/// and does nothing else that way. Run again, it updates each in the folder it's in, or moves it to a new one.
/// </summary>
internal static class UserAppInstaller
{
    private static string LocalAppData => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

    public static string DesktopShortcut => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "Delta.lnk");
    public static string WorkspaceShortcut => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "Delta Workspace.lnk");

    /// <summary>Where the workspaces keep their data, wherever the program is (each in a folder of its name).</summary>
    public static string WorkspaceData => Path.Combine(LocalAppData, "DeltaWorkspace");

    public static string DefaultDesktopFolder => Path.Combine(LocalAppData, "Delta");
    public static string DefaultWorkspaceFolder => Path.Combine(WorkspaceData, "app");

    /// <summary>Where Delta.exe is installed, or null. One installed by an earlier Delta.exe itself (no record) counts.</summary>
    public static string? DesktopFolder =>
        InstallRecord.Read(InstallRecord.Desktop)?.Folder
        ?? (File.Exists(Path.Combine(DefaultDesktopFolder, "Delta.exe")) ? DefaultDesktopFolder : null);

    /// <summary>Where DeltaWorkspace.exe is installed, or null. One set up by an earlier DeltaWorkspace.exe (no record) counts.</summary>
    public static string? WorkspaceFolder =>
        InstallRecord.Read(InstallRecord.Workspace)?.Folder
        ?? (File.Exists(Path.Combine(DefaultWorkspaceFolder, "DeltaWorkspace.exe")) ? DefaultWorkspaceFolder : null);

    public static bool IsDesktopInstalled => DesktopFolder is { } f && File.Exists(Path.Combine(f, "Delta.exe"));
    public static bool IsWorkspaceInstalled => WorkspaceFolder is { } f && File.Exists(Path.Combine(f, "DeltaWorkspace.exe"));

    /// <summary>
    /// The folder to suggest: where it's installed, else the default. An earlier Setup put DeltaWorkspace.exe straight in the
    /// workspaces' data folder: that one moves to its own.
    /// </summary>
    public static string SuggestedDesktopFolder => DesktopFolder ?? DefaultDesktopFolder;

    public static string SuggestedWorkspaceFolder =>
        WorkspaceFolder is { } f && !InstallRecord.Same(f, WorkspaceData) ? f : DefaultWorkspaceFolder;

    public static void InstallDesktop(string downloadedExe, string version, string folder, string? setupExePath, Action<string> log)
    {
        folder = Path.GetFullPath(folder);
        var exe = Path.Combine(folder, "Delta.exe");
        var before = DesktopFolder;
        foreach (var old in new[] { before, folder }.OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase))
        {
            StopRunningProcess("Delta", Path.Combine(old, "Delta.exe"), log);
        }
        string? uninstaller;
        var stage = Path.Combine(Path.GetTempPath(), "delta-desktop-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(stage);
            File.Copy(downloadedExe, Path.Combine(stage, "Delta.exe"));
            uninstaller = AddSetup(setupExePath, stage, folder);
            Put(stage, folder, log);
        }
        finally
        {
            try { Directory.Delete(stage, recursive: true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        CreateShortcut(DesktopShortcut, exe, folder, "Delta personal assistant");
        using (var run = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run"))
        {
            run.SetValue("Delta", $"\"{exe}\" --start");
        }
        InstallRecord.Write(InstallRecord.Desktop, "Delta Desktop", folder, version, exe,
            uninstaller is not null ? $"\"{uninstaller}\" --uninstall-desktop" : $"\"{exe}\" --uninstall");
        if (before is not null && !InstallRecord.Same(before, folder))
        {
            RemoveProgram(InstallRecord.Desktop, before, DesktopFiles, log);
            log($"Moved Delta Desktop from {before}.");
        }
        log($"Installed Delta Desktop v{version} in {folder} (Start menu, and starts with Windows).");
    }

    /// <summary>
    /// The workspace program goes in its folder: the downloaded DeltaWorkspace.exe lays itself out (the program and its files)
    /// in a staging folder, which is copied in. Workspaces set up already stop for it, and start again from it.
    /// </summary>
    public static void InstallWorkspace(string downloadedExe, string version, string folder, string? setupExePath, Action<string> log)
    {
        folder = Path.GetFullPath(folder);
        var exe = Path.Combine(folder, "DeltaWorkspace.exe");
        var before = WorkspaceFolder;
        string? uninstaller;
        var stage = Path.Combine(Path.GetTempPath(), "delta-workspace-" + Guid.NewGuid().ToString("N"));
        try
        {
            Run(downloadedExe, ["stage-program", "--to", stage], "lay out the workspace program");
            foreach (var old in new[] { before, folder }.OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase))
            {
                StopWorkspaces(Path.Combine(old, "DeltaWorkspace.exe"), log);
            }
            uninstaller = AddSetup(setupExePath, stage, folder);
            Put(stage, folder, log);
        }
        finally
        {
            try { Directory.Delete(stage, recursive: true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        CreateShortcut(WorkspaceShortcut, exe, folder, "Delta workspace");
        InstallRecord.Write(InstallRecord.Workspace, "Delta Workspace", folder, version, exe,
            uninstaller is not null ? $"\"{uninstaller}\" --uninstall-workspace" : $"\"{exe}\" uninstall");
        if (before is not null && !InstallRecord.Same(before, folder))
        {
            // An earlier Setup's copy sat in the data folder itself: only the program goes, never the data.
            RemoveProgram(InstallRecord.Workspace, before, WorkspaceFiles(before), log);
            log($"Moved Delta Workspace from {before}.");
        }
        // Those set up already start again, from here (and at sign-in from here).
        Run(exe, ["start-all"], "start the workspaces");
        log($"Installed Delta Workspace v{version} in {folder}.");
    }

    public static void UninstallDesktop(Action<string> log)
    {
        if (DesktopFolder is { } folder)
        {
            StopRunningProcess("Delta", Path.Combine(folder, "Delta.exe"), log);
            RemoveProgram(InstallRecord.Desktop, folder, DesktopFiles, log);
        }
        TryDeleteFile(DesktopShortcut);
        using (var run = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run"))
        {
            run.DeleteValue("Delta", throwOnMissingValue: false);
        }
        InstallRecord.Remove(InstallRecord.Desktop);
        log("Removed Delta Desktop (your settings in %LocalAppData%\\DeltaDesktop were kept).");
    }

    public static void UninstallWorkspace(Action<string> log)
    {
        if (WorkspaceFolder is { } folder)
        {
            StopWorkspaces(Path.Combine(folder, "DeltaWorkspace.exe"), log);
            RemoveProgram(InstallRecord.Workspace, folder, WorkspaceFiles(folder), log);
        }
        TryDeleteFile(WorkspaceShortcut);
        using (var run = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run"))
        {
            foreach (var name in run.GetValueNames().Where(n => n.StartsWith("DeltaWorkspace-", StringComparison.Ordinal)))
            {
                run.DeleteValue(name, throwOnMissingValue: false);
            }
        }
        InstallRecord.Remove(InstallRecord.Workspace);
        log($"Removed Delta Workspace (each workspace's data in {WorkspaceData} was kept).");
    }

    // ---- copying, as you or (when the folder needs it) as administrator --------------------------------------------------

    /// <summary>Copies a file, or a folder's contents, to <paramref name="to"/>: directly, or as administrator when Windows has to ask.</summary>
    private static void Put(string from, string to, Action<string> log)
    {
        var folder = Directory.Exists(from) ? to : Path.GetDirectoryName(to)!;
        if (!InstallRecord.NeedsAdmin(folder))
        {
            Elevated.Copy(from, to);
            return;
        }
        log($"{folder} needs an administrator: Windows will ask.");
        Elevated.Run(["--elevated-copy", from, to], $"Windows didn't get your permission to change {folder}.");
    }

    // What Setup puts in each program's folder. Removing takes these and nothing else: the folder is one you chose, and may
    // hold other things.
    private static readonly string[] DesktopFiles = ["Delta.exe"];

    private static string[] WorkspaceFiles(string folder) =>
        InstallRecord.Same(folder, WorkspaceData) ? ["DeltaWorkspace.exe"] : ["DeltaWorkspace.exe", "appsettings.json", "specialists"];

    /// <summary>Removes a program's files, and the copy of Setup kept with them unless another part in that folder uses it.</summary>
    private static void RemoveProgram(string key, string folder, string[] names, Action<string> log)
    {
        var shared = new[] { InstallRecord.Desktop, InstallRecord.Workspace, InstallRecord.Server }
            .Any(other => other != key && InstallRecord.Same(InstallRecord.Read(other)?.Folder, folder));
        string[] paths = [.. (shared ? names : [.. names, "DeltaSetup.exe"]).Select(n => Path.Combine(folder, n))];
        try
        {
            if (!InstallRecord.NeedsAdmin(folder))
            {
                Elevated.Delete(folder, paths);
                return;
            }
            Elevated.Run(["--elevated-delete", folder, .. paths], $"Windows didn't get your permission to remove it from {folder}.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            log($"Couldn't remove everything from {folder}: {ex.Message}");
        }
    }

    /// <summary>
    /// Adds this Setup to what's about to be copied into <paramref name="folder"/> (one copy, so Windows asks once): removing the
    /// program from Settings → Apps runs it. Its path there, or null when there's none to keep.
    /// </summary>
    private static string? AddSetup(string? setupExePath, string stage, string folder)
    {
        if (string.IsNullOrWhiteSpace(setupExePath) || !File.Exists(setupExePath))
        {
            return null;
        }
        var target = Path.Combine(folder, "DeltaSetup.exe");
        if (!InstallRecord.Same(setupExePath, target))
        {
            File.Copy(setupExePath, Path.Combine(stage, "DeltaSetup.exe"), overwrite: true);
        }
        return target;
    }
    private static void Run(string exe, string[] args, string what)
    {
        using var process = Process.Start(new ProcessStartInfo(exe, args)
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(exe)!,
        }) ?? throw new InvalidOperationException($"Couldn't {what}.");
        if (!process.WaitForExit(120_000))
        {
            throw new InvalidOperationException($"Couldn't {what}: it didn't finish.");
        }
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"Couldn't {what} (exit {process.ExitCode}).");
        }
    }

    /// <summary>Stops what runs from that DeltaWorkspace.exe (keepers first: the oldest), and nothing else.</summary>
    private static void StopWorkspaces(string exe, Action<string> log)
    {
        foreach (var proc in Process.GetProcessesByName("DeltaWorkspace").OrderBy(StartedOrNow).ToList())
        {
            using (proc)
            {
                try
                {
                    if (InstallRecord.Same(proc.MainModule?.FileName, exe))
                    {
                        log($"Stopping DeltaWorkspace (PID {proc.Id})...");
                        proc.Kill(entireProcessTree: true);
                        proc.WaitForExit(10_000);
                    }
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    // another person's, or ended meanwhile
                }
            }
        }
    }

    private static DateTime StartedOrNow(Process p)
    {
        try
        {
            return p.StartTime;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return DateTime.Now;
        }
    }

    private static void StopRunningProcess(string processName, string expectedPath, Action<string> log)
    {
        foreach (var proc in Process.GetProcessesByName(processName))
        {
            try
            {
                if (InstallRecord.Same(proc.MainModule?.FileName, expectedPath))
                {
                    log($"Closing running {processName} (PID {proc.Id})...");
                    proc.CloseMainWindow();
                    if (!proc.WaitForExit(4000))
                    {
                        proc.Kill();
                        proc.WaitForExit(4000);
                    }
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
            }
            finally
            {
                proc.Dispose();
            }
        }
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public static void CreateShortcut(string shortcutPath, string targetPath, string workingDirectory, string description)
    {
        var shellType = Type.GetTypeFromProgID("WScript.Shell");
        if (shellType is null) return;
        dynamic? shell = Activator.CreateInstance(shellType);
        if (shell is null) return;
        try
        {
            dynamic shortcut = shell.CreateShortcut(shortcutPath);
            shortcut.TargetPath = targetPath;
            shortcut.WorkingDirectory = workingDirectory;
            shortcut.Description = description;
            shortcut.IconLocation = $"{targetPath},0";
            shortcut.Save();
            if (Marshal.IsComObject(shortcut)) Marshal.ReleaseComObject(shortcut);
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or IOException)
        {
        }
        finally
        {
            if (Marshal.IsComObject(shell)) Marshal.ReleaseComObject(shell);
        }
    }
}

/// <summary>
/// What Setup does as administrator for a folder you can't change yourself: one copy or one removal, started with Windows'
/// permission (<c>--elevated-copy</c>, <c>--elevated-delete</c>) and nothing else.
/// </summary>
internal static class Elevated
{
    /// <summary>Runs this Setup as administrator with <paramref name="args"/> and waits. Throws when Windows was told no, or it failed.</summary>
    public static void Run(string[] args, string declined)
    {
        Process? admin;
        try
        {
            var psi = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = true, Verb = "runas" };
            foreach (var arg in args)
            {
                psi.ArgumentList.Add(arg);
            }
            admin = Process.Start(psi);
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)  // ERROR_CANCELLED: No on Windows' prompt
        {
            throw new DeclinedException(declined);
        }
        using (admin)
        {
            if (admin is null)
            {
                throw new InvalidOperationException("Windows didn't start it.");
            }
            admin.WaitForExit();
            if (admin.ExitCode != 0)
            {
                throw new InvalidOperationException($"It didn't work as administrator (exit {admin.ExitCode}); see delta-setup.log in your temp folder.");
            }
        }
    }

    /// <summary>The administrator side: <c>--elevated-copy from to</c> or <c>--elevated-delete folder paths</c>. Null when it's neither.</summary>
    public static int? Handle(string[] args)
    {
        try
        {
            switch (args)
            {
                case ["--elevated-copy", var from, var to]:
                    Copy(from, to);
                    return 0;
                case ["--elevated-delete", var folder, .. var paths]:
                    Delete(folder, paths);
                    return 0;
                default:
                    return null;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            try
            {
                File.AppendAllText(Path.Combine(Path.GetTempPath(), "delta-setup.log"), $"{DateTimeOffset.Now:o} {string.Join(' ', args)}: {ex.Message}{Environment.NewLine}");
            }
            catch (IOException)
            {
            }
            return 1;
        }
    }

    /// <summary>A file to a file, or a folder's contents into a folder (what's there and not in it stays).</summary>
    public static void Copy(string from, string to)
    {
        if (Directory.Exists(from))
        {
            Directory.CreateDirectory(to);
            foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
            {
                var target = Path.Combine(to, Path.GetRelativePath(from, file));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                Retry(() => File.Copy(file, target, overwrite: true));
            }
            return;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(to)!);
        Retry(() => File.Copy(from, to, overwrite: true));
    }

    /// <summary>
    /// Deletes these files and folders of <paramref name="folder"/>, then the folder once it's empty. Setup removing a program
    /// from Settings → Apps runs from inside it, so its own file stays.
    /// </summary>
    public static void Delete(string folder, string[] paths)
    {
        foreach (var path in paths)
        {
            if (Directory.Exists(path))
            {
                Retry(() => Directory.Delete(path, recursive: true));
            }
            else if (File.Exists(path) && !InstallRecord.Same(path, Environment.ProcessPath))
            {
                Retry(() => File.Delete(path));
            }
        }
        if (Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any())
        {
            Directory.Delete(folder);
        }
    }
    /// <summary>A file just closed (a program just stopped) can stay held for a moment, by a virus scanner say.</summary>
    private static void Retry(Action action)
    {
        for (var tries = 1; ; tries++)
        {
            try
            {
                action();
                return;
            }
            catch (Exception ex) when (tries < 20 && ex is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(500);
            }
        }
    }
}

/// <summary>Windows asked for an administrator's permission and didn't get it: nothing was changed.</summary>
internal sealed class DeclinedException(string message) : InvalidOperationException(message);
