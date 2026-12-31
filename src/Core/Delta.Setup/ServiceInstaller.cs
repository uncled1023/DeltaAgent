using Delta.Installing;
using System.Diagnostics;
using System.IO.Compression;
using System.Security.AccessControl;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Win32;

namespace Delta.Setup;

/// <summary>
/// Administrator-level Windows Service installer/updater/uninstaller for <c>Delta</c> (<c>NT SERVICE\Delta</c>) and
/// <c>DeltaHost</c> (<c>LocalSystem</c>). Mirrors <c>scripts/install-service.ps1</c>, pre-seeds
/// <c>host-private\release-config.json</c>, initializes the update key, publishes client installers to <c>updates\</c>,
/// sets up the shared read-only Python venv (when Python is present), and registers Add/Remove Programs.
/// </summary>
internal static class ServiceInstaller
{
    public const string DeltaService = "Delta";
    public const string HostService = "DeltaHost";
    private const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\DeltaServer";

    public static bool IsAdministrator =>
        new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);

    public static (bool Installed, string InstallDir, string DataDir) DetectExisting()
    {
        var defaultInstall = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Delta", "app");
        var defaultData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Delta");
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\Delta");
            if (key?.GetValue("ImagePath") is string imagePath && !string.IsNullOrWhiteSpace(imagePath))
            {
                var trimmed = imagePath.Trim();
                var exe = trimmed.StartsWith('"')
                    ? trimmed[1..trimmed.IndexOf('"', 1)]
                    : trimmed.Split(' ', 2)[0];
                var appDir = Path.GetDirectoryName(exe) ?? defaultInstall;
                var dataDir = defaultData;
                var appSettings = Path.Combine(appDir, "appsettings.json");
                if (File.Exists(appSettings))
                {
                    try
                    {
                        var node = JsonNode.Parse(File.ReadAllText(appSettings));
                        var configured = (string?)node?["Delta"]?["DataDirectory"];
                        if (!string.IsNullOrWhiteSpace(configured))
                        {
                            dataDir = configured;
                        }
                    }
                    catch (JsonException)
                    {
                    }
                }
                return (true, appDir, dataDir);
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
        }
        return (false, defaultInstall, defaultData);
    }

    /// <summary>
    /// The folders to install the server in: once it's installed, the ones it has. Setup updates it there and doesn't move it: in
    /// another data folder it would start with nothing (scripts/move-delta.ps1 moves it). Other folders asked for are refused.
    /// </summary>
    internal static SetupOptions KeepFolders((bool Installed, string InstallDir, string DataDir) existing, SetupOptions asked)
    {
        if (!existing.Installed)
        {
            return asked;
        }
        var defaults = new SetupOptions();
        foreach (var (has, wants, usual) in new[] { (existing.InstallDir, asked.InstallDir, defaults.InstallDir), (existing.DataDir, asked.DataDir, defaults.DataDir) })
        {
            if (!InstallRecord.Same(wants, has) && !InstallRecord.Same(wants, usual))
            {
                throw new InvalidOperationException($"Delta's server is in {existing.InstallDir}, with its data in {existing.DataDir}. Setup doesn't move it to {wants}: use scripts/move-delta.ps1.");
            }
        }
        return asked with { InstallDir = existing.InstallDir, DataDir = existing.DataDir };
    }

    public static async Task<string> InstallOrUpdateAsync(
        SetupOptions options,
        GitHubReleaseInfo release,
        string serverZipPath,
        IReadOnlyDictionary<string, string> clientFiles,
        string? setupExePath,
        Action<string> log,
        CancellationToken ct)
    {
        if (!IsAdministrator)
        {
            throw new UnauthorizedAccessException("Installing or updating Delta Server requires Administrator privileges.");
        }

        options = KeepFolders(DetectExisting(), options);  // before anything stops
        var installDir = Path.GetFullPath(options.InstallDir);
        var dataDir = Path.GetFullPath(options.DataDir);
        var appsRoot = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(installDir)) ?? installDir;
        var exe = Path.Combine(installDir, "Delta.Agent.exe");

        // Stage into app.new and swap atomically so upgrading (e.g. framework-dependent -> self-contained) leaves zero stale DLLs.
        var stagedNew = Path.Combine(appsRoot, "app.new");
        var appOld = Path.Combine(appsRoot, "app.old");
        var existingSettingsJson = File.Exists(Path.Combine(installDir, "appsettings.json"))
            ? await File.ReadAllTextAsync(Path.Combine(installDir, "appsettings.json"), ct)
            : null;
        if (Directory.Exists(stagedNew)) Directory.Delete(stagedNew, recursive: true);
        if (Directory.Exists(appOld)) Directory.Delete(appOld, recursive: true);
        Directory.CreateDirectory(stagedNew);

        log($"Extracting Delta Server v{release.Version} to {installDir}...");
        ZipFile.ExtractToDirectory(serverZipPath, stagedNew, overwriteFiles: true);

        // Preserve existing appsettings.json (or use shipped default) and write Delta:DataDirectory into it.
        var stagedSettingsPath = Path.Combine(stagedNew, "appsettings.json");
        var baseSettingsText = existingSettingsJson ?? (File.Exists(stagedSettingsPath) ? await File.ReadAllTextAsync(stagedSettingsPath, ct) : "{}");
        var rootNode = JsonNode.Parse(baseSettingsText) as JsonObject ?? new JsonObject();
        var deltaNode = rootNode["Delta"] as JsonObject ?? new JsonObject();
        deltaNode["DataDirectory"] = dataDir;
        rootNode["Delta"] = deltaNode;
        await File.WriteAllTextAsync(stagedSettingsPath, rootNode.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), ct);

        var port = DetectPort(deltaNode);
        var services = new Services();
        var every = new EveryDelta(services, dataDir, $"http://127.0.0.1:{port}", log, wait: TimeSpan.FromMinutes(3));
        if (Directory.Exists(installDir))
        {
            log("Stopping Delta, putting the new version in, and starting it again (up to 3 minutes)...");
            services.Stop(HostService);  // before anyone is checked: it could be adding or removing somebody
            try
            {
                await every.UpdateAsync(installDir, stagedNew, appOld, () => Configure(options, installDir, appsRoot, dataDir, exe, log));
            }
            catch
            {
                // The version that was there is back: Host runs again too.
                try { StartService(HostService); } catch (Exception ex) when (ex is InvalidOperationException or System.ServiceProcess.TimeoutException) { }
                throw;
            }
        }
        else
        {
            // Nothing to go back to: a service that's here without its app gets this one.
            every.StopAll();
            await FolderSwap.SwapAsync(installDir, stagedNew, appOld);
            Configure(options, installDir, appsRoot, dataDir, exe, log);
            log("Starting Delta...");
            if (await every.StartAsync([DeltaService]) is { } problem)
            {
                log($"{problem} It may still be starting for the first time.");
            }
        }
        try { if (Directory.Exists(appOld)) Directory.Delete(appOld, recursive: true); } catch (IOException) { }

        // Seed client installers (Desktop, Workspace, Phone) into <data>\updates\ so devices can download immediately.
        foreach (var (component, filePath) in clientFiles)
        {
            if (File.Exists(filePath))
            {
                log($"Signing & publishing {component} v{release.Version} to updates store...");
                RunCommand(exe, ["updates", "publish", component, filePath, release.Version], installDir, throwOnError: false);
            }
        }

        // Copy DeltaSetup.exe beside apps for Windows Add/Remove Programs uninstall.
        var uninstallerPath = Path.Combine(appsRoot, "DeltaSetup.exe");
        if (!string.IsNullOrWhiteSpace(setupExePath) && File.Exists(setupExePath)
            && !string.Equals(Path.GetFullPath(setupExePath), Path.GetFullPath(uninstallerPath), StringComparison.OrdinalIgnoreCase))
        {
            try { File.Copy(setupExePath, uninstallerPath, overwrite: true); } catch (IOException) { }
        }
        RegisterMachineUninstall(release.Version, appsRoot, exe, uninstallerPath);

        StartService(HostService);
        log("Delta is installed and its services are running.");
        return $"http://localhost:{port}";
    }

    /// <summary>What the new version needs before it starts: the services, who may use which folder, its keys and settings.</summary>
    private static void Configure(SetupOptions options, string installDir, string appsRoot, string dataDir, string exe, Action<string> log)
    {
        // Install / configure Windows Services.
        log("Configuring Windows services (Delta & DeltaHost)...");
        EnsureService(DeltaService, $"\"{exe}\"", "Delta personal assistant",
            "Delta: personal assistant agent (Claude + Home Assistant). Listens on port 5180.", $"NT SERVICE\\{DeltaService}");
        EnsureService(HostService, $"\"{exe}\" host", "Delta Host",
            "Delta Host: runs Delta's workspaces and server updates on requests signed by your approved devices.", null);

        // Apply least-privilege folder ACLs matching install-service.ps1.
        log("Setting least-privilege folder permissions...");
        ApplyAllPermissions(installDir, appsRoot, dataDir);

        // Initialize one-time ECDSA update key.
        log("Initializing server update signing key...");
        RunCommand(exe, ["updates", "init"], installDir, throwOnError: true);

        // Write host-private\release-config.json so future updates are 1-click from Web UI Settings.
        var hostPrivate = Path.Combine(dataDir, "host-private");
        Directory.CreateDirectory(hostPrivate);
        var releaseCfg = new JsonObject
        {
            ["repo"] = options.Repo,
            ["token"] = string.IsNullOrWhiteSpace(options.Token) ? null : options.Token,
        };
        File.WriteAllText(Path.Combine(hostPrivate, "release-config.json"),
            releaseCfg.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));

        // Optional Python venv setup for Garmin Connect & transcription.
        if (options.SetupPython)
        {
            SetupPythonVenv(installDir, dataDir, log);
        }

        // Event log source.
        try
        {
            if (!EventLog.SourceExists("Delta.Agent"))
            {
                EventLog.CreateEventSource("Delta.Agent", "Application");
            }
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or InvalidOperationException)
        {
        }
    }

    public static void Uninstall(Action<string> log)
    {
        if (!IsAdministrator)
        {
            throw new UnauthorizedAccessException("Uninstalling Delta Server requires Administrator privileges.");
        }
        log("Stopping and removing Delta's services (everyone's on this server)...");
        foreach (var name in ServerServices.Here(new Services()))
        {
            StopServiceIfExists(name);
            if (ServiceExists(name))
            {
                RunCommand("sc.exe", ["delete", name], Environment.SystemDirectory, throwOnError: false);
                log($"Removed {name} service.");
            }
        }
        Registry.LocalMachine.DeleteSubKeyTree(UninstallKey, throwOnMissingSubKey: false);
        log("Delta services removed. Your data folder, with everyone's data, was preserved.");
    }

    private static void SetupPythonVenv(string installDir, string dataDir, Action<string> log)
    {
        var wakeWork = Path.Combine(dataDir, "wakeword-training");
        var setupJson = Path.Combine(dataDir, "setup.json");
        if (File.Exists(setupJson))
        {
            try
            {
                var configured = (string?)JsonNode.Parse(File.ReadAllText(setupJson))?["Delta"]?["WakeWordWork"];
                if (!string.IsNullOrWhiteSpace(configured))
                {
                    wakeWork = configured;
                }
            }
            catch (JsonException)
            {
            }
        }
        var venv = Path.Combine(wakeWork, ".venv");
        var venvPython = Path.Combine(venv, "Scripts", "python.exe");
        var venvPip = Path.Combine(venv, "Scripts", "pip.exe");
        var reqs = Path.Combine(installDir, "Scripts", "requirements.txt");

        if (!File.Exists(venvPython))
        {
            var py = FindOnPath("python.exe");
            if (py is null)
            {
                log("Python not found on PATH — skipping optional Garmin/transcription venv setup.");
                return;
            }
            Directory.CreateDirectory(wakeWork);
            log($"Creating Delta's Python virtual environment at {venv}...");
            RunCommand(py, ["-m", "venv", venv], wakeWork, throwOnError: false);
        }
        if (File.Exists(venvPython) && File.Exists(venvPip) && File.Exists(reqs))
        {
            var check = RunCommand(venvPython, ["-c", "import garth, garminconnect"], wakeWork, throwOnError: false);
            if (check != 0)
            {
                log("Installing Python helper packages (garth, garminconnect)...");
                RunCommand(venvPip, ["install", "--quiet", "-r", reqs], wakeWork, throwOnError: false);
            }
            // Ensure the base Python home directory (pyvenv.cfg) is readable by services too.
            var pyvenvCfg = Path.Combine(venv, "pyvenv.cfg");
            var delta = new NTAccount($"NT SERVICE\\{DeltaService}");
            var users = new SecurityIdentifier("S-1-5-32-545");
            var allServices = new SecurityIdentifier("S-1-5-80-0");
            if (File.Exists(pyvenvCfg))
            {
                foreach (var line in File.ReadLines(pyvenvCfg))
                {
                    var m = System.Text.RegularExpressions.Regex.Match(line, @"^\s*home\s*=\s*(.+)$");
                    if (m.Success && Directory.Exists(m.Groups[1].Value.Trim()))
                    {
                        var homeDir = new DirectoryInfo(m.Groups[1].Value.Trim());
                        var homeAcl = homeDir.GetAccessControl();
                        homeAcl.AddAccessRule(Allow(delta, FileSystemRights.ReadAndExecute));
                        homeAcl.AddAccessRule(Allow(allServices, FileSystemRights.ReadAndExecute));
                        homeDir.SetAccessControl(homeAcl);
                    }
                }
            }
            // Lock .venv read-only for services & users (Admins/SYSTEM retain full control).
            SetFolderAcl(venv, [Allow(users, FileSystemRights.ReadAndExecute), Allow(allServices, FileSystemRights.ReadAndExecute)]);
            log("Locked Python .venv read-only for Delta and workspaces.");
        }
    }

    private static string? FindOnPath(string exeName)
    {
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var candidate = Path.Combine(dir, exeName);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }
        return null;
    }

    private static void ApplyAllPermissions(string installDir, string appsRoot, string dataDir)
    {
        var users = new SecurityIdentifier("S-1-5-32-545");
        var allServices = new SecurityIdentifier("S-1-5-80-0");
        var delta = new NTAccount($"NT SERVICE\\{DeltaService}");

        var appsFolder = Path.GetDirectoryName(appsRoot) is not null ? appsRoot : installDir;
        SetFolderAcl(appsFolder, [Allow(users, FileSystemRights.ReadAndExecute), Allow(allServices, FileSystemRights.ReadAndExecute)]);

        SetFolderAcl(dataDir, [Allow(delta, FileSystemRights.Modify)]);
        // setup.json: Delta reads only; Administrators & SYSTEM retain full control.
        var setupFile = Path.Combine(dataDir, "setup.json");
        if (File.Exists(setupFile))
        {
            var system = new SecurityIdentifier("S-1-5-18");
            var admins = new SecurityIdentifier("S-1-5-32-544");
            var fAcl = new FileSecurity();
            fAcl.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            fAcl.SetOwner(admins);
            fAcl.AddAccessRule(new FileSystemAccessRule(system, FileSystemRights.FullControl, AccessControlType.Allow));
            fAcl.AddAccessRule(new FileSystemAccessRule(admins, FileSystemRights.FullControl, AccessControlType.Allow));
            fAcl.AddAccessRule(new FileSystemAccessRule(delta, FileSystemRights.Read, AccessControlType.Allow));
            new FileInfo(setupFile).SetAccessControl(fAcl);
        }
        SetFolderAcl(Path.Combine(dataDir, "workspaces"), []);
        SetFolderAcl(Path.Combine(dataDir, "host-private"), []);
        SetFolderAcl(Path.Combine(dataDir, "backups"), []);
        SetFolderAcl(Path.Combine(dataDir, "updates-private"), []);
        // Other people's Deltas on this server read the updates and take turns at the GPU too (Delta Host gives them their own folders).
        var people = new Services().Named(ServerServices.PersonPrefix).Select(s => (IdentityReference)new NTAccount($"NT SERVICE\\{s}")).ToList();
        SetFolderAcl(Path.Combine(dataDir, "updates"), people.Prepend(delta).Select(p => Allow(p, FileSystemRights.ReadAndExecute)));
        var bridgeDir = Path.Combine(dataDir, "bridge");
        SetFolderAcl(bridgeDir, []);

        var workspaceAccounts = ServiceController.GetServices()
            .Where(s => s.ServiceName.StartsWith("DeltaWorkspace-", StringComparison.OrdinalIgnoreCase))
            .Select(s => (IdentityReference)new NTAccount($"NT SERVICE\\{s.ServiceName}"))
            .ToList();
        var bridgeKey = Path.Combine(bridgeDir, "bridge_key.txt");
        if (File.Exists(bridgeKey))
        {
            var fInfo = new FileInfo(bridgeKey);
            var fAcl = fInfo.GetAccessControl();
            // Not another person's workspace (DeltaWorkspace-robin.personal): the bridge has the texts of whoever runs the install.
            foreach (var who in workspaceAccounts.Where(w => !w.Value.Contains('.')).Prepend(delta))
            {
                fAcl.AddAccessRule(new FileSystemAccessRule(who, FileSystemRights.Read, AccessControlType.Allow));
            }
            fInfo.SetAccessControl(fAcl);
        }

        // Machine GPU queue: Delta + any existing workspace services.
        var machineRules = new List<FileSystemAccessRule> { Allow(delta, FileSystemRights.Modify) };
        machineRules.AddRange(workspaceAccounts.Concat(people).Select(w => Allow(w, FileSystemRights.Modify)));
        SetFolderAcl(Path.Combine(dataDir, "machine"), machineRules);

        // Host queue: Delta can create files/dirs and modify inside, but cannot replace folders with links.
        var hostRules = new[]
        {
            new FileSystemAccessRule(delta, FileSystemRights.ReadAndExecute | FileSystemRights.CreateFiles | FileSystemRights.CreateDirectories,
                InheritanceFlags.None, PropagationFlags.None, AccessControlType.Allow),
            new FileSystemAccessRule(delta, FileSystemRights.Modify,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.InheritOnly, AccessControlType.Allow),
        };
        var hostDir = Path.Combine(dataDir, "host");
        SetFolderAcl(hostDir, hostRules);
        SetFolderAcl(Path.Combine(hostDir, "requests"), hostRules);
        SetFolderAcl(Path.Combine(hostDir, "results"), hostRules);
    }

    private static FileSystemAccessRule Allow(IdentityReference who, FileSystemRights rights) =>
        new(who, rights, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow);

    private static void SetFolderAcl(string path, IEnumerable<FileSystemAccessRule> rules)
    {
        Directory.CreateDirectory(path);
        var info = new DirectoryInfo(path);
        if (info.Attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            throw new InvalidOperationException($"{path} is a symlink/junction; refusing to modify.");
        }
        var system = new SecurityIdentifier("S-1-5-18");
        var admins = new SecurityIdentifier("S-1-5-32-544");
        var acl = new DirectorySecurity();
        acl.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        acl.SetOwner(admins);
        acl.AddAccessRule(Allow(system, FileSystemRights.FullControl));
        acl.AddAccessRule(Allow(admins, FileSystemRights.FullControl));
        foreach (var rule in rules)
        {
            acl.AddAccessRule(rule);
        }
        info.SetAccessControl(acl);
    }

    private static void EnsureService(string name, string binPath, string displayName, string description, string? account)
    {
        if (!ServiceExists(name))
        {
            // sc.exe wants each option name ("start=", with its equals sign) and its value as separate arguments.
            RunCommand("sc.exe", ["create", name, "binPath=", binPath, "start=", "auto", "DisplayName=", displayName], Environment.SystemDirectory, throwOnError: true);
            RunCommand("sc.exe", ["description", name, description], Environment.SystemDirectory, throwOnError: false);
            RunCommand("sc.exe", ["failure", name, "reset=", "86400", "actions=", "restart/5000/restart/30000/restart/60000"], Environment.SystemDirectory, throwOnError: false);
        }
        else
        {
            RunCommand("sc.exe", ["config", name, "binPath=", binPath, "start=", "auto"], Environment.SystemDirectory, throwOnError: true);
        }
        if (account is not null)
        {
            RunCommand("sc.exe", ["config", name, "obj=", account], Environment.SystemDirectory, throwOnError: true);
        }
    }

    private static bool ServiceExists(string name) =>
        ServiceController.GetServices().Any(s => s.ServiceName.Equals(name, StringComparison.OrdinalIgnoreCase));

    /// <summary>The services as <see cref="EveryDelta"/> uses them.</summary>
    private sealed class Services : IServiceControl
    {
        public IReadOnlyList<string> Named(string prefix) =>
            [.. ServiceController.GetServices().Select(s => s.ServiceName).Where(n => n.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))];

        public string? State(string service)
        {
            using var svc = ServiceController.GetServices().FirstOrDefault(s => s.ServiceName.Equals(service, StringComparison.OrdinalIgnoreCase));
            return svc?.Status switch
            {
                null => null,
                ServiceControllerStatus.Running => "running",
                ServiceControllerStatus.Stopped => "stopped",
                ServiceControllerStatus.StartPending or ServiceControllerStatus.ContinuePending => "starting",
                ServiceControllerStatus.StopPending or ServiceControllerStatus.PausePending => "stopping",
                _ => "paused",
            };
        }

        public void Start(string service) => StartService(service);
        public void Stop(string service) => StopServiceIfExists(service);
    }

    private static void StopServiceIfExists(string name)
    {
        using var svc = ServiceController.GetServices().FirstOrDefault(s => s.ServiceName.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (svc is null || svc.Status == ServiceControllerStatus.Stopped) return;
        if (svc.Status != ServiceControllerStatus.StopPending) svc.Stop();
        svc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(45));
    }

    private static void StartService(string name)
    {
        using var svc = ServiceController.GetServices().FirstOrDefault(s => s.ServiceName.Equals(name, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException($"Service {name} wasn't found after installation.");
        if (svc.Status == ServiceControllerStatus.Running) return;
        if (svc.Status != ServiceControllerStatus.StartPending) svc.Start();
        svc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(45));
    }

    private static void RegisterMachineUninstall(string version, string appsRoot, string displayIcon, string uninstallerPath)
    {
        using var key = Registry.LocalMachine.CreateSubKey(UninstallKey);
        key.SetValue("DisplayName", "Delta Server (Delta & Delta Host)");
        key.SetValue("DisplayVersion", version);
        key.SetValue("Publisher", "Delta");
        key.SetValue("InstallLocation", appsRoot);
        key.SetValue("DisplayIcon", displayIcon);
        key.SetValue("UninstallString", $"\"{uninstallerPath}\" --uninstall-server");
        key.SetValue("NoModify", 1, RegistryValueKind.DWord);
        key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
    }

    public static int DetectConfiguredPort(string installDir)
    {
        var path = Path.Combine(installDir, "appsettings.json");
        if (File.Exists(path))
        {
            try
            {
                if (JsonNode.Parse(File.ReadAllText(path))?["Delta"] is JsonObject deltaNode)
                {
                    return DetectPort(deltaNode);
                }
            }
            catch (JsonException)
            {
            }
        }
        return 5180;
    }

    private static int DetectPort(JsonObject deltaNode)
    {
        var urls = (string?)deltaNode["Urls"] ?? "http://0.0.0.0:5180";
        var m = System.Text.RegularExpressions.Regex.Match(urls, @":(\d+)");
        return m.Success && int.TryParse(m.Groups[1].Value, out var p) ? p : 5180;
    }

    private static int RunCommand(string fileName, IEnumerable<string> args, string workingDir, bool throwOnError)
    {
        var psi = new ProcessStartInfo(fileName)
        {
            WorkingDirectory = workingDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException($"Couldn't start {fileName}.");
        var stdout = proc.StandardOutput.ReadToEnd();
        var stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit();
        if (throwOnError && proc.ExitCode != 0)
        {
            var detail = string.IsNullOrWhiteSpace(stderr) ? stdout.Trim() : stderr.Trim();
            throw new InvalidOperationException($"{Path.GetFileName(fileName)} failed (exit {proc.ExitCode}): {detail}");
        }
        return proc.ExitCode;
    }
}
