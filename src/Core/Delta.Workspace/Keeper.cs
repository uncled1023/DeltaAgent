using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Delta.Workspaces.Spoke;

namespace Delta.Workspace;

/// <summary>
/// Keeps one workspace running while the person is signed in: starts it, and starts it again when it ends. Windows does this
/// for a service; here there's none, since that takes an administrator.
/// </summary>
internal sealed class Keeper(Installation installation, string name)
{
    /// <summary>One keeper per workspace and folder: the folder is in the name, so one being tried out can run beside an installed one.</summary>
    public static string MutexOf(Installation installation, string name) =>
        $@"Local\DeltaWorkspace.{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(installation.Root.ToLowerInvariant())))[..8]}.{name}";

    public int Run()
    {
        using var only = new Mutex(true, MutexOf(installation, name), out var first);
        if (!first)
        {
            return 0;  // kept already
        }
        var soon = 0;
        while (Directory.Exists(installation.DataOf(name)))  // gone: it was removed
        {
            var start = new ProcessStartInfo(Environment.ProcessPath!, ["workspace", "--name", name, "--data", installation.DataOf(name)])
            {
                UseShellExecute = false, WorkingDirectory = AppContext.BaseDirectory,
            };
            start.Environment[WorkspaceHost.KeptVariable] = "1";
            var ran = Stopwatch.StartNew();
            int code;
            using (var workspace = Process.Start(start)!)
            {
                workspace.WaitForExit();
                code = workspace.ExitCode;
            }
            soon = ran.Elapsed > TimeSpan.FromMinutes(10) ? 0 : soon + 1;
            Thread.Sleep(Wait(code, soon));
        }
        return 0;
    }

    /// <summary>At once when it asked for it (its setup changed); else longer each time it ends soon after starting, up to 5 minutes.</summary>
    public static TimeSpan Wait(int code, int soon) => code == WorkspaceHost.RestartCode ? TimeSpan.Zero
        : TimeSpan.FromSeconds(Math.Min(300, 5 * Math.Pow(2, Math.Min(soon, 10))));
}
