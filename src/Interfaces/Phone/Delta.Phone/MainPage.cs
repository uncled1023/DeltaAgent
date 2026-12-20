using Delta.Phone.WatchLink;

namespace Delta.Phone;

/// <summary>
/// The watch screen (secondary; the chat with Delta is the home page): connect
/// to the watch (Wireless or Simulator/ADB), ask a test question through the
/// watch path, and see the log.
/// Transient: a new page per window (Android can recreate the activity), while
/// the bridge, router and log are app-wide singletons.
/// </summary>
public sealed class MainPage : ContentPage
{
    private const string LastModeKey = WatchAutoConnect.LastModeKey;

    private readonly ConnectIQBridge _bridge;
    private readonly WatchMessageRouter _router;
    private readonly AppLog _log;
    private readonly Picker _modePicker;
    private readonly Label _statusLabel;
    private readonly Entry _question;

    public MainPage(ConnectIQBridge bridge, WatchMessageRouter router, AppLog log, IServiceProvider services)
    {
        _bridge = bridge;
        _router = router;
        _log = log;
        Title = "Watch";

        ToolbarItems.Add(new ToolbarItem { Text = "Settings", Command = new Command(async () =>
            await Navigation.PushAsync(services.GetRequiredService<SettingsPage>())) });

        _modePicker = new Picker
        {
            Title = "Connection",
            ItemsSource = new[] { "Wireless (real watch)", "Simulator (ADB 7381)" },
            SelectedIndex = Preferences.Get(LastModeKey, 0),
        };

        var connectButton = new Button { Text = "Connect" };
        connectButton.Clicked += async (_, _) => await ConnectAsync();

        var refreshButton = new Button { Text = "Refresh" };
        refreshButton.Clicked += (_, _) => _bridge.RefreshDevices();

        var clearButton = new Button { Text = "Clear log" };
        clearButton.Clicked += (_, _) => _log.Clear();
        _statusLabel = new Label { Text = bridge.IsReady ? $"Connected ({bridge.Mode})." : "Not connected", FontAttributes = FontAttributes.Bold };

        _question = new Entry { Placeholder = "Ask a test question...", ReturnType = ReturnType.Send };
        _question.Completed += async (_, _) => await AskAsync();
        var askButton = new Button { Text = "Ask" };
        askButton.Clicked += async (_, _) => await AskAsync();
        var talkButton = new Button { Text = "Talk" };
        talkButton.Clicked += async (_, _) => await TalkAsync();

        var logView = new CollectionView
        {
            ItemsSource = _log.Lines,
            ItemTemplate = new DataTemplate(() =>
            {
                var label = new Label { FontFamily = "monospace", FontSize = 12, Margin = new Thickness(0, 2) };
                label.SetBinding(Label.TextProperty, ".");
                return label;
            }),
        };

        var askRow = new Grid
        {
            ColumnSpacing = 8,
            ColumnDefinitions = { new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Auto), new ColumnDefinition(GridLength.Auto) },
        };
        askRow.Add(_question, 0, 0);
        askRow.Add(askButton, 1, 0);
        askRow.Add(talkButton, 2, 0);

        var grid = new Grid
        {
            Padding = 16,
            RowSpacing = 8,
            RowDefinitions =
            {
                new RowDefinition(GridLength.Auto),
                new RowDefinition(GridLength.Auto),
                new RowDefinition(GridLength.Auto),
                new RowDefinition(GridLength.Auto),
                new RowDefinition(GridLength.Star),
            },
        };
        grid.Add(_modePicker, 0, 0);
        grid.Add(new HorizontalStackLayout { Spacing = 8, Children = { connectButton, refreshButton, clearButton } }, 0, 1);
        grid.Add(_statusLabel, 0, 2);
        grid.Add(askRow, 0, 3);
        grid.Add(logView, 0, 4);
        Content = grid;
    }

    protected override void OnAppearing()
    {
        base.OnAppearing();
        _statusLabel.Text = _bridge.IsReady ? $"Connected ({_bridge.Mode})." : "Not connected";
    }

    private async Task ConnectAsync()
    {
        var mode = _modePicker.SelectedIndex == 1 ? BridgeMode.Simulator : BridgeMode.Wireless;
        _statusLabel.Text = $"Connecting ({mode})...";
        try
        {
            await _bridge.InitializeAsync(mode);
            Preferences.Set(LastModeKey, _modePicker.SelectedIndex);
            _statusLabel.Text = $"Connected ({mode}). Press START on the watch.";
            await WatchAutoConnect.StartBackgroundServiceAsync(_log);
        }
        catch (Exception ex)
        {
            _statusLabel.Text = ex.Message;
        }
    }

    private async Task TalkAsync()
    {
        try
        {
            if (await Permissions.RequestAsync<Permissions.Microphone>() != PermissionStatus.Granted)
            {
                AppendLog("Microphone permission denied.");
                return;
            }
            await _router.TalkFromPhoneAsync();
        }
        catch (Exception ex)
        {
            AppendLog($"Talk failed: {ex.Message}");
        }
    }

    private async Task AskAsync()
    {
        var text = _question.Text?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            return;
        }
        _question.Text = string.Empty;
        AppendLog($"You: {text}");
        try
        {
            await _router.AskFromPhoneAsync(text);
        }
        catch (Exception ex)
        {
            AppendLog($"Ask failed: {ex.Message}");
        }
    }

    private void AppendLog(string line) => _log.Append(line);
}
