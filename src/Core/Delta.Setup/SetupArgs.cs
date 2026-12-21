using System.Text.RegularExpressions;

namespace Delta.Setup;

/// <summary>Parsed command-line options for GUI, elevated relaunch, silent install, and uninstall.</summary>
internal sealed partial record SetupOptions
{
    public const string DefaultRepo = "uncled1023/DeltaAgent";

    public string Repo { get; init; } = DefaultRepo;
    public string Token { get; init; } = "";
    public string InstallDir { get; init; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Delta", "app");
    public string DataDir { get; init; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Delta");
    public string LocalDir { get; init; } = "";

    /// <summary>Where to install the desktop app and the workspace program; null: where each is, else its default.</summary>
    public string? DesktopDir { get; init; }
    public string? WorkspaceDir { get; init; }
    public bool InstallServer { get; init; }
    public bool InstallDesktop { get; init; }
    public bool InstallWorkspace { get; init; }
    public bool IncludeClientInstallersOnServer { get; init; } = true;
    public bool SetupPython { get; init; } = true;
    public bool Silent { get; init; }
    public bool ElevatedRun { get; init; }

    /// <summary>Where the administrator's copy leaves its details, for the window that started it to show.</summary>
    public string LogFile { get; init; } = "";
    public bool Uninstall { get; init; }
    public bool UninstallServerOnly { get; init; }
    public bool UninstallDesktopOnly { get; init; }
    public bool UninstallWorkspaceOnly { get; init; }

    [GeneratedRegex(@"^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$")]
    private static partial Regex RepoPattern();

    public static bool IsValidRepo(string? repo) => !string.IsNullOrWhiteSpace(repo) && RepoPattern().IsMatch(repo.Trim());

    public static SetupOptions Parse(string[] args)
    {
        var opts = new SetupOptions();
        for (var i = 0; i < args.Length; i++)
        {
            string Next() => i + 1 < args.Length ? args[++i] : "";
            opts = args[i].ToLowerInvariant() switch
            {
                "--repo" => opts with { Repo = Next().Trim() },
                "--token" => opts with { Token = Next().Trim() },
                "--install-dir" => opts with { InstallDir = Next().Trim() },
                "--data-dir" => opts with { DataDir = Next().Trim() },
                "--local-dir" => opts with { LocalDir = Next().Trim() },
                "--desktop-dir" => opts with { DesktopDir = Next().Trim() },
                "--workspace-dir" => opts with { WorkspaceDir = Next().Trim() },
                "--log" => opts with { LogFile = Next().Trim() },
                "--server" => opts with { InstallServer = true },
                "--desktop" => opts with { InstallDesktop = true },
                "--workspace" => opts with { InstallWorkspace = true },
                "--no-client-seed" => opts with { IncludeClientInstallersOnServer = false },
                "--no-python" => opts with { SetupPython = false },
                "--silent" => opts with { Silent = true },
                "--elevated" => opts with { ElevatedRun = true },
                "--uninstall" => opts with { Uninstall = true },
                "--uninstall-server" => opts with { Uninstall = true, UninstallServerOnly = true },
                "--uninstall-desktop" => opts with { Uninstall = true, UninstallDesktopOnly = true },
                "--uninstall-workspace" => opts with { Uninstall = true, UninstallWorkspaceOnly = true },
                _ => opts,
            };
        }
        if (string.IsNullOrWhiteSpace(opts.Repo))
        {
            opts = opts with { Repo = DefaultRepo };
        }
        return opts;
    }

    /// <summary>Builds command-line arguments for launching the elevated Server-only step.</summary>
    public List<string> ToElevatedServerArgs()
    {
        var list = new List<string> { "--elevated", "--server", "--repo", Repo, "--install-dir", InstallDir, "--data-dir", DataDir };
        if (!string.IsNullOrWhiteSpace(Token))
        {
            list.Add("--token");
            list.Add(Token);
        }
        if (!string.IsNullOrWhiteSpace(LocalDir))
        {
            list.Add("--local-dir");
            list.Add(LocalDir);
        }
        if (!IncludeClientInstallersOnServer)
        {
            list.Add("--no-client-seed");
        }
        if (!SetupPython)
        {
            list.Add("--no-python");
        }
        if (Silent)
        {
            list.Add("--silent");
        }
        return list;
    }

    public static string QuoteArg(string arg) =>
        arg.Length == 0 || arg.Any(c => char.IsWhiteSpace(c) || c == '"')
            ? "\"" + arg.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\""
            : arg;
}
