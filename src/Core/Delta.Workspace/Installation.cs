using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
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
/// The workspaces installed for this person on this computer: the program in <c>app</c>, and each workspace's data in a folder
/// of its own name, all in <c>%LOCALAPPDATA%\DeltaWorkspace</c>.
/// </summary>
internal sealed partial class Installation(string root, IAtSignIn signIn)
{
    /// <summary>DELTA_WORKSPACE_HOME is for trying it out beside an installed one (it doesn't start at sign-in).</summary>
    public static Installation Current { get; } = Environment.GetEnvironmentVariable("DELTA_WORKSPACE_HOME") is { Length: > 0 } other
        ? new(Path.GetFullPath(other), new Never())
        : new(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DeltaWorkspace"), new RunKey());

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
    public string App => Path.Combine(root, "app");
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

    /// <summary>Whether the program installed here isn't <paramref name="running"/>, the one just opened (an older or newer version).</summary>
    public bool Outdated(string running) => File.Exists(Exe) && !SamePath(running, Exe) && !Hash(running).SequenceEqual(Hash(Exe));

    private static byte[] Hash(string file)
    {
        using var stream = File.OpenRead(file);
        return SHA256.HashData(stream);
    }

    /// <summary>Puts the program (<paramref name="running"/>, as it was downloaded) in its folder. What's running from there stops first.</summary>
    public void PutProgram(string running)
    {
        if (SamePath(running, Exe))
        {
            return;
        }
        Stop();
        Directory.CreateDirectory(App);
        Retry(() =>
        {
            using (var from = File.OpenRead(running))
            using (var to = File.Create(Exe + ".new"))
            {
                from.CopyTo(to);
            }
            File.Move(Exe + ".new", Exe, overwrite: true);
        });
        var program = Assembly.GetExecutingAssembly();
        foreach (var resource in program.GetManifestResourceNames().Where(r => r.StartsWith("app/", StringComparison.Ordinal)))
        {
            var file = Path.Combine(root, resource.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            using var content = program.GetManifestResourceStream(resource)!;
            using var to = File.Create(file);
            content.CopyTo(to);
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
    /// Removes a workspace from this computer with everything it keeps (its keys too: it would have to be set up again), and the
    /// program with the last one. The others go on.
    /// </summary>
    public void Remove(string name)
    {
        signIn.Remove($"DeltaWorkspace-{name}");
        Stop();
        Retry(() => Directory.Delete(DataOf(name), recursive: true));
        var others = Workspaces();
        if (others.Count == 0 && Directory.Exists(App) && !SamePath(Environment.ProcessPath, Exe))
        {
            Retry(() => Directory.Delete(App, recursive: true));
        }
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
