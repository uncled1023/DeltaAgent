using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Delta.Host;

/// <summary>
/// Folders on Delta's server that Delta's own account (NT SERVICE\Delta) must not write: what Delta Host keeps for itself, and
/// the copies of Delta's database made before a move into a workspace (which hold that workspace's data). install-service.ps1
/// sets them up; this makes sure of them where they're used, so a folder Delta made first (to read or plant what goes in it)
/// is taken back.
/// </summary>
public static class HostFolders
{
    private static readonly SecurityIdentifier System = new(WellKnownSidType.LocalSystemSid, null);
    private static readonly SecurityIdentifier Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);

    /// <summary>
    /// The folder, made if it isn't there, readable and writable by LocalSystem and Administrators only (and the account
    /// running this, when it's neither: a test, a CLI run without elevation), owned by Administrators. A file in it that
    /// someone else owns (put there before it was locked) is deleted: nothing in it is trusted unless it was written by
    /// one of them. Returns the names of the files deleted. Elsewhere than Windows it's only made.
    /// </summary>
    public static IReadOnlyList<string> EnsurePrivate(string path)
    {
        Directory.CreateDirectory(path);
        if (!OperatingSystem.IsWindows())
        {
            return [];
        }
        return Lock(path);
    }

    [SupportedOSPlatform("windows")]
    private static List<string> Lock(string path)
    {
        var folder = new DirectoryInfo(path);
        if (folder.Attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            throw new InvalidOperationException($"{path} is a link to somewhere else: refused (remove it, and run install-service.ps1 again).");
        }
        var me = WindowsIdentity.GetCurrent().User!;
        DirectorySecurity Access()
        {
            var acl = new DirectorySecurity();
            acl.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);  // nothing inherited from Delta's folder
            foreach (var who in new[] { System, Administrators, me }.Distinct())
            {
                acl.AddAccessRule(new FileSystemAccessRule(who, FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            }
            return acl;
        }
        try
        {
            // Owned by Administrators: an owner can always change who may use it, so one Delta made doesn't stay Delta's.
            var owned = Access();
            owned.SetOwner(Administrators);
            folder.SetAccessControl(owned);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or InvalidOperationException or PrivilegeNotHeldException)
        {
            folder.SetAccessControl(Access());  // not elevated: the owner stays as it is, the access is still set
        }
        var removed = new List<string>();
        foreach (var item in folder.EnumerateFileSystemInfos())
        {
            if (!Trusted(item, me))
            {
                if (item is DirectoryInfo d)
                {
                    d.Delete(recursive: !d.Attributes.HasFlag(FileAttributes.ReparsePoint));
                }
                else
                {
                    item.Delete();
                }
                removed.Add(item.Name);
            }
        }
        return removed;
    }

    /// <summary>
    /// Whether a file was written by LocalSystem, Administrators or the account running this (its owner), and is a file
    /// rather than a link somewhere else. Elsewhere than Windows, whether it's not a link.
    /// </summary>
    public static bool Trusted(FileSystemInfo item)
    {
        if (item.Attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            return false;
        }
        return !OperatingSystem.IsWindows() || Trusted(item, WindowsIdentity.GetCurrent().User!);
    }

    [SupportedOSPlatform("windows")]
    private static bool Trusted(FileSystemInfo item, SecurityIdentifier me)
    {
        if (item.Attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            return false;
        }
        var owner = (item is DirectoryInfo d ? (FileSystemSecurity)d.GetAccessControl(AccessControlSections.Owner)
            : ((FileInfo)item).GetAccessControl(AccessControlSections.Owner)).GetOwner(typeof(SecurityIdentifier));
        return owner is not null && (owner.Equals(System) || owner.Equals(Administrators) || owner.Equals(me));
    }

    /// <summary>Refuses a folder that's a link to somewhere else (a junction Delta made, for LocalSystem to write through).</summary>
    public static void NotALink(string path)
    {
        if (Directory.Exists(path) && new DirectoryInfo(path).Attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            throw new InvalidOperationException($"{path} is a link to somewhere else: refused.");
        }
    }
}
