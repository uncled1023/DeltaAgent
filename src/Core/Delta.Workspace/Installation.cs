using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Text.RegularExpressions;
using Delta.Installing;
using Delta.Workspaces.Spoke;
using Microsoft.Win32;

namespace Delta.Workspace;

/// <summary>What Windows starts when the person signs in.</summary>
internal interface IAtSignIn
{
    void Set(string name, string command);
    void Remove(string name);
}

/// <summary>The person's own Run key: no administrator needed (a sign-in task can need one).</summary>
internal sealed class RunKey : IAtSignIn
{
    private const string Run = @"Software\Microsoft\Windows\CurrentVersion\Run";

    public void Set(string name, string command)
    {
        using var key = Registry.CurrentUser.CreateSubKey(Run);
        key.SetValue(name, command);
    }

    public void Remove(string name)
    {
        using var key = Registry.CurrentUser.OpenSubKey(Run, writable: true);
        key?.DeleteValue(name, throwOnMissingValue: false);
    }
}

/// <summary>
/// The workspaces set up for this person on this computer: each one's data in a folder of its own name in
/// <c>%LOCALAPPDATA%\DeltaWorkspace</c>, and the program they run where Delta Setup installed it (Windows' record of installed
/// programs; <c>%LOCALAPPDATA%\DeltaWorkspace\app</c> to start with). Setup installs and moves the program
/// (docs/operations/install.md); this only lays it out for Setup (<see cref="Stage"/>) and runs it.
/// </summary>
internal sealed partial class Installation(string root, IAtSignIn signIn, string? program = null)
{
    /// <summary>DELTA_WORKSPACE_HOME is for trying it out beside an installed one (it doesn't start at sign-in).</summary>
    public static Installation Current { get; } = Environment.GetEnvironmentVariable("DELTA_WORKSPACE_HOME") is { Length: > 0 } other
        ? new(Path.GetFullPath(other), new Never())
        : new(Data, new RunKey(),
            // An earlier Setup put the program straight in the data folder: not a program folder (an update, or Setup, moves it to its own).
            InstallRecord.Read(InstallRecord.Workspace)?.Folder is { } folder && !InstallRecord.Same(folder, Data) ? folder : null);

    private static string Data => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DeltaWorkspace");

    private sealed class Never : IAtSignIn
    {
        public void Set(string name, string command)
        {
        }

        public void Remove(string name)
        {
        }
    }

    public string Root => root;

    /// <summary>The program's folder.</summary>
    public string App => program ?? Path.Combine(root, "app");
    public string Exe => Path.Combine(App, "DeltaWorkspace.exe");
    public string DataOf(string name) => Path.Combine(root, name);

    /// <summary>The name as Delta has it, or null when it can't be one ("app" is the program's folder).</summary>
    public static string? NameFrom(string typed) =>
        typed.Trim().ToLowerInvariant() is var name && name != "app" && NamePattern().IsMatch(name) ? name : null;

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,31}$")]
    private static partial Regex NamePattern();

    /// <summary>Delta's address as typed: https, or plain http only at home. Null when it isn't one.</summary>
    public static string? HubFrom(string typed)
    {
        var text = typed.Trim();
        if (!Uri.TryCreate(text.Contains("://", StringComparison.Ordinal) ? text : $"https://{text}", UriKind.Absolute, out var uri) || uri.Host.Length == 0)
        {
            return null;
        }
        return uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && AtHome(uri)) ? uri.GetLeftPart(UriPartial.Authority) : null;
    }

    private static bool AtHome(Uri uri) => uri.IsLoopback
        || (IPAddress.TryParse(uri.Host, out var ip) && ip.GetAddressBytes() is [10, _, _, _] or [192, 168, _, _] or [172, >= 16 and <= 31, _, _]);

    /// <summary>The workspaces set up here: each has a folder with its settings, and is paired with Delta.</summary>
    public IReadOnlyList<string> Workspaces() => !Directory.Exists(root) ? []
        : [.. Directory.EnumerateDirectories(root).Where(d => File.Exists(Path.Combine(d, "workspace.json"))).Select(d => Path.GetFileName(d)!)
            .Where(n => NameFrom(n) == n && Open(n).Config.Hub is not null).Order(StringComparer.Ordinal)];

    public WorkspaceInstance Open(string name) => new(name, DataOf(name), machineScope: false);

    /// <summary>Tried out beside an installed one (DELTA_WORKSPACE_HOME): it keeps its own copy of the program.</summary>
    public bool TryingOut => signIn is Never;

    /// <summary>Whether the program is installed (by Delta Setup), and this is it.</summary>
    public bool Installed => File.Exists(Exe);

    public bool IsInstalledProgram(string? running) => Installed && SamePath(running, Exe);

    /// <summary>
    /// Lays the program out in <paramref name="to"/>: <paramref name="running"/> (the downloaded DeltaWorkspace.exe) and the
    /// files it carries (its settings, the desks). Delta Setup, or an update, then copies that folder in.
    /// </summary>
    public static void Stage(string running, string to)
    {
        Directory.CreateDirectory(to);
        Retry(() => File.Copy(running, Path.Combine(to, "DeltaWorkspace.exe"), overwrite: true));
        var program = Assembly.GetExecutingAssembly();
        foreach (var resource in program.GetManifestResourceNames().Where(r => r.StartsWith("app/", StringComparison.Ordinal)))
        {
            var file = Path.Combine(to, resource["app/".Length..].Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            using var content = program.GetManifestResourceStream(resource)!;
            using var target = File.Create(file);
            content.CopyTo(target);
        }
    }

    /// <summary>Runs it now, and whenever the person signs in. One that's running already goes on.</summary>
    public void Start(string name)
    {
        signIn.Set($"DeltaWorkspace-{name}", $"\"{Exe}\" keep --name {name}");
        using var started = Process.Start(new ProcessStartInfo(Exe, ["keep", "--name", name]) { UseShellExecute = false, WorkingDirectory = App });
    }

    public bool Running(string name)
    {
        if (!Mutex.TryOpenExisting(Keeper.MutexOf(this, name), out var kept))
        {
            return false;
        }
        kept.Dispose();
        return true;
    }

    /// <summary>Stops every workspace here (an update replaces what they run).</summary>
    public void StopAll() => Stop();

    /// <summary>
    /// Starts every workspace set up here, from the installed program (and at sign-in from it): what Delta Setup runs once it
    /// has put the program in place, wherever that is now.
    /// </summary>
    public void StartAll()
    {
        foreach (var name in Workspaces())
        {
            Start(name);
        }
    }

    /// <summary>What Setup's record runs to remove it when Setup itself wasn't kept: nothing starts at sign-in, and it isn't listed.</summary>
    public void Uninstall()
    {
        Stop();
        foreach (var name in Workspaces())
        {
            signIn.Remove($"DeltaWorkspace-{name}");
        }
        InstallRecord.Remove(InstallRecord.Workspace);
    }

    /// <summary>
    /// Stops what runs from the program's folder, and nothing else. The oldest first: a keeper is older than the workspace it
    /// keeps, which ends with it.
    /// </summary>
    private void Stop()
    {
        foreach (var process in Process.GetProcessesByName("DeltaWorkspace").Where(Ours).OrderBy(p => p.StartTime).ToList())
        {
            using (process)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit(10_000);
                }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
                {
                    // ended meanwhile
                }
            }
        }
    }

    private bool Ours(Process process)
    {
        try
        {
            return process.Id != Environment.ProcessId && SamePath(process.MainModule?.FileName, Exe);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            return false;  // another person's, or ended meanwhile
        }
    }

    /// <summary>
    /// Removes a workspace from this computer with everything it keeps (its keys too: it would have to be set up again). The
    /// others go on, and the program stays (Delta Setup removes it, from Settings → Apps).
    /// </summary>
    public void Remove(string name)
    {
        signIn.Remove($"DeltaWorkspace-{name}");
        Stop();
        Retry(() => Directory.Delete(DataOf(name), recursive: true));
        var others = Workspaces();
        // Stopping stopped them all (they run from the same program): those left start again.
        foreach (var other in File.Exists(Exe) ? others : [])
        {
            Start(other);
        }
    }

    /// <summary>A file just closed can stay held for a moment (by a virus scanner).</summary>
    private static void Retry(Action action)
    {
        for (var tries = 1; ; tries++)
        {
            try
            {
                action();
                return;
            }
            catch (Exception ex) when (tries < 15 && ex is IOException or UnauthorizedAccessException)
            {
                if (tries >= 15)
                {
                    throw;
                }
                Thread.Sleep(300);
            }
        }
    }

    private static bool SamePath(string? a, string b) => a is not null && string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);
}
