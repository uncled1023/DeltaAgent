using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace Delta.Host;

/// <summary>
/// Folders for named services only. Delta's own account may change most of its data folder, so one that isn't Delta's (another
/// person's) is made with its access already set: there's no moment when Delta could open it. Elsewhere than Windows
/// folders are only made.
/// </summary>
public static class FolderAccess
{
    public const FileSystemRights Read = FileSystemRights.ReadAndExecute;
    public const FileSystemRights Change = FileSystemRights.Modify;

    private const InheritanceFlags Everything = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;

    /// <summary>
    /// The folder with exactly this access: Host's and Administrators' in full, and these services'. Made if it isn't there.
    /// One that somebody else made is refused, not taken over: what's in it could be anything.
    /// </summary>
    public static void Own(string path, params (string Service, FileSystemRights Rights)[] services)
    {
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(path);
            return;
        }
        HostFolders.NotALink(path);
        var folder = new DirectoryInfo(path);
        var acl = Access(services);
        if (!folder.Exists)
        {
            folder.Create(acl);
        }
        else if (HostFolders.Trusted(folder))
        {
            folder.SetAccessControl(acl);
        }
        else
        {
            throw new InvalidOperationException($"{path} wasn't made by Delta Host or an administrator: remove it.");
        }
    }

    /// <summary>
    /// A folder a service leaves requests in for Host (<see cref="HostQueue"/>), as install-service.ps1 makes Delta's: it writes
    /// what's in it, but can't put a link in place of the folder or of the two in it.
    /// </summary>
    public static void OwnQueue(string path, string service)
    {
        foreach (var folder in new[] { path, Path.Combine(path, "requests"), Path.Combine(path, "results") })
        {
            Own(folder);
            if (OperatingSystem.IsWindows())
            {
                var info = new DirectoryInfo(folder);
                var acl = info.GetAccessControl();
                acl.AddAccessRule(new FileSystemAccessRule(ServiceSid(service), Read | FileSystemRights.CreateFiles, InheritanceFlags.None,
                    PropagationFlags.None, AccessControlType.Allow));
                acl.AddAccessRule(new FileSystemAccessRule(ServiceSid(service), Change, InheritanceFlags.ObjectInherit, PropagationFlags.InheritOnly, AccessControlType.Allow));
                info.SetAccessControl(acl);
            }
        }
    }

    /// <summary>Lets a service use this file or folder too, besides whoever may already.</summary>
    public static void Allow(string path, string service, FileSystemRights rights)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        if (Directory.Exists(path))
        {
            HostFolders.NotALink(path);
            var folder = new DirectoryInfo(path);
            var acl = folder.GetAccessControl();
            acl.AddAccessRule(new FileSystemAccessRule(ServiceSid(service), rights, Everything, PropagationFlags.None, AccessControlType.Allow));
            folder.SetAccessControl(acl);
        }
        else
        {
            var file = new FileInfo(path);
            if (file.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                throw new InvalidOperationException($"{path} is a link to somewhere else: refused.");
            }
            var acl = file.GetAccessControl();
            acl.AddAccessRule(new FileSystemAccessRule(ServiceSid(service), rights, AccessControlType.Allow));
            file.SetAccessControl(acl);
        }
    }

    [SupportedOSPlatform("windows")]
    private static DirectorySecurity Access((string Service, FileSystemRights Rights)[] services)
    {
        var acl = new DirectorySecurity();
        acl.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        var me = WindowsIdentity.GetCurrent().User!;  // LocalSystem, or whoever runs a test
        foreach (var who in new[] { new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), me }.Distinct())
        {
            acl.AddAccessRule(new FileSystemAccessRule(who, FileSystemRights.FullControl, Everything, PropagationFlags.None, AccessControlType.Allow));
        }
        foreach (var (service, rights) in services)
        {
            acl.AddAccessRule(new FileSystemAccessRule(ServiceSid(service), rights, Everything, PropagationFlags.None, AccessControlType.Allow));
        }
        return acl;
    }

    /// <summary>
    /// The account NT SERVICE\&lt;name&gt;, which Windows works out from the service's name alone: so a folder can be a
    /// service's before the service is there.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static SecurityIdentifier ServiceSid(string service)
    {
        var hash = SHA1.HashData(Encoding.Unicode.GetBytes(service.ToUpperInvariant()));
        return new SecurityIdentifier("S-1-5-80-" + string.Join('-', Enumerable.Range(0, 5).Select(i => BitConverter.ToUInt32(hash, i * 4))));
    }
}
