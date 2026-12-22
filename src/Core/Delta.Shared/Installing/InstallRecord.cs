using System.Runtime.Versioning;
using Microsoft.Win32;

namespace Delta.Installing;

/// <summary>
/// Windows' record of an installed Delta program (Settings → Apps; <c>…\CurrentVersion\Uninstall\&lt;key&gt;</c>). It is what
/// "installed" means, and where: Delta Setup writes it when it installs (and is the only thing that installs, docs/install.md);
/// the programs read it, and keep its version current as they update themselves.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed record InstallRecord(string Folder, string? Version)
{
    /// <summary>The desktop app (Delta.exe), for the person who installed it.</summary>
    public const string Desktop = "DeltaDesktop";

    /// <summary>The workspace for another computer (DeltaWorkspace.exe), for the person who installed it.</summary>
    public const string Workspace = "DeltaWorkspace";

    /// <summary>Delta's server, for the whole computer.</summary>
    public const string Server = "DeltaServer";

    private const string Root = @"Software\Microsoft\Windows\CurrentVersion\Uninstall";

    /// <summary>Where Delta Setup is downloaded, for a program started before it was installed.</summary>
    public const string SetupDownload = "https://github.com/uncled1023/DeltaAgent/releases/latest";

    /// <summary>
    /// Delta Setup, when it's on this computer: beside <paramref name="program"/> (downloaded together, or the copy Setup
    /// keeps in an install's folder to remove it), or in an installed program's folder.
    /// </summary>
    public static string? FindSetup(string? program)
    {
        var folders = new[] { Path.GetDirectoryName(program ?? ""), Read(Desktop)?.Folder, Read(Workspace)?.Folder, Read(Server)?.Folder };
        return folders.Where(f => !string.IsNullOrEmpty(f)).Select(f => Path.Combine(f!, "DeltaSetup.exe")).FirstOrDefault(File.Exists);
    }

    private static RegistryKey Hive(string key) => key == Server ? Registry.LocalMachine : Registry.CurrentUser;

    /// <summary>The record, or null when it isn't installed.</summary>
    public static InstallRecord? Read(string key)
    {
        try
        {
            using var at = Hive(key).OpenSubKey($@"{Root}\{key}");
            return at?.GetValue("InstallLocation") is string { Length: > 0 } folder ? new(folder, at.GetValue("DisplayVersion") as string) : null;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            return null;
        }
    }

    /// <summary>Writes the record: what Windows lists, and how it's removed (<paramref name="uninstall"/>, a command line).</summary>
    public static void Write(string key, string displayName, string folder, string version, string icon, string uninstall)
    {
        using var at = Hive(key).CreateSubKey($@"{Root}\{key}");
        at.SetValue("DisplayName", displayName);
        at.SetValue("DisplayVersion", version);
        at.SetValue("Publisher", "Delta");
        at.SetValue("InstallLocation", folder);
        at.SetValue("DisplayIcon", icon);
        at.SetValue("UninstallString", uninstall);
        at.SetValue("NoModify", 1, RegistryValueKind.DWord);
        at.SetValue("NoRepair", 1, RegistryValueKind.DWord);
    }

    /// <summary>After a program updated itself: the version Windows shows. Nothing when it isn't installed.</summary>
    public static void NoteVersion(string key, string version)
    {
        try
        {
            using var at = Hive(key).OpenSubKey($@"{Root}\{key}", writable: true);
            if (at is not null && at.GetValue("DisplayVersion") as string != version)
            {
                at.SetValue("DisplayVersion", version);
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            // Only what Windows shows.
        }
    }

    public static void Remove(string key) => Hive(key).DeleteSubKeyTree($@"{Root}\{key}", throwOnMissingSubKey: false);

    /// <summary>
    /// Whether you can't change <paramref name="folder"/> yourself, so Windows has to ask first (Program Files, say). A folder
    /// not made yet goes by the nearest one that is.
    /// </summary>
    public static bool NeedsAdmin(string folder)
    {
        var probe = Path.GetFullPath(folder);
        while (!Directory.Exists(probe) && Path.GetDirectoryName(probe) is { } parent)
        {
            probe = parent;
        }
        try
        {
            var file = Path.Combine(probe, $".delta-{Guid.NewGuid():N}");
            File.WriteAllText(file, "");
            File.Delete(file);
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    /// <summary>The same file or folder, however it's written.</summary>
    public static bool Same(string? a, string? b) => a is not null && b is not null
        && string.Equals(Path.GetFullPath(a).TrimEnd('\\'), Path.GetFullPath(b).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
}
