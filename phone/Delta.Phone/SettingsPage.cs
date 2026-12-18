using Delta.Phone.Assistant;

namespace Delta.Phone;

/// <summary>Delta's address and pairing (the phone's only connection), the paired watches, and the rest of the settings.</summary>
public sealed class SettingsPage : ContentPage
{
    private readonly AssistantSettings _settings;
    private readonly DeltaClient _delta;
    private readonly WatchLink.WatchPairing _watchPairing;
    private readonly WatchLink.WatchMessageRouter _router;
    private readonly Label _pairStatus = DeltaTheme.Status();
    private readonly Entry _pairCode = new() { Placeholder = "Pairing code (6 digits)", Keyboard = Keyboard.Numeric, MaxLength = 7 };
    private readonly DeltaButton _pair = new("Pair with Delta", primary: true);
    private readonly DeltaButton _unpair = new("Unpair this phone");
    private readonly VerticalStackLayout _watches = new() { Spacing = 6 };
    private readonly DeltaButton _pairWatch = new("Pair a watch", primary: true);
    private readonly Label _watchStatus = DeltaTheme.Status();
    private readonly ChoiceField _deltaModel;
    private readonly Label _contactsStatus = DeltaTheme.Status();
    private readonly DeltaButton _contactsSync = new("Sync contacts now");
    private readonly Switch _locationReminders = new();
    private readonly Label _locationStatus = DeltaTheme.Status();
    private bool _settingLocation;
    private readonly Switch _readMessages = new();
    private readonly Label _messagesStatus = DeltaTheme.Status();
    private readonly VerticalStackLayout _messageApps = new() { Spacing = 4 };
    private readonly ChoiceField _weatherApp = new("Weather app");
    private readonly TimePicker _morningBrief = new() { Format = "h:mm tt" };
    private readonly TimePicker _eveningBrief = new() { Format = "h:mm tt" };
    private readonly Label _briefStatus = DeltaTheme.Status();
    private bool _loadingBriefs;
    private readonly Switch _shareLocation = new();
    private readonly Label _shareStatus = DeltaTheme.Status();
    private readonly Switch _callReminders = new();
    private readonly Label _callStatus = DeltaTheme.Status();
    private readonly Switch _readSms = new();
    private readonly Switch _wakeWord = new();
    private readonly ChoiceField _wakeSensitivity = new("How readily it wakes")
    {
        ItemsSource = ["Less (fewer false wakes)", "Normal", "More (hears you from farther away)"],
    };
    private readonly Switch _wakeCharging = new();
    private readonly ChoiceField _wakeNetwork = new("Networks")
    {
        ItemsSource = ["Wi‑Fi and mobile data", "Wi‑Fi only"],
    };
    private readonly Label _wakeStatus = DeltaTheme.Status();
    private readonly Switch _wakeRecordings = new();
    private readonly DeltaButton _wakeTeach = new("Teach it your voice");
    private readonly DeltaButton _wakeRetrain = new("Retrain with my voice");
    private readonly Label _wakeRetrainStatus = DeltaTheme.Status();
    private IDispatcherTimer? _wakePoll;
    private readonly Label _smsStatus = DeltaTheme.Status();
    private List<DeltaModel> _deltaModels = [];
    private bool _loadingModels;
    private readonly Entry _deltaUrl;
    private readonly Entry _deltaRemoteUrl;
    private readonly ChoiceField _speakMode;
    private readonly Switch _headsetMic;
    private readonly Switch _onDeviceSpeech;
    private readonly Label _status;
    private readonly Label _roomHint = DeltaTheme.Secondary("An old phone or tablet that stays in a room isn't paired as yours: whoever talks to it would be you.");
    private readonly DeltaButton _roomSetup = new("Use it in a room instead");
    private readonly OnDevice.GeminiNano _nano;
    private readonly OnDevice.GemmaModel _gemma;
    private readonly Label _offlineStatus = DeltaTheme.Status();
    private readonly DeltaButton _syncNow = new("Sync now");
    private readonly Label _nanoStatus = DeltaTheme.Status();
    private readonly DeltaButton _nanoPrepare = new("Download Gemini Nano") { IsVisible = false };
    private readonly Label _gemmaStatus = DeltaTheme.Status();
    private readonly ProgressBar _gemmaProgress = new() { IsVisible = false };
    private readonly DeltaButton _gemmaDownload = new("Download (2.6 GB)");
    private readonly DeltaButton _gemmaDelete = new("Delete the offline model");
    private readonly Label _claudeStatus = DeltaTheme.Status();
    private readonly Label _offlineLog = DeltaTheme.Secondary("", 12);
    private readonly Switch _forceOffline = new() { IsToggled = DeltaClient.ForceOffline };
    private readonly Switch _forceNoInternet = new() { IsToggled = DeltaClient.ForceNoInternet };

    public SettingsPage(AssistantSettings settings, DeltaClient delta, OnDevice.GeminiNano nano,
        OnDevice.GemmaModel gemma, WatchLink.WatchPairing watchPairing, WatchLink.WatchMessageRouter router)
    {
        _settings = settings;
        _delta = delta;
        _watchPairing = watchPairing;
        _router = router;
        _pair.Clicked += async (_, _) => await PairAsync();
        _unpair.Clicked += async (_, _) => await UnpairAsync();
        _roomSetup.Clicked += async (_, _) => await Navigation.PushAsync(new RoomSetupPage(IPlatformApplication.Current!.Services));
        _pairWatch.Clicked += (_, _) => OpenWatchPairing();
        _nano = nano;
        _gemma = gemma;
        _syncNow.Clicked += async (_, _) => await SyncNowAsync();
        _nanoPrepare.Clicked += async (_, _) =>
        {
            _nanoPrepare.IsEnabled = false;
            try
            {
                await _nano.DownloadAsync(text => MainThread.BeginInvokeOnMainThread(() => _nanoStatus.Text = text));
                var (status, _) = await _nano.StatusAsync();
                _nanoPrepare.IsVisible = status == "Downloadable";
                if (status == "Available")
                {
                    await LoadOfflineAsync();
                }
            }
            finally
            {
                _nanoPrepare.IsEnabled = true;
            }
        };
        _gemmaDownload.Clicked += async (_, _) => await GemmaDownloadAsync();
        _gemmaDelete.Clicked += async (_, _) =>
        {
            if (await DeltaSheet.ConfirmAsync("Delete the offline model?", "Gemma will need the 2.6 GB download again to answer in the background without a connection.", "Delete", Icons.Delete))
            {
                _gemma.Delete();
                await LoadOfflineAsync();
            }
        };
        OnDevice.GemmaModel.Progress += OnGemmaProgress;
        _forceOffline.Toggled += (_, e) =>
        {
            DeltaClient.ForceOffline = e.Value;
            if (!e.Value)
            {
                _delta.NetworkChanged();
            }
        };
        _forceNoInternet.Toggled += (_, e) =>
        {
            DeltaClient.ForceNoInternet = e.Value;
            if (e.Value)
            {
                _ = OnDevice.GemmaModel.WarmIfNeededAsync();
            }
        };
        _deltaModel = new ChoiceField("Delta's model");
        _deltaModel.SelectedIndexChanged += async (_, _) => await SwitchModelAsync();
        _contactsSync.Clicked += async (_, _) => await SyncContactsAsync();
        _locationReminders.IsToggled = settings.LocationReminders;
        _locationReminders.Toggled += async (_, e) => await SetLocationRemindersAsync(e.Value);
        var weatherApps = WeatherApps.Installed();
        _weatherApp.ItemsSource = weatherApps.Select(a => a.Name).ToList();
        _weatherApp.SelectedIndex = Math.Max(0, weatherApps.FindIndex(a => a.Package == settings.WeatherApp));
        _weatherApp.SelectedIndexChanged += (_, _) =>
        {
            if (_weatherApp.SelectedIndex >= 0 && _weatherApp.SelectedIndex < weatherApps.Count)
            {
                settings.WeatherApp = weatherApps[_weatherApp.SelectedIndex].Package;
            }
        };
        _wakeWord.IsToggled = settings.WakeWord;
        _wakeWord.Toggled += async (_, e) => await SetWakeWordAsync(e.Value);
        _wakeCharging.IsToggled = settings.WakeWordOnlyCharging;
        _wakeCharging.Toggled += (_, e) =>
        {
            settings.WakeWordOnlyCharging = e.Value;
            WakeWordListener.ConditionsChanged();
        };
        _wakeNetwork.SelectedIndex = settings.WakeWordWifiOnly ? 1 : 0;
        _wakeNetwork.SelectedIndexChanged += (_, _) =>
        {
            settings.WakeWordWifiOnly = _wakeNetwork.SelectedIndex == 1;
            WakeWordListener.ConditionsChanged();
        };
        _wakeSensitivity.SelectedIndex = settings.WakeWordSensitivity;
        _wakeSensitivity.SelectedIndexChanged += (_, _) => settings.WakeWordSensitivity = _wakeSensitivity.SelectedIndex;
        _wakeRecordings.IsToggled = settings.WakeWordKeepRecordings;
        _wakeRecordings.Toggled += (_, e) => settings.WakeWordKeepRecordings = e.Value;
        _wakeTeach.Clicked += async (_, _) => await Navigation.PushAsync(new VoiceTrainingPage());
        _wakeRetrain.Clicked += async (_, _) => await RetrainWakeWordAsync();
        _shareLocation.IsToggled = settings.ShareLocation;
        _shareLocation.Toggled += async (_, e) => await SetShareLocationAsync(e.Value);
        _callReminders.IsToggled = settings.CallReminders;
        _callReminders.Toggled += async (_, e) => await SetCallRemindersAsync(e.Value);
        _readSms.IsToggled = settings.ReadSms;
        _readSms.Toggled += async (_, e) => await SetReadSmsAsync(e.Value);
        _readMessages.IsToggled = settings.ReadMessages;
        _readMessages.Toggled += async (_, e) => await SetReadMessagesAsync(e.Value);
        foreach (var app in MessageReader.Apps.Where(a => IsInstalled(a.Package)))
        {
            var toggle = new Switch { IsToggled = MessageReader.IsAppOn(app.Package) };
            toggle.Toggled += (_, e) => MessageReader.SetAppOn(app.Package, e.Value);
            _messageApps.Children.Add(DeltaTheme.SwitchRow(toggle, app.Label));
        }
        foreach (var (picker, kind) in new[] { (_morningBrief, "morning"), (_eveningBrief, "evening") })
        {
            picker.PropertyChanged += async (_, e) =>
            {
                if (e.PropertyName == nameof(TimePicker.Time))
                {
                    await SaveBriefTimeAsync(kind, picker.Time);
                }
            };
        }
        Title = "Settings";
        this.Styled();

        _deltaUrl = new Entry { Placeholder = "http://192.168.1.20:5180", Keyboard = Keyboard.Url, Text = settings.DeltaUrl };
        _deltaRemoteUrl = new Entry { Placeholder = "https://delta.example.com", Keyboard = Keyboard.Url, Text = settings.DeltaRemoteUrl };
        _speakMode = new ChoiceField("Read replies aloud")
        {
            ItemsSource = ["Never", "Only with headphones connected", "Always"],
            SelectedIndex = (int)settings.SpeakMode,
        };
        _headsetMic = new Switch { IsToggled = settings.UseHeadsetMic };
        _onDeviceSpeech = new Switch { IsToggled = settings.PreferOnDeviceSpeech };
        _status = DeltaTheme.Status();

        var save = new DeltaButton("Save", primary: true, icon: Icons.Check);
        save.Clicked += async (_, _) => await SaveAsync();

        Label Hint(string text) => DeltaTheme.Secondary(text);
        Border Field(View input) => DeltaTheme.Field(input);
        _sections = new()
        {
            ["connection"] = ("Connection", [
                Hint("The phone talks only to Delta. Delta alone holds the keys to Home Assistant, your mail and everything else; the phone has its own key from pairing, and you can unpair it here any time."),
                Caption("Delta's address"),
                Hint("Internet address (works anywhere)"), Field(_deltaRemoteUrl),
                Hint("Home network address (fallback)"), Field(_deltaUrl),
                Caption("Pairing"),
                _pairStatus,
                Hint("Get a code on Delta's website (sign in, then Settings → Pair a new device). It's good for 10 minutes. Your devices are under Settings → Devices and encryption, here and on the website."),
                Field(_pairCode), _pair, _unpair,
                _roomHint, _roomSetup,
            ]),
            ["watch"] = ("Watch", [
                Hint("The phone only listens to watches paired with it, and signs everything it sends them, so no other watch (or app) can talk to Delta through it."),
                _watches,
                Hint("To pair: tap Pair a watch, then open Delta on the watch and press START. Check that both show the same code."),
                _pairWatch, _watchStatus,
            ]),
            ["delta"] = ("Delta's model", [
                Hint("Claude uses the Max plan's API credit; Local runs on the home server's GPU."),
                _deltaModel,
            ]),
            ["sources"] = ("Sources", [
                Caption("Contacts"),
                Hint("Delta gets your phone's contacts (names, relationships, birthdays, emails) once a day so it knows who people are."),
                _contactsStatus, _contactsSync,
                Caption("Texts and voicemail"),
                DeltaTheme.SwitchRow(_readSms, "Read SMS/MMS directly from the phone (received and sent, including texts that fell back from RCS). Picks up where it left off after being offline."),
                _smsStatus,
                DeltaTheme.SwitchRow(_readMessages, "Read new texts and voicemail transcripts from these apps' notifications to keep track of what you owe and are waiting on. Verification codes stay on the phone."),
                _messagesStatus, _messageApps,
            ]),
            ["reminders"] = ("Reminders", [
                Caption("Location"),
                DeltaTheme.SwitchRow(_shareLocation, "Share my location with Delta: precise GPS, updated as you move (every couple of minutes or 20 m), for weather where you are and context. Uses some battery."),
                _shareStatus,
                DeltaTheme.SwitchRow(_locationReminders, "When you've been at a store for a couple of minutes, Delta mentions anything you could get there (shopping list, errands, gifts for upcoming birthdays). Your location goes only to Delta."),
                _locationStatus,
                Caption("People"),
                Hint("Tell Delta \"next time I talk to Mom, ask about her trip\": it reminds you when you text, message or email each other."),
                DeltaTheme.SwitchRow(_callReminders, "Also during calls: show their reminders when a call with them rings or you dial"),
                _callStatus,
            ]),
            ["briefings"] = ("Briefings", [
                Caption("Morning brief"),
                Hint("Your day: a short read on Today, and the full brief as a notification (and on your watch)."),
                Field(_morningBrief),
                Caption("Evening wrap-up"),
                Hint("How things stand tonight and what tomorrow holds."),
                Field(_eveningBrief),
                _briefStatus,
            ]),
            ["today"] = ("Today screen", [
                Caption("Weather app"),
                Hint("Tapping the weather card opens this app."),
                _weatherApp,
            ]),
            ["offline"] = ("Offline", [
                Hint("When the phone can't reach Delta, it still answers and makes changes. Changes (Notebook, loops, lists, reminders) and what it answered wait on the phone and sync, merged with anything that changed on the server, as soon as Delta is back. Questions it couldn't answer aren't kept."),
                _offlineStatus, _syncNow,
                Caption("With internet (Delta down or unreachable)"),
                Hint("The phone asks Claude itself, with web search. Delta hands the phone its key when they sync; the usage counts toward Delta's daily budget."),
                _claudeStatus,
                Caption("Gemini Nano (no internet, app on screen)"),
                Hint("Android's on-device model, on the phone's Tensor chip. Android only lets the app on screen use it."),
                _nanoStatus, _nanoPrepare,
                Caption("Gemma (no internet, in the background)"),
                Hint("Answers from the watch with the phone locked. A one-time download; runs on the phone's GPU."),
                _gemmaStatus, _gemmaProgress, _gemmaDownload, _gemmaDelete,
                Caption("Test"),
                DeltaTheme.SwitchRow(_forceOffline, "Act as if Delta can't be reached"),
                DeltaTheme.SwitchRow(_forceNoInternet, "And as if there's no internet (only the on-device models answer)"),
                Caption("Recent activity"),
                _offlineLog,
            ]),
            ["voice"] = ("Voice", [
                _speakMode,
                DeltaTheme.SwitchRow(_headsetMic, "Use the earbuds' microphone when connected"),
                DeltaTheme.SwitchRow(_onDeviceSpeech, "On-device speech recognition first (falls back to Google's online one)"),
                Caption("Hey Delta"),
                Hint("Say \"hey Delta\" to start talking, like \"Hey Google\". With the screen on, Delta's panel opens over what you're doing (when Delta is the phone's assistant); with it off, Delta listens, answers out loud and sends the reply to your watch. The wake word is recognised on the phone: no audio leaves it until Delta is woken. It keeps the mic open, so it uses some battery and Android shows its mic dot."),
                DeltaTheme.SwitchRow(_wakeWord, "Listen for \"hey Delta\""),
                DeltaTheme.SwitchRow(_wakeCharging, "Only while charging"),
                _wakeNetwork,
                _wakeSensitivity,
                _wakeStatus,
                _wakeTeach,
                Hint("Retraining sends your takes and the kept recordings to Delta, which trains a new model on its GPU (about an hour). It only switches to the new model if it does better than the current one on recordings it didn't train on."),
                _wakeRetrain,
                _wakeRetrainStatus,
                DeltaTheme.SwitchRow(_wakeRecordings, "Keep recordings of what it hears, for tuning (the last 300 sounds, a few seconds each, saved only on this phone)"),
            ]),
        };
        _save = save;
        ShowSection(null);
    }

    private readonly Dictionary<string, (string Title, View[] Views)> _sections;
    private readonly DeltaButton _save;
    private VerticalStackLayout? _layout;

    /// <summary>Starts a new group in a section: a section label over its own card, like the rest of the app.</summary>
    private static View Caption(string text) => new GroupStart(text);

    private sealed class GroupStart(string text) : ContentView
    {
        public string Text { get; } = text;
    }

    /// <summary>The settings page showing just one section (from the More tab).</summary>
    public static SettingsPage For(IServiceProvider services, string section)
    {
        var page = services.GetRequiredService<SettingsPage>();
        page.ShowSection(section);
        return page;
    }

    /// <summary>Lays out one section (or all of them) as cards; Save appears where there's something to save.</summary>
    private void ShowSection(string? section)
    {
        // A view can only have one parent: take every control out of its previous card first.
        foreach (var view in _sections.Values.SelectMany(s => s.Views).Append(_save).Append(_status))
        {
            if (view.Parent is Layout parent)
            {
                parent.Children.Remove(view);
            }
        }
        _layout = new VerticalStackLayout { Padding = new Thickness(16, 12, 16, 24), Spacing = 12 };
        var keys = section is not null && _sections.ContainsKey(section) ? [section] : _sections.Keys.ToArray();
        Title = keys.Length == 1 ? _sections[keys[0]].Title : "Settings";
        foreach (var key in keys)
        {
            var (title, views) = _sections[key];
            if (keys.Length > 1)
            {
                _layout.Children.Add(DeltaTheme.Heading(title, 20).Apply(h => h.Margin = new Thickness(4, 12, 0, 0)));
            }
            // Each caption starts a group: its label above, its controls in their own card.
            VerticalStackLayout? card = null;
            foreach (var view in views)
            {
                if (view is GroupStart group)
                {
                    _layout.Children.Add(DeltaTheme.SectionLabel(group.Text));
                    card = null;
                    continue;
                }
                if (card is null)
                {
                    card = new VerticalStackLayout { Spacing = 12 };
                    _layout.Children.Add(DeltaTheme.Card(card));
                }
                card.Children.Add(view);
            }
        }
        if (keys.Any(k => k is "connection" or "voice"))
        {
            _layout.Children.Add(_save);
            _layout.Children.Add(_status);
        }
        Content = new ScrollView { Content = _layout };
    }


    protected override async void OnAppearing()
    {
        base.OnAppearing();
        _ = LoadPairingAsync();
        _ = LoadWatchesAsync();
        await LoadModelsAsync();
        _ = LoadBriefTimesAsync();
        _contactsStatus.Text = ContactSync.LastSync is { } synced ? $"Last synced {synced.ToLocalTime():MMM d h:mm tt}." : "Not synced yet.";
        _ = LoadOfflineAsync();
        var waiting = TextOutbox.Count;
        _smsStatus.Text = (!_settings.ReadSms ? "Off." : SmsReader.HasPermission(Platform.AppContext) ? "On." : "Needs the SMS permission.")
            + (waiting > 0 ? $" {waiting} batch(es) waiting to reach Delta." : "");
        _messagesStatus.Text = !_settings.ReadMessages ? "Off."
            : MessageReader.IsEnabled(Platform.AppContext) ? "On."
            : "Needs notification access: Android settings → Notification access (\"Device & app notifications\") → Delta.";
        _wakeStatus.Text = WakeWordListener.State;
        WakeWordListener.StateChanged -= OnWakeState;
        WakeWordListener.StateChanged += OnWakeState;
        _ = RefreshWakeRetrainAsync();
    }

    private async Task RetrainWakeWordAsync()
    {
        _wakeRetrain.IsEnabled = false;
        try
        {
            var status = await WakeWordModels.RetrainAsync(_delta, line => MainThread.BeginInvokeOnMainThread(() => _wakeRetrainStatus.Text = line));
            _wakeRetrainStatus.Text = WakeWordModels.Describe(status);
        }
        catch (Exception ex)
        {
            _wakeRetrainStatus.Text = $"Couldn't retrain: {ex.Message}";
        }
        finally
        {
            _wakeRetrain.IsEnabled = true;
        }
        _ = RefreshWakeRetrainAsync();
    }

    /// <summary>Shows Delta's retrain status; while one runs, checks again every 20 s while this page is open.</summary>
    private async Task RefreshWakeRetrainAsync()
    {
        try
        {
            if (await WakeWordModels.UpdateAsync(_delta))
            {
                _wakeStatus.Text = WakeWordListener.State;
            }
            var status = await _delta.GetWakeStatusAsync();
            _wakeRetrainStatus.Text = WakeWordModels.Describe(status);
            var running = (string?)status["state"] == "running";
            _wakeRetrain.IsEnabled = !running;
            if (running && _wakePoll is null)
            {
                _wakePoll = Dispatcher.CreateTimer();
                _wakePoll.Interval = TimeSpan.FromSeconds(20);
                _wakePoll.Tick += async (_, _) => await RefreshWakeRetrainAsync();
                _wakePoll.Start();
            }
            else if (!running && _wakePoll is not null)
            {
                _wakePoll.Stop();
                _wakePoll = null;
            }
        }
        catch (Exception ex)
        {
            _wakeRetrainStatus.Text = WakeWordModels.LocalVersion > 0
                ? $"Using your trained model (v{WakeWordModels.LocalVersion}). Couldn't reach Delta: {ex.Message}"
                : $"Couldn't reach Delta: {ex.Message}";
        }
    }

    protected override void OnDisappearing()
    {
        _wakePoll?.Stop();
        _wakePoll = null;
        WakeWordListener.StateChanged -= OnWakeState;
        StopWatchPairing();
        base.OnDisappearing();
    }

    private void OnWakeState(string state) => _wakeStatus.Text = state;

    private async Task SetWakeWordAsync(bool on)
    {
        _settings.WakeWord = on;
        if (!on)
        {
            WakeWordListener.Stop();
            return;
        }
        if (await Permissions.RequestAsync<Permissions.Microphone>() != PermissionStatus.Granted)
        {
            _wakeStatus.Text = "Microphone permission is needed.";
            return;
        }
        if (!AssistantService.IsRunning)
        {
            AssistantService.Start();  // it starts the listener once it's up
            return;
        }
        WakeWordListener.Start(Platform.AppContext);
    }

    // ---- offline ------------------------------------------------------------------------

    private async Task LoadOfflineAsync()
    {
        var pending = _delta.Offline.PendingCount;
        var snapshot = _delta.Offline.SnapshotTime;
        _offlineStatus.Text = (_delta.Reachable == false ? "Delta can't be reached right now. " : "")
            + (pending == 0 ? "Everything's synced." : $"{pending} change(s) waiting to sync.")
            + (snapshot is { } at ? $" Offline copy from {at.ToLocalTime():MMM d h:mm tt}." : " No offline copy yet (it's saved after the next sync).");
        _claudeStatus.Text = await Assistant.Local.ClaudeDirect.IsConfiguredAsync()
            ? $"Ready ({Assistant.Local.ClaudeDirectSettings.Model})." + (Assistant.Local.ClaudeDirectSettings.OverBudget ? " Today's budget is used up." : "")
            : "Not set up yet: it's set up the next time the phone syncs with Delta.";
        var (status, model) = await _nano.StatusAsync();
        _nanoStatus.Text = status switch
        {
            "Available" => $"Ready{(model is { Length: > 0 } ? $" ({model})" : "")}.",
            "Downloadable" => "Supported, not downloaded yet.",
            "Downloading" => "Android is downloading it.",
            _ => status,
        };
        _nanoPrepare.IsVisible = status == "Downloadable";
        ShowGemma(OnDevice.GemmaModel.Downloaded, null);
        var recent = Assistant.Offline.OfflineLog.Recent(15);
        _offlineLog.Text = recent.Length == 0 ? "Nothing yet." : string.Join("\n", recent.Reverse());
    }

    private async Task SyncNowAsync()
    {
        _syncNow.IsEnabled = false;
        try
        {
            var synced = await _delta.SyncAsync();
            if (synced)
            {
                await _delta.RefreshOfflineDataAsync();
            }
            await LoadOfflineAsync();
            if (!synced)
            {
                _offlineStatus.Text = "Couldn't reach Delta. " + _offlineStatus.Text;
            }
        }
        finally
        {
            _syncNow.IsEnabled = true;
        }
    }

    private async Task GemmaDownloadAsync()
    {
        if (OnDevice.GemmaModel.IsDownloading)
        {
            OnDevice.GemmaModel.CancelDownload();
            return;
        }
        if (!Connectivity.Current.ConnectionProfiles.Contains(ConnectionProfile.WiFi)
            && !await DeltaSheet.ConfirmAsync("Not on Wi-Fi", "The offline model is 2.6 GB. Download it over mobile data now, or cancel and wait for Wi-Fi?", "Download now", Icons.CloudDownload))
        {
            return;
        }
        OnDevice.GemmaModel.StartDownload();
        ShowGemma(OnDevice.GemmaModel.Downloaded, null);
    }

    private void OnGemmaProgress(long done, string? error) => MainThread.BeginInvokeOnMainThread(() => ShowGemma(done, error));

    private void ShowGemma(long done, string? error)
    {
        var downloaded = OnDevice.GemmaModel.IsDownloaded;
        var downloading = OnDevice.GemmaModel.IsDownloading;
        var size = OnDevice.GemmaModel.Size / 1_000_000;
        _gemmaStatus.Text = downloaded ? "Downloaded; ready."
            : downloading ? $"Downloading: {done / 1_000_000:N0} of {size:N0} MB."
            : done > 0 ? $"Paused at {done / 1_000_000:N0} of {size:N0} MB." + (error is { Length: > 0 } && error != "Paused" ? $" {error}" : "")
            : "Not downloaded.";
        _gemmaProgress.IsVisible = downloading || (!downloaded && done > 0);
        _gemmaProgress.Progress = (double)done / OnDevice.GemmaModel.Size;
        _gemmaDownload.IsVisible = !downloaded;
        _gemmaDownload.Text = downloading ? "Pause" : done > 0 ? "Resume download" : "Download (2.6 GB)";
        _gemmaDelete.IsVisible = downloaded;
    }

    private async Task SetShareLocationAsync(bool on)
    {
        _settings.ShareLocation = on;
        var context = Platform.AppContext;
        if (!on)
        {
            LocationReporter.Stop();
            _shareStatus.Text = "Off.";
            return;
        }
        if (await Permissions.RequestAsync<Permissions.LocationWhenInUse>() != PermissionStatus.Granted)
        {
            _shareStatus.Text = "Location permission is needed.";
            return;
        }
        LocationReporter.Start(context);
        _shareStatus.Text = Geofences.HasPermission(context)
            ? "On, including in the background."
            : "On while the app is open. For background updates, allow location \"all the time\" (Android settings → Apps → Delta → Permissions).";
    }

    private sealed class CallPermissions : Permissions.BasePlatformPermission
    {
        public override (string androidPermission, bool isRuntime)[] RequiredPermissions =>
            [.. CallWatcher.Permissions.Select(p => (p, true))];
    }

    private async Task SetCallRemindersAsync(bool on)
    {
        _settings.CallReminders = on;
        var context = Platform.AppContext;
        if (!on)
        {
            CallWatcher.Stop(context);
            _callStatus.Text = "";
            return;
        }
        await Permissions.RequestAsync<CallPermissions>();
        if (!CallWatcher.HasPermission(context))
        {
            _callStatus.Text = "Needs the Phone and Call logs permissions (Android settings → Apps → Delta → Permissions).";
            return;
        }
        CallWatcher.Start(context);
        _callStatus.Text = "On.";
    }

    private sealed class ReadSmsPermission : Permissions.BasePlatformPermission
    {
        public override (string androidPermission, bool isRuntime)[] RequiredPermissions =>
            [(Android.Manifest.Permission.ReadSms, true)];
    }

    private async Task SetReadSmsAsync(bool on)
    {
        _settings.ReadSms = on;
        if (!on)
        {
            _smsStatus.Text = "Off.";
            return;
        }
        if (await Permissions.RequestAsync<ReadSmsPermission>() != PermissionStatus.Granted)
        {
            _smsStatus.Text = "The SMS permission is needed (Android settings → Apps → Delta → Permissions → SMS).";
            return;
        }
        _smsStatus.Text = "On. Catching up on the last 48 hours…";
        await SmsReader.SyncAsync(Platform.AppContext);
        await TextOutbox.FlushAsync();
        _smsStatus.Text = TextOutbox.Count is var waiting and > 0 ? $"On. {waiting} batch(es) waiting to reach Delta." : "On. Up to date.";
    }

    private async Task SetReadMessagesAsync(bool on)
    {
        _settings.ReadMessages = on;
        if (!on)
        {
            _messagesStatus.Text = "Off.";
            return;
        }
        if (MessageReader.IsEnabled(Platform.AppContext))
        {
            _messagesStatus.Text = "On.";
            return;
        }
        await DeltaSheet.NoticeAsync("Notification access",
            "Android only lets an app read other apps' notifications with \"notification access\". On the next screen, " +
            "turn on Delta, then come back.", "Open settings");
        try
        {
            var intent = new Android.Content.Intent(Android.Provider.Settings.ActionNotificationListenerSettings)
                .AddFlags(Android.Content.ActivityFlags.NewTask);
            Platform.AppContext.StartActivity(intent);
        }
        catch (Exception ex)
        {
            _messagesStatus.Text = $"Couldn't open the settings: {ex.Message}";
            return;
        }
        _messagesStatus.Text = "Turn on Delta under notification access; this updates when you come back.";
    }

    private static bool IsInstalled(string package)
    {
        try
        {
            Platform.AppContext.PackageManager!.GetPackageInfo(package, 0);
            return true;
        }
        catch (Android.Content.PM.PackageManager.NameNotFoundException)
        {
            return false;
        }
    }

    /// <summary>
    /// Turning on asks for location (precise), then "Allow all the time", which Android only offers
    /// on the app's settings page; then registers the store fences.
    /// </summary>
    private async Task SetLocationRemindersAsync(bool on)
    {
        if (_settingLocation)
        {
            return;
        }
        var context = Platform.AppContext;
        if (!on)
        {
            _settings.LocationReminders = false;
            _locationStatus.Text = "Off.";
            try
            {
                await Geofences.RemoveAllAsync(context);
            }
            catch (Exception ex)
            {
                _locationStatus.Text = $"Off (couldn't clear the fences: {ex.Message}).";
            }
            return;
        }

        if (await Permissions.RequestAsync<Permissions.LocationWhenInUse>() != PermissionStatus.Granted)
        {
            Revert("Location permission is needed.");
            return;
        }
        if (!Geofences.HasPermission(context))
        {
            await DeltaSheet.NoticeAsync("Allow all the time",
                "So reminders work while the phone is in your pocket, Delta needs location \"all the time\". " +
                "On the next screen choose Permissions → Location → Allow all the time, then come back.", "Continue");
            await Permissions.RequestAsync<Permissions.LocationAlways>();
            if (!Geofences.HasPermission(context))
            {
                AppInfo.ShowSettingsUI();
                Revert("Choose Location → \"Allow all the time\" in Delta's app settings, then turn this on again.");
                return;
            }
        }

        _settings.LocationReminders = true;
        _locationStatus.Text = "Finding nearby stores…";
        try
        {
            var loading = await Geofences.RegisterAsync(context, null, CancellationToken.None);
            Geofences.Start(context);
            _locationStatus.Text = loading
                ? "On. Delta is still looking up stores around here; it'll pick them up in a few minutes."
                : "On. Watching the stores around you.";
        }
        catch (Exception ex)
        {
            _locationStatus.Text = $"On, but couldn't set up the stores yet ({ex.Message}). It retries on its own.";
            Geofences.Start(context);
        }

        void Revert(string message)
        {
            _settingLocation = true;
            _locationReminders.IsToggled = false;
            _settingLocation = false;
            _locationStatus.Text = message;
        }
    }

    private async Task SyncContactsAsync()
    {
        _contactsStatus.Text = "Syncing…";
        try
        {
            var stored = await ContactSync.SyncAsync(_delta, force: true);
            _contactsStatus.Text = stored is { } n ? $"Synced {n} contacts." : "Contacts permission is needed (Android settings → Apps → Delta → Permissions).";
        }
        catch (Exception ex)
        {
            _contactsStatus.Text = $"Couldn't sync: {ex.Message}";
        }
    }

    private async Task LoadBriefTimesAsync()
    {
        _loadingBriefs = true;
        try
        {
            (_morningBrief.Time, _eveningBrief.Time) = await _delta.GetBriefTimesAsync();
            _briefStatus.Text = "";
        }
        catch (Exception ex)
        {
            _briefStatus.Text = $"Couldn't reach Delta: {ex.Message}";
        }
        finally
        {
            _loadingBriefs = false;
        }
    }

    private async Task SaveBriefTimeAsync(string kind, TimeSpan? time)
    {
        if (_loadingBriefs || time is not { } at)
        {
            return;
        }
        try
        {
            await _delta.SetBriefTimesAsync(kind == "morning" ? at : null, kind == "evening" ? at : null);
            _briefStatus.Text = $"The {(kind == "morning" ? "morning brief" : "evening wrap-up")} now comes at {DateTime.Today.Add(at):h:mm tt}.";
        }
        catch (Exception ex)
        {
            _briefStatus.Text = $"Couldn't save: {ex.Message}";
        }
    }

    private async Task LoadModelsAsync()
    {
        if (!_settings.IsPaired)
        {
            return;
        }
        _loadingModels = true;
        try
        {
            var (current, models) = await _delta.GetModelsAsync();
            _deltaModels = models.ToList();
            _deltaModel.ItemsSource = _deltaModels.Select(m => m.Label).ToList();
            _deltaModel.SelectedIndex = _deltaModels.FindIndex(m => m.Provider == current.Provider && m.Model == current.Model);
        }
        catch (Exception ex)
        {
            _deltaModels = [];
            _deltaModel.ItemsSource = new List<string> { "Couldn't reach Delta" };
            _deltaModel.SelectedIndex = 0;
            _status.Text = $"Delta: {ex.Message}";
        }
        finally
        {
            _loadingModels = false;
        }
    }

    private async Task SwitchModelAsync()
    {
        if (_loadingModels || _deltaModel.SelectedIndex < 0 || _deltaModel.SelectedIndex >= _deltaModels.Count)
        {
            return;
        }
        try
        {
            var current = await _delta.SetModelAsync(_deltaModels[_deltaModel.SelectedIndex]);
            _status.Text = $"Delta now uses {current.Label}.";
        }
        catch (Exception ex)
        {
            _status.Text = $"Couldn't switch the model: {ex.Message}";
        }
    }

    private async Task SaveAsync()
    {
        try
        {
            await SaveCoreAsync();
        }
        catch (Exception ex)
        {
            _status.Text = $"Couldn't save: {ex.Message}";
        }
    }

    private Task SaveCoreAsync()
    {
        if ((HomeNetwork.Problem(_deltaRemoteUrl.Text, "Internet address") ?? HomeNetwork.Problem(_deltaUrl.Text, "Home address")) is { } problem)
        {
            _status.Text = problem;
            return Task.CompletedTask;
        }
        _settings.DeltaUrl = _deltaUrl.Text ?? string.Empty;
        _settings.DeltaRemoteUrl = _deltaRemoteUrl.Text ?? string.Empty;
        _settings.SpeakMode = (Voice.SpeakMode)Math.Max(0, _speakMode.SelectedIndex);
        _settings.UseHeadsetMic = _headsetMic.IsToggled;
        _settings.PreferOnDeviceSpeech = _onDeviceSpeech.IsToggled;
        _status.Text = "Saved.";
        return Task.CompletedTask;
    }

    // ---- pairing with Delta -------------------------------------------------------------

    private async Task LoadPairingAsync()
    {
        var paired = _settings.IsPaired;
        _pairCode.IsVisible = _pair.IsVisible = _roomHint.IsVisible = _roomSetup.IsVisible = !paired;
        _unpair.IsVisible = paired;
        if (!paired)
        {
            _pairStatus.Text = "This phone isn't paired with Delta yet.";
            return;
        }
        _pairStatus.Text = $"Paired as \"{_settings.DeviceName}\".";
        try
        {
            var me = await _delta.GetMeAsync();
            _pairStatus.Text = $"Paired as \"{me.Name}\" since {me.Paired.ToLocalTime():MMM d}.";
        }
        catch (NotPairedException ex)
        {
            _settings.ClearPairing();
            await LoadPairingAsync();
            _pairStatus.Text = ex.Message;
        }
        catch (Exception)
        {
            // Delta can't be reached right now: the saved pairing still stands.
        }
    }

    private async Task PairAsync()
    {
        var code = new string((_pairCode.Text ?? "").Where(char.IsAsciiDigit).ToArray());
        if (code.Length != 6)
        {
            _pairStatus.Text = "The code has 6 digits.";
            return;
        }
        await SaveCoreAsync();  // the addresses to pair through
        _pair.IsEnabled = false;
        _pairStatus.Text = "Pairing…";
        try
        {
            await _delta.PairAsync(code, DeviceInfo.Current.Name is { Length: > 0 } name ? name : DeviceInfo.Current.Model);
            _pairCode.Text = "";
            await LoadPairingAsync();
            _ = LoadModelsAsync();
            // Everything that waited for a pairing (background service, contacts, notifications) starts now.
            _ = AppStartup.RunAsync(Handler?.MauiContext?.Services ?? IPlatformApplication.Current!.Services);
        }
        catch (Exception ex)
        {
            _pairStatus.Text = $"Couldn't pair: {ex.Message}";
        }
        finally
        {
            _pair.IsEnabled = true;
        }
    }

    private async Task UnpairAsync()
    {
        if (_settings.DeviceId is not { } id
            || !await DeltaSheet.ConfirmAsync("Unpair this phone?", "Delta stops answering this phone until it's paired again with a new code from Delta's website. Your data stays on Delta.", "Unpair", Icons.Block))
        {
            return;
        }
        try
        {
            await _delta.UnpairAsync(id);
        }
        catch (Exception ex) when (ex is not NotPairedException)
        {
            _pairStatus.Text = $"Couldn't unpair: {ex.Message}";
            return;
        }
        catch (NotPairedException)
        {
            _settings.ClearPairing();  // Delta had already forgotten it
        }
        await LoadPairingAsync();
    }

    // ---- watches ----------------------------------------------------------------------------

    private async Task LoadWatchesAsync()
    {
        var watches = await _watchPairing.ListAsync();
        _watches.Children.Clear();
        if (watches.Count == 0)
        {
            _watches.Children.Add(DeltaTheme.Secondary("No watch is paired with this phone."));
        }
        foreach (var watch in watches)
        {
            var forget = new DeltaButton("Forget", compact: true);
            forget.Clicked += async (_, _) =>
            {
                if (await DeltaSheet.ConfirmAsync($"Forget {watch.Name}?", "The phone stops listening to it. It can be paired again.", "Forget", Icons.Delete))
                {
                    await _router.ForgetWatchAsync(watch.DeviceId);
                    await LoadWatchesAsync();
                }
            };
            var row = new Grid { ColumnDefinitions = [new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Auto)], ColumnSpacing = 8 };
            row.Add(new VerticalStackLayout
            {
                VerticalOptions = LayoutOptions.Center,
                Children =
                {
                    DeltaTheme.Body(watch.Name, 15),
                    DeltaTheme.Secondary($"Paired {watch.Paired.ToLocalTime():MMM d}", 12),
                },
            }, 0);
            row.Add(forget, 1);
            _watches.Children.Add(row);
        }
    }

    /// <summary>Two minutes for an unpaired watch to ask (START on its home screen); the user compares the codes.</summary>
    private void OpenWatchPairing()
    {
        _watchPairing.PairRequested -= OnWatchPairRequested;
        _watchPairing.PairRequested += OnWatchPairRequested;
        _watchPairing.OpenPairing();
        _watchStatus.Text = "Waiting for the watch: open Delta on it and press START (or hold UP → Pair with phone).";
        var attempt = ++_watchPairingAttempt;
        Dispatcher.StartTimer(TimeSpan.FromMinutes(2), () =>
        {
            if (attempt == _watchPairingAttempt && _watchStatus.Text.StartsWith("Waiting", StringComparison.Ordinal))
            {
                StopWatchPairing();
                _watchStatus.Text = "No watch asked to pair. Tap Pair a watch to try again.";
            }
            return false;
        });
    }

    // Each tap on Pair a watch starts its own two minutes; only the latest one's timer closes the window.
    private int _watchPairingAttempt;

    private void StopWatchPairing()
    {
        _watchPairing.PairRequested -= OnWatchPairRequested;
        _watchPairing.ClosePairing();
    }

    private void OnWatchPairRequested(WatchLink.WatchPairRequest request) => MainThread.BeginInvokeOnMainThread(async () =>
    {
        StopWatchPairing();
        var code = request.Code.Length == 6 ? $"{request.Code[..3]} {request.Code[3..]}" : request.Code;
        if (await DeltaSheet.ConfirmAsync($"Pair {request.DeviceName}?", $"Does the watch show {code}? If it doesn't, cancel.", "Yes, pair", Icons.Watch))
        {
            await _router.CompletePairingAsync(request);
            _watchStatus.Text = $"Paired with {request.DeviceName}.";
            await LoadWatchesAsync();
        }
        else
        {
            await _router.DeclinePairingAsync(request);
            _watchStatus.Text = "Not paired.";
        }
    });
}
