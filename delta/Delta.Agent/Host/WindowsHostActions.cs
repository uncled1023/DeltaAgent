using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.ServiceProcess;
using Microsoft.Extensions.Logging;

namespace Delta.Host;

/// <summary>
/// The workspaces on the server as Windows services, as install-workspace.ps1 makes them: one shared app folder
/// (&lt;apps&gt;\workspace-app, copied from Delta's own), a service DeltaWorkspace-&lt;name&gt; running as its own virtual account,
/// and a data folder only that account and Administrators can read.
/// </summary>
[SupportedOSPlatform("windows")]
/// <param name="machine">The machine's shared folder (<see cref="Delta.Agent.DeltaOptions.MachinePath"/>: the GPU's turn).</param>
public sealed class WindowsHostActions(string sourceApp, string workspaceApp, string dataRoot, ILogger log, string? bridgeKey = null,
    string? machine = null) : IHostActions
{
    public const string Prefix = "DeltaWorkspace-";

    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    /// <summary>
    /// As install-service.ps1 lays them out: the workspaces' app beside Delta's own (&lt;apps&gt;\app → &lt;apps&gt;\workspace-app),
    /// their data folders in Delta's (workspaces\&lt;name&gt;).
    /// </summary>
    public static WindowsHostActions ForServer(ILogger log, Delta.Agent.DeltaOptions options) => new(AppContext.BaseDirectory,
        Path.Combine(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory))!, "workspace-app"),
        options.DataPath("workspaces"), log, options.BridgeKeyPath, options.MachinePath);

    /// <summary>
    /// Lets each workspace here use the machine's shared services (docs/orchestrator.md, "Machine services"): read the message
    /// bridge's key, so it can talk to the bridge, and take its turn at the GPU (the machine's folder). The bridge itself
    /// decides which one workspace gets the texts (its claim); a workspace needs the key before it can claim it. Done once for
    /// each workspace Host sees (its status, every few seconds), so those made before this, by install-workspace.ps1 too, get it.
    /// </summary>
    private void ShareMachineServices(string service)
    {
        if (!_shared.Add(service))
        {
            return;
        }
        if (bridgeKey is not null && File.Exists(bridgeKey))
        {
            var file = new FileInfo(bridgeKey);
            var acl = file.GetAccessControl();
            acl.AddAccessRule(new FileSystemAccessRule($"NT SERVICE\\{service}", FileSystemRights.Read, AccessControlType.Allow));
            file.SetAccessControl(acl);
        }
        if (machine is not null)
        {
            var folder = Directory.CreateDirectory(machine);
            var acl = folder.GetAccessControl();
            acl.AddAccessRule(new FileSystemAccessRule($"NT SERVICE\\{service}", FileSystemRights.Modify,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            folder.SetAccessControl(acl);
        }
    }

    private string Exe => Path.Combine(workspaceApp, "Delta.Agent.exe");

    private readonly HashSet<string> _shared = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<HostedWorkspace> List() =>
        [.. ServiceController.GetServices().Where(s => s.ServiceName.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
            .Select(s => { Try(() => ShareMachineServices(s.ServiceName)); return s; })
            .Select(s => new HostedWorkspace(s.ServiceName[Prefix.Length..], s.Status switch
            {
                ServiceControllerStatus.Running => "running",
                ServiceControllerStatus.Stopped => "stopped",
                ServiceControllerStatus.StartPending or ServiceControllerStatus.ContinuePending => "starting",
                ServiceControllerStatus.StopPending or ServiceControllerStatus.PausePending => "stopping",
                _ => "paused",
            }))
            .OrderBy(w => w.Name, StringComparer.Ordinal)];

    public async Task CreateAsync(string name, string hub, string code, CancellationToken ct)
    {
        var service = Prefix + name;
        if (Exists(service))
        {
            throw new InvalidOperationException($"{name} is on this server already.");
        }
        if (!File.Exists(Exe))
        {
            Copy(sourceApp, workspaceApp);
        }
        var data = Path.Combine(dataRoot, name);
        HostFolders.NotALink(data);
        Directory.CreateDirectory(data);
        var acl = new DirectorySecurity();
        acl.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);  // no inherited access
        // Owned by Administrators, whoever made the folder: its owner could always change who may read it.
        acl.SetOwner(new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.BuiltinAdministratorsSid, null));
        Run("sc.exe", $"create {service} binPath= \"\\\"{Exe}\\\" workspace --name {name}\" start= auto DisplayName= \"Delta workspace: {name}\"");
        Run("sc.exe", $"description {service} \"A Delta workspace: its own agent, data and model key, connected to Delta.\"");
        // Its own virtual account: its folder is readable by it and Administrators only.
        Run("sc.exe", $"config {service} obj= \"NT SERVICE\\{service}\"");
        // Restarted when it stops with an error code too: that's how it restarts after a setup change from a device.
        Run("sc.exe", $"failure {service} reset= 3600 actions= restart/5000/restart/5000/restart/30000");
        Run("sc.exe", $"failureflag {service} 1");
        foreach (var who in new[] { "BUILTIN\\Administrators", "NT AUTHORITY\\SYSTEM", $"NT SERVICE\\{service}" })
        {
            acl.AddAccessRule(new FileSystemAccessRule(who, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        }
        new DirectoryInfo(data).SetAccessControl(acl);
        // Paired with the code Delta made for it, here and now (as `pair` would, typed on the server).
        var paired = Run(Exe, $"workspace --name {name} --data \"{data}\" pair --hub {hub}", input: code);
        if (!paired.Contains("Paired with", StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"It didn't pair: {paired.Trim()}");
        }
        await StartAsync(name, ct);
        log.LogInformation("Created the {Name} workspace ({Folder}).", name, data);
    }

    public Task StartAsync(string name, CancellationToken ct)
    {
        using var s = Service(name);
        if (s.Status != ServiceControllerStatus.Running)
        {
            s.Start();
            s.WaitForStatus(ServiceControllerStatus.Running, Wait);
        }
        return Task.CompletedTask;
    }

    public Task StopAsync(string name, CancellationToken ct)
    {
        using var s = Service(name);
        if (s.Status != ServiceControllerStatus.Stopped)
        {
            s.Stop();
            s.WaitForStatus(ServiceControllerStatus.Stopped, Wait);
        }
        return Task.CompletedTask;
    }

    public async Task UpdateAsync(CancellationToken ct)
    {
        var running = List().Where(w => w.State is "running" or "starting").Select(w => w.Name).ToList();
        foreach (var name in running)
        {
            await StopAsync(name, ct);
        }
        try
        {
            Copy(sourceApp, workspaceApp);
            // Each runs this app, wherever it ran from before (an install moved off C:, say).
            foreach (var w in List())
            {
                Run("sc.exe", $"config {Prefix}{w.Name} binPath= \"\\\"{Exe}\\\" workspace --name {w.Name}\"");
            }
        }
        finally
        {
            foreach (var name in running)
            {
                await StartAsync(name, ct);
            }
        }
    }

    public async Task RemoveAsync(string name, CancellationToken ct)
    {
        if (!Exists(Prefix + name))
        {
            return;
        }
        await StopAsync(name, ct);
        Run("sc.exe", $"delete {Prefix}{name}");
        log.LogInformation("Removed the {Name} workspace's service; its data stays in {Folder}.", name, Path.Combine(dataRoot, name));
    }

    private void Try(Action action)
    {
        try
        {
            action();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.Principal.IdentityNotMappedException)
        {
            log.LogWarning("Couldn't let a workspace read the message bridge's key: {Error}", e.Message);
        }
    }

    private static bool Exists(string service) =>
        ServiceController.GetServices().Any(s => s.ServiceName.Equals(service, StringComparison.OrdinalIgnoreCase));

    private static ServiceController Service(string name) =>
        Exists(Prefix + name) ? new ServiceController(Prefix + name) : throw new InvalidOperationException($"{name} isn't on this server.");

    /// <summary>Every file of Delta's app, over the workspaces' (their own data is elsewhere).</summary>
    private static void Copy(string from, string to)
    {
        foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(to, Path.GetRelativePath(from, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
        }
    }

    private static string Run(string exe, string arguments, string? input = null)
    {
        using var p = Process.Start(new ProcessStartInfo(exe, arguments)
        {
            RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = input is not null, UseShellExecute = false,
        }) ?? throw new InvalidOperationException($"Couldn't run {exe}.");
        if (input is not null)
        {
            p.StandardInput.WriteLine(input);
            p.StandardInput.Close();
        }
        var output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
        if (!p.WaitForExit(TimeSpan.FromMinutes(2)))
        {
            p.Kill();
            throw new System.TimeoutException($"{Path.GetFileName(exe)} {arguments.Split(' ')[0]} took too long.");
        }
        if (p.ExitCode != 0)
        {
            throw new InvalidOperationException($"{Path.GetFileName(exe)} {arguments.Split(' ')[0]}: {output.Trim()}");
        }
        return output;
    }
}
