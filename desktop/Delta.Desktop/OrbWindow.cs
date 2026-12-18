using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace Delta.Desktop;

/// <summary>
/// Delta on the desktop: a round window with nothing behind it, above the others, that never takes the keyboard. The page in
/// it (web/orb.html) draws Delta's shapes; this moves it, and passes on clicks. The window's round edge is also where the
/// mouse reaches it, so its corners don't block what's underneath.
/// </summary>
internal sealed class OrbWindow : Form
{
    /// <summary>Across, at 100% scaling.</summary>
    public const int Size100 = 132;
    private const int Margin100 = 12;

    private const int WS_EX_TOPMOST = 0x8, WS_EX_TOOLWINDOW = 0x80, WS_EX_NOACTIVATE = 0x08000000, WS_EX_NOREDIRECTIONBITMAP = 0x00200000;

    private readonly SettingsStore _settings;
    private readonly WebView2 _web = new() { Dock = DockStyle.Fill, DefaultBackgroundColor = Color.Transparent };
    private readonly System.Windows.Forms.Timer _tick = new() { Interval = 60 };
    private Point? _grab;
    private Point _lastLook;
    private string _state = "rest";
    private bool _loaded;

    public OrbWindow(SettingsStore settings)
    {
        _settings = settings;
        Text = "Delta";
        FormBorderStyle = FormBorderStyle.None;
        AutoScaleMode = AutoScaleMode.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        Controls.Add(_web);
        _tick.Tick += (_, _) => Tick();
    }

    public event Action? Clicked;
    public event Action<Point>? MenuWanted;

    /// <summary>The taskbar icon, drawn by the page: a PNG.</summary>
    public event Action<byte[]>? IconDrawn;

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var p = base.CreateParams;
            p.ExStyle |= WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_NOREDIRECTIONBITMAP;
            return p;
        }
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        // Nothing: that's what is behind Delta.
    }

    public async Task LoadAsync(CoreWebView2Environment environment)
    {
        _ = Handle;
        Place();
        await _web.EnsureCoreWebView2Async(environment);
        var web = _web.CoreWebView2;
        web.Settings.AreDefaultContextMenusEnabled = false;
        web.Settings.AreDevToolsEnabled = false;
        web.Settings.IsZoomControlEnabled = false;
        web.Settings.IsStatusBarEnabled = false;
        web.Settings.AreBrowserAcceleratorKeysEnabled = false;
        LocalPages.Serve(web);
        web.NavigationStarting += (_, e) => e.Cancel = !DeltaAddress.SamePlace(e.Uri, LocalPages.Address);
        web.NewWindowRequested += (_, e) => e.Handled = true;
        web.WebMessageReceived += (_, e) => Received(e.WebMessageAsJson);
        web.ProcessFailed += (_, e) =>
        {
            Log.Write($"Delta's page stopped: {e.ProcessFailedKind}");
            if (e.ProcessFailedKind == CoreWebView2ProcessFailedKind.RenderProcessExited)
            {
                web.Reload();
            }
        };
        web.Navigate(LocalPages.Address + "/orb.html");
    }

    private void Received(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var m = doc.RootElement;
        switch (m.GetProperty("type").GetString())
        {
            case "loaded":
                _loaded = true;
                Apply();
                Send(new { type = "state", state = _state });
                Send(new { type = "visible", on = Visible });
                break;
            case "click": Clicked?.Invoke(); break;
            case "menu": MenuWanted?.Invoke(Cursor.Position); break;
            case "grab":
                _grab = new Point(Cursor.Position.X - Left, Cursor.Position.Y - Top);
                Watch();
                break;
            case "icon": IconDrawn?.Invoke(Convert.FromBase64String(m.GetProperty("png").GetString()!)); break;
        }
    }

    // ---- what it shows ------------------------------------------------------------------------------------

    public void ShowState(string state)
    {
        if (_state == state)
        {
            return;
        }
        _state = state;
        Send(new { type = "state", state });
        Watch();
    }

    public void ShowLevel(double value) => Send(new { type = "level", value });

    /// <summary>The settings that change how it's drawn.</summary>
    public void Apply()
    {
        var s = _settings.Current;
        Send(new
        {
            type = "settings",
            background = s.Background,
            move = s.AlwaysMove,
            lightTaskbar = TrayIcon.LightTaskbar,
            icon = SystemInformation.SmallIconSize.Width,
        });
        Native.SetWindowDisplayAffinity(Handle, s.HideFromSharing ? Native.HiddenFromCapture : Native.ShownInCapture);
    }

    private void Send(object message)
    {
        if (_loaded)
        {
            _web.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(message));
        }
    }

    // ---- where it is ------------------------------------------------------------------------------------------

    public void Place()
    {
        var s = _settings.Current;
        Point? middle = s is { X: { } x, Y: { } y } ? new Point(x, y) : null;
        var screen = middle is { } m ? Screen.FromPoint(m) : Screen.PrimaryScreen ?? Screen.AllScreens[0];
        Bounds = Placement.Corner(middle, LogicalToDeviceUnits(Size100), screen.WorkingArea, LogicalToDeviceUnits(Margin100));
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        if (_grab is null)
        {
            Place();
        }
    }

    protected override void OnSizeChanged(EventArgs e)
    {
        base.OnSizeChanged(e);
        // Windows owns the region from here on.
        _ = Native.SetWindowRgn(Handle, Native.CreateEllipticRgn(0, 0, Width + 1, Height + 1), true);
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        Send(new { type = "visible", on = Visible });
        Watch();
    }

    /// <summary>Follows the mouse only while it's dragged, or while Delta is looking at you.</summary>
    private void Watch()
    {
        _tick.Interval = _grab is null ? 60 : 10;
        _tick.Enabled = Visible && (_grab is not null || _state == "ready");
    }

    private void Tick()
    {
        var mouse = Cursor.Position;
        if (_grab is { } grab)
        {
            if (Native.MainButtonDown)
            {
                Location = new Point(mouse.X - grab.X, mouse.Y - grab.Y);
                return;
            }
            _grab = null;
            _settings.Change(s => s with { X = Left + Width / 2, Y = Top + Height / 2 });
            Place();  // back on the screen, if it was left half off it
            Watch();
            return;
        }
        if (mouse == _lastLook)
        {
            return;
        }
        _lastLook = mouse;
        Send(new { type = "look", x = (mouse.X - Left - Width / 2) / (double)Width, y = (mouse.Y - Top - Height / 2) / (double)Height });
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _tick.Dispose();
            _web.Dispose();
        }
        base.Dispose(disposing);
    }
}
