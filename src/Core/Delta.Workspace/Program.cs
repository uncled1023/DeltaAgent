using Delta.Workspaces.Spoke;

namespace Delta.Workspace;

internal static class Program
{
    /// <summary>
    /// Opened: the window to set a workspace up, or to see how it is. <c>keep --name work</c>: keeps that workspace running
    /// (what Windows starts at sign-in). <c>workspace --name work …</c>: the workspace itself, or one of its commands.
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
            case ["keep", "--name", var name]:
                return new Keeper(Installation.Current, name).Run();
        }
        ApplicationConfiguration.Initialize();
        Application.Run(new SetupWindow(Installation.Current));
        return 0;
    }
}
