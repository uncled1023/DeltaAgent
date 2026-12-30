using System.Runtime.Versioning;
using System.ServiceProcess;

namespace Delta.Host;

/// <summary>Windows services that run Delta's own app, each as its own virtual account (NT SERVICE\&lt;name&gt;).</summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsServices(string exe) : IServices
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(45);

    public IReadOnlyList<string> Named(string prefix) =>
        [.. All(s => s.ServiceName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).Select(s => { using (s) { return s.ServiceName; } })];

    public string? State(string service)
    {
        using var s = Find(service);
        return s?.Status switch
        {
            null => null,
            ServiceControllerStatus.Running => "running",
            ServiceControllerStatus.Stopped => "stopped",
            ServiceControllerStatus.StartPending or ServiceControllerStatus.ContinuePending => "starting",
            ServiceControllerStatus.StopPending or ServiceControllerStatus.PausePending => "stopping",
            _ => "paused",
        };
    }

    public void Install(string service, string arguments, string title, string description)
    {
        WindowsHostActions.Run("sc.exe", $"create {service} binPath= \"\\\"{exe}\\\" {arguments}\" start= auto obj= \"NT SERVICE\\{service}\" DisplayName= \"{title}\"");
        WindowsHostActions.Run("sc.exe", $"description {service} \"{description}\"");
        WindowsHostActions.Run("sc.exe", $"failure {service} reset= 3600 actions= restart/5000/restart/5000/restart/30000");
        WindowsHostActions.Run("sc.exe", $"failureflag {service} 1");
    }

    public void Start(string service)
    {
        using var s = Find(service) ?? throw new InvalidOperationException($"There's no {service} service.");
        if (s.Status is ServiceControllerStatus.Stopped)
        {
            s.Start();
        }
        s.WaitForStatus(ServiceControllerStatus.Running, Wait);
    }

    public void Stop(string service)
    {
        using var s = Find(service);
        if (s is null || s.Status == ServiceControllerStatus.Stopped)
        {
            return;
        }
        if (s.Status != ServiceControllerStatus.StopPending)
        {
            s.Stop();
        }
        s.WaitForStatus(ServiceControllerStatus.Stopped, Wait);
    }

    public void Delete(string service)
    {
        Stop(service);
        if (State(service) is not null)
        {
            WindowsHostActions.Run("sc.exe", $"delete {service}");
        }
    }

    private static ServiceController? Find(string service) =>
        All(s => s.ServiceName.Equals(service, StringComparison.OrdinalIgnoreCase)).FirstOrDefault();

    /// <summary>The matching ones; the rest are let go (a service held open can't be deleted for good).</summary>
    private static List<ServiceController> All(Func<ServiceController, bool> matches)
    {
        var found = new List<ServiceController>();
        foreach (var s in ServiceController.GetServices())
        {
            if (matches(s))
            {
                found.Add(s);
            }
            else
            {
                s.Dispose();
            }
        }
        return found;
    }
}
