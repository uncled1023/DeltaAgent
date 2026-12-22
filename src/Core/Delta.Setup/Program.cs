namespace Delta.Setup;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        // One copy or removal as administrator, for a folder you can't change yourself (Windows asked first).
        if (Elevated.Handle(args) is { } done)
        {
            return done;
        }
        var opts = SetupOptions.Parse(args);
        if (opts.Uninstall)
        {
            return RunUninstall(opts);
        }
        if (opts.Silent)
        {
            return RunSilentAsync(opts).GetAwaiter().GetResult();
        }
        ApplicationConfiguration.Initialize();
        Application.Run(new SetupForm(opts));
        return Environment.ExitCode;
    }

    private static int RunUninstall(SetupOptions opts)
    {
        try
        {
            if (opts.UninstallServerOnly)
            {
                ServiceInstaller.Uninstall(line =>
                {
                    Console.WriteLine(line);
                    if (opts.LogFile.Length > 0)
                    {
                        File.AppendAllText(opts.LogFile, line + Environment.NewLine);
                    }
                });
                return 0;
            }
            if (opts.UninstallDesktopOnly)
            {
                UserAppInstaller.UninstallDesktop(Console.WriteLine);
                return 0;
            }
            if (opts.UninstallWorkspaceOnly)
            {
                UserAppInstaller.UninstallWorkspace(Console.WriteLine);
                return 0;
            }
            if (ServiceInstaller.DetectExisting().Installed)
            {
                ServiceInstaller.Uninstall(Console.WriteLine);
            }
            if (UserAppInstaller.IsDesktopInstalled)
            {
                UserAppInstaller.UninstallDesktop(Console.WriteLine);
            }
            if (UserAppInstaller.IsWorkspaceInstalled)
            {
                UserAppInstaller.UninstallWorkspace(Console.WriteLine);
            }
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }

    private static async Task<int> RunSilentAsync(SetupOptions opts)
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "delta-setup-" + Guid.NewGuid().ToString("N"));
        try
        {
            var github = new GitHubReleaseClient();
            var release = !string.IsNullOrWhiteSpace(opts.LocalDir)
                ? GitHubReleaseClient.FromLocalFolder(opts.LocalDir)
                : await github.FetchLatestAsync(opts.Repo, opts.Token, CancellationToken.None);
            Directory.CreateDirectory(tempDir);
            var checksums = await github.FetchChecksumsAsync(release, opts.Token, tempDir, CancellationToken.None);

            if (opts.InstallDesktop)
            {
                var exe = await github.DownloadVerifiedAsync(release, GitHubReleaseClient.DesktopAsset, checksums, opts.Token, tempDir, null, CancellationToken.None);
                UserAppInstaller.InstallDesktop(exe, release.Version, opts.DesktopDir ?? UserAppInstaller.SuggestedDesktopFolder, Environment.ProcessPath, Console.WriteLine);
            }
            if (opts.InstallWorkspace)
            {
                var exe = await github.DownloadVerifiedAsync(release, GitHubReleaseClient.WorkspaceAsset, checksums, opts.Token, tempDir, null, CancellationToken.None);
                UserAppInstaller.InstallWorkspace(exe, release.Version, opts.WorkspaceDir ?? UserAppInstaller.SuggestedWorkspaceFolder, Environment.ProcessPath, Console.WriteLine);
            }
            if (opts.InstallServer)
            {
                var serverZip = await github.DownloadVerifiedAsync(release, GitHubReleaseClient.ServerAsset, checksums, opts.Token, tempDir, null, CancellationToken.None);
                var clientFiles = new Dictionary<string, string>();
                if (opts.IncludeClientInstallersOnServer)
                {
                    foreach (var (comp, asset) in new[] { ("desktop", GitHubReleaseClient.DesktopAsset), ("workspace", GitHubReleaseClient.WorkspaceAsset), ("phone", GitHubReleaseClient.PhoneAsset), ("setup", GitHubReleaseClient.SetupAsset) })
                    {
                        if (release.Assets.ContainsKey(asset))
                        {
                            clientFiles[comp] = await github.DownloadVerifiedAsync(release, asset, checksums, opts.Token, tempDir, null, CancellationToken.None);
                        }
                    }
                }
                await ServiceInstaller.InstallOrUpdateAsync(opts, release, serverZip, clientFiles, Environment.ProcessPath, Console.WriteLine, CancellationToken.None);
            }
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
        finally
        {
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch (IOException) { }
        }
    }
}
