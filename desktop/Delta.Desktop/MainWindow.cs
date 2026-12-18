using System.Runtime.InteropServices;
using Microsoft.Web.WebView2.Core;

namespace Delta.Desktop;

/// <summary>
/// Delta's window: all of Delta, as on its website (Today, Chat, Loops, Trips, Money, Settings…), signed in as this computer,
/// and this computer's own settings. A window like any other: in the taskbar and Alt+Tab, where you left it, the size you
/// left it. Closing it keeps Delta running (the orb, the panel, the shortcut).
/// </summary>
internal sealed class MainWindow : Form
{
    private static readonly Color Ground = Color.FromArgb(0x0c, 0x10, 0x24);
    private static readonly Size Default100 = new(1180, 800), Smallest100 = new(560, 480);

    private readonly SettingsStore _settings;
    private bool _placed;

    public MainWindow(SettingsStore settings)
    {
        _settings = settings;
        View = new DeltaView(settings, "/", window: true, () => Visible && WindowState != FormWindowState.Minimized);
        Text = "Delta";
        BackColor = Ground;
        Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath!);
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;
        Controls.Add(View.Control);
    }

    /// <summary>Its page: Delta's website, or one of the app's (this computer's settings, pairing, "can't reach Delta").</summary>
    public DeltaView View { get; }

    public async Task LoadAsync(CoreWebView2Environment environment)
    {
        _ = Handle;
        var dark = 1;
        _ = Native.DwmSetWindowAttribute(Handle, 20, ref dark, sizeof(int));  // a dark title bar, as Delta is
        MinimumSize = LogicalToDeviceUnits(Smallest100);
        await View.LoadAsync(environment);
    }

    /// <summary>Shows it (where it was), in front, with the keyboard.</summary>
    public void Open()
    {
        if (!_placed)
        {
            Place();
            _placed = true;
        }
        if (!Visible)
        {
            Show();
        }
        if (WindowState == FormWindowState.Minimized)
        {
            WindowState = _settings.Current.WindowMaximized ? FormWindowState.Maximized : FormWindowState.Normal;
        }
        Activate();
        Native.TakeKeyboard(Handle);
        View.Control.Focus();
    }

    /// <summary>Where you left it, if that's still on a screen; else in the middle of the main one.</summary>
    private void Place()
    {
        var s = _settings.Current;
        var saved = s.WindowWidth > 0 ? new Rectangle(s.WindowX, s.WindowY, s.WindowWidth, s.WindowHeight) : Rectangle.Empty;
        if (saved != Rectangle.Empty && Screen.AllScreens.Any(screen => screen.WorkingArea.IntersectsWith(saved)
                && Rectangle.Intersect(screen.WorkingArea, saved).Width >= 200 && Rectangle.Intersect(screen.WorkingArea, saved).Height >= 100))
        {
            Bounds = saved;
        }
        else
        {
            var area = Screen.PrimaryScreen!.WorkingArea;
            var size = LogicalToDeviceUnits(Default100);
            size = new Size(Math.Min(size.Width, area.Width - 40), Math.Min(size.Height, area.Height - 40));
            Bounds = new Rectangle(area.Left + (area.Width - size.Width) / 2, area.Top + (area.Height - size.Height) / 2, size.Width, size.Height);
        }
        if (s.WindowMaximized)
        {
            WindowState = FormWindowState.Maximized;
        }
    }

    private void Remember()
    {
        var normal = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
        if (normal.Width <= 0 || WindowState == FormWindowState.Minimized && RestoreBounds.Width <= 0)
        {
            return;
        }
        var maximized = WindowState == FormWindowState.Maximized;
        var s = _settings.Current;
        if (s.WindowX != normal.X || s.WindowY != normal.Y || s.WindowWidth != normal.Width || s.WindowHeight != normal.Height || s.WindowMaximized != maximized)
        {
            _settings.Change(c => c with { WindowX = normal.X, WindowY = normal.Y, WindowWidth = normal.Width, WindowHeight = normal.Height, WindowMaximized = maximized });
        }
    }

    /// <summary>
    /// Whether screen sharing and screenshots see it: set only while it's on screen (Windows drew the edge of a hidden one
    /// when it changed), and again each time it shows.
    /// </summary>
    public void Apply()
    {
        if (Visible)
        {
            Native.SetWindowDisplayAffinity(Handle, _settings.Current.HideFromSharing ? Native.HiddenFromCapture : Native.ShownInCapture);
        }
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        Apply();
    }

    protected override void OnResizeEnd(EventArgs e)
    {
        base.OnResizeEnd(e);
        Remember();
    }

    protected override void OnSizeChanged(EventArgs e)
    {
        base.OnSizeChanged(e);
        if (_placed && Visible && WindowState != FormWindowState.Minimized)
        {
            Remember();  // maximized or restored
        }
    }

    /// <summary>Closing it only hides it: Delta goes on (the orb, the panel). Quit is in Delta's menu.</summary>
    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            Remember();
            Hide();
        }
        base.OnFormClosing(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            View.Dispose();
        }
        base.Dispose(disposing);
    }
}
