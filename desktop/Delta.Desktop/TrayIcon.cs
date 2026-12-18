using Microsoft.Win32;

namespace Delta.Desktop;

/// <summary>Delta by the clock: the smallest of its shapes, so you can see what it's doing with the corner empty.</summary>
internal sealed class TrayIcon : IDisposable
{
    private readonly NotifyIcon _icon;
    private IntPtr _drawn;

    public TrayIcon(ContextMenuStrip menu)
    {
        _icon = new NotifyIcon
        {
            Text = "Delta",
            Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath!),
            ContextMenuStrip = menu,
            Visible = true,
        };
        _icon.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
            {
                Clicked?.Invoke();
            }
        };
        _icon.BalloonTipClicked += (_, _) => NoticeClicked?.Invoke();
    }

    public event Action? Clicked;
    public event Action? NoticeClicked;

    public static bool LightTaskbar =>
        Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "SystemUsesLightTheme", 0) is 1;

    public void Draw(byte[] png)
    {
        using var stream = new MemoryStream(png);
        using var picture = new Bitmap(stream);
        var next = picture.GetHicon();
        _icon.Icon = Icon.FromHandle(next);
        if (_drawn != IntPtr.Zero)
        {
            Native.DestroyIcon(_drawn);
        }
        _drawn = next;
    }

    public void Say(string state) => _icon.Text = state.Length == 0 ? "Delta" : $"Delta: {state}";

    public void Tell(string text) => _icon.ShowBalloonTip(8000, "Delta", text, ToolTipIcon.None);

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
        if (_drawn != IntPtr.Zero)
        {
            Native.DestroyIcon(_drawn);
        }
    }
}

/// <summary>Starting with Windows: this person's Run list, where Task Manager's Startup page shows it too.</summary>
internal static class StartUp
{
    private const string Run = @"Software\Microsoft\Windows\CurrentVersion\Run", Name = "Delta";

    public static bool On
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(Run);
            return key?.GetValue(Name) is string;
        }
        set
        {
            using var key = Registry.CurrentUser.CreateSubKey(Run);
            if (value)
            {
                key.SetValue(Name, $"\"{Environment.ProcessPath}\" --start");
            }
            else
            {
                key.DeleteValue(Name, throwOnMissingValue: false);
            }
        }
    }

    /// <summary>The program may have been moved: start the one that's running now.</summary>
    public static void Refresh()
    {
        if (On)
        {
            On = true;
        }
    }
}
