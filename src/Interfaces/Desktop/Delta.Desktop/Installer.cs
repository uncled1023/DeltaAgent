using System.Diagnostics;
using Delta.Installing;

namespace Delta.Desktop;

/// <summary>
/// Delta.exe doesn't install itself: Delta Setup does (docs/operations/install.md), and records where in Windows' list of
/// installed programs. Started from there, it just runs. Started before it's installed, it says so and offers Delta Setup (or to
/// run from where it is); started from somewhere else while it's installed, it offers the installed one.
/// </summary>
internal static class Installer
{
    public static string? InstalledExe =>
        InstallRecord.Read(InstallRecord.Desktop) is { } record && Path.Combine(record.Folder, "Delta.exe") is var exe && File.Exists(exe) ? exe : null;

    public enum Start
    {
        /// <summary>Just run.</summary>
        Run,
        /// <summary>Not installed: say so, and offer Delta Setup.</summary>
        NotInstalled,
        /// <summary>Installed somewhere else: offer that one.</summary>
        InstalledElsewhere,
    }

    /// <summary>What starting this copy should do, given where Delta is installed (null: it isn't).</summary>
    public static Start Decide(string? processPath, string? installedExe, string[] args, string? devHome = null)
    {
        if (string.IsNullOrWhiteSpace(processPath) || !string.IsNullOrWhiteSpace(devHome)
            || args.Any(a => a is "--portable" or "--apply-update" or "--put-file" or "--updated" or "--start" or "--uninstall"))
        {
            return Start.Run;
        }
        // A build being worked on (dotnet run, Visual Studio) isn't something to install.
        if (processPath.Contains(@"\bin\Debug\", StringComparison.OrdinalIgnoreCase) || processPath.Contains(@"\bin\Release\", StringComparison.OrdinalIgnoreCase))
        {
            return Start.Run;
        }
        return installedExe is null ? Start.NotInstalled : InstallRecord.Same(processPath, installedExe) ? Start.Run : Start.InstalledElsewhere;
    }

    /// <summary>
    /// Before Delta starts: <c>--uninstall</c> (what Setup's record runs when Setup itself isn't kept), and the checks above.
    /// True when this process should end.
    /// </summary>
    public static bool MaybeHandle(string[] args)
    {
        if (args.Contains("--uninstall"))
        {
            Uninstall();
            return true;
        }
        var current = Environment.ProcessPath;
        Adopt(current);
        var installed = InstalledExe;
        switch (Decide(current, installed, args, Environment.GetEnvironmentVariable("DELTA_DESKTOP_HOME")))
        {
            case Start.NotInstalled:
                return OfferSetup(current);
            case Start.InstalledElsewhere:
            {
                var choice = MessageBox.Show(
                    $"Delta is installed in {Path.GetDirectoryName(installed)}. Start that one?\n\nTo update it, or to install it somewhere else, use Delta Setup.\n\nChoose No to run this copy from here.",
                    "Delta", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
                if (choice == DialogResult.Yes)
                {
                    Process.Start(new ProcessStartInfo(installed!) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(installed)! })?.Dispose();
                }
                return choice != DialogResult.No;
            }
            default:
                if (installed is not null && InstallRecord.Same(current, installed))
                {
                    InstallRecord.NoteVersion(InstallRecord.Desktop, Updater.Running);  // after it updated itself
                }
                return false;
        }
    }

    /// <summary>Not installed: Delta Setup installs it (where you choose). Or it runs from here, as it is.</summary>
    private static bool OfferSetup(string? current)
    {
        var setup = InstallRecord.FindSetup(current);
        var text = setup is not null
            ? "Delta isn't installed on this computer. Delta Setup installs it: you choose where, and it adds Delta to the Start menu and to starting with Windows.\n\nOpen Delta Setup now? Choose No to run Delta from here without installing it."
            : $"Delta isn't installed on this computer. Delta Setup installs it: you choose where, and it adds Delta to the Start menu and to starting with Windows. Get DeltaSetup.exe from the same place as Delta.exe:\n{InstallRecord.SetupDownload}\n\nOpen that page now? Choose No to run Delta from here without installing it.";
        var choice = MessageBox.Show(text, "Delta", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Information);
        if (choice == DialogResult.Yes)
        {
            try
            {
                Process.Start(setup is not null
                    ? new ProcessStartInfo(setup, ["--desktop"]) { UseShellExecute = true }
                    : new ProcessStartInfo(InstallRecord.SetupDownload) { UseShellExecute = true })?.Dispose();
            }
            catch (System.ComponentModel.Win32Exception ex)
            {
                MessageBox.Show($"Couldn't open it: {ex.Message}", "Delta", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }
        return choice != DialogResult.No;
    }

    /// <summary>
    /// A Delta installed before Setup recorded it (by an earlier Delta.exe, in %LocalAppData%\Delta) is installed: it's
    /// recorded, not asked about.
    /// </summary>
    private static void Adopt(string? current)
    {
        var legacy = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Delta");
        if (current is null || InstallRecord.Read(InstallRecord.Desktop) is not null || !InstallRecord.Same(current, Path.Combine(legacy, "Delta.exe")))
        {
            return;
        }
        try
        {
            InstallRecord.Write(InstallRecord.Desktop, "Delta Desktop", legacy, Updater.Running, current, $"\"{current}\" --uninstall");
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            Log.Write($"Couldn't record the install: {ex.Message}");
        }
    }

    /// <summary>What Setup's record runs when Setup itself wasn't kept: Delta stops starting with Windows, and isn't listed.</summary>
    public static void Uninstall()
    {
        try
        {
            var shortcut = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "Delta.lnk");
            if (File.Exists(shortcut))
            {
                File.Delete(shortcut);
            }
        }
        catch (IOException)
        {
        }
        StartUp.On = false;
        InstallRecord.Remove(InstallRecord.Desktop);
    }
}
