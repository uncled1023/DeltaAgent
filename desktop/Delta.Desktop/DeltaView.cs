using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace Delta.Desktop;

/// <summary>
/// A window's page: one of Delta's own (the panel's chat, or the whole website in Delta's window), so it's always the one Delta
/// has now, or one of the app's (pairing, this computer's settings, "can't reach Delta"). This computer's token is added to the
/// page's calls to Delta on their way out, so no page ever has it.
/// </summary>
internal sealed partial class DeltaView : IDisposable
{
    /// <summary><see cref="Page"/> while Delta's own page shows.</summary>
    public const string Delta = "delta";

    private static readonly Color Ground = Color.FromArgb(0x0c, 0x10, 0x24);

    private readonly SettingsStore _settings;
    private readonly string _entry;
    private readonly bool _window;
    private readonly Func<bool> _visible;
    private string? _filter;
    private bool _loaded, _talkWhenLoaded;

    /// <param name="entry">Delta's page it shows: "/panel.html" (only that), or "/" (the website, every page of it).</param>
    /// <param name="window">In Delta's window: the app's pages show no close button of their own (the window has one).</param>
    /// <param name="visible">Whether you can see it (the microphone only then).</param>
    public DeltaView(SettingsStore settings, string entry, bool window, Func<bool> visible)
    {
        _settings = settings;
        _entry = entry;
        _window = window;
        _visible = visible;
    }

    public WebView2 Control { get; } = new() { Dock = DockStyle.Fill, DefaultBackgroundColor = Ground };

    /// <summary>A page said something: Delta's own (true), or one of the app's.</summary>
    public event Action<JsonElement, bool>? Told;

    /// <summary>Delta's page didn't load.</summary>
    public event Action? Failed;

    /// <summary>Which page is showing: <see cref="Delta"/> or one of the app's.</summary>
    public string Page { get; private set; } = "";

    public bool Ready => Control.CoreWebView2 is not null;

    public async Task LoadAsync(CoreWebView2Environment environment)
    {
        await Control.EnsureCoreWebView2Async(environment);
        var web = Control.CoreWebView2;
        web.Settings.AreDevToolsEnabled = false;
        web.Settings.IsStatusBarEnabled = false;
        web.Settings.AreBrowserAcceleratorKeysEnabled = false;
        web.Settings.IsPasswordAutosaveEnabled = false;
        web.Settings.IsGeneralAutofillEnabled = false;
        web.Settings.IsNonClientRegionSupportEnabled = true;  // the panel's top bar moves the window
        LocalPages.Serve(web);
        web.WebResourceRequested += (_, e) =>
        {
            if (DeltaAddress.MayHaveToken(e.Request.Uri, _settings.Current.Address) && _settings.Token is { } token)
            {
                e.Request.Headers.SetHeader("Authorization", "Bearer " + token);
            }
        };
        web.PermissionRequested += (_, e) =>
        {
            // Only the microphone, only for Delta's page, and only while you can see it.
            var ok = e.PermissionKind == CoreWebView2PermissionKind.Microphone && _visible() && DeltaAddress.SamePlace(e.Uri, _settings.Current.Address);
            e.State = ok ? CoreWebView2PermissionState.Allow : CoreWebView2PermissionState.Deny;
            e.SavesInProfile = false;
            e.Handled = true;
        };
        web.NavigationStarting += (_, e) =>
        {
            if (DeltaAddress.SamePlace(e.Uri, LocalPages.Address) || IsDeltas(e.Uri))
            {
                return;
            }
            e.Cancel = true;
            OpenOutside(e.Uri);
        };
        web.NewWindowRequested += (_, e) =>
        {
            e.Handled = true;
            OpenOutside(e.Uri);
        };
        web.NavigationCompleted += (_, e) =>
        {
            if (Page == Delta && !e.IsSuccess && e.WebErrorStatus != CoreWebView2WebErrorStatus.OperationCanceled)
            {
                Failed?.Invoke();
            }
        };
        web.WebMessageReceived += (_, e) => Received(e.Source, e.WebMessageAsJson);
        web.ProcessFailed += (_, e) =>
        {
            Log.Write($"A page stopped: {e.ProcessFailedKind}");
            if (e.ProcessFailedKind == CoreWebView2ProcessFailedKind.RenderProcessExited)
            {
                web.Reload();
            }
        };
    }

    private void Received(string source, string json)
    {
        var local = DeltaAddress.SamePlace(source, LocalPages.Address);
        if (!local && !DeltaAddress.SamePlace(source, _settings.Current.Address))
        {
            return;
        }
        using var doc = JsonDocument.Parse(json);
        var m = doc.RootElement;
        if (m.ValueKind != JsonValueKind.Object || !m.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String)
        {
            return;
        }
        Told?.Invoke(m, !local);
        if (!local && type.ValueEquals("loaded"))
        {
            _loaded = true;
            if (_talkWhenLoaded)
            {
                _talkWhenLoaded = false;
                Send(new { type = "talk" });
            }
        }
    }

    /// <summary>Delta's page this view shows (the panel: only /panel.html; the window: the website, not its API).</summary>
    private bool IsDeltas(string url)
    {
        if (!DeltaAddress.SamePlace(url, _settings.Current.Address))
        {
            return false;
        }
        var path = new Uri(url).AbsolutePath;
        return _entry == "/" ? !path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase) && path != "/panel.html" : path == _entry;
    }

    // ---- links ----------------------------------------------------------------------------------------------------

    /// <summary>Links go to your own browser (or mail, or messages). Nothing else a page might name is opened.</summary>
    public static void OpenOutside(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https" or "mailto" or "sms"))
        {
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true })?.Dispose();
        }
        catch (System.ComponentModel.Win32Exception e)
        {
            Log.Write(e);
        }
    }

    /// <summary>A page of Delta's website ("#packages"), or null when it isn't one.</summary>
    public static string? WebsitePage(string? page) => page is not null && PageLink().IsMatch(page) ? page : null;

    [GeneratedRegex("^#[a-z]+(/[A-Za-z0-9%:._-]+)*$")]
    private static partial Regex PageLink();

    // ---- which page ---------------------------------------------------------------------------------------------

    /// <summary>Delta's page, at one of the website's pages ("#settings") in the window.</summary>
    public void ShowDelta(string? page = null)
    {
        if (!Ready)
        {
            return;
        }
        page = WebsitePage(page);
        if (Page == Delta)
        {
            if (page is not null)
            {
                _ = Control.CoreWebView2.ExecuteScriptAsync($"location.hash = {JsonSerializer.Serialize(page)}");
            }
            return;
        }
        Page = Delta;
        _loaded = false;
        var address = _settings.Current.Address;
        var filter = address + "/api/*";
        if (_filter != filter)
        {
            if (_filter is not null)
            {
                Control.CoreWebView2.RemoveWebResourceRequestedFilter(_filter, CoreWebView2WebResourceContext.All);
            }
            Control.CoreWebView2.AddWebResourceRequestedFilter(filter, CoreWebView2WebResourceContext.All);
            _filter = filter;
        }
        Control.CoreWebView2.Navigate(address + _entry + (page ?? ""));
    }

    /// <summary>One of the app's own: "pair", "settings", "offline" or "refused".</summary>
    public void ShowLocal(string page)
    {
        if (!Ready || Page == page)
        {
            return;
        }
        Page = page;
        _loaded = _talkWhenLoaded = false;
        Control.CoreWebView2.Navigate($"{LocalPages.Address}/local.html?{page}{(_window ? "&window" : "")}");
    }

    public void Send(object message)
    {
        if (Ready)
        {
            Control.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(message));
        }
    }

    /// <summary>Presses Talk for you, as soon as the chat is there.</summary>
    public void Talk()
    {
        if (Page != Delta)
        {
            return;
        }
        if (_loaded)
        {
            Send(new { type = "talk" });
        }
        else
        {
            _talkWhenLoaded = true;
        }
    }

    public void Dispose() => Control.Dispose();
}
