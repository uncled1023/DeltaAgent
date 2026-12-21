using System.ComponentModel;
using System.Security.Cryptography;
using Delta.Installing;
using Delta.Workspaces.Spoke;

namespace Delta.Workspace;

/// <summary>
/// Sets a workspace up on this computer (its name and code from Delta), and shows how the ones here are. The program itself
/// is installed by Delta Setup: opened before it is, this says so and offers Setup.
/// </summary>
internal sealed class SetupWindow : Form
{
    // The website's colors (delta.css).
    private static readonly Color Ground = Color.FromArgb(0x0c, 0x10, 0x24), Surface = Color.FromArgb(0x1a, 0x20, 0x40), Ink = Color.FromArgb(0xee, 0xf0, 0xff),
        Quiet = Color.FromArgb(0xb4, 0xbb, 0xdf), Act = Color.FromArgb(0x8f, 0x9d, 0xff), Danger = Color.FromArgb(0xff, 0x9a, 0xa8);

    private readonly Installation _installation;
    private readonly FlowLayoutPanel _page;
    private readonly System.Windows.Forms.Timer _watch = new() { Interval = 5000 };
    private Func<Task>? _refresh;

    private static string Me => Environment.ProcessPath!;

    private readonly bool _notInstalled;

    public SetupWindow(Installation installation, bool notInstalled = false)
    {
        _installation = installation;
        _notInstalled = notInstalled;
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        Text = "Delta workspace";
        Icon = Icon.ExtractAssociatedIcon(Me);
        BackColor = Ground;
        ForeColor = Ink;
        ClientSize = new Size(480, 540);
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        _page = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true, Padding = new Padding(28, 22, 28, 20) };
        Controls.Add(_page);
        _watch.Tick += async (_, _) =>
        {
            if (_refresh is { } refresh)
            {
                await refresh();
            }
        };
        _watch.Start();
        Load += (_, _) => ShowStart();
    }

    private void ShowStart()
    {
        if (_notInstalled)
        {
            ShowNotInstalled();
        }
        else if (_installation.Workspaces().Count > 0)
        {
            ShowInstalled();
        }
        else
        {
            ShowSetup();
        }
    }

    /// <summary>Delta Setup installs the program (where you choose); this copy is only what Setup downloads.</summary>
    private void ShowNotInstalled()
    {
        Clear();
        Say("Install the Delta workspace first", 15, bold: true);
        Say("Delta Setup installs it on this computer: you choose where, and it keeps it up to date. Then this window opens again to set a workspace up.", color: Quiet);
        var setup = InstallRecord.FindSetup(Me);
        if (setup is not null)
        {
            var open = Button("Open Delta Setup", primary: true);
            open.Click += (_, _) =>
            {
                Tell(Open(new System.Diagnostics.ProcessStartInfo(setup, ["--workspace"]) { UseShellExecute = true }));
                Close();
            };
        }
        else
        {
            Say($"Get DeltaSetup.exe from the same place as this program: {InstallRecord.SetupDownload}", color: Quiet);
            Button("Open that page", primary: true).Click += (_, _) => Tell(Open(new System.Diagnostics.ProcessStartInfo(InstallRecord.SetupDownload) { UseShellExecute = true }));
        }
    }

    private static string? Open(System.Diagnostics.ProcessStartInfo start)
    {
        try
        {
            System.Diagnostics.Process.Start(start)?.Dispose();
            return null;
        }
        catch (Win32Exception ex)
        {
            return $"Couldn't open it: {ex.Message}";
        }
    }

    private void ShowSetup()
    {
        Clear();
        Say("Set up a workspace on this computer", 15, bold: true);
        Say("On your phone or Delta's website, go to Settings → Add a workspace. Type the same name here, and the code it shows.", color: Quiet);
        var name = Field("Name", "work");
        var hub = Field("Delta's address", "https://delta.example.com");
        var code = Field("Code", "", "123456-ABCDE-FGHJK");
        var go = Button("Set up", primary: true);
        var problem = Say("", color: Danger);
        AcceptButton = go;
        go.Click += async (_, _) =>
        {
            if (Installation.NameFrom(name.Text) is not { } workspace)
            {
                problem.Text = "The name is lowercase letters, numbers and dashes, as it is in Delta.";
                return;
            }
            if (Installation.HubFrom(hub.Text) is not { } address)
            {
                problem.Text = "Delta's address starts with https://.";
                return;
            }
            var typed = code.Text;
            problem.Text = "";
            go.Enabled = false;
            go.Text = "Setting up…";
            var refused = await Try(async () =>
            {
                if (_installation.TryingOut && !_installation.Installed)
                {
                    Installation.Stage(Me, _installation.App);  // tried out beside an installed one: its own copy
                }
                var instance = _installation.Open(workspace);
                var why = await WorkspaceHost.PairAsync(instance, new WorkspaceSecrets(instance), address, typed, CancellationToken.None);
                StartAll();  // those here already go on, whether or not this one paired
                return why is null ? null : $"It didn't connect: {why}";
            });
            if (refused is null)
            {
                ShowInstalled();
                return;
            }
            problem.Text = refused;
            go.Enabled = true;
            go.Text = "Set up";
        };
        if (_installation.Workspaces().Count > 0)
        {
            Button("Back").Click += (_, _) => ShowInstalled();
        }
        code.Select();
    }

    private void ShowInstalled()
    {
        Clear();
        var states = new List<(string Name, Label State)>();
        foreach (var name in _installation.Workspaces())
        {
            var instance = _installation.Open(name);
            using var identity = WorkspaceIdentity.Load(new WorkspaceSecrets(instance));
            Say(char.ToUpperInvariant(name[0]) + name[1..], 15, bold: true);
            states.Add((name, Say("Checking…")));
            Say($"Connected to {instance.Config.Hub}", color: Quiet);
            Say("Its fingerprint. The page where you approve it must show the same:", color: Quiet);
            Say(identity.Fingerprint(name), 12, family: "Consolas");
            var remove = Button("Remove from this computer");
            remove.ForeColor = Danger;
            remove.Click += async (_, _) =>
            {
                if (MessageBox.Show(this, $"Remove {name} from this computer? What it keeps here is deleted: its keys, its notes and what it read. This can't be undone.\n\n"
                    + "Then remove it in Delta's settings too.", Text, MessageBoxButtons.OKCancel, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.OK)
                {
                    return;
                }
                remove.Enabled = false;
                Tell(await Try(() => _installation.Remove(name)));
                ShowStart();
            };
        }

        Button("Set up another workspace").Click += (_, _) => ShowSetup();
        _refresh = async () =>
        {
            foreach (var (name, state) in states)
            {
                var (text, good) = await Task.Run(() => StateAsync(name));
                if (!state.IsDisposed)
                {
                    state.Text = text;
                    state.ForeColor = good ? Ink : Danger;
                }
            }
        };
        _ = _refresh();
    }

    private void StartAll()
    {
        foreach (var name in _installation.Workspaces())
        {
            _installation.Start(name);
        }
    }

    /// <summary>How it is, and what's next when something is.</summary>
    private async Task<(string Text, bool Good)> StateAsync(string name)
    {
        try
        {
            if (!_installation.Running(name))
            {
                return ("It isn't running. It starts when you sign in to Windows.", false);
            }
            var instance = _installation.Open(name);
            var secrets = new WorkspaceSecrets(instance);
            using var identity = WorkspaceIdentity.Load(secrets);
            using var client = new HubClient(instance.Config.Hub!, secrets.Get(WorkspaceSecrets.HubToken) ?? "");
            if (!WorkspaceHost.Approved(await client.DirectoryAsync(CancellationToken.None), instance, identity))
            {
                return ($"Waiting for you to approve it: on your phone or Delta's website, Settings → {name}.", true);
            }
            return secrets.HasModel ? ("Running and approved. You can close this window.", true)
                : ($"Running and approved. Next, its Claude account: Settings → {name} → Model and desks.", true);
        }
        catch (HubRefusedException ex)
        {
            return ($"Delta turned it down: {ex.Message}", false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or InvalidOperationException)
        {
            return ($"This window can't reach Delta: {ex.Message}", false);
        }
    }

    /// <summary>Off the window's thread; what went wrong, for the person, or null.</summary>
    private static Task<string?> Try(Func<Task<string?>> work) => Task.Run(async () =>
    {
        try
        {
            return await work();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or Win32Exception or CryptographicException)
        {
            return $"That didn't work: {ex.Message}";
        }
    });

    private static Task<string?> Try(Action work) => Try(() =>
    {
        work();
        return Task.FromResult<string?>(null);
    });

    private void Tell(string? problem)
    {
        if (problem is not null)
        {
            MessageBox.Show(this, problem, Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    // ---- the window's parts ----------------------------------------------------------------------------------------------

    private void Clear()
    {
        _refresh = null;
        AcceptButton = null;
        foreach (var control in _page.Controls.Cast<Control>().ToList())
        {
            control.Dispose();
        }
    }

    private int Wide => _page.ClientSize.Width - _page.Padding.Horizontal - SystemInformation.VerticalScrollBarWidth;

    private Label Say(string text, float size = 10.5f, bool bold = false, Color? color = null, string family = "Segoe UI")
    {
        var label = new Label
        {
            Text = text, AutoSize = true, MaximumSize = new Size(Wide, 0), ForeColor = color ?? Ink, Margin = new Padding(0, 0, 0, LogicalToDeviceUnits(10)),
            Font = new Font(family, size, bold ? FontStyle.Bold : FontStyle.Regular), UseMnemonic = false,
        };
        _page.Controls.Add(label);
        return label;
    }

    private TextBox Field(string title, string value, string hint = "")
    {
        Say(title, 9.5f, bold: true).Margin = new Padding(0, LogicalToDeviceUnits(6), 0, LogicalToDeviceUnits(4));
        var box = new TextBox
        {
            Text = value, PlaceholderText = hint, Width = Wide, BackColor = Surface, ForeColor = Ink, BorderStyle = BorderStyle.FixedSingle, AccessibleName = title,
            Font = new Font("Segoe UI", 12), Margin = new Padding(0, 0, 0, LogicalToDeviceUnits(8)),
        };
        _page.Controls.Add(box);
        return box;
    }

    private Button Button(string text, bool primary = false)
    {
        var button = new Button
        {
            Text = text, AutoSize = true, FlatStyle = FlatStyle.Flat, BackColor = primary ? Act : Surface, ForeColor = primary ? Ground : Ink,
            Font = new Font("Segoe UI", 10.5f, primary ? FontStyle.Bold : FontStyle.Regular), UseMnemonic = false,
            Padding = new Padding(LogicalToDeviceUnits(10), LogicalToDeviceUnits(4), LogicalToDeviceUnits(10), LogicalToDeviceUnits(4)),
            Margin = new Padding(0, LogicalToDeviceUnits(6), 0, LogicalToDeviceUnits(10)),
        };
        button.FlatAppearance.BorderSize = 0;
        _page.Controls.Add(button);
        return button;
    }
}
