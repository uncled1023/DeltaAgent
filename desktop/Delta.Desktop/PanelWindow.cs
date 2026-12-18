using System.Runtime.InteropServices;
using Microsoft.Web.WebView2.Core;

namespace Delta.Desktop;

/// <summary>Where you ask, beside Delta: its chat (<see cref="DeltaView"/>), quick to call and put away. Delta's window has the rest.</summary>
internal sealed class PanelWindow : Form
{
    private const int Edge100 = 6, Gap100 = 4;
    private static readonly Color Ground = Color.FromArgb(0x0c, 0x10, 0x24);
    private static readonly Size Smallest100 = new(340, 360);

    private readonly SettingsStore _settings;

    public PanelWindow(SettingsStore settings)
    {
        _settings = settings;
        View = new DeltaView(settings, "/panel.html", window: false, () => Visible);
        Text = "Delta";
        BackColor = Ground;
        FormBorderStyle = FormBorderStyle.None;
        AutoScaleMode = AutoScaleMode.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        TopMost = true;
        Controls.Add(View.Control);
    }

    /// <summary>Its page: the chat (/panel.html), or one of the app's.</summary>
    public DeltaView View { get; }

    /// <summary>Alt+F4: send Delta away, don't end it.</summary>
    public event Action? CloseWanted;

    public async Task LoadAsync(CoreWebView2Environment environment)
    {
        _ = Handle;
        Padding = new Padding(LogicalToDeviceUnits(Edge100));
        Size = SavedSize;
        var round = 2;
        _ = Native.DwmSetWindowAttribute(Handle, 33, ref round, sizeof(int));  // rounded corners, with Windows' own shadow (Windows 11)
        await View.LoadAsync(environment);
    }

    // ---- the window ------------------------------------------------------------------------------------------------

    private Size SavedSize => LogicalToDeviceUnits(new Size(_settings.Current.PanelWidth, _settings.Current.PanelHeight));

    public void Open(Rectangle delta)
    {
        if (!Visible)
        {
            PutBeside(delta);
            Show();
            PutBeside(delta);  // on a screen with another scaling it has another size once it's there
        }
        Native.TakeKeyboard(Handle);
        View.Control.Focus();
        View.Send(new { type = "shown" });
    }

    private void PutBeside(Rectangle delta) =>
        Bounds = Placement.Beside(delta, SavedSize, Screen.FromRectangle(delta).WorkingArea, LogicalToDeviceUnits(Gap100));

    public void Away()
    {
        View.Send(new { type = "hidden" });
        Hide();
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

    /// <summary>After you resize it (or move it: then the size is the same).</summary>
    protected override void OnResizeEnd(EventArgs e)
    {
        base.OnResizeEnd(e);
        var size = new Size(Width * 96 / DeviceDpi, Height * 96 / DeviceDpi);
        if (size != new Size(_settings.Current.PanelWidth, _settings.Current.PanelHeight))
        {
            _settings.Change(s => s with { PanelWidth = size.Width, PanelHeight = size.Height });
        }
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        Padding = new Padding(LogicalToDeviceUnits(Edge100));
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            CloseWanted?.Invoke();
        }
        base.OnFormClosing(e);
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var p = base.CreateParams;
            p.ExStyle |= 0x80;  // not among the windows Alt+Tab shows
            return p;
        }
    }

    /// <summary>The thin edge around the page resizes the window.</summary>
    protected override void WndProc(ref Message m)
    {
        const int WM_NCHITTEST = 0x84, WM_GETMINMAXINFO = 0x24;
        if (m.Msg == WM_NCHITTEST)
        {
            var at = PointToClient(new Point(unchecked((short)(long)m.LParam), unchecked((short)((long)m.LParam >> 16))));
            var edge = LogicalToDeviceUnits(Edge100);
            var (column, row) = (at.X < edge * 2 ? 0 : at.X >= Width - edge * 2 ? 2 : 1, at.Y < edge * 2 ? 0 : at.Y >= Height - edge * 2 ? 2 : 1);
            var onEdge = at.X < edge || at.Y < edge || at.X >= Width - edge || at.Y >= Height - edge;
            int[,] hits = { { 13, 12, 14 }, { 10, 1, 11 }, { 16, 15, 17 } };
            m.Result = onEdge ? hits[row, column] : 1;
            return;
        }
        base.WndProc(ref m);
        if (m.Msg == WM_GETMINMAXINFO)
        {
            var least = LogicalToDeviceUnits(Smallest100);
            Marshal.WriteInt32(m.LParam, 24, least.Width);
            Marshal.WriteInt32(m.LParam, 28, least.Height);
        }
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
