using System.ComponentModel;
using System.Diagnostics;
using Delta.Installing;

namespace Delta.Setup;

/// <summary>
/// Delta Setup's window (docs/operations/install.md): a card for each part, which is installed and where it goes, then a
/// checklist of what it's doing as it does it, and what went wrong in plain words with what to do about it. The log is
/// there for the details.
/// </summary>
internal sealed class SetupForm : Form
{
    // The website's colors (delta.css).
    private static readonly Color Ground = Color.FromArgb(0x0c, 0x10, 0x24), Surface = Color.FromArgb(0x1a, 0x20, 0x40),
        Raised = Color.FromArgb(0x24, 0x2b, 0x52), Line = Color.FromArgb(0x33, 0x3b, 0x6b), Ink = Color.FromArgb(0xee, 0xf0, 0xff),
        Quiet = Color.FromArgb(0xb4, 0xbb, 0xdf), Faint = Color.FromArgb(0x7d, 0x85, 0xb0), Act = Color.FromArgb(0x8f, 0x9d, 0xff),
        Good = Color.FromArgb(0x7f, 0xe0, 0xa8), Warn = Color.FromArgb(0xff, 0xd0, 0x80), Danger = Color.FromArgb(0xff, 0x9a, 0xa8);

    private const int Wide = 640;

    private readonly SetupOptions _initial;
    private readonly GitHubReleaseClient _github = new();
    private readonly FlowLayoutPanel _page, _work;  // what to install; then how it is going

    // Release
    private readonly Label _releaseLine = new();
    private readonly Panel _source = new();
    private readonly TextBox _repo = new(), _token = new();
    private GitHubReleaseInfo? _release;
    private Exception? _releaseError;
    private bool _checking;
    private string _localDir;

    // Parts
    private readonly Part _server, _desktop, _workspace;
    private readonly TextBox _installDir = new(), _dataDir = new(), _desktopDir = new(), _workspaceDir = new();
    private readonly CheckBox _seedClients = new(), _python = new();

    // Progress and outcome
    private readonly FlowLayoutPanel _steps = new();
    private readonly Label _doing = new();
    private readonly Label _workTitle = new();
    private readonly Bar _bar = new();
    private readonly LinkLabel _showLog = new();
    private readonly TextBox _log = new();
    private readonly Panel _banner = new();
    private readonly Label _bannerTitle = new(), _bannerText = new();
    private readonly FlowLayoutPanel _bannerButtons = new();
    private readonly Label _footNote = new();
    private readonly Button _install = new(), _close = new(), _uninstall = new(), _back = new();
    private readonly System.Windows.Forms.Timer _spin = new() { Interval = 120 };
    private readonly List<Step> _plan = [];
    private Step? _current;
    private bool _busy;
    private string? _serverUrl;

    public SetupForm(SetupOptions initial)
    {
        _initial = initial;
        _localDir = initial.LocalDir;
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        Text = "Delta Setup";
        try { Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath!); } catch (Exception ex) when (ex is ArgumentException or IOException) { }
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        BackColor = Ground;
        ForeColor = Ink;
        Font = new Font("Segoe UI", 9.75f);
        ClientSize = new Size(Wide + 56, 760);

        // Footer: uninstall on the left; close and the one thing to do on the right.
        var footer = new Panel { Dock = DockStyle.Bottom, Height = 64, BackColor = Surface, Padding = new Padding(28, 14, 28, 14) };
        Style(_uninstall, "Uninstall…", primary: false);
        _uninstall.Dock = DockStyle.Left;
        _uninstall.Click += async (_, _) => await UninstallAsync();
        Style(_back, "Back", primary: false);
        _back.Dock = DockStyle.Left;
        _back.Visible = false;
        _back.Click += (_, _) => ShowChoices();
        Style(_install, "Install", primary: true);
        _install.Dock = DockStyle.Right;
        _install.Click += async (_, _) => await InstallAsync();
        Style(_close, "Close", primary: false);
        _close.Dock = DockStyle.Right;
        _close.Click += (_, _) => Close();
        var gap = new Panel { Dock = DockStyle.Right, Width = 10 };
        _footNote.Dock = DockStyle.Fill;
        _footNote.ForeColor = Warn;
        _footNote.TextAlign = ContentAlignment.MiddleRight;
        _footNote.Padding = new Padding(8, 0, 12, 0);
        footer.Controls.AddRange([_footNote, _close, gap, _install, _uninstall, _back]);
        _close.BringToFront();
        gap.BringToFront();
        _install.BringToFront();
        _footNote.BringToFront();

        _page = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true,
            Padding = new Padding(28, 22, 28, 16),
        };
        _work = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true,
            Padding = new Padding(28, 22, 28, 16), Visible = false,
        };
        Controls.Add(_page);
        Controls.Add(_work);
        Controls.Add(footer);

        // ---- header and release ----
        Add(Caption("Delta Setup", 18, bold: true, bottom: 2));
        Add(Caption("Choose what you want on this computer. Run Setup again any time to update it.", color: Quiet, bottom: 12));
        var releaseRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 0, 0, 6) };
        _releaseLine.AutoSize = true;
        _releaseLine.ForeColor = Quiet;
        _releaseLine.Margin = new Padding(0, 3, 10, 0);
        var change = Link("Advanced", () => _source.Visible = !_source.Visible);
        releaseRow.Controls.AddRange([_releaseLine, change]);
        Add(releaseRow);
        BuildSource();
        Add(_source);

        // ---- parts ----
        var existing = ServiceInstaller.DetectExisting();
        _server = new Part(this, "Delta, on this computer",
            "New to Delta? Start here. Install it once, on a computer at home that stays on: everyone in the house uses it from there. Windows will ask for permission.",
            existing.Installed ? existing.InstallDir : null, "Delta.Agent.exe");
        _server.Box.Checked = initial.InstallServer || (!initial.InstallDesktop && !initial.InstallWorkspace && existing.Installed);
        _installDir.Text = existing.Installed ? existing.InstallDir : initial.InstallDir;
        _dataDir.Text = existing.Installed ? existing.DataDir : initial.DataDir;
        _server.AddFolder("Program", _installDir, fixedOnceInstalled: "");
        _server.AddFolder("Data", _dataDir, fixedOnceInstalled: "Setup updates it where it is. To move it, use scripts/move-delta.ps1.");
        _seedClients.Text = "Offer Delta Setup and the phone app on Delta's website (Settings → Devices and security)";
        _seedClients.Checked = initial.IncludeClientInstallersOnServer;
        _python.Text = "Set up Python for Garmin Connect";
        _python.Checked = initial.SetupPython;
        _server.AddOption(_seedClients);
        _server.AddOption(_python);

        _desktop = new Part(this, "Desktop app",
            "Delta in the corner of your screen. For any computer you use, once Delta itself is set up.",
            UserAppInstaller.IsDesktopInstalled ? UserAppInstaller.DesktopFolder : null, "Delta.exe");
        _desktop.Box.Checked = initial.InstallDesktop;  // nothing is ticked on a new computer: which one it is for is the person's to say
        _desktopDir.Text = initial.DesktopDir ?? UserAppInstaller.SuggestedDesktopFolder;
        _desktop.AddFolder("Folder", _desktopDir, () => UserAppInstaller.IsDesktopInstalled ? UserAppInstaller.DesktopFolder : null, "Your settings stay.");

        _workspace = new Part(this, "A work computer's private space",
            "For a work laptop, say: what's on it stays on it, and your Delta only gets short answers. Most people don't need this.",
            UserAppInstaller.IsWorkspaceInstalled ? UserAppInstaller.WorkspaceFolder : null, "DeltaWorkspace.exe");
        _workspace.Box.Checked = initial.InstallWorkspace;
        _workspaceDir.Text = initial.WorkspaceDir ?? UserAppInstaller.SuggestedWorkspaceFolder;
        _workspace.AddFolder("Folder", _workspaceDir, () => UserAppInstaller.IsWorkspaceInstalled ? UserAppInstaller.WorkspaceFolder : null, "Your workspaces stay.");

        foreach (var part in new[] { _server, _desktop, _workspace })
        {
            Add(part.Card);
            part.Changed += RefreshChoices;
        }

        // ---- progress, outcome, details ----
        _workTitle.AutoSize = true;
        _workTitle.Font = new Font("Segoe UI", 18, FontStyle.Bold);
        _workTitle.Margin = new Padding(0, 0, 0, 10);
        _work.Controls.Add(_workTitle);
        _banner.MinimumSize = _banner.MaximumSize = new Size(Wide, 0);
        _banner.Padding = new Padding(16, 12, 16, 12);
        _banner.Margin = new Padding(0, 6, 0, 10);
        _banner.Visible = false;
        _banner.AutoSize = true;
        var bannerStack = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true, Dock = DockStyle.Fill };
        _bannerTitle.AutoSize = true;
        _bannerTitle.Font = new Font(Font.FontFamily, 11, FontStyle.Bold);
        _bannerText.AutoSize = true;
        _bannerText.MaximumSize = new Size(Wide - 32, 0);
        _bannerText.Margin = new Padding(0, 4, 0, 6);
        _bannerButtons.AutoSize = true;
        _bannerButtons.WrapContents = false;
        bannerStack.Controls.AddRange([_bannerTitle, _bannerText, _bannerButtons]);
        _banner.Controls.Add(bannerStack);
        _work.Controls.Add(_banner);

        _steps.FlowDirection = FlowDirection.TopDown;
        _steps.WrapContents = false;
        _steps.AutoSize = true;
        _steps.Visible = false;
        _steps.Margin = new Padding(0, 6, 0, 10);
        _work.Controls.Add(_steps);
        _doing.AutoSize = true;
        _doing.MaximumSize = new Size(Wide, 0);
        _doing.ForeColor = Quiet;
        _doing.Visible = false;
        _work.Controls.Add(_doing);
        _bar.Width = Wide;
        _bar.Height = 6;
        _bar.Visible = false;
        _bar.Margin = new Padding(0, 6, 0, 6);
        _work.Controls.Add(_bar);
        _showLog.Text = "Show details";
        _showLog.AutoSize = true;
        _showLog.LinkColor = Act;
        _showLog.ActiveLinkColor = Ink;
        _showLog.LinkClicked += (_, _) =>
        {
            _log.Visible = !_log.Visible;
            _showLog.Text = _log.Visible ? "Hide details" : "Show details";
            if (_log.Visible && !_busy)
            {
                // Finished: from the beginning, not the last lines.
                _log.Select(0, 0);
                _log.ScrollToCaret();
            }
        };
        _work.Controls.Add(_showLog);
        _log.Multiline = true;
        _log.ReadOnly = true;
        _log.ScrollBars = ScrollBars.Vertical;
        _log.BackColor = Surface;
        _log.ForeColor = Quiet;
        _log.BorderStyle = BorderStyle.None;
        _log.Font = new Font("Consolas", 8.75f);
        _log.Size = new Size(Wide, 300);
        _log.Visible = false;
        _work.Controls.Add(_log);

        _spin.Tick += (_, _) => _current?.Spin();
        FormClosing += (_, e) =>
        {
            if (_busy)
            {
                e.Cancel = true;
                MessageBox.Show(this, "Setup is still working. Closing now could leave a part half installed: wait until it finishes.", Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
        };
        FormClosed += (_, _) =>
        {
            if (initial.LogFile.Length > 0)
            {
                try { File.WriteAllText(initial.LogFile, _log.Text); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        };
        RefreshChoices();
        Shown += async (_, _) =>
        {
            if (initial.ElevatedRun)
            {
                await InstallAsync();
            }
            else
            {
                await CheckReleaseAsync();
            }
        };
    }

    // ---- the release ------------------------------------------------------------------------------------------------------

    private void BuildSource()
    {
        _source.Width = Wide;
        _source.Height = 112;
        _source.BackColor = Surface;
        _source.Margin = new Padding(0, 0, 0, 10);
        _source.Visible = false;
        var repoLabel = new Label { Text = "GitHub repository", Bounds = new Rectangle(14, 14, 130, 20), ForeColor = Quiet };
        StyleBox(_repo);
        _repo.Text = _initial.Repo;
        _repo.PlaceholderText = "owner/repo";
        _repo.Bounds = new Rectangle(150, 11, 250, 24);
        var check = new Button();
        Style(check, "Check", primary: false);
        check.Bounds = new Rectangle(410, 10, 90, 27);
        check.Click += async (_, _) =>
        {
            _localDir = "";
            await CheckReleaseAsync();
        };
        var local = new Button();
        Style(local, "Local folder…", primary: false);
        local.Bounds = new Rectangle(508, 10, 118, 27);
        local.Click += async (_, _) => await PickLocalFolderAsync();
        var tokenLabel = new Label { Text = "Token (private only)", Bounds = new Rectangle(14, 48, 130, 20), ForeColor = Quiet };
        StyleBox(_token);
        _token.Text = _initial.Token;
        _token.UseSystemPasswordChar = true;
        _token.PlaceholderText = "Only for a private repository";
        _token.Bounds = new Rectangle(150, 45, 476, 24);
        var hint = new Label
        {
            Text = "A local folder is one scripts/release.ps1 -NoPush made: Setup installs from it without the internet.",
            Bounds = new Rectangle(14, 80, 612, 20), ForeColor = Faint,
        };
        _source.Controls.AddRange([repoLabel, _repo, check, local, tokenLabel, _token, hint]);
    }

    private async Task PickLocalFolderAsync()
    {
        using var dlg = new FolderBrowserDialog { Description = "A Delta release folder (from scripts/release.ps1 -NoPush)", UseDescriptionForTitle = true };
        if (dlg.ShowDialog(this) != DialogResult.OK)
        {
            return;
        }
        _localDir = dlg.SelectedPath;
        await CheckReleaseAsync();
    }

    private async Task<GitHubReleaseInfo?> CheckReleaseAsync()
    {
        _checking = true;
        RefreshChoices();
        try
        {
            if (!string.IsNullOrWhiteSpace(_localDir) && Directory.Exists(_localDir))
            {
                _release = GitHubReleaseClient.FromLocalFolder(_localDir);
                SetRelease($"Release v{_release.Version}, from {_localDir}", Good);
                return _release;
            }
            SetRelease($"Looking for the newest release of {_repo.Text.Trim()}…", Quiet);
            _release = await _github.FetchLatestAsync(_repo.Text.Trim(), _token.Text.Trim(), CancellationToken.None);
            var when = DateTimeOffset.TryParse(_release.PublishedAt, out var at) ? $" · {at.LocalDateTime:MMM d, yyyy}" : "";
            SetRelease($"Newest release: v{_release.Version}{when}", Good);
            return _release;
        }
        catch (Exception ex)
        {
            _release = null;
            _releaseError = ex;
            SetRelease(Plain(ex).Title, Danger);
            _source.Visible = true;
            Log("Release check failed: " + ex.Message);
            return null;
        }
        finally
        {
            _checking = false;
            UpdateParts();
        }
    }

    private void SetRelease(string text, Color color)
    {
        _releaseLine.Text = text;
        _releaseLine.ForeColor = color;
    }

    // ---- what the button says, and who has to say yes --------------------------------------------------------------------

    private void RefreshChoices()
    {
        if (_busy || !_page.Visible && Visible)
        {
            return;  // the footer is the progress page's
        }
        var chosen = Chosen().ToList();
        // What's up to date already only counts when it's all that's ticked: then it can be put in again.
        var due = chosen.Where(p => p.Does != Doing.Reinstall || p.Moves).ToList();
        _install.Enabled = chosen.Count > 0 && !_checking;
        _install.Text = _checking && chosen.Any(p => p.Installed) ? "Checking…"
            : chosen.Count == 0 || due.Any(p => p.Does == Doing.Install) && due.All(p => p.Does == Doing.Install) ? "Install"
            : due.Count == 0 ? "Reinstall"
            : due.Any(p => p.Does == Doing.Install) ? "Install & update"
            : due.All(p => p.Does == Doing.GoBack) ? $"Go back to v{_release?.Version}"
            : due.Any(p => p.Moves) ? (due.Any(p => p.Does == Doing.Update) ? "Move & update" : "Move")
            : "Update";
        // Nothing needs doing: it's there, but not the thing to press.
        var quiet = chosen.Count > 0 && due.Count == 0;
        _install.BackColor = quiet ? Raised : Act;
        _install.ForeColor = quiet ? Ink : Ground;
        _install.FlatAppearance.BorderSize = quiet ? 1 : 0;
        _uninstall.Visible = _server.Installed || _desktop.Installed || _workspace.Installed;
        _footNote.Text = "";
    }

    private static bool NeedsAdmin(TextBox box) =>
        box.Text.Trim() is { Length: > 0 } f && Path.IsPathFullyQualified(f) && InstallRecord.NeedsAdmin(f);

    private IEnumerable<Part> Chosen() => new[] { _server, _desktop, _workspace }.Where(p => p.Box.Checked);

    // ---- installing --------------------------------------------------------------------------------------------------------

    private async Task InstallAsync()
    {
        var opts = Options();
        foreach (var (on, box, what) in new[] { (opts.InstallDesktop, _desktopDir, "the desktop app"), (opts.InstallWorkspace, _workspaceDir, "the workspace"), (opts.InstallServer, _installDir, "Delta's server"), (opts.InstallServer, _dataDir, "Delta's data") })
        {
            if (on && !(box.Text.Trim() is { Length: > 0 } f && Path.IsPathFullyQualified(f)))
            {
                foreach (var part in Chosen()) part.ShowMore();
                _footNote.ForeColor = Danger;
                _footNote.Text = $"Choose a folder for {what}: a full path, or Browse.";
                box.Focus();
                return;
            }
        }
        // Ticked but up to date already, beside something that isn't: left as it is.
        var upToDate = new List<string>();
        if (Chosen().Any(p => p.Does != Doing.Reinstall || p.Moves))
        {
            bool Leave(Part part, string what)
            {
                if (!part.Box.Checked || part.Does != Doing.Reinstall || part.Moves)
                {
                    return false;
                }
                upToDate.Add(what);
                return true;
            }
            opts = opts with
            {
                InstallServer = opts.InstallServer && !Leave(_server, "Delta's server"),
                InstallDesktop = opts.InstallDesktop && !Leave(_desktop, "The desktop app"),
                InstallWorkspace = opts.InstallWorkspace && !Leave(_workspace, "The workspace"),
            };
        }
        var elevateServer = opts.InstallServer && !ServiceInstaller.IsAdministrator;
        _plan.Clear();
        var check = Plan("Get the release");
        Step? getDesktop = null, putDesktop = null, getWorkspace = null, putWorkspace = null, getServer = null, putServer = null;
        if (opts.InstallDesktop)
        {
            getDesktop = Plan("Download the desktop app");
            putDesktop = Plan(_desktop.Step("the desktop app"));
        }
        if (opts.InstallWorkspace)
        {
            getWorkspace = Plan("Download the workspace");
            putWorkspace = Plan(_workspace.Step("the workspace"));
        }
        if (opts.InstallServer)
        {
            if (!elevateServer)
            {
                getServer = Plan("Download Delta's server");
            }
            putServer = Plan(elevateServer ? $"{_server.Step("Delta's server")} (in a window Windows asks to open)" : _server.Step("Delta's server"));
        }
        foreach (var what in upToDate)
        {
            Plan(what).Set(StepState.Done, "already up to date");
        }
        ShowPlan(_initial.ElevatedRun ? "Installing Delta's server" : "Installing Delta");
        SetBusy(true);
        var tempDir = Path.Combine(Path.GetTempPath(), "delta-setup-" + Guid.NewGuid().ToString("N"));
        var done = new List<string>();
        try
        {
            Begin(check);
            var release = _release ?? await CheckReleaseAsync() ?? throw _releaseError ?? new InvalidOperationException("There's no release to install.");
            Directory.CreateDirectory(tempDir);
            var checksums = await _github.FetchChecksumsAsync(release, opts.Token, tempDir, CancellationToken.None);
            Finish(check, $"v{release.Version}{(checksums is null ? ", without checksums" : ", checksums checked")}");

            if (opts.InstallDesktop)
            {
                var exe = await DownloadAsync(getDesktop!, release, GitHubReleaseClient.DesktopAsset, checksums, opts.Token, tempDir);
                Begin(putDesktop!);
                await Task.Run(() => UserAppInstaller.InstallDesktop(exe, release.Version, opts.DesktopDir!, Environment.ProcessPath, Log));
                Finish(putDesktop!, opts.DesktopDir);
                done.Add($"The desktop app, in {opts.DesktopDir}");
            }
            if (opts.InstallWorkspace)
            {
                var exe = await DownloadAsync(getWorkspace!, release, GitHubReleaseClient.WorkspaceAsset, checksums, opts.Token, tempDir);
                Begin(putWorkspace!);
                await Task.Run(() => UserAppInstaller.InstallWorkspace(exe, release.Version, opts.WorkspaceDir!, Environment.ProcessPath, Log));
                Finish(putWorkspace!, opts.WorkspaceDir);
                done.Add($"The space, in {opts.WorkspaceDir}");
            }
            if (opts.InstallServer)
            {
                if (elevateServer)
                {
                    Begin(putServer!);
                    Log("Windows will ask to let Setup install Delta's server as an administrator.");
                    var adminLog = Path.Combine(tempDir, "administrator.log");
                    Process? elevated;
                    try
                    {
                        elevated = Process.Start(new ProcessStartInfo(Environment.ProcessPath!)
                        {
                            UseShellExecute = true, Verb = "runas",
                            Arguments = string.Join(' ', opts.ToElevatedServerArgs().Concat(["--log", adminLog]).Select(SetupOptions.QuoteArg)),
                        });
                    }
                    catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
                    {
                        throw new SetupProblem("Windows didn't get your permission", "Delta's server needs an administrator. Click Install again and choose Yes when Windows asks.");
                    }
                    using (elevated)
                    {
                        Detail(putServer!, "Working in the administrator window…");
                        await elevated!.WaitForExitAsync();
                        AddLog(adminLog);
                        if (elevated.ExitCode != 0)
                        {
                            throw new SetupProblem("Delta's server wasn't installed", "The administrator window says what went wrong. Fix that, then click Install again.");
                        }
                    }
                }
                else
                {
                    var serverZip = await DownloadAsync(getServer!, release, GitHubReleaseClient.ServerAsset, checksums, opts.Token, tempDir);
                    Begin(putServer!);
                    var clientFiles = new Dictionary<string, string>();
                    if (opts.IncludeClientInstallersOnServer)
                    {
                        foreach (var (component, asset) in new[] { ("desktop", GitHubReleaseClient.DesktopAsset), ("workspace", GitHubReleaseClient.WorkspaceAsset), ("phone", GitHubReleaseClient.PhoneAsset), ("setup", GitHubReleaseClient.SetupAsset) })
                        {
                            if (release.Assets.ContainsKey(asset))
                            {
                                Detail(putServer!, $"Downloading {asset} for Delta's website…");
                                clientFiles[component] = await _github.DownloadVerifiedAsync(release, asset, checksums, opts.Token, tempDir, Progress, CancellationToken.None);
                            }
                        }
                    }
                    _serverUrl = await ServiceInstaller.InstallOrUpdateAsync(opts, release, serverZip, clientFiles, Environment.ProcessPath, Log, CancellationToken.None);
                }
                _serverUrl ??= $"http://localhost:{ServiceInstaller.DetectConfiguredPort(opts.InstallDir)}";
                Finish(putServer!, _serverUrl);
                done.Add($"Delta's server, at {_serverUrl}");
                if (_initial.ElevatedRun)
                {
                    Environment.ExitCode = 0;  // an earlier try may have failed
                    await Task.Delay(1500);  // the window that asked for this one shows the outcome
                    SetBusy(false);
                    Close();
                    return;
                }
            }

            Environment.ExitCode = 0;  // an earlier try may have failed
            ShowBanner(true, "All done", string.Join(Environment.NewLine, done.Select(d => "• " + d))
                + (_serverUrl is not null ? Environment.NewLine + "Next: press Open Delta. It takes you through the rest, a step at a time." : ""));
            if (_serverUrl is not null)
            {
                BannerButton("Open Delta", primary: true, () => Process.Start(new ProcessStartInfo(_serverUrl) { UseShellExecute = true })?.Dispose());
            }
            StartWhatWasInstalled(opts);
        }
        catch (Exception ex)
        {
            var (title, advice) = Plain(ex);
            if (_current is { } failed)
            {
                failed.Set(StepState.Failed, ex.Message);
            }
            foreach (var step in _plan.Where(s => s.State == StepState.Waiting))
            {
                step.Set(StepState.Skipped, "not done");
            }
            Log("ERROR: " + ex);
            ShowBanner(false, title, advice);
            BannerButton("Try again", primary: true, () => _ = InstallAsync());
            BannerButton("Copy details", primary: false, () => Clipboard.SetText(_log.Text.Length > 0 ? _log.Text : ex.ToString()));
            if (_initial.ElevatedRun)
            {
                Environment.ExitCode = 1;
            }
        }
        finally
        {
            _current = null;
            _spin.Stop();
            _bar.Visible = false;
            _doing.Visible = false;
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            SetBusy(false);
            UpdateParts();
        }
    }

    /// <summary>The desktop app starts; a workspace program with none set up opens its window, to set one up.</summary>
    private static void StartWhatWasInstalled(SetupOptions opts)
    {
        try
        {
            if (opts.InstallDesktop && !opts.InstallServer && Path.Combine(opts.DesktopDir!, "Delta.exe") is var desktop && File.Exists(desktop))
            {
                Process.Start(new ProcessStartInfo(desktop) { UseShellExecute = false, WorkingDirectory = opts.DesktopDir! })?.Dispose();
            }
            if (opts.InstallWorkspace && Path.Combine(opts.WorkspaceDir!, "DeltaWorkspace.exe") is var workspace && File.Exists(workspace)
                && !(Directory.Exists(UserAppInstaller.WorkspaceData)
                    && Directory.EnumerateDirectories(UserAppInstaller.WorkspaceData).Any(d => File.Exists(Path.Combine(d, "workspace.json")))))
            {
                Process.Start(new ProcessStartInfo(workspace) { UseShellExecute = false, WorkingDirectory = opts.WorkspaceDir! })?.Dispose();
            }
        }
        catch (Win32Exception)
        {
            // It's installed; it starts with Windows or from the Start menu.
        }
    }

    private async Task<string> DownloadAsync(Step step, GitHubReleaseInfo release, string asset, ChecksumManifest? checksums, string token, string tempDir)
    {
        Begin(step);
        if (!release.Assets.ContainsKey(asset))
        {
            throw new SetupProblem($"This release has no {asset}", "Pick another release source (Change source), or leave that part unticked.");
        }
        _bar.Value = 0;
        _bar.Visible = true;
        var file = await _github.DownloadVerifiedAsync(release, asset, checksums, token, tempDir, Progress, CancellationToken.None);
        _bar.Visible = false;
        Finish(step, $"{new FileInfo(file).Length / 1024d / 1024:0.#} MB{(checksums is null ? "" : ", checked")}");
        return file;
    }

    private void Progress(long read, long total)
    {
        if (InvokeRequired)
        {
            BeginInvoke(() => Progress(read, total));
            return;
        }
        if (total > 0)
        {
            _bar.Value = (int)Math.Clamp(read * 100 / total, 0, 100);
            if (_current is { } step)
            {
                step.Detail($"{read / 1024d / 1024:0.0} of {total / 1024d / 1024:0.0} MB");
            }
        }
    }

    // ---- uninstalling ------------------------------------------------------------------------------------------------------

    private async Task UninstallAsync()
    {
        using var ask = new UninstallDialog(_server.Installed, _desktop.Installed, _workspace.Installed);
        if (ask.ShowDialog(this) != DialogResult.OK || !(ask.Server || ask.Desktop || ask.Workspace))
        {
            return;
        }
        _plan.Clear();
        var desktop = ask.Desktop ? Plan("Remove the desktop app") : null;
        var workspace = ask.Workspace ? Plan("Remove the workspace program") : null;
        var server = ask.Server ? Plan(ServiceInstaller.IsAdministrator ? "Remove Delta's server" : "Remove Delta's server (Windows will ask)") : null;
        ShowPlan("Removing");
        SetBusy(true);
        try
        {
            if (desktop is not null)
            {
                Begin(desktop);
                await Task.Run(() => UserAppInstaller.UninstallDesktop(Log));
                Finish(desktop, null);
            }
            if (workspace is not null)
            {
                Begin(workspace);
                await Task.Run(() => UserAppInstaller.UninstallWorkspace(Log));
                Finish(workspace, "each workspace's data was kept");
            }
            if (server is not null)
            {
                Begin(server);
                if (ServiceInstaller.IsAdministrator)
                {
                    await Task.Run(() => ServiceInstaller.Uninstall(Log));
                }
                else
                {
                    var adminLog = Path.Combine(Path.GetTempPath(), $"delta-setup-{Guid.NewGuid():N}.log");
                    Process? proc;
                    try
                    {
                        proc = Process.Start(new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = true, Verb = "runas", Arguments = $"--uninstall-server --silent --log {SetupOptions.QuoteArg(adminLog)}" });
                    }
                    catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
                    {
                        throw new SetupProblem("Windows didn't get your permission", "Removing Delta's server needs an administrator. Try again and choose Yes when Windows asks.");
                    }
                    using (proc)
                    {
                        await proc!.WaitForExitAsync();
                        AddLog(adminLog);
                        try { File.Delete(adminLog); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                        if (proc.ExitCode != 0)
                        {
                            throw new SetupProblem("Delta's server wasn't removed", "Try again from an administrator's account.");
                        }
                    }
                }
                Finish(server, "its data folder was kept");
            }
            ShowBanner(true, "Removed", "Your data and settings were kept, so installing again picks up where you were.");
        }
        catch (Exception ex)
        {
            var (title, advice) = Plain(ex);
            _current?.Set(StepState.Failed, ex.Message);
            Log("ERROR: " + ex);
            ShowBanner(false, title, advice);
        }
        finally
        {
            _current = null;
            _spin.Stop();
            SetBusy(false);
            UpdateParts();
        }
    }

    // ---- what went wrong, in plain words -----------------------------------------------------------------------------------

    private sealed class SetupProblem(string title, string advice) : Exception(title)
    {
        public string Advice => advice;
    }

    private static (string Title, string Advice) Plain(Exception ex) => ex switch
    {
        SetupProblem p => (p.Message, p.Advice),
        DeclinedException => ("Windows didn't get your permission", "Try again and choose Yes when Windows asks, or go back and choose a folder of your own."),
        InvalidOperationException { Message: var m } when m.StartsWith("No releases found", StringComparison.Ordinal) || m.StartsWith("Repository must be", StringComparison.Ordinal) =>
            ("Couldn't find a release", "Check the repository under Change source (owner/repo). A private one needs a token."),
        InvalidOperationException { Message: var m } when m.StartsWith("GitHub refused", StringComparison.Ordinal) =>
            ("GitHub turned the request down", "A private repository needs a token with read access, under Change source. GitHub also limits how often it's asked: wait a few minutes."),
        HttpRequestException { StatusCode: System.Net.HttpStatusCode.NotFound } =>
            ("Couldn't find that release", "Check the repository under Change source (owner/repo). A private one needs a token."),
        HttpRequestException { StatusCode: System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden } =>
            ("GitHub turned the request down", "A private repository needs a token with read access, under Change source. GitHub also limits how often it's asked: wait a few minutes."),
        HttpRequestException or TaskCanceledException =>
            ("Couldn't reach GitHub", "Check this computer's internet connection, then try again. Or install from a local release folder (Change source)."),
        UnauthorizedAccessException =>
            ("Setup wasn't allowed to change a folder", "Choose a folder of your own, or try again and choose Yes when Windows asks."),
        IOException { Message: var m } when m.Contains("being used", StringComparison.OrdinalIgnoreCase) =>
            ("A file is in use", "Close Delta and any workspace window, then try again."),
        IOException =>
            ("A file couldn't be written", "Check there's room on the drive and the folder is one you can change, then try again."),
        InvalidOperationException { Message: var m } when m.Contains("checksums.json", StringComparison.Ordinal) || m.Contains("size mismatch", StringComparison.Ordinal) || m.Contains("SHA-256", StringComparison.Ordinal) =>
            ("A download didn't match the release", "It may have been cut short. Try again; if it keeps happening, the release's files don't match its checksums."),
        _ => ("Something went wrong", ex.Message + " Show details has the whole story; Copy details puts it on the clipboard."),
    };

    /// <summary>A slim progress bar in Delta's colors.</summary>
    private sealed class Bar : Control
    {
        public Bar() => SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint, true);

        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public int Value { get; set { field = value; Invalidate(); } }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.Clear(Raised);
            using var fill = new SolidBrush(Act);
            e.Graphics.FillRectangle(fill, 0, 0, Width * Value / 100, Height);
        }
    }

    // ---- the checklist -----------------------------------------------------------------------------------------------------

    private enum StepState { Waiting, Running, Done, Failed, Skipped }

    private sealed class Step
    {
        private static readonly string[] Frames = ["◐", "◓", "◑", "◒"];
        private readonly Label _mark = new() { AutoSize = false, Size = new Size(22, 22), Font = new Font("Segoe UI Symbol", 10.5f), TextAlign = ContentAlignment.MiddleCenter };
        private readonly Label _title = new() { AutoSize = true, Margin = new Padding(4, 2, 8, 0) };
        private readonly Label _detail = new() { AutoSize = true, ForeColor = Faint, Margin = new Padding(0, 2, 0, 0) };
        private int _frame;

        public Step(string title)
        {
            _title.Text = title;
            Row = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 1, 0, 1) };
            Row.Controls.AddRange([_mark, _title, _detail]);
            Set(StepState.Waiting, null);
        }

        public FlowLayoutPanel Row { get; }
        public StepState State { get; private set; }
        public string Title => _title.Text;

        public void Set(StepState state, string? detail)
        {
            State = state;
            (_mark.Text, _mark.ForeColor, _title.ForeColor) = state switch
            {
                StepState.Running => (Frames[_frame], Act, Ink),
                StepState.Done => ("✓", Good, Ink),
                StepState.Failed => ("✕", Danger, Danger),
                StepState.Skipped => ("–", Faint, Faint),
                _ => ("○", Faint, Quiet),
            };
            _title.Font = new Font("Segoe UI", 9.75f, state == StepState.Running ? FontStyle.Bold : FontStyle.Regular);
            Detail(detail);
        }

        public void Detail(string? detail)
        {
            var text = detail ?? "";
            _detail.Text = text.Length > 70 ? text[..67] + "…" : text;
        }

        public void Spin()
        {
            _frame = (_frame + 1) % Frames.Length;
            if (State == StepState.Running)
            {
                _mark.Text = Frames[_frame];
            }
        }
    }

    private Step Plan(string title)
    {
        var step = new Step(title);
        _plan.Add(step);
        return step;
    }

    private void ShowChoices()
    {
        _work.Visible = false;
        _page.Visible = true;
        _back.Visible = false;
        _install.Visible = true;
        RefreshChoices();
    }

    private void ShowPlan(string title)
    {
        _workTitle.Text = title;
        _page.Visible = false;
        _work.Visible = true;
        _banner.Visible = false;
        _steps.SuspendLayout();
        _steps.Controls.Clear();
        _steps.Controls.AddRange([.. _plan.Select(s => (Control)s.Row)]);
        _steps.ResumeLayout();
        _steps.Visible = true;
        _doing.Visible = true;
        _doing.Text = "";
    }

    private void Begin(Step step)
    {
        _current = step;
        step.Set(StepState.Running, null);
        Log($"{step.Title}…");
        _doing.Text = "";
        _spin.Start();
    }

    private void Finish(Step step, string? detail)
    {
        step.Set(StepState.Done, detail);
        Log($"Done: {step.Title}{(string.IsNullOrEmpty(detail) ? "" : $" ({detail})")}");
        _doing.Text = "";
    }

    private void Detail(Step step, string text)
    {
        step.Detail(text);
        Log(text);
    }

    /// <summary>A line for the details; the newest also says what the step is doing now.</summary>
    private void Log(string line)
    {
        if (InvokeRequired)
        {
            BeginInvoke(() => Log(line));
            return;
        }
        _log.AppendText($"[{DateTime.Now:HH:mm:ss}] {line}{Environment.NewLine}");
        if (_current is not null && !line.StartsWith("ERROR", StringComparison.Ordinal))
        {
            _doing.Text = line;
        }
    }

    /// <summary>What the administrator's copy did goes in these details too.</summary>
    private void AddLog(string file)
    {
        try
        {
            if (File.Exists(file))
            {
                _log.AppendText(string.Concat(File.ReadLines(file).Select(l => "    " + l + Environment.NewLine)));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log($"The administrator window's details couldn't be read: {ex.Message}");
        }
    }

    private void ShowBanner(bool good, string title, string text)
    {
        _banner.BackColor = good ? Color.FromArgb(0x16, 0x33, 0x2a) : Color.FromArgb(0x3a, 0x1a, 0x26);
        _bannerTitle.Text = (good ? "✓  " : "✕  ") + title;
        _bannerTitle.ForeColor = good ? Good : Danger;
        _bannerText.Text = text;
        _bannerText.ForeColor = Ink;
        _bannerButtons.Controls.Clear();
        _banner.Visible = true;
        _workTitle.Text = good ? "Finished" : "That didn't work";
        _work.ScrollControlIntoView(_banner);
    }

    private void BannerButton(string text, bool primary, Action click)
    {
        var button = new Button();
        Style(button, text, primary);
        button.Margin = new Padding(0, 4, 8, 0);
        button.Click += (_, _) => click();
        _bannerButtons.Controls.Add(button);
    }

    // ---- state -------------------------------------------------------------------------------------------------------------

    private void SetBusy(bool busy)
    {
        _busy = busy;
        // Only while the choices show: what to install, and removing. Working, there is nothing to press.
        _install.Visible = _uninstall.Visible = false;
        _back.Visible = !busy && !_initial.ElevatedRun;
        _close.Visible = !busy;
        _footNote.ForeColor = Quiet;
        _footNote.Text = busy ? "Keep this window open until it finishes." : "";
    }

    /// <summary>Each card says what's there now, and whether the release is newer.</summary>
    private void UpdateParts()
    {
        var existing = ServiceInstaller.DetectExisting();
        _server.SetInstalled(existing.Installed ? existing.InstallDir : null, _release?.Version);
        _desktop.SetInstalled(UserAppInstaller.IsDesktopInstalled ? UserAppInstaller.DesktopFolder : null, _release?.Version);
        _workspace.SetInstalled(UserAppInstaller.IsWorkspaceInstalled ? UserAppInstaller.WorkspaceFolder : null, _release?.Version);
        RefreshChoices();
    }

    private SetupOptions Options() => new()
    {
        Repo = _repo.Text.Trim(),
        Token = _token.Text.Trim(),
        InstallDir = _installDir.Text.Trim(),
        DataDir = _dataDir.Text.Trim(),
        LocalDir = _localDir,
        DesktopDir = Full(_desktopDir.Text, UserAppInstaller.SuggestedDesktopFolder),
        WorkspaceDir = Full(_workspaceDir.Text, UserAppInstaller.SuggestedWorkspaceFolder),
        InstallServer = _server.Box.Checked,
        InstallDesktop = _desktop.Box.Checked,
        InstallWorkspace = _workspace.Box.Checked,
        IncludeClientInstallersOnServer = _seedClients.Checked,
        SetupPython = _python.Checked,
        Silent = _initial.Silent,
    };

    private static string Full(string typed, string otherwise) =>
        typed.Trim() is { Length: > 0 } t && Path.IsPathFullyQualified(t) ? Path.GetFullPath(t) : typed.Trim().Length == 0 ? otherwise : typed.Trim();

    // ---- parts of the window -----------------------------------------------------------------------------------------------

    private void Add(Control control) => _page.Controls.Add(control);

    private static Label Caption(string text, float size = 9.75f, bool bold = false, Color? color = null, int bottom = 6) => new()
    {
        Text = text, AutoSize = true, MaximumSize = new Size(Wide, 0), ForeColor = color ?? Ink, UseMnemonic = false,
        Font = new Font("Segoe UI", size, bold ? FontStyle.Bold : FontStyle.Regular), Margin = new Padding(0, 0, 0, bottom),
    };

    private static LinkLabel Link(string text, Action click)
    {
        var link = new LinkLabel { Text = text, AutoSize = true, LinkColor = Act, ActiveLinkColor = Ink, Margin = new Padding(0, 3, 0, 0) };
        link.LinkClicked += (_, _) => click();
        return link;
    }

    private static void Style(Button button, string text, bool primary)
    {
        button.Text = text;
        button.AutoSize = true;
        button.MinimumSize = new Size(96, 34);
        button.FlatStyle = FlatStyle.Flat;
        button.FlatAppearance.BorderSize = primary ? 0 : 1;
        button.FlatAppearance.BorderColor = Line;
        button.BackColor = primary ? Act : Raised;
        button.ForeColor = primary ? Ground : Ink;
        button.Font = new Font("Segoe UI", 9.75f, primary ? FontStyle.Bold : FontStyle.Regular);
        button.Padding = new Padding(10, 2, 10, 2);
        button.Cursor = Cursors.Hand;
        button.UseMnemonic = false;
    }

    private static void StyleBox(TextBox box)
    {
        box.BackColor = Raised;
        box.ForeColor = Ink;
        box.BorderStyle = BorderStyle.FixedSingle;
    }

    private enum Doing { Install, Update, Reinstall, GoBack }

    /// <summary>One part's card: tick it, what it is, whether it's installed, and where it goes.</summary>
    private sealed class Part
    {
        private readonly SetupForm _form;
        private readonly string _program;
        private readonly Label _status = new() { AutoSize = true, Margin = new Padding(26, 0, 0, 4) };
        private readonly FlowLayoutPanel _where = new() { FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true, Margin = new Padding(26, 4, 0, 0) };

        public Part(SetupForm form, string title, string description, string? installed, string program)
        {
            _form = form;
            _program = program;
            Box = new CheckBox { Text = title, AutoSize = true, Font = new Font("Segoe UI", 11, FontStyle.Bold), ForeColor = Ink, Margin = new Padding(0, 0, 0, 2) };
            var about = new Label { Text = description, AutoSize = true, MaximumSize = new Size(Wide - 60, 0), ForeColor = Quiet, Margin = new Padding(26, 0, 0, 4) };
            var stack = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true, Dock = DockStyle.Fill };
            _more = SetupForm.Link("Where it goes, and other options", () => { _open = !_open; Arrange(); });
            _more.Margin = new Padding(26, 2, 0, 2);
            stack.Controls.AddRange([Box, about, _status, _more, _where]);
            Card = new Panel { MinimumSize = new Size(Wide, 0), MaximumSize = new Size(Wide, 0), AutoSize = true, BackColor = Surface, Padding = new Padding(14, 12, 14, 12), Margin = new Padding(0, 0, 0, 10) };
            Card.Controls.Add(stack);
            Box.CheckedChanged += (_, _) =>
            {
                Arrange();
                Changed?.Invoke();
            };
            SetInstalled(installed, null);
            Arrange();
        }

        /// <summary>Its folders and options are there to open, and out of the way until then: what's suggested suits nearly everyone.</summary>
        private void Arrange()
        {
            _more.Visible = Box.Checked;
            _where.Visible = Box.Checked && _open;
        }

        public void ShowMore()
        {
            _open = true;
            Arrange();
        }

        private readonly LinkLabel _more;
        private bool _open;

        public CheckBox Box { get; }
        public Panel Card { get; }
        public bool Installed { get; private set; }
        /// <summary>It's installed, and the folder chosen is another one.</summary>
        public bool Moves { get; private set; }

        public event Action? Changed;
        private Action? _renote;

        /// <summary>What installing it does: puts it in, brings it up to date, puts the same version in again, or an older one.</summary>
        public Doing Does { get; private set; }

        public void SetInstalled(string? folder, string? release)
        {
            Installed = folder is not null;
            // The program's own version: it updates itself, and Windows' record can lag behind.
            var has = folder is not null ? ProgramVersion(Path.Combine(folder, _program)) : null;
            var offered = System.Version.TryParse(release, out var r) ? r : null;
            Does = !Installed ? Doing.Install
                : has is null || offered is null || has < offered ? Doing.Update
                : has == offered ? Doing.Reinstall : Doing.GoBack;
            var version = has is null ? "" : $" (v{has})";
            _status.Text = !Installed ? "Not installed"
                : Does == Doing.Reinstall ? $"Up to date{version} in {folder}"
                : Does == Doing.Update && has is not null && offered is not null ? $"v{offered} is available. Installed{version} in {folder}"
                : $"Installed{version} in {folder}";
            _status.ForeColor = !Installed ? Faint : Does == Doing.Update && has is not null && offered is not null ? Act : Good;
            _renote?.Invoke();
        }

        private static System.Version? ProgramVersion(string exe) =>
            File.Exists(exe) && FileVersionInfo.GetVersionInfo(exe) is { FileVersion.Length: > 0 } v
                ? new System.Version(v.FileMajorPart, v.FileMinorPart, v.FileBuildPart) : null;

        /// <summary>The step's words: "Install the desktop app", "Move and update the workspace".</summary>
        public string Step(string what) => (Does, Moves) switch
        {
            (Doing.Install, _) => $"Install {what}",
            (Doing.Update, true) => $"Move and update {what}",
            (Doing.Update, _) => $"Update {what}",
            (_, true) => $"Move {what}",
            (Doing.GoBack, _) => $"Go back to the older version of {what}",
            _ => $"Reinstall {what}",
        };

        /// <summary>
        /// A folder to choose. With <paramref name="installedIn"/>, it says under it when that moves the program, and when Windows
        /// will ask first (the server always needs that, and its card says so). With <paramref name="fixedOnceInstalled"/>, the
        /// folder can't be changed once it's installed, and that says why.
        /// </summary>
        public void AddFolder(string label, TextBox box, Func<string?>? installedIn = null, string stays = "", string? fixedOnceInstalled = null)
        {
            var row = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 2, 0, 2) };
            var name = new Label { Text = label, AutoSize = false, Size = new Size(64, 26), TextAlign = ContentAlignment.MiddleLeft, ForeColor = Quiet };
            StyleBox(box);
            box.Width = 380;
            box.Margin = new Padding(0, 2, 8, 0);
            var browse = new Button();
            Style(browse, "Browse…", primary: false);
            browse.AutoSize = false;
            browse.MinimumSize = Size.Empty;
            browse.Padding = Padding.Empty;
            browse.Size = new Size(84, 27);
            browse.Margin = new Padding(0, 1, 8, 0);
            browse.Click += (_, _) =>
            {
                using var pick = new FolderBrowserDialog { Description = $"{Box.Text}: {label.ToLowerInvariant()} folder", UseDescriptionForTitle = true, SelectedPath = box.Text, ShowNewFolderButton = true };
                if (pick.ShowDialog(_form) == DialogResult.OK)
                {
                    box.Text = pick.SelectedPath;
                }
            };
            // On its own line, lined up with the folder, so all of it shows.
            var note = new Label { AutoSize = true, MaximumSize = new Size(Wide - 130, 0), ForeColor = Warn, Margin = new Padding(70, 0, 0, 4), Visible = false };
            void Note()
            {
                if (fixedOnceInstalled is not null)
                {
                    box.ReadOnly = Installed;
                    browse.Visible = !Installed;
                    note.Text = fixedOnceInstalled;
                    note.ForeColor = Quiet;
                    note.Visible = Installed && fixedOnceInstalled.Length > 0;
                }
                if (installedIn is not null)
                {
                    var from = installedIn();
                    Moves = from is not null && Path.IsPathFullyQualified(box.Text.Trim()) && !InstallRecord.Same(from, box.Text.Trim());
                    var admin = NeedsAdmin(box);
                    note.Text = string.Join(Environment.NewLine, new[]
                    {
                        Moves ? $"Moves it here and removes it from {from}. {stays}" : "",
                        admin ? "Windows will ask for permission to use this folder, now and for each update." : "",
                    }.Where(l => l.Length > 0));
                    note.ForeColor = admin ? Warn : Quiet;
                    note.Visible = note.Text.Length > 0;
                }
                Changed?.Invoke();
            }
            _renote += Note;
            box.TextChanged += (_, _) => Note();
            row.Controls.AddRange([name, box, browse]);
            _where.Controls.Add(row);
            _where.Controls.Add(note);
            Note();
        }

        public void AddOption(CheckBox option)
        {
            option.AutoSize = true;
            option.ForeColor = Quiet;
            option.Margin = new Padding(0, 4, 0, 0);
            _where.Controls.Add(option);
        }
    }
}

/// <summary>What to remove: each installed part, ticked. Data and settings always stay.</summary>
internal sealed class UninstallDialog : Form
{
    private readonly CheckBox _server = new(), _desktop = new(), _workspace = new();

    public bool Server => _server.Checked && _server.Visible;
    public bool Desktop => _desktop.Checked && _desktop.Visible;
    public bool Workspace => _workspace.Checked && _workspace.Visible;

    public UninstallDialog(bool server, bool desktop, bool workspace)
    {
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        Text = "Uninstall Delta";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        StartPosition = FormStartPosition.CenterParent;
        BackColor = Color.FromArgb(0x0c, 0x10, 0x24);
        ForeColor = Color.FromArgb(0xee, 0xf0, 0xff);
        Font = new Font("Segoe UI", 9.75f);
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(20);
        var stack = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true };
        stack.Controls.Add(new Label { Text = "Remove from this computer:", AutoSize = true, Font = new Font("Segoe UI", 11, FontStyle.Bold), Margin = new Padding(0, 0, 0, 8) });
        foreach (var (box, text, on) in new[] { (_desktop, "The desktop app", desktop), (_workspace, "The workspace program", workspace), (_server, "Delta's server (Windows will ask)", server) })
        {
            box.Text = text;
            box.AutoSize = true;
            box.Checked = on;
            box.Visible = on;
            box.Margin = new Padding(0, 2, 0, 2);
            stack.Controls.Add(box);
        }
        stack.Controls.Add(new Label
        {
            Text = "Your data and settings stay: Delta's data folder, each workspace's data, and the desktop app's settings. Installing again picks up where you were.",
            AutoSize = true, MaximumSize = new Size(380, 0), ForeColor = Color.FromArgb(0xb4, 0xbb, 0xdf), Margin = new Padding(0, 10, 0, 12),
        });
        var buttons = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.RightToLeft, Width = 380 };
        var remove = new Button { Text = "Remove", DialogResult = DialogResult.OK, AutoSize = true, MinimumSize = new Size(90, 32), FlatStyle = FlatStyle.Flat, BackColor = Color.FromArgb(0xff, 0x9a, 0xa8), ForeColor = Color.FromArgb(0x0c, 0x10, 0x24) };
        remove.FlatAppearance.BorderSize = 0;
        var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, AutoSize = true, MinimumSize = new Size(90, 32), FlatStyle = FlatStyle.Flat, BackColor = Color.FromArgb(0x24, 0x2b, 0x52), ForeColor = Color.FromArgb(0xee, 0xf0, 0xff) };
        buttons.Controls.AddRange([cancel, remove]);
        stack.Controls.Add(buttons);
        Controls.Add(stack);
        AcceptButton = remove;
        CancelButton = cancel;
    }
}
