using Delta.Workspaces.Spoke;

namespace Delta.Workspace;

internal static class Program
{
    /// <summary>
    /// Opened: the window to set a workspace up, or to see how it is. <c>keep --name work</c>: keeps that workspace running
    /// (what Windows starts at sign-in). <c>workspace --name work …</c>: the workspace itself, or one of its commands. What
    /// Delta Setup runs: <c>stage-program --to …</c> (this program laid out to be copied in), <c>start-all</c> (once it is),
    /// <c>uninstall</c>. What an update runs as administrator, when the program's folder needs one: <c>put-program</c>.
    /// </summary>
    [STAThread]
    private static int Main(string[] args)
    {
        switch (args)
        {
            case ["workspace", ..]:
                WorkspaceUpdates.InstalledBy = new Updates(Installation.Current);  // it updates itself from Delta
                return WorkspaceHost.RunAsync(args).GetAwaiter().GetResult();
            case ["apply-update", "--version", var version]:
                return new Updates(Installation.Current).Detach(version);
            case ["apply-update", "--version", var version, "--apart"]:
                return new Updates(Installation.Current).ApplyUpdate(version);
            case ["put-program", "--from", var from, "--to", var to]:
                return Updates.PutProgram(Installation.Current, from, to);
            case ["keep", "--name", var name]:
                return new Keeper(Installation.Current, name).Run();
            case ["stage-program", "--to", var to]:
                Installation.Stage(Environment.ProcessPath!, to);
                return 0;
            case ["start-all"]:
                Installation.Current.StartAll();
                return 0;
            case ["uninstall"]:
                Installation.Current.Uninstall();
                return 0;
        }
        ApplicationConfiguration.Initialize();
        var installation = Installation.Current;
        if (!installation.IsInstalledProgram(Environment.ProcessPath) && Environment.GetEnvironmentVariable("DELTA_WORKSPACE_HOME") is not { Length: > 0 })
        {
            // Not this copy: the installed one (Setup installed it, and updates it), or Setup to install it.
            if (installation.Installed)
            {
                using var _ = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(installation.Exe) { UseShellExecute = false, WorkingDirectory = installation.App });
                return 0;
            }
            Application.Run(new SetupWindow(installation, notInstalled: true));
            return 0;
        }
        Application.Run(new SetupWindow(installation));
        return 0;
    }
}
