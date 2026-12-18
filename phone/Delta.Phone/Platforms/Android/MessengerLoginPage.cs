using Delta.Phone.Assistant;
using CookieManager = Android.Webkit.CookieManager;

namespace Delta.Phone;

/// <summary>
/// Log in to Facebook inside the app so the home server's Messenger bridge can use the session.
/// You sign in yourself on facebook.com (any 2-factor step included); once Facebook has set the
/// session cookies (xs, c_user, datr), the app reads them from Android's WebView cookie store and
/// sends them to Delta over its authenticated connection, which hands them straight to the bridge.
/// The cookies are then cleared from the app: the session lives only on the server.
/// </summary>
public sealed class MessengerLoginPage : ContentPage
{
    private static readonly string[] Needed = ["xs", "c_user", "datr"];

    private readonly Func<IReadOnlyDictionary<string, string>, Task<string>> _send;
    private readonly string _who;
    private readonly WebView _web;
    private readonly Label _status = DeltaTheme.Secondary("", 14).Apply(l => l.Padding = new Thickness(16, 10));
    private IDispatcherTimer? _timer;
    private bool _sending;

    /// <param name="send">Where the login's cookies go: sealed to the workspace that has the bridge.</param>
    /// <param name="who">Who reads Messenger with them ("The personal workspace").</param>
    public MessengerLoginPage(Func<IReadOnlyDictionary<string, string>, Task<string>> send, string who)
    {
        _send = send;
        _who = who;
        Title = "Log in to Messenger";
        this.Styled();
        _status.Text = "Log in to Facebook. When you're in, Delta takes it from there.";

        // Start from a clean slate so this is a fresh session just for the server.
        var cookies = CookieManager.Instance!;
        cookies.RemoveAllCookies(null);
        cookies.Flush();

        _web = new WebView { Source = "https://www.facebook.com/login/" };
        _web.Navigated += async (_, _) => await CheckAsync();
        Content = new Grid
        {
            RowDefinitions = [new RowDefinition(GridLength.Auto), new RowDefinition(GridLength.Star)],
            Children = { _status, _web },
        };
        Grid.SetRow(_web, 1);
    }

    protected override void OnAppearing()
    {
        base.OnAppearing();
        // Facebook's login finishes with script redirects too, so also check every couple of seconds.
        _timer = Dispatcher.CreateTimer();
        _timer.Interval = TimeSpan.FromSeconds(2);
        _timer.Tick += async (_, _) => await CheckAsync();
        _timer.Start();
    }

    protected override void OnDisappearing()
    {
        _timer?.Stop();
        ClearCookies();
        base.OnDisappearing();
    }

    private async Task CheckAsync()
    {
        if (_sending)
        {
            return;
        }
        var found = ReadCookies();
        if (Needed.Any(n => !found.ContainsKey(n)))
        {
            return;  // not logged in yet (or still on a 2-factor / checkpoint step)
        }
        _sending = true;
        _timer?.Stop();
        _status.Text = $"Logged in. Connecting {_who.ToLowerInvariant()} to Messenger…";
        try
        {
            var account = await _send(found);
            ClearCookies();
            await DeltaSheet.NoticeAsync("Messenger connected", $"{_who} is reading Messenger as {account}.");
            await Navigation.PopAsync();
        }
        catch (Exception ex)
        {
            ClearCookies();
            _status.Text = $"That didn't work: {ex.Message}";
            await DeltaSheet.NoticeAsync("Couldn't connect Messenger",
                $"{ex.Message}\n\nIf Facebook asked for a security check, finish it in the Facebook app or a browser, then try again.", "OK");
            await Navigation.PopAsync();
        }
    }

    private static Dictionary<string, string> ReadCookies()
    {
        var result = new Dictionary<string, string>();
        var header = CookieManager.Instance!.GetCookie("https://www.facebook.com") ?? "";
        foreach (var part in header.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = part.IndexOf('=');
            if (eq > 0 && Needed.Contains(part[..eq]))
            {
                result[part[..eq]] = part[(eq + 1)..];
            }
        }
        return result;
    }

    private static void ClearCookies()
    {
        CookieManager.Instance!.RemoveAllCookies(null);
        CookieManager.Instance.Flush();
    }
}
