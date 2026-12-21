using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;

namespace Delta.Desktop;

/// <summary>The app: Delta in the corner, its panel, the icon by the clock and the shortcut, and what each shows.</summary>
internal sealed class DesktopApp : ApplicationContext
{
    private readonly SettingsStore _settings;
    private readonly DeltaLink _link;
    private readonly FocusMonitor _focus;
    private readonly OrbWindow _orb;
    private readonly PanelWindow _panel;
    private readonly MainWindow _window;
    private readonly ContextMenuStrip _menu = new();
    private readonly TrayIcon _tray;
    private readonly GlobalShortcut _shortcut = new();
    private readonly System.Windows.Forms.Timer _screen = new() { Interval = 2000 };
    private readonly RegisteredWaitHandle _calls;
    private readonly Updater _updater;
    private readonly CancellationTokenSource _ending = new();
    private string? _updated;
    private string _doing = "ready";
    private bool _fullScreen, _shortcutTaken, _toldReady;

    /// <param name="updated">The version this is, when an update just started it: it stays once it reaches Delta.</param>
    public DesktopApp(SettingsStore settings, WaitHandle called, bool quiet, string? updated = null)
    {
        _settings = settings;
        _updated = updated;
        _link = new DeltaLink(settings);
        _focus = new FocusMonitor(settings, _link);
        _updater = new Updater(settings, () => _link.Http);
        if (updated is null)
        {
            Updater.Tidy();
        }
        _orb = new OrbWindow(settings);
        _panel = new PanelWindow(settings);
        _window = new MainWindow(settings);
        _ = _orb.Handle;  // made on this thread, so BeginInvoke works from the start
        _tray = new TrayIcon(_menu);
        FillMenu();

        _orb.Clicked += Toggle;
        _orb.MenuWanted += at => _menu.Show(at);
        _orb.IconDrawn += _tray.Draw;
        _tray.Clicked += Toggle;
        _tray.NoticeClicked += OpenSettings;
        _shortcut.Pressed += ToggleByKey;
        _panel.View.Told += (m, fromDelta) => Told(_panel.View, m, fromDelta);
        _window.View.Told += (m, fromDelta) => Told(_window.View, m, fromDelta);
        _window.Activated += (_, _) => { if (_panel.Visible) SendAway(); };  // the window has it all: the panel doesn't stay over it
        _panel.CloseWanted += SendAway;
        _panel.View.Failed += () =>
        {
            _panel.View.ShowLocal("offline");
            Refresh();
            _link.CheckNow();
        };
        _window.View.Failed += () =>
        {
            _window.View.ShowLocal("offline");
            _link.CheckNow();
        };
        _link.Changed += LinkChanged;
        _updater.Changed += () => _orb.BeginInvoke(UpdateChanged);
        _link.Reached += () =>
        {
            if (_updated is { } version)
            {
                Updater.Confirm(version);
                _updated = null;
            }
            _ = _updater.MaybeCheckAsync(_ending.Token, _link.LatestDesktopVersion);
            foreach (var view in new[] { _panel.View, _window.View }.Where(v => v.Page is "offline" or "refused"))
            {
                ShowRightPage(view);
            }
            Refresh();
        };
        _screen.Tick += (_, _) => LookAround();
        SystemEvents.DisplaySettingsChanged += OnDisplay;
        SystemEvents.UserPreferenceChanged += OnPreference;
        SystemEvents.PowerModeChanged += OnPower;
        _calls = ThreadPool.RegisterWaitForSingleObject(called, (_, _) => _orb.BeginInvoke(() => OpenWindow(null)), null, Timeout.Infinite, executeOnlyOnce: false);

        StartUp.Refresh();
        _orb.BeginInvoke(() => _ = StartAsync(quiet));  // once the message loop runs, which the pages need
    }

    private async Task StartAsync(bool quiet)
    {
        try
        {
            _shortcutTaken = !_shortcut.Use(_settings.Current.Shortcut);
            CoreWebView2EnvironmentOptions? options = null;
#if DEBUG
            // For trying it out: a microphone that plays a file, a way to look at the pages (docs/desktop.md).
            options = new(Environment.GetEnvironmentVariable("DELTA_DESKTOP_BROWSER"));
#endif
            var environment = await CoreWebView2Environment.CreateAsync(null, Path.Combine(AppFolder.Path, "web"), options);
            await _orb.LoadAsync(environment);
            await _panel.LoadAsync(environment);
            await _window.LoadAsync(environment);
            _orb.Apply();
            _panel.Apply();
            _window.Apply();
            _screen.Start();
            _link.Start();
            _focus.Start();
            ShowRightPage(_panel.View);
            Refresh();
            // Started by you: Delta's window. Started with Windows: only the orb, unless there's pairing to do.
            if (!quiet)
            {
                OpenWindow(null);
            }
            else if (_settings.Token is null)
            {
                Summon();
            }
            if (_shortcutTaken)
            {
                _tray.Tell($"Another program is using {_settings.Current.Shortcut}. Pick another shortcut in Delta's settings.");
            }
        }
        catch (WebView2RuntimeNotFoundException)
        {
            MessageBox.Show("Delta needs Microsoft Edge WebView2, which comes with Windows 11 and is missing here. Get the Evergreen version from Microsoft's website, then start Delta again.", "Delta");
            ExitThread();
        }
        catch (Exception e)
        {
            Log.Write(e);
            MessageBox.Show($"Delta couldn't start: {e.Message}", "Delta");
            ExitThread();
        }
    }

    // ---- calling it, and sending it away ----------------------------------------------------------------------

    /// <summary>A click on Delta or its icon: opens the panel, or closes it.</summary>
    private void Toggle()
    {
        if (_panel.Visible)
        {
            SendAway();
        }
        else
        {
            Summon();
        }
    }

    /// <summary>The shortcut does the same, except that with the panel open and you typing somewhere else, it takes you back to it.</summary>
    private void ToggleByKey()
    {
        if (_panel.Visible && Form.ActiveForm != _panel)
        {
            Summon();
        }
        else
        {
            Toggle();
        }
    }

    private void Summon()
    {
        if (!_panel.View.Ready)
        {
            return;
        }
        ShowOrb(true);
        _panel.Open(_orb.Bounds);
        Refresh();
    }

    private void SendAway()
    {
        _panel.Away();
        if (_panel.View.Page != DeltaView.Delta)
        {
            ShowRightPage(_panel.View);  // called again, it's there to talk to
        }
        Refresh();
    }

    /// <summary>This computer's settings, in Delta's window.</summary>
    private void OpenSettings() => OpenWindow(null, settings: true);

    /// <summary>Delta's window, at one of the website's pages ("#packages"), or at this computer's settings.</summary>
    private void OpenWindow(string? page, bool settings = false)
    {
        if (!_window.View.Ready)
        {
            return;
        }
        if (_panel.Visible)
        {
            SendAway();  // the window has it all
        }
        if (settings && _settings.Token is not null)
        {
            _window.View.ShowLocal("settings");
        }
        else
        {
            ShowRightPage(_window.View, page);
        }
        _window.Open();
    }

    // ---- what Delta is doing -------------------------------------------------------------------------------------

    /// <summary>Everything that decides what's shown, in one place.</summary>
    private void Refresh()
    {
        var state = _settings.Token is null ? "ready"
            : _link.State is LinkState.Offline or LinkState.Refused || _panel.View.Page is "offline" or "refused" ? "offline"
            : _doing == "ready" && !_panel.Visible ? "rest"
            : _doing;
        _orb.ShowState(state);
        _tray.Say(state switch
        {
            "listening" => "listening",
            "thinking" => "thinking",
            "speaking" => "answering",
            "done" => "done",
            "needs" => "waiting for you",
            "offline" => _link.State == LinkState.Refused ? "this computer isn't paired any more" : "can't be reached",
            _ => "",
        });
        ShowOrb(_panel.Visible || _settings.Current.StayInCorner && !_fullScreen);
    }

    private void ShowOrb(bool show)
    {
        if (show && !_orb.Visible)
        {
            _orb.Place();
            _orb.Show();
            Native.OnTop(_orb.Handle);
        }
        else if (show)
        {
            Native.OnTop(_orb.Handle);
        }
        else if (!show && _orb.Visible)
        {
            _orb.Hide();
        }
    }

    /// <summary>Out of the way of a game, a film or a presentation, unless you're talking to it.</summary>
    private void LookAround()
    {
        UpdateWhenIdle();
        var full = Native.SomethingFullScreen;
        if (full != _fullScreen)
        {
            _fullScreen = full;
            Refresh();
        }
        else if (_orb.Visible)
        {
            Native.OnTop(_orb.Handle);  // still above the others, whatever came forward since
        }
    }

    // ---- updates ----------------------------------------------------------------------------------------------------------

    private void UpdateChanged()
    {
        FillMenu();
        SendSettings();
        // Where Windows has to ask first (Delta.exe in Program Files, say), it isn't done by itself: you're told, and say when.
        var admin = Updater.NeedsAdmin;
        if (_updater.Ready is { } ready && (_settings.Current.Updates == "ask" || _settings.Current.Updates == "auto" && admin) && !_toldReady)
        {
            _toldReady = true;
            _tray.Tell(admin
                ? $"Delta {ready.Manifest.Version} is ready. Update from Delta's menu, or its settings: Windows will ask to let it change {Path.GetDirectoryName(Environment.ProcessPath)}."
                : $"Delta {ready.Manifest.Version} is ready. Update from Delta's menu, or its settings.");
        }
    }

    /// <summary>
    /// Set to update by itself: once a build is ready and Delta isn't in use (no panel, nothing going on), and Windows needn't
    /// ask (an administrator prompt out of nowhere is one to say no to).
    /// </summary>
    private void UpdateWhenIdle()
    {
        if (_updater.Ready is not null && _settings.Current.Updates == "auto" && !_panel.Visible && !_window.Visible && _doing == "ready" && !_fullScreen && !Updater.NeedsAdmin)
        {
            UpdateNow();
        }
    }

    private void UpdateNow()
    {
        if (_updater.Apply())
        {
            ExitThread();
        }
    }

    private void LinkChanged()
    {
        // Lost with a chat open: it stays, since it waits for its answer by itself and says so.
        if (_link.State == LinkState.Refused)
        {
            _doing = "ready";
            _panel.View.ShowLocal("refused");
            if (_window.View.Page != "")
            {
                _window.View.ShowLocal("refused");
            }
        }
        Refresh();
    }

    /// <summary>Delta's page (at <paramref name="page"/>, in the window), or the one that says why not.</summary>
    private void ShowRightPage(DeltaView view, string? page = null)
    {
        if (_settings.Token is null)
        {
            view.ShowLocal("pair");
        }
        else if (_link.State == LinkState.Refused)
        {
            view.ShowLocal("refused");
        }
        else
        {
            view.ShowDelta(page);
        }
    }

    // ---- what the pages say ------------------------------------------------------------------------------------------

    /// <param name="view">The panel's page or the window's.</param>
    /// <param name="fromDelta">Delta's page said it (true), or one of the app's.</param>
    private void Told(DeltaView view, JsonElement m, bool fromDelta)
    {
        var fromPanel = view == _panel.View;
        switch (m.GetProperty("type").GetString())
        {
            case "close":
                if (fromPanel)
                {
                    SendAway();
                }
                else
                {
                    _window.Hide();
                }
                return;
            case "website": OpenWindow(Text(m, "page")); return;  // a page of Delta's: in its window
            case "browser": DeltaView.OpenOutside(_settings.Current.Address + "/" + (DeltaView.WebsitePage(Text(m, "page")) ?? "")); return;
            case "settings": OpenSettings(); return;
        }
        if (!fromDelta)
        {
            ToldLocal(view, m);
            return;
        }
        switch (m.GetProperty("type").GetString())
        {
            case "loaded":
                view.Send(new { type = "app", settings = true });  // its settings button: this app opens them
                if (fromPanel && _panel.Visible)
                {
                    view.Send(new { type = "shown" });
                }
                break;
            case "state" when fromPanel:
                _doing = Text(m, "state") is "listening" or "thinking" or "speaking" or "done" or "needs" or "offline" ? Text(m, "state")! : "ready";
                Refresh();
                break;
            case "level" when fromPanel && m.TryGetProperty("value", out var level) && level.ValueKind == JsonValueKind.Number: _orb.ShowLevel(level.GetDouble()); break;
            case "unpaired": _link.Refused(); break;
        }
    }

    /// <summary>Only the app's own pages may pair, or change how the app behaves.</summary>
    private async void ToldLocal(DeltaView view, JsonElement m)
    {
        try
        {
            switch (m.GetProperty("type").GetString())
            {
                case "loaded": SendSettings(); break;
                case "retry":
                    ShowRightPage(view);
                    _link.CheckNow();
                    break;
                case "back": ShowRightPage(view, view == _window.View ? "#settings" : null); break;
                case "repair": view.ShowLocal("pair"); break;
                case "pair":
                    var problem = await _link.PairAsync(Text(m, "address") ?? "", Text(m, "code") ?? "", Environment.MachineName);
                    if (problem is not null)
                    {
                        view.Send(new { type = "pairing", problem });
                        break;
                    }
                    _doing = "ready";
                    ShowRightPage(_panel.View);
                    if (_window.View.Page != "")
                    {
                        ShowRightPage(_window.View);
                    }
                    Refresh();
                    break;
                case "unpair":
                    _doing = "ready";
                    _panel.View.ShowLocal("pair");
                    if (_window.View.Page != "")
                    {
                        _window.View.ShowLocal("pair");
                    }
                    await _link.UnpairAsync();
                    Refresh();
                    break;
                case "change": Change(Text(m, "name"), m.TryGetProperty("on", out var on) && on.ValueKind == JsonValueKind.True, Text(m, "value") ?? ""); break;
            }
        }
        catch (Exception e)
        {
            Log.Write(e);
        }
    }

    private void Change(string? name, bool on, string value)
    {
        string? problem = null;
        switch (name)
        {
            case "corner": _settings.Change(s => s with { StayInCorner = on }); break;
            case "background": _settings.Change(s => s with { Background = on }); break;
            case "sharing": _settings.Change(s => s with { HideFromSharing = on }); break;
            case "move": _settings.Change(s => s with { AlwaysMove = on }); break;
            case "startup": StartUp.On = on; break;
            case "updates" when value is "auto" or "ask" or "off":
                _settings.Change(s => s with { Updates = value });
                _toldReady = false;
                break;
            case "update-now": UpdateNow(); return;
            case "update-check": _ = _updater.CheckAsync(_ending.Token); break;
            case "shortcut":
                if (_shortcut.Use(value))
                {
                    _settings.Change(s => s with { Shortcut = value });
                    _shortcutTaken = false;
                }
                else
                {
                    problem = Shortcut.Parse(value) is null ? "Use Ctrl, Alt or the Windows key with another key." : $"Another program is using {value}.";
                    _shortcutTaken = !_shortcut.Use(_settings.Current.Shortcut);
                }
                FillMenu();
                break;
        }
        _orb.Apply();
        _panel.Apply();
        _window.Apply();
        Refresh();
        SendSettings(problem);
    }

    private void SendSettings(string? problem = null)
    {
        var s = _settings.Current;
        var message = new
        {
            type = "settings",
            address = s.Address,
            name = s.DeviceName.Length > 0 ? s.DeviceName : Environment.MachineName,
            paired = _settings.Token is not null,
            shortcut = s.Shortcut,
            shortcutProblem = problem ?? (_shortcutTaken ? $"Another program is using {s.Shortcut}." : null),
            corner = s.StayInCorner,
            background = s.Background,
            sharing = s.HideFromSharing,
            move = s.AlwaysMove,
            startup = StartUp.On,
            version = Application.ProductVersion.Split('+')[0],
            updates = s.Updates,
            updateReady = _updater.Ready?.Manifest.Version,
            updateProblem = _updater.Problem,
            updateChecked = _updater.Checked?.ToLocalTime().ToString("h:mm tt"),
        };
        _panel.View.Send(message);
        _window.View.Send(message);
    }

    private static string? Text(JsonElement m, string name) =>
        m.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    // ---- the menu ----------------------------------------------------------------------------------------------------

    private void FillMenu()
    {
        _menu.Items.Clear();
        _menu.Items.Add(new ToolStripMenuItem("Open Delta", null, (_, _) => Summon()) { ShortcutKeyDisplayString = _settings.Current.Shortcut });
        _menu.Items.Add("Talk", null, (_, _) =>
        {
            ShowRightPage(_panel.View);
            Summon();
            _panel.View.Talk();
        });
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add("Delta's window", null, (_, _) => OpenWindow(null));
        _menu.Items.Add("Settings", null, (_, _) => OpenSettings());
        if (_updater.Ready is { } ready)
        {
            _menu.Items.Add($"Update to {ready.Manifest.Version}", null, (_, _) => UpdateNow());
        }
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add("Quit", null, (_, _) => ExitThread());
    }

    // ---- Windows ---------------------------------------------------------------------------------------------------------

    private void OnDisplay(object? sender, EventArgs e) => _orb.BeginInvoke(_orb.Place);

    private void OnPreference(object? sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category is UserPreferenceCategory.General or UserPreferenceCategory.VisualStyle)
        {
            _orb.BeginInvoke(_orb.Apply);
        }
    }

    private void OnPower(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume)
        {
            _link.CheckNow();
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _ending.Cancel();
            SystemEvents.DisplaySettingsChanged -= OnDisplay;
            SystemEvents.UserPreferenceChanged -= OnPreference;
            SystemEvents.PowerModeChanged -= OnPower;
            _calls.Unregister(null);
            _screen.Dispose();
            _shortcut.Dispose();
            _focus.Dispose();
            _link.Dispose();
            _tray.Dispose();
            _panel.Dispose();
            _window.Dispose();
            _orb.Dispose();
            _menu.Dispose();
        }
        base.Dispose(disposing);
    }
}
