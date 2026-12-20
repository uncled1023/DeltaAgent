using Delta.Phone.Assistant;

namespace Delta.Phone;

/// <summary>
/// Makes this phone or tablet a room's device (docs/presence.md, "Room mode"). One that was ever yours is cleared first: a
/// phone left in a room must have nothing of yours on it.
/// </summary>
public sealed class RoomSetupPage : ContentPage
{
    private readonly IServiceProvider _services;
    private readonly AssistantSettings _settings;
    private readonly DeltaClient _delta;
    private readonly Entry _room = new() { Placeholder = "Kitchen" };
    private readonly Entry _code = new() { Placeholder = "123 456", Keyboard = Keyboard.Numeric };
    private readonly Entry _home;
    private readonly DeltaButton _pair = new("Use it in this room", primary: true);
    private readonly Label _status = DeltaTheme.Status();

    public RoomSetupPage(IServiceProvider services)
    {
        _services = services;
        _settings = services.GetRequiredService<AssistantSettings>();
        _delta = services.GetRequiredService<DeltaClient>();
        _home = new Entry { Text = _settings.DeltaUrl, Keyboard = Keyboard.Url, Placeholder = "http://192.168.1.20:5180" };
        Title = "Use it in a room";
        this.Styled();
        _pair.Clicked += async (_, _) => await PairAsync();

        var layout = new VerticalStackLayout { Padding = new Thickness(16, 12, 16, 24), Spacing = 12 };
        layout.Children.Add(DeltaTheme.Body("For an old phone or tablet that stays in one room, plugged in. It listens for “hey Delta” and answers anyone there: the house, the weather, timers and general questions. Nothing of yours, unless you tap It's me on your own phone."));
        if (RoomDevice.HasTracesOfYou(_settings))
        {
            var clear = new DeltaButton("Clear Delta from this device", primary: true);
            clear.Clicked += async (_, _) => await ClearAsync();
            layout.Children.Add(DeltaTheme.Body("This one has been your own phone, so Delta's copies of your things and its keys may still be on it. They have to go first. Don't do this on the phone you carry."));
            layout.Children.Add(clear);
        }
        else
        {
            layout.Children.Add(DeltaTheme.SectionLabel("The room, as Home Assistant calls it"));
            layout.Children.Add(DeltaTheme.Field(_room));
            layout.Children.Add(DeltaTheme.SectionLabel("Code"));
            layout.Children.Add(DeltaTheme.Secondary("From Delta's website: Settings, Pair a new device. It's good for 10 minutes."));
            layout.Children.Add(DeltaTheme.Field(_code));
            layout.Children.Add(DeltaTheme.SectionLabel("Delta's address on the home network"));
            layout.Children.Add(DeltaTheme.Field(_home));
            layout.Children.Add(_pair);
        }
        layout.Children.Add(_status);
        Content = new ScrollView { Content = layout };
    }

    private async Task ClearAsync()
    {
        if (_settings.IsPaired)
        {
            _status.Text = "It's still paired as your phone. Unpair it first, on the page before this one.";
            return;
        }
        if (!await DeltaSheet.ConfirmAsync("Clear Delta from this device?", "Everything the app keeps here is deleted, its encryption keys too. This can't be undone. What Delta itself has stays. The app closes: open it again and come back here.", "Clear it", Icons.Delete))
        {
            return;
        }
        if (!RoomDevice.ClearEverything())
        {
            _status.Text = "Android wouldn't clear it. Do it in Android's settings: Apps, Delta, Storage, Clear storage.";
        }
    }

    private async Task PairAsync()
    {
        var room = (_room.Text ?? "").Trim();
        var code = new string((_code.Text ?? "").Where(char.IsAsciiDigit).ToArray());
        if (room.Length == 0 || code.Length != 6)
        {
            _status.Text = room.Length == 0 ? "Which room is it in?" : "The code has 6 digits.";
            return;
        }
        if (string.IsNullOrWhiteSpace(_home.Text) || HomeNetwork.Problem(_home.Text, "Delta's address") is not null)
        {
            _status.Text = HomeNetwork.Problem(_home.Text, "Delta's address") ?? "Where is Delta on this network?";
            return;
        }
        _settings.DeltaUrl = _home.Text ?? "";
        _pair.IsEnabled = false;
        _status.Text = "Pairing…";
        try
        {
            await _delta.PairRoomAsync(code, room);
            if (Window is { } window)
            {
                window.Page = new RoomPage(_services);
            }
        }
        catch (Exception ex)
        {
            _status.Text = $"Couldn't pair: {ex.Message}";
        }
        finally
        {
            _pair.IsEnabled = true;
        }
    }
}
