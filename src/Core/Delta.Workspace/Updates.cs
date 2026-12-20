using System.Diagnostics;
using System.Reflection;
using Delta.Workspaces.Spoke;

namespace Delta.Workspace;

/// <summary>
/// How this computer's workspaces get a new version from Delta (docs/updates.md): the build, downloaded and checked by a
/// workspace, is started from where it was downloaded; it keeps the program folder as it was, puts itself in, and starts the
/// workspaces again. If none reaches Delta within 3 minutes, the folder as it was goes back, and that version isn't tried again.
/// </summary>
internal sealed class Updates(Installation installation) : IWorkspaceInstaller
{
    private static readonly TimeSpan Wait = TimeSpan.FromMinutes(3);

    public string Running { get; } = Assembly.GetEntryAssembly()?.GetName().Version is { } v ? $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}" : "0.0.0";

    public string Staging => Path.Combine(installation.Root, "updates");

    private string Backup => installation.App + ".old";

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
        }
        catch (IOException)
        {
        }
    }

    public bool Failed(string version) => File.Exists(FailedFile(version));

    /// <summary>Run as the new build (<c>apply-update --version x</c>): see the class.</summary>
    public int ApplyUpdate(string version)
    {
        var names = installation.Workspaces();
        try
        {
            File.Delete(OkFile(version));
            if (Directory.Exists(Backup))
            {
                Directory.Delete(Backup, recursive: true);
            }
            installation.StopAll();
            if (Directory.Exists(installation.App))
            {
                CopyFolder(installation.App, Backup);
            }
            installation.PutProgram(Environment.ProcessPath!);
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
                Directory.Delete(Backup, recursive: true);
                return 0;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            File.AppendAllText(Path.Combine(Staging, "update.log"), $"{DateTimeOffset.Now:o} {version}: {ex.Message}{Environment.NewLine}");
        }
        // Back as it was, and not this version again.
        File.WriteAllText(FailedFile(version), DateTimeOffset.Now.ToString("o"));
        if (Directory.Exists(Backup))
        {
            installation.StopAll();
            if (Directory.Exists(installation.App))
            {
                Directory.Delete(installation.App, recursive: true);
            }
            Directory.Move(Backup, installation.App);
        }
        foreach (var name in names)
        {
            installation.Start(name);
        }
        return 1;
    }

    private static void CopyFolder(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(to, Path.GetRelativePath(from, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
        }
    }
}
