using System.Diagnostics;

namespace Delta.Setup;

/// <summary>
/// Unified single-window installer UI for Delta: lets you install any combination of Delta Server (elevates via UAC
/// only when checked), Desktop App (no admin needed), and Standalone Workspace (no admin needed) from any GitHub repo
/// or local release folder.
/// </summary>
internal sealed class SetupForm : Form
{
    private readonly SetupOptions _initial;
    private readonly GitHubReleaseClient _github = new();
    private readonly TextBox _repo = new();
    private readonly TextBox _token = new();
    private readonly Label _releaseStatus = new();
    private readonly CheckBox _chkServer = new();
    private readonly CheckBox _chkDesktop = new();
    private readonly CheckBox _chkWorkspace = new();
    private readonly Panel _serverOptions = new();
    private readonly TextBox _installDir = new();
    private readonly TextBox _dataDir = new();
    private readonly CheckBox _chkSeedClients = new();
    private readonly CheckBox _chkPython = new();
    private readonly ProgressBar _progress = new();
    private readonly TextBox _logBox = new();
    private readonly Button _btnInstall = new();
    private readonly Button _btnCheck = new();
    private readonly Button _btnLocal = new();
    private readonly Button _btnUninstall = new();
    private readonly Button _btnOpenBrowser = new();

    private GitHubReleaseInfo? _release;
    private string _localDir = "";
    private string? _serverUrl;

    public SetupForm(SetupOptions initial)
    {
        _initial = initial;
        _localDir = initial.LocalDir;

        var existing = ServiceInstaller.DetectExisting();
        var installDir = initial.InstallDir;
        var dataDir = initial.DataDir;
        if (existing.Installed)
        {
            installDir = existing.InstallDir;
            dataDir = existing.DataDir;
        }

        Text = "Delta Setup";
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        ClientSize = new Size(640, 620);
        BackColor = Color.FromArgb(18, 22, 34);
        ForeColor = Color.FromArgb(236, 239, 248);
        Font = new Font("Segoe UI", 9.5f);

        var y = 16;
        AddTitle("Delta Setup", "Install or update Delta Server, Desktop App, and Standalone Workspace from GitHub Releases.", ref y);

        // Release source section
        AddSectionLabel("Release source", ref y);
        var repoRow = MakeRow(y, 28);
        _repo.Text = initial.Repo;
        _repo.PlaceholderText = "owner/repo (e.g. uncled1023/DeltaAgent)";
        StyleTextBox(_repo);
        _repo.Bounds = new Rectangle(0, 0, 340, 26);

        _btnCheck.Text = "Check latest";
        StyleButton(_btnCheck, primary: false);
        _btnCheck.Bounds = new Rectangle(348, 0, 112, 26);
        _btnCheck.Click += async (_, _) => await CheckReleaseAsync();

        _btnLocal.Text = "Local folder…";
        StyleButton(_btnLocal, primary: false);
        _btnLocal.Bounds = new Rectangle(468, 0, 124, 26);
        _btnLocal.Click += (_, _) => PickLocalFolder();
        repoRow.Controls.AddRange([_repo, _btnCheck, _btnLocal]);
        Controls.Add(repoRow);
        y += 32;

        var tokRow = MakeRow(y, 26);
        _token.Text = initial.Token;
        _token.UseSystemPasswordChar = true;
        _token.PlaceholderText = "Optional: GitHub token (only needed for private repositories)";
        StyleTextBox(_token);
        _token.Bounds = new Rectangle(0, 0, 592, 26);
        tokRow.Controls.Add(_token);
        Controls.Add(tokRow);
        y += 30;

        _releaseStatus.Text = "Click 'Check latest' or 'Install' to fetch the newest release.";
        _releaseStatus.ForeColor = Color.FromArgb(165, 175, 200);
        _releaseStatus.Bounds = new Rectangle(24, y, 592, 20);
        Controls.Add(_releaseStatus);
        y += 26;

        // Components section
        AddSectionLabel("Components to install", ref y);
        _chkServer.Text = existing.Installed
            ? "Delta Server (Update Delta & DeltaHost services — requires Administrator)"
            : "Delta Server (Delta & DeltaHost services + hosted workspaces — requires Administrator)";
        _chkServer.Checked = initial.InstallServer || (!initial.InstallDesktop && !initial.InstallWorkspace && existing.Installed);
        StyleCheck(_chkServer, ref y);
        _chkServer.CheckedChanged += (_, _) => UpdateComponentState();

        _chkDesktop.Text = UserAppInstaller.IsDesktopInstalled
            ? "Desktop App (Update Delta.exe in %LocalAppData%\\Delta — no Admin needed)"
            : "Desktop App (Delta.exe with Start Menu, autostart & silent updates — no Admin needed)";
        _chkDesktop.Checked = initial.InstallDesktop || (!initial.InstallServer && !initial.InstallWorkspace && !existing.Installed);
        StyleCheck(_chkDesktop, ref y);
        _chkDesktop.CheckedChanged += (_, _) => UpdateComponentState();

        _chkWorkspace.Text = UserAppInstaller.IsWorkspaceInstalled
            ? "Standalone Workspace (Update DeltaWorkspace.exe — no Admin needed)"
            : "Standalone Workspace (DeltaWorkspace.exe for a work laptop or remote PC — no Admin needed)";
        _chkWorkspace.Checked = initial.InstallWorkspace;
        StyleCheck(_chkWorkspace, ref y);
        _chkWorkspace.CheckedChanged += (_, _) => UpdateComponentState();

        // Server options panel
        _serverOptions.Bounds = new Rectangle(24, y + 2, 592, 114);
        _serverOptions.BackColor = Color.FromArgb(26, 31, 48);
        _serverOptions.Padding = new Padding(10);

        var lblInst = new Label { Text = "App folder:", Bounds = new Rectangle(10, 12, 82, 22), ForeColor = Color.FromArgb(190, 198, 220) };
        _installDir.Text = installDir;
        StyleTextBox(_installDir);
        _installDir.Bounds = new Rectangle(96, 9, 412, 24);
        var btnBrowseInst = MakeBrowseButton(514, 9, _installDir);

        var lblData = new Label { Text = "Data folder:", Bounds = new Rectangle(10, 44, 82, 22), ForeColor = Color.FromArgb(190, 198, 220) };
        _dataDir.Text = dataDir;
        StyleTextBox(_dataDir);
        _dataDir.Bounds = new Rectangle(96, 41, 412, 24);
        var btnBrowseData = MakeBrowseButton(514, 41, _dataDir);

        _chkSeedClients.Text = "Publish Desktop/Workspace/Phone installers on server (Settings → Devices)";
        _chkSeedClients.Checked = initial.IncludeClientInstallersOnServer;
        _chkSeedClients.ForeColor = Color.FromArgb(210, 216, 234);
        _chkSeedClients.Bounds = new Rectangle(10, 72, 570, 20);

        _chkPython.Text = "Set up Python venv (garth & garminconnect for Garmin Connect sync)";
        _chkPython.Checked = initial.SetupPython;
        _chkPython.ForeColor = Color.FromArgb(210, 216, 234);
        _chkPython.Bounds = new Rectangle(10, 92, 570, 20);

        _serverOptions.Controls.AddRange([lblInst, _installDir, btnBrowseInst, lblData, _dataDir, btnBrowseData, _chkSeedClients, _chkPython]);
        Controls.Add(_serverOptions);
        y += 126;

        // Progress & log
        _progress.Bounds = new Rectangle(24, y, 592, 16);
        _progress.Style = ProgressBarStyle.Continuous;
        Controls.Add(_progress);
        y += 24;

        _logBox.Multiline = true;
        _logBox.ReadOnly = true;
        _logBox.ScrollBars = ScrollBars.Vertical;
        _logBox.BackColor = Color.FromArgb(12, 15, 24);
        _logBox.ForeColor = Color.FromArgb(186, 198, 225);
        _logBox.BorderStyle = BorderStyle.FixedSingle;
        _logBox.Font = new Font("Consolas", 8.5f);
        _logBox.Bounds = new Rectangle(24, y, 592, 128);
        Controls.Add(_logBox);
        y += 140;

        // Action buttons
        _btnInstall.Text = "Install";
        StyleButton(_btnInstall, primary: true);
        _btnInstall.Bounds = new Rectangle(476, y, 140, 34);
        _btnInstall.Click += async (_, _) => await RunInstallAsync();

        _btnOpenBrowser.Text = "Open Delta";
        StyleButton(_btnOpenBrowser, primary: true);
        _btnOpenBrowser.Bounds = new Rectangle(348, y, 120, 34);
        _btnOpenBrowser.Visible = false;
        _btnOpenBrowser.Click += (_, _) =>
        {
            if (_serverUrl is not null)
            {
                Process.Start(new ProcessStartInfo(_serverUrl) { UseShellExecute = true });
            }
        };

        _btnUninstall.Text = "Uninstall…";
        StyleButton(_btnUninstall, primary: false);
        _btnUninstall.Bounds = new Rectangle(24, y, 110, 34);
        _btnUninstall.Visible = existing.Installed || UserAppInstaller.IsDesktopInstalled || UserAppInstaller.IsWorkspaceInstalled;
        _btnUninstall.Click += async (_, _) => await RunUninstallDialogAsync();

        Controls.AddRange([_btnUninstall, _btnOpenBrowser, _btnInstall]);

        UpdateComponentState();
        Shown += async (_, _) =>
        {
            if (initial.ElevatedRun)
            {
                await RunInstallAsync();
            }
            else
            {
                await CheckReleaseAsync(silent: true);
            }
        };
    }

    private void AddTitle(string title, string subtitle, ref int y)
    {
        var t = new Label { Text = title, Font = new Font("Segoe UI Semibold", 16f), Bounds = new Rectangle(24, y, 592, 30) };
        y += 32;
        var s = new Label { Text = subtitle, ForeColor = Color.FromArgb(165, 175, 200), Bounds = new Rectangle(24, y, 592, 20) };
        Controls.AddRange([t, s]);
        y += 28;
    }

    private void AddSectionLabel(string text, ref int y)
    {
        var l = new Label { Text = text.ToUpperInvariant(), Font = new Font("Segoe UI Semibold", 8.5f), ForeColor = Color.FromArgb(130, 150, 210), Bounds = new Rectangle(24, y, 592, 18) };
        Controls.Add(l);
        y += 20;
    }

    private static Panel MakeRow(int y, int height) => new() { Bounds = new Rectangle(24, y, 592, height) };

    private void StyleCheck(CheckBox box, ref int y)
    {
        box.ForeColor = ForeColor;
        box.Bounds = new Rectangle(24, y, 592, 24);
        Controls.Add(box);
        y += 26;
    }

    private static void StyleTextBox(TextBox box)
    {
        box.BackColor = Color.FromArgb(30, 36, 54);
        box.ForeColor = Color.FromArgb(240, 244, 255);
        box.BorderStyle = BorderStyle.FixedSingle;
    }

    private static void StyleButton(Button btn, bool primary)
    {
        btn.FlatStyle = FlatStyle.Flat;
        btn.FlatAppearance.BorderSize = primary ? 0 : 1;
        btn.FlatAppearance.BorderColor = Color.FromArgb(65, 76, 108);
        btn.BackColor = primary ? Color.FromArgb(72, 114, 255) : Color.FromArgb(34, 41, 62);
        btn.ForeColor = Color.White;
        btn.Cursor = Cursors.Hand;
    }

    private Button MakeBrowseButton(int x, int y, TextBox target)
    {
        var btn = new Button { Text = "Browse…", Bounds = new Rectangle(x, y, 68, 24) };
        StyleButton(btn, primary: false);
        btn.Click += (_, _) =>
        {
            using var dlg = new FolderBrowserDialog { SelectedPath = target.Text };
            if (dlg.ShowDialog(this) == DialogResult.OK)
            {
                target.Text = dlg.SelectedPath;
            }
        };
        return btn;
    }

    private void UpdateComponentState()
    {
        _serverOptions.Enabled = _chkServer.Checked;
        _btnInstall.Enabled = _chkServer.Checked || _chkDesktop.Checked || _chkWorkspace.Checked;
        _btnInstall.Text = _chkServer.Checked && !ServiceInstaller.IsAdministrator ? "Install (Admin)…" : "Install";
    }

    private void PickLocalFolder()
    {
        using var dlg = new FolderBrowserDialog { Description = "Select a local Delta release folder (from scripts/release.ps1 -NoPush)" };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            _release = GitHubReleaseClient.FromLocalFolder(dlg.SelectedPath);
            _localDir = dlg.SelectedPath;
            _releaseStatus.ForeColor = Color.FromArgb(120, 220, 160);
            _releaseStatus.Text = $"Local release v{_release.Version} ({string.Join(", ", _release.Assets.Keys)})";
            AppendLog($"Loaded local release folder: {dlg.SelectedPath} (v{_release.Version})");
        }
        catch (Exception ex)
        {
            _releaseStatus.ForeColor = Color.FromArgb(245, 130, 130);
            _releaseStatus.Text = ex.Message;
        }
    }

    private async Task<GitHubReleaseInfo?> CheckReleaseAsync(bool silent = false)
    {
        if (!string.IsNullOrWhiteSpace(_localDir) && Directory.Exists(_localDir))
        {
            _release = GitHubReleaseClient.FromLocalFolder(_localDir);
            _releaseStatus.ForeColor = Color.FromArgb(120, 220, 160);
            _releaseStatus.Text = $"Local release v{_release.Version}";
            return _release;
        }
        _releaseStatus.ForeColor = Color.FromArgb(165, 175, 200);
        _releaseStatus.Text = $"Checking github.com/{_repo.Text.Trim()}…";
        try
        {
            _release = await _github.FetchLatestAsync(_repo.Text.Trim(), _token.Text.Trim(), CancellationToken.None);
            var parts = new List<string>();
            if (_release.Assets.ContainsKey(GitHubReleaseClient.ServerAsset)) parts.Add("Server");
            if (_release.Assets.ContainsKey(GitHubReleaseClient.DesktopAsset)) parts.Add("Desktop");
            if (_release.Assets.ContainsKey(GitHubReleaseClient.WorkspaceAsset)) parts.Add("Workspace");
            if (_release.Assets.ContainsKey(GitHubReleaseClient.PhoneAsset)) parts.Add("Android");
            _releaseStatus.ForeColor = Color.FromArgb(120, 220, 160);
            _releaseStatus.Text = $"Latest release: v{_release.Version} ({string.Join(", ", parts)})";
            return _release;
        }
        catch (Exception ex)
        {
            _release = null;
            _releaseStatus.ForeColor = Color.FromArgb(245, 130, 130);
            _releaseStatus.Text = ex.Message;
            if (!silent) AppendLog("Check failed: " + ex.Message);
            return null;
        }
    }

    private async Task RunInstallAsync()
    {
        SetBusy(true);
        var tempDir = Path.Combine(Path.GetTempPath(), "delta-setup-" + Guid.NewGuid().ToString("N"));
        try
        {
            var opts = CurrentOptions();
            var release = _release ?? await CheckReleaseAsync();
            if (release is null)
            {
                throw new InvalidOperationException("No release available to install.");
            }
            Directory.CreateDirectory(tempDir);
            AppendLog($"Starting install of Delta v{release.Version}…");
            var checksums = await _github.FetchChecksumsAsync(release, opts.Token, tempDir, CancellationToken.None);
            if (checksums is not null) AppendLog("Loaded checksums.json (SHA-256 verification enabled).");

            // 1) Install per-user apps FIRST (non-elevated) so shortcuts & HKCU autostart land in the real user's profile.
            if (opts.InstallDesktop)
            {
                AppendLog("Downloading Desktop App (Delta.exe)…");
                var exe = await _github.DownloadVerifiedAsync(release, GitHubReleaseClient.DesktopAsset, checksums, opts.Token, tempDir, ReportProgress, CancellationToken.None);
                UserAppInstaller.InstallDesktop(exe, release.Version, Environment.ProcessPath, AppendLog);
            }
            if (opts.InstallWorkspace)
            {
                AppendLog("Downloading Standalone Workspace (DeltaWorkspace.exe)…");
                var exe = await _github.DownloadVerifiedAsync(release, GitHubReleaseClient.WorkspaceAsset, checksums, opts.Token, tempDir, ReportProgress, CancellationToken.None);
                UserAppInstaller.InstallWorkspace(exe, release.Version, Environment.ProcessPath, AppendLog);
            }

            // 2) Server install: elevate via UAC ONLY if not already Administrator.
            if (opts.InstallServer)
            {
                if (!ServiceInstaller.IsAdministrator)
                {
                    AppendLog("Requesting Administrator privileges (UAC) to install Delta Server services…");
                    var psi = new ProcessStartInfo(Environment.ProcessPath!)
                    {
                        UseShellExecute = true,
                        Verb = "runas",
                        Arguments = string.Join(' ', opts.ToElevatedServerArgs().Select(SetupOptions.QuoteArg)),
                    };
                    using var elevated = Process.Start(psi) ?? throw new InvalidOperationException("UAC elevation was cancelled.");
                    await elevated.WaitForExitAsync();
                    if (elevated.ExitCode != 0)
                    {
                        throw new InvalidOperationException($"Elevated server installation did not complete (exit {elevated.ExitCode}).");
                    }
                    AppendLog("Delta Server installed successfully!");
                    _serverUrl = $"http://localhost:{ServiceInstaller.DetectConfiguredPort(opts.InstallDir)}";
                    _btnOpenBrowser.Visible = true;
                }
                else
                {
                    AppendLog("Downloading Delta Server (Delta-server-win-x64.zip)…");
                    var serverZip = await _github.DownloadVerifiedAsync(release, GitHubReleaseClient.ServerAsset, checksums, opts.Token, tempDir, ReportProgress, CancellationToken.None);
                    var clientFiles = new Dictionary<string, string>();
                    if (opts.IncludeClientInstallersOnServer)
                    {
                        foreach (var (comp, asset) in new[] { ("desktop", GitHubReleaseClient.DesktopAsset), ("workspace", GitHubReleaseClient.WorkspaceAsset), ("phone", GitHubReleaseClient.PhoneAsset) })
                        {
                            if (release.Assets.ContainsKey(asset))
                            {
                                AppendLog($"Downloading {asset} to seed server updates store…");
                                clientFiles[comp] = await _github.DownloadVerifiedAsync(release, asset, checksums, opts.Token, tempDir, ReportProgress, CancellationToken.None);
                            }
                        }
                    }
                    _serverUrl = await ServiceInstaller.InstallOrUpdateAsync(opts, release, serverZip, clientFiles, Environment.ProcessPath, AppendLog, CancellationToken.None);
                    _btnOpenBrowser.Visible = true;
                    if (_initial.ElevatedRun)
                    {
                        // Elevated child spawned by non-elevated parent: close cleanly after brief pause.
                        await Task.Delay(1200);
                        DialogResult = DialogResult.OK;
                        Close();
                        return;
                    }
                }
            }

            _progress.Value = 100;
            AppendLog("All selected components installed cleanly!");
            if (opts.InstallDesktop && !opts.InstallServer && File.Exists(UserAppInstaller.DesktopExe))
            {
                Process.Start(new ProcessStartInfo(UserAppInstaller.DesktopExe) { UseShellExecute = true });
            }
            if (!_initial.Silent)
            {
                MessageBox.Show(this, "Delta installation finished successfully.", "Delta Setup", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
        }
        catch (Exception ex)
        {
            AppendLog("ERROR: " + ex.Message);
            if (!_initial.Silent)
            {
                MessageBox.Show(this, ex.Message, "Delta Setup", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            if (_initial.ElevatedRun)
            {
                Environment.ExitCode = 1;
            }
        }
        finally
        {
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch (IOException) { }
            SetBusy(false);
        }
    }

    private async Task RunUninstallDialogAsync()
    {
        var choice = MessageBox.Show(this,
            "Uninstall installed Delta components on this PC?\n(Your data and settings folders are always preserved.)",
            "Uninstall Delta", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
        if (choice != DialogResult.Yes) return;
        SetBusy(true);
        try
        {
            if (UserAppInstaller.IsDesktopInstalled) UserAppInstaller.UninstallDesktop(AppendLog);
            if (UserAppInstaller.IsWorkspaceInstalled) UserAppInstaller.UninstallWorkspace(AppendLog);
            if (ServiceInstaller.DetectExisting().Installed)
            {
                if (!ServiceInstaller.IsAdministrator)
                {
                    var psi = new ProcessStartInfo(Environment.ProcessPath!)
                    {
                        UseShellExecute = true,
                        Verb = "runas",
                        Arguments = "--uninstall --silent",
                    };
                    using var proc = Process.Start(psi);
                    if (proc is not null) await proc.WaitForExitAsync();
                    AppendLog("Delta Server services removed.");
                }
                else
                {
                    ServiceInstaller.Uninstall(AppendLog);
                }
            }
            MessageBox.Show(this, "Uninstall complete.", "Delta Setup", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            AppendLog("Uninstall failed: " + ex.Message);
            MessageBox.Show(this, ex.Message, "Delta Setup", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private SetupOptions CurrentOptions() => new()
    {
        Repo = _repo.Text.Trim(),
        Token = _token.Text.Trim(),
        InstallDir = _installDir.Text.Trim(),
        DataDir = _dataDir.Text.Trim(),
        LocalDir = _localDir,
        InstallServer = _chkServer.Checked,
        InstallDesktop = _chkDesktop.Checked,
        InstallWorkspace = _chkWorkspace.Checked,
        IncludeClientInstallersOnServer = _chkSeedClients.Checked,
        SetupPython = _chkPython.Checked,
        Silent = _initial.Silent,
    };

    private void ReportProgress(long read, long total)
    {
        if (InvokeRequired)
        {
            BeginInvoke(() => ReportProgress(read, total));
            return;
        }
        if (total > 0)
        {
            _progress.Value = (int)Math.Clamp(read * 100 / total, 0, 100);
        }
    }

    private void AppendLog(string line)
    {
        if (InvokeRequired)
        {
            BeginInvoke(() => AppendLog(line));
            return;
        }
        _logBox.AppendText($"[{DateTime.Now:HH:mm:ss}] {line}{Environment.NewLine}");
    }

    private void SetBusy(bool busy)
    {
        _btnInstall.Enabled = !busy && (_chkServer.Checked || _chkDesktop.Checked || _chkWorkspace.Checked);
        _btnCheck.Enabled = !busy;
        _btnLocal.Enabled = !busy;
        _btnUninstall.Enabled = !busy;
        _repo.Enabled = !busy;
        _token.Enabled = !busy;
        if (busy) _progress.Value = 5;
    }
}
