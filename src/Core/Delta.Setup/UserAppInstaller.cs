using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Delta.Setup;

/// <summary>
/// Per-user installer for Desktop App (<c>Delta.exe</c>) and Standalone Workspace (<c>DeltaWorkspace.exe</c>).
/// Installs into <c>%LocalAppData%</c> with Start Menu shortcuts, optional login autostart, and Windows
/// Add/Remove Programs entries — requiring ZERO Administrator privileges.
/// </summary>
internal static class UserAppInstaller
{
    public static string DesktopFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Delta");
    public static string DesktopExe => Path.Combine(DesktopFolder, "Delta.exe");
    public static string DesktopShortcut => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "Delta.lnk");

    public static string WorkspaceFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DeltaWorkspace");
    public static string WorkspaceExe => Path.Combine(WorkspaceFolder, "DeltaWorkspace.exe");
    public static string WorkspaceShortcut => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "Delta Workspace.lnk");

    private const string UninstallRoot = @"Software\Microsoft\Windows\CurrentVersion\Uninstall";

    public static bool IsDesktopInstalled => File.Exists(DesktopExe);
    public static bool IsWorkspaceInstalled => File.Exists(WorkspaceExe);

    public static void InstallDesktop(string downloadedExe, string version, string? setupExePath, Action<string> log)
    {
        StopRunningProcess("Delta", DesktopExe, log);
        Directory.CreateDirectory(DesktopFolder);
        File.Copy(downloadedExe, DesktopExe, overwrite: true);
        CreateShortcut(DesktopShortcut, DesktopExe, DesktopFolder, "Delta personal assistant");
        using (var run = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run"))
        {
            run.SetValue("Delta", $"\"{DesktopExe}\" --start");
        }
        var uninstaller = CopySetupBeside(setupExePath, DesktopFolder);
        RegisterUserUninstall("DeltaDesktop", "Delta Desktop", version, DesktopFolder, DesktopExe,
            uninstaller is not null ? $"\"{uninstaller}\" --uninstall-desktop" : $"\"{DesktopExe}\" --uninstall");
        log($"Installed Delta Desktop v{version} to {DesktopExe} (Start Menu + login autostart enabled).");
    }

    public static void InstallWorkspace(string downloadedExe, string version, string? setupExePath, Action<string> log)
    {
        StopRunningProcess("DeltaWorkspace", WorkspaceExe, log);
        Directory.CreateDirectory(WorkspaceFolder);
        File.Copy(downloadedExe, WorkspaceExe, overwrite: true);
        CreateShortcut(WorkspaceShortcut, WorkspaceExe, WorkspaceFolder, "Delta standalone workspace");
        var uninstaller = CopySetupBeside(setupExePath, WorkspaceFolder);
        RegisterUserUninstall("DeltaWorkspace", "Delta Workspace", version, WorkspaceFolder, WorkspaceExe,
            uninstaller is not null ? $"\"{uninstaller}\" --uninstall-workspace" : null);
        log($"Installed Delta Workspace v{version} to {WorkspaceExe} (Start Menu shortcut created).");
    }

    public static void UninstallDesktop(Action<string> log)
    {
        StopRunningProcess("Delta", DesktopExe, log);
        TryDeleteFile(DesktopShortcut);
        TryDeleteFile(DesktopExe);
        using (var run = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run"))
        {
            run.DeleteValue("Delta", throwOnMissingValue: false);
        }
        Registry.CurrentUser.DeleteSubKeyTree($@"{UninstallRoot}\DeltaDesktop", throwOnMissingSubKey: false);
        log("Removed Delta Desktop (your settings in %LocalAppData%\\DeltaDesktop were preserved).");
    }

    public static void UninstallWorkspace(Action<string> log)
    {
        StopRunningProcess("DeltaWorkspace", WorkspaceExe, log);
        TryDeleteFile(WorkspaceShortcut);
        TryDeleteFile(WorkspaceExe);
        Registry.CurrentUser.DeleteSubKeyTree($@"{UninstallRoot}\DeltaWorkspace", throwOnMissingSubKey: false);
        log("Removed Delta Workspace (your workspace data was preserved).");
    }

    private static string? CopySetupBeside(string? setupExePath, string folder)
    {
        if (string.IsNullOrWhiteSpace(setupExePath) || !File.Exists(setupExePath))
        {
            return null;
        }
        var target = Path.Combine(folder, "DeltaSetup.exe");
        if (!string.Equals(Path.GetFullPath(setupExePath), Path.GetFullPath(target), StringComparison.OrdinalIgnoreCase))
        {
            try { File.Copy(setupExePath, target, overwrite: true); } catch (IOException) { }
        }
        return target;
    }

    private static void RegisterUserUninstall(string keyName, string displayName, string version, string installLocation, string displayIcon, string? uninstallCmd)
    {
        if (string.IsNullOrWhiteSpace(uninstallCmd))
        {
            return;
        }
        using var key = Registry.CurrentUser.CreateSubKey($@"{UninstallRoot}\{keyName}");
        key.SetValue("DisplayName", displayName);
        key.SetValue("DisplayVersion", version);
        key.SetValue("Publisher", "Delta");
        key.SetValue("InstallLocation", installLocation);
        key.SetValue("DisplayIcon", displayIcon);
        key.SetValue("UninstallString", uninstallCmd);
        key.SetValue("NoModify", 1, RegistryValueKind.DWord);
        key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
    }

    private static void StopRunningProcess(string processName, string expectedPath, Action<string> log)
    {
        foreach (var proc in Process.GetProcessesByName(processName))
        {
            try
            {
                var path = proc.MainModule?.FileName;
                if (path is not null && string.Equals(Path.GetFullPath(path), Path.GetFullPath(expectedPath), StringComparison.OrdinalIgnoreCase))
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
        try { if (File.Exists(path)) File.Delete(path); } catch (IOException) { }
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
