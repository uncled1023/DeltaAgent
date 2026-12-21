using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Delta.Desktop;

/// <summary>
/// One-click self-installer for Delta.exe: installs into <c>%LocalAppData%\Delta\Delta.exe</c> (always user-writable,
/// no Administrator rights needed, so <see cref="Updater"/> can silently replace it forever), creates a Start Menu
/// shortcut, enables Run-at-Windows-startup, and launches the installed copy.
/// </summary>
internal static class Installer
{
    public static string InstallFolder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Delta");

    public static string InstallExe => Path.Combine(InstallFolder, "Delta.exe");

    public static string StartMenuShortcut =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "Delta.lnk");

    /// <summary>True when running from an ad-hoc folder (like Downloads) where installing into LocalAppData makes sense.</summary>
    public static bool ShouldOfferInstall(string? processPath, string installExe, string[] args, string? devHome = null)
    {
        if (string.IsNullOrWhiteSpace(processPath) || !string.IsNullOrWhiteSpace(devHome))
        {
            return false;
        }
        if (args.Any(a => a is "--portable" or "--apply-update" or "--put-file" or "--updated" or "--start" or "--uninstall"))
        {
            return false;
        }
        var current = Path.GetFullPath(processPath);
        var target = Path.GetFullPath(installExe);
        if (string.Equals(current, target, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        // Don't prompt during local dotnet run / Visual Studio debug runs.
        if (current.Contains(@"\bin\Debug\", StringComparison.OrdinalIgnoreCase)
            || current.Contains(@"\bin\Release\", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        return true;
    }

    /// <summary>
    /// Handles <c>--uninstall</c>, <c>--install</c>, or a first-run prompt when launched from Downloads.
    /// Returns true if the current process should exit (installed &amp; relaunched, or uninstalled).
    /// </summary>
    public static bool MaybeHandle(string[] args)
    {
        if (args.Contains("--uninstall"))
        {
            Uninstall();
            return true;
        }
        var force = args.Contains("--install");
        var current = Environment.ProcessPath;
        if (!force && !ShouldOfferInstall(current, InstallExe, args, Environment.GetEnvironmentVariable("DELTA_DESKTOP_HOME")))
        {
            return false;
        }
        if (!force)
        {
            var already = File.Exists(InstallExe);
            var question = already
                ? $"Update your installed Delta ({InstallFolder}) with this copy and launch it?\n\nChoose No to run Delta directly from this folder instead."
                : $"Install Delta on this PC?\n\nInstalls to {InstallFolder} (no admin needed), adds a Start Menu shortcut, starts with Windows, and updates itself automatically.\n\nChoose No to run portable from this folder instead.";
            var choice = MessageBox.Show(question, "Install Delta", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
            if (choice == DialogResult.Cancel)
            {
                return true;
            }
            if (choice != DialogResult.Yes)
            {
                return false;
            }
        }
        if (string.IsNullOrWhiteSpace(current))
        {
            return false;
        }
        try
        {
            InstallFrom(current);
            Process.Start(new ProcessStartInfo(InstallExe) { UseShellExecute = true });
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            Log.Write($"Self-install failed: {ex.Message}");
            MessageBox.Show($"Couldn't install Delta to {InstallFolder}: {ex.Message}\n\nDelta will run from here instead.", "Delta", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return false;
        }
    }

    public static void InstallFrom(string sourceExe)
    {
        Directory.CreateDirectory(InstallFolder);
        if (!string.Equals(Path.GetFullPath(sourceExe), Path.GetFullPath(InstallExe), StringComparison.OrdinalIgnoreCase))
        {
            File.Copy(sourceExe, InstallExe, overwrite: true);
        }
        CreateShortcut(StartMenuShortcut, InstallExe, InstallFolder, "Delta personal assistant");
        using var key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run");
        key.SetValue("Delta", $"\"{InstallExe}\" --start");
    }

    public static void Uninstall()
    {
        try
        {
            if (File.Exists(StartMenuShortcut))
            {
                File.Delete(StartMenuShortcut);
            }
        }
        catch (IOException)
        {
        }
        StartUp.On = false;
    }

    /// <summary>Creates a Windows .lnk shortcut via COM WScript.Shell without extra dependencies.</summary>
    private static void CreateShortcut(string shortcutPath, string targetPath, string workingDirectory, string description)
    {
        try
        {
            var shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType is null)
            {
                return;
            }
            dynamic? shell = Activator.CreateInstance(shellType);
            if (shell is null)
            {
                return;
            }
            try
            {
                dynamic shortcut = shell.CreateShortcut(shortcutPath);
                shortcut.TargetPath = targetPath;
                shortcut.WorkingDirectory = workingDirectory;
                shortcut.Description = description;
                shortcut.IconLocation = $"{targetPath},0";
                shortcut.Save();
                if (Marshal.IsComObject(shortcut))
                {
                    Marshal.ReleaseComObject(shortcut);
                }
            }
            finally
            {
                if (Marshal.IsComObject(shell))
                {
                    Marshal.ReleaseComObject(shell);
                }
            }
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or IOException)
        {
            Log.Write($"Start Menu shortcut: {ex.Message}");
        }
    }
}
