using System.Runtime.InteropServices;

namespace Delta.Desktop;

internal static partial class Native
{
    public const uint ShownInCapture = 0, HiddenFromCapture = 0x11;

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool RegisterHotKey(IntPtr window, int id, uint modifiers, uint key);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool UnregisterHotKey(IntPtr window, int id);

    /// <summary>Keeps a window out of screenshots and shared screens, while you still see it.</summary>
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool SetWindowDisplayAffinity(IntPtr window, uint affinity);

    [LibraryImport("user32.dll")]
    public static partial int SetWindowRgn(IntPtr window, IntPtr region, [MarshalAs(UnmanagedType.Bool)] bool redraw);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);

    /// <summary>
    /// Back on top of everything, without moving, sizing or taking the keyboard. Windows lets an ordinary window that's
    /// brought forward cover a topmost one that never takes the keyboard (Firefox did), so Delta says so again now and then.
    /// </summary>
    public static void OnTop(IntPtr window) => SetWindowPos(window, new IntPtr(-1), 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010);  // HWND_TOPMOST; NOSIZE | NOMOVE | NOACTIVATE

    [LibraryImport("gdi32.dll")]
    public static partial IntPtr CreateEllipticRgn(int left, int top, int right, int bottom);

    [LibraryImport("user32.dll")]
    private static partial short GetAsyncKeyState(int key);

    [LibraryImport("user32.dll")]
    private static partial int GetSystemMetrics(int index);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool DestroyIcon(IntPtr icon);

    [LibraryImport("dwmapi.dll")]
    public static partial int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

    [LibraryImport("shell32.dll")]
    private static partial int SHQueryUserNotificationState(out int state);

    [LibraryImport("user32.dll")]
    private static partial IntPtr GetForegroundWindow();

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetForegroundWindow(IntPtr window);

    [LibraryImport("user32.dll")]
    private static partial uint GetWindowThreadProcessId(IntPtr window, IntPtr process);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AttachThreadInput(uint from, uint to, [MarshalAs(UnmanagedType.Bool)] bool attach);

    [LibraryImport("kernel32.dll")]
    private static partial uint GetCurrentThreadId();

    /// <summary>
    /// Gives a window the keyboard. Windows only lets the program you just clicked do that, and a click on Delta lands in
    /// WebView2's process, not this one: then it goes by way of the window that has the keyboard now.
    /// </summary>
    public static void TakeKeyboard(IntPtr window)
    {
        if (SetForegroundWindow(window) && GetForegroundWindow() == window)
        {
            return;
        }
        uint other = GetWindowThreadProcessId(GetForegroundWindow(), IntPtr.Zero), own = GetCurrentThreadId();
        if (other == 0 || other == own || !AttachThreadInput(own, other, true))
        {
            return;
        }
        SetForegroundWindow(window);
        AttachThreadInput(own, other, false);
    }

    /// <summary>The main mouse button is down (the right one, if you swapped them).</summary>
    public static bool MainButtonDown => (GetAsyncKeyState(GetSystemMetrics(23) != 0 ? 2 : 1) & 0x8000) != 0;

    /// <summary>A game, a full-screen video or a presentation has the screen.</summary>
    public static bool SomethingFullScreen => SHQueryUserNotificationState(out var state) == 0 && state is 2 or 3 or 4;
}
