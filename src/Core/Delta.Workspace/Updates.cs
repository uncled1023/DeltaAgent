using System.Diagnostics;
using System.Reflection;
using Delta.Installing;
using Delta.Workspaces.Spoke;

namespace Delta.Workspace;

/// <summary>
/// How this computer's workspaces get a new version from Delta (docs/operations/updates.md): the build, downloaded and checked
/// by a workspace, is started from where it was downloaded. It lays the new program out and keeps the one before (both in the
/// workspaces' own folder), puts the new one in the program's folder, and starts the workspaces again. If none reaches Delta
/// within 3 minutes, the one before goes back, and that version isn't tried again. Where only an administrator can change the
/// program's folder (Delta Setup installed it in Program Files, say), Windows asks first, before anything stops.
/// </summary>
internal sealed class Updates(Installation installation) : IWorkspaceInstaller
{
    private static readonly TimeSpan Wait = TimeSpan.FromMinutes(3);

    public string Running { get; } = Assembly.GetEntryAssembly()?.GetName().Version is { } v ? $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}" : "0.0.0";

    public string Staging => Path.Combine(installation.Root, "updates");

    public bool NeedsAdmin => InstallRecord.NeedsAdmin(installation.App);

    private string Next => Path.Combine(Staging, "program-next");

    private string Previous => Path.Combine(Staging, "program-previous");

    private string OkFile(string version) => Path.Combine(Staging, $"ok-{version}");

    private string FailedFile(string version) => Path.Combine(Staging, $"failed-{version}");

    /// <remarks>
    /// Started by a workspace, it would be in that workspace's process tree, which stopping the workspaces ends: so it starts
    /// a copy of itself apart (<see cref="Detach"/>) and that one does the work.
    /// </remarks>
    public void Apply(string file, string version) =>
        Process.Start(new ProcessStartInfo(file, ["apply-update", "--version", version]) { UseShellExecute = false, WorkingDirectory = Staging });

    /// <summary>The copy that does the work, started apart from the workspace that asked (its starter ends at once).</summary>
    public int Detach(string version)
    {
        using var _ = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, ["apply-update", "--version", version, "--apart"])
        {
            UseShellExecute = false, WorkingDirectory = Staging,
        });
        return 0;
    }

    public void Confirm(string version)
    {
        try
        {
            Directory.CreateDirectory(Staging);
            File.WriteAllText(OkFile(version), DateTimeOffset.Now.ToString("o"));
            InstallRecord.NoteVersion(InstallRecord.Workspace, version);  // what Settings → Apps shows
        }
        catch (IOException)
        {
        }
    }

    public bool Failed(string version) => File.Exists(FailedFile(version));

    /// <summary>Run as the new build (<c>apply-update --version x --apart</c>): see the class.</summary>
    public int ApplyUpdate(string version)
    {
        var names = installation.Workspaces();
        var replaced = false;
        try
        {
            File.Delete(OkFile(version));
            Fresh(Next);
            Fresh(Previous);
            Installation.Stage(Environment.ProcessPath!, Next);
            if (Directory.Exists(installation.App))
            {
                CopyFolder(installation.App, Previous);
            }
            replaced = true;  // from here a half-done copy may have been left: the one before goes back
            Put(Next);
            foreach (var name in names)
            {
                installation.Start(name);
            }
            var until = DateTime.UtcNow + Wait;
            while (DateTime.UtcNow < until && !File.Exists(OkFile(version)))
            {
                Thread.Sleep(2000);
            }
            if (File.Exists(OkFile(version)) || names.Count == 0)
            {
                Tidy();
                return 0;
            }
            Log($"{version} didn't reach Delta within 3 minutes: the one before goes back.");
        }
        catch (DeclinedException)
        {
            // Nothing stopped and nothing changed; not held against this version (it's offered again).
            Log($"{version}: Windows didn't get permission to change {installation.App}, so nothing changed.");
            Tidy();
            return 1;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Log($"{version}: {ex.Message}");
        }
        // Back as it was, and not this version again.
        File.WriteAllText(FailedFile(version), DateTimeOffset.Now.ToString("o"));
        if (replaced && Directory.Exists(Previous))
        {
            try
            {
                Put(Previous);
            }
            catch (Exception ex) when (ex is DeclinedException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                Log($"Couldn't put the one before back in {installation.App}: {ex.Message}");
            }
        }
        foreach (var name in names)
        {
            installation.Start(name);
        }
        return 1;
    }

    /// <summary>
    /// The workspaces stop, and the laid-out program goes into the program's folder: directly, or (where that folder needs an
    /// administrator) by this program again as one, once Windows has asked. Only then does anything stop.
    /// </summary>
    private void Put(string from)
    {
        if (!NeedsAdmin)
        {
            PutProgram(installation, from, installation.App);
            return;
        }
        Process? admin;
        try
        {
            admin = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, ["put-program", "--from", from, "--to", installation.App])
            {
                UseShellExecute = true, Verb = "runas", WorkingDirectory = Staging,
            });
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)  // ERROR_CANCELLED: No on Windows' prompt
        {
            throw new DeclinedException();
        }
        using (admin)
        {
            if (admin is null)
            {
                throw new InvalidOperationException("Windows didn't start the copy.");
            }
            admin.WaitForExit();
            if (admin.ExitCode != 0)
            {
                throw new IOException($"Couldn't put the program in {installation.App} (as administrator, exit {admin.ExitCode}).");
            }
        }
    }

    /// <summary>
    /// <c>put-program</c> (as administrator, where the folder needs one): the workspaces here stop, then the folder's program is
    /// replaced by <paramref name="from"/>'s. Nothing else.
    /// </summary>
    public static int PutProgram(Installation installation, string from, string to)
    {
        try
        {
            installation.StopAll();
            CopyFolder(from, to);
            return 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            try
            {
                File.AppendAllText(Path.Combine(installation.Root, "updates", "update.log"), $"{DateTimeOffset.Now:o} put-program: {ex.Message}{Environment.NewLine}");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
            return 1;
        }
    }

    private sealed class DeclinedException() : Exception("Windows didn't get permission.");

    private void Tidy()
    {
        foreach (var folder in new[] { Next, Previous })
        {
            try
            {
                if (Directory.Exists(folder))
                {
                    Directory.Delete(folder, recursive: true);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    private static void Fresh(string folder)
    {
        if (Directory.Exists(folder))
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private void Log(string line)
    {
        try
        {
            Directory.CreateDirectory(Staging);
            File.AppendAllText(Path.Combine(Staging, "update.log"), $"{DateTimeOffset.Now:o} {line}{Environment.NewLine}");
        }
        catch (IOException)
        {
        }
    }

    private static void CopyFolder(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(to, Path.GetRelativePath(from, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            for (var tries = 1; ; tries++)
            {
                try
                {
                    File.Copy(file, target, overwrite: true);
                    break;
                }
                catch (Exception ex) when (tries < 20 && ex is IOException or UnauthorizedAccessException)
                {
                    Thread.Sleep(500);  // a program just stopped can stay held for a moment
                }
            }
        }
    }
}
