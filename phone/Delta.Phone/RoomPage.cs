using Delta.Phone.Assistant;
using Delta.Phone.Voice;

namespace Delta.Phone;

/// <summary>
/// The whole app in room mode (docs/presence.md): the room's name, the time, Delta's orb, what was asked and the answer, and
/// the timers. Nothing of yours is ever on it but an answer you asked for there, gone a minute later. Quiet for a minute, it
/// dims to a clock that moves about, so nothing burns into the screen.
/// </summary>
public sealed class RoomPage : ContentPage
{
    private static readonly TimeSpan DimAfter = TimeSpan.FromMinutes(1);

    private readonly IServiceProvider _services;
    private readonly AssistantSettings _settings;
    private readonly DeltaClient _delta;
    private readonly SpeechListener _speech;
    private readonly RoomDevice _room;

    private readonly DeltaShape _orb = new(220) { HorizontalOptions = LayoutOptions.Center };
    private readonly ContentView _orbPlace = new() { HeightRequest = 240 };
    private readonly Label _clock = Centered(DeltaTheme.Heading("", 44));
    private readonly Label _state = Centered(DeltaTheme.Secondary("", 16));
    private readonly Label _asked = Centered(DeltaTheme.Secondary("", 18));
    private readonly Label _answer = Centered(DeltaTheme.Body("", 24));
    private readonly Label _timers = Centered(DeltaTheme.Body("", 20));
    private readonly Label _night = DeltaTheme.Heading("", 56);
    private readonly Grid _awake;

    private IDispatcherTimer? _tick;
    private DateTime _lastUsed = DateTime.UtcNow;
    private bool _dim;
    private int _movedAt = -1;

    public RoomPage(IServiceProvider services)
    {
        _services = services;
        _settings = services.GetRequiredService<AssistantSettings>();
        _delta = services.GetRequiredService<DeltaClient>();
        _speech = services.GetRequiredService<SpeechListener>();
        _room = services.GetRequiredService<RoomDevice>();
        this.Styled();

        _night.IsVisible = false;
        _night.HorizontalOptions = _night.VerticalOptions = LayoutOptions.Start;
        _orbPlace.Content = _orb;
        var name = DeltaTheme.Heading(_settings.RoomName, 22);
        name.VerticalOptions = LayoutOptions.Center;
        var top = new Grid { ColumnDefinitions = [new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Auto)] };
        top.Add(name, 0, 0);
        top.Add(DeltaTheme.IconButton(Icons.Settings, OpenSettingsAsync), 1, 0);
        var middle = new VerticalStackLayout
        {
            Spacing = 14, VerticalOptions = LayoutOptions.Center,
            Children = { _clock, _orbPlace, _state, _asked, _answer, _timers },
        };
        _awake = new Grid { RowDefinitions = [new RowDefinition(GridLength.Auto), new RowDefinition(GridLength.Star)], Padding = new Thickness(24, 16) };
        _awake.Add(top, 0, 0);
        _awake.Add(new ScrollView { Content = middle, VerticalOptions = LayoutOptions.Center }, 0, 1);

        var all = new Grid { Children = { _awake, _night } };
        all.GestureRecognizers.Add(Tap());
        middle.GestureRecognizers.Add(Tap());
        Content = all;
    }

    private static Label Centered(Label label)
    {
        label.HorizontalTextAlignment = TextAlignment.Center;
        return label;
    }

    private TapGestureRecognizer Tap()
    {
        var tap = new TapGestureRecognizer();
        tap.Tapped += async (_, _) => await TappedAsync();
        return tap;
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        _room.Changed += Refresh;
        _speech.Level += OnLevel;
        _speech.Partial += OnPartial;
        WakeWordListener.StateChanged += OnListenerState;
        _tick = Dispatcher.CreateTimer();
        _tick.Interval = TimeSpan.FromSeconds(1);
        _tick.Tick += (_, _) => Tick();
        _tick.Start();
        DeviceDisplay.Current.KeepScreenOn = true;
        RoomDevice.ShowOverLockScreen(true);
        _room.Start();
        Used();
        Refresh();
        await AppStartup.EnsureBackgroundAsync(_services.GetRequiredService<AppLog>());  // the microphone, listening
        Refresh();
    }

    protected override void OnDisappearing()
    {
        base.OnDisappearing();
        _room.Changed -= Refresh;
        _speech.Level -= OnLevel;
        _speech.Partial -= OnPartial;
        WakeWordListener.StateChanged -= OnListenerState;
        _tick?.Stop();
        _tick = null;
        DeviceDisplay.Current.KeepScreenOn = false;
        RoomDevice.SetBrightness(null);
    }

    protected override bool OnBackButtonPressed() => true;  // there's nowhere to go back to

    private void OnLevel(float level) => _orb.Level = level;

    private void OnPartial(string text) => MainThread.BeginInvokeOnMainThread(() => _asked.Text = text);

    private void OnListenerState(string _) => Refresh();

    private async Task TappedAsync()
    {
        var wasDim = _dim;
        Used();
        if (!wasDim)  // the first tap only lights it
        {
            await _room.PokeAsync(tapped: true);
        }
    }

    private void Used()
    {
        _lastUsed = DateTime.UtcNow;
        if (!_dim)
        {
            return;
        }
        _dim = false;
        _orbPlace.Content = _orb;
        _awake.IsVisible = true;
        _night.IsVisible = false;
        RoomDevice.SetBrightness(null);
    }

    private void Refresh()
    {
        var talk = _room.Talk;
        if (talk.State != RoomState.Idle || _room.Ringing is not null)
        {
            Used();
        }
        _orb.State = _room.Ringing is not null ? OrbState.Concerned : talk.State switch
        {
            RoomState.Listening => OrbState.Listening,
            RoomState.Thinking => OrbState.Thinking,
            RoomState.Speaking => OrbState.Speaking,
            _ => OrbState.Idle,
        };
        _state.Text = _room.Ringing is { } ringing ? $"The {ringing.Name} timer is done. Tap to stop." : talk.State switch
        {
            RoomState.Listening => "Listening…",
            RoomState.Thinking => "Thinking…",
            RoomState.Speaking => talk.Yours ? "Answering you" : "",
            _ => WakeWordListener.IsListening ? "Say “hey Delta”, or tap" : $"Tap to talk. {WakeWordListener.State}",
        };
        _asked.Text = talk.Asked;
        _answer.Text = talk.Answer;
        Tick();
    }

    private void Tick()
    {
        var now = DateTime.Now;
        _clock.Text = _night.Text = now.ToString("t");
        _timers.Text = string.Join("\n", _room.Timers.Running.Select(t =>
        {
            var left = t.Ends - DateTimeOffset.Now;
            left = left < TimeSpan.Zero ? TimeSpan.Zero : left;
            return $"{t.Name}: {(left.TotalHours >= 1 ? $"{(int)left.TotalHours}:{left:mm\\:ss}" : left.ToString(@"m\:ss"))}";
        }));
        if (!_dim && _room.Talk.State == RoomState.Idle && _room.Ringing is null && DateTime.UtcNow - _lastUsed > DimAfter)
        {
            _dim = true;
            _room.Talk.Forget();
            _asked.Text = _answer.Text = "";  // an answer isn't left up for the next person
            _orbPlace.Content = null;  // off the page, it stops drawing
            _awake.IsVisible = false;
            _night.IsVisible = true;
            _movedAt = -1;
            RoomDevice.SetBrightness(0.02f);
        }
        if (_dim && _movedAt != now.Minute && Width > 0)
        {
            _movedAt = now.Minute;
            _night.Margin = new Thickness(Random.Shared.NextDouble() * Math.Max(0, Width - 240), Random.Shared.NextDouble() * Math.Max(0, Height - 120), 0, 0);
        }
    }

    private Task OpenSettingsAsync()
    {
        Used();
        string[] levels = ["Less often (fewer mistakes)", "Normal", "More readily"];
        DeltaSheet.Show(_settings.RoomName,
        [
            new(Icons.Mic, DeltaTheme.Blue, "How readily “hey Delta” wakes it", $"{levels[_settings.WakeWordSensitivity]}. Tap to change.", () =>
            {
                _settings.WakeWordSensitivity = (_settings.WakeWordSensitivity + 1) % levels.Length;
                return DeltaSheet.NoticeAsync("“Hey Delta”", levels[_settings.WakeWordSensitivity]);
            }),
            new(Icons.Block, DeltaTheme.Gray, "Leave room mode", "Unpairs this device from Delta", LeaveAsync),
        ]);
        return Task.CompletedTask;
    }

    private async Task LeaveAsync()
    {
        if (!await DeltaSheet.ConfirmAsync("Leave room mode?", "This device stops answering here. To use it again, pair it with a new code from Delta's website.", "Leave", Icons.Block))
        {
            return;
        }
        var told = await _delta.LeaveRoomAsync();
        _room.Stop();
        AssistantService.StopNow();
        RoomDevice.ShowOverLockScreen(false);
        if (!told)
        {
            await DeltaSheet.NoticeAsync("Delta couldn't be reached", "This device has forgotten its pairing. Remove it on Delta's website too, under Settings, Devices.");
        }
        if (Window is { } window)
        {
            window.Page = new AppShell(_services);
        }
    }
}
