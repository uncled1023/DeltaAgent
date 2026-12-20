namespace Delta.Desktop;

/// <summary>A key combination, written as people do ("Ctrl+Alt+Space").</summary>
internal readonly record struct Shortcut(Keys Key, bool Ctrl, bool Alt, bool Shift, bool Win)
{
    public static Shortcut? Parse(string text)
    {
        var (ctrl, alt, shift, win) = (false, false, false, false);
        Keys? key = null;
        foreach (var part in text.Split('+', StringSplitOptions.TrimEntries))
        {
            switch (part.ToLowerInvariant())
            {
                case "ctrl": ctrl = true; break;
                case "alt": alt = true; break;
                case "shift": shift = true; break;
                case "win": win = true; break;
                default:
                    if (key is not null || KeyFor(part) is not { } k)
                    {
                        return null;
                    }
                    key = k;
                    break;
            }
        }
        // Ctrl, Alt or Win has to be in it (Shift+D is just typing), except for the function keys.
        return key is { } found && (ctrl || alt || win || found is >= Keys.F1 and <= Keys.F24) ? new Shortcut(found, ctrl, alt, shift, win) : null;
    }

    private static Keys? KeyFor(string name) => name switch
    {
        [var c] when char.IsAsciiLetter(c) => Keys.A + (char.ToUpperInvariant(c) - 'A'),
        [var c] when char.IsAsciiDigit(c) => Keys.D0 + (c - '0'),
        _ => name.ToLowerInvariant() switch
        {
            "space" => Keys.Space,
            "enter" => Keys.Enter,
            "tab" => Keys.Tab,
            "insert" => Keys.Insert,
            "home" => Keys.Home,
            "end" => Keys.End,
            "pageup" => Keys.PageUp,
            "pagedown" => Keys.PageDown,
            "`" => Keys.Oemtilde,
            ['f', .. var n] when int.TryParse(n, out var i) && i is >= 1 and <= 24 => Keys.F1 + (i - 1),
            _ => null,
        },
    };
}

/// <summary>The shortcut that calls Delta from anywhere in Windows.</summary>
internal sealed class GlobalShortcut : NativeWindow, IDisposable
{
    private const int WM_HOTKEY = 0x0312, Id = 1;
    private const uint NoRepeat = 0x4000;
    private bool _set;

    public GlobalShortcut() => CreateHandle(new CreateParams { Caption = "Delta shortcut", Parent = new IntPtr(-3) });  // a message-only window

    public event Action? Pressed;

    /// <summary>False when it isn't a shortcut, or another program has it. The one from before stops either way.</summary>
    public bool Use(string text)
    {
        if (_set)
        {
            Native.UnregisterHotKey(Handle, Id);
            _set = false;
        }
        if (Shortcut.Parse(text) is not { } s)
        {
            return false;
        }
        var modifiers = (s.Alt ? 1u : 0) | (s.Ctrl ? 2u : 0) | (s.Shift ? 4u : 0) | (s.Win ? 8u : 0);
        return _set = Native.RegisterHotKey(Handle, Id, modifiers | NoRepeat, (uint)s.Key);
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_HOTKEY)
        {
            Pressed?.Invoke();
            return;
        }
        base.WndProc(ref m);
    }

    public void Dispose()
    {
        if (_set)
        {
            Native.UnregisterHotKey(Handle, Id);
        }
        DestroyHandle();
    }
}
