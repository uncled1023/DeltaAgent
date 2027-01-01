using Delta.Phone.Assistant;

namespace Delta.Phone;

/// <summary>
/// Settings (from More, on any tab), as pages (docs/orchestrator.md, "Settings, as pages"), the same as the website's:
/// Devices, each Workspace, Delta, and then what's this phone's own. A status shows where there is one (Delta reachable,
/// the message bridges, a workspace in touch).
/// </summary>
public sealed class SettingsHomePage : ContentPage
{
    private readonly DeltaClient _delta;
    private readonly AssistantSettings _settings;
    private readonly ContentView _connectionStatus = new();
    private readonly VerticalStackLayout _workspaces = new() { Spacing = 0 };

    /// <summary>Checks Delta for a newer version, and offers Android's installer when there is one.</summary>
    private async Task UpdatesAsync(PhoneUpdates updates)
    {
        await updates.CheckAsync(CancellationToken.None);
        if (updates.Ready is { } ready)
        {
            if (await DisplayAlertAsync($"Delta {ready.Manifest.Version}", "Checked and signed by your Delta. Android asks you to confirm (the first time, to allow Delta to install apps).", "Install", "Not now"))
            {
                await updates.InstallAsync();
            }
            return;
        }
        await DisplayAlertAsync("Updates", updates.Problem ?? $"Version {PhoneUpdates.Running} is the newest.", "OK");
    }

    public SettingsHomePage(IServiceProvider services, DeltaClient delta, AssistantSettings appSettings)
    {
        _delta = delta;
        _settings = appSettings;
        Title = "Settings";
        this.Styled();

        Task Section(string key) => Navigation.PushAsync(SettingsPage.For(services, key));
        static Border Group(params View[] rows)
        {
            var stack = new VerticalStackLayout();
            for (var i = 0; i < rows.Length; i++)
            {
                if (i > 0 && rows[i] is not BoxView && rows[i - 1] is not BoxView)
                {
                    stack.Children.Add(DeltaTheme.Divider());
                }
                stack.Children.Add(rows[i]);
            }
            return DeltaTheme.Card(stack);
        }

        _workspaces.Children.Add(DeltaTheme.Secondary("…", 13));

        Content = new ScrollView
        {
            Content = new VerticalStackLayout
            {
                Padding = new Thickness(16, 12, 16, 24),
                Spacing = 12,
                Children =
                {
                    DeltaTheme.SectionLabel("Your spaces"),
                    DeltaTheme.Card(_workspaces),
                    DeltaTheme.SectionLabel("What Delta may do"),
                    Group(
                        DeltaTheme.Row(Icons.Bolt, "What Delta may do", "By itself or after asking, its routines, and who it may message",
                            onTap: () => Navigation.PushAsync(new ActionsPage(_delta, permissions: true))),
                        DeltaTheme.Row(Icons.Notebook, "Your rules", "What Delta always or never does, and what it does on a schedule",
                            onTap: () => Navigation.PushAsync(new NotebookPage(_delta, rules: true)))),
                    DeltaTheme.SectionLabel("Notifications"),
                    Group(
                        DeltaTheme.Row(Icons.Alarm, "Briefs", "Morning brief and evening wrap-up times", onTap: () => Section("briefings")),
                        DeltaTheme.Row(Icons.Bell, "What may buzz you", "Nudges a day, and quiet hours",
                            onTap: () => Navigation.PushAsync(new DeltaSettingsPage(_delta, "notifications")))),
                    DeltaTheme.SectionLabel("Claude and usage"),
                    Group(
                        DeltaTheme.Row(Icons.Delta, "Delta's model", "Claude or a local model", onTap: () => Section("delta")),
                        DeltaTheme.Row(Icons.Health, "Limits and usage", "How much Delta may use a day, and what it used today",
                            onTap: () => Navigation.PushAsync(new DeltaSettingsPage(_delta, "usage")))),
                    DeltaTheme.SectionLabel("Devices and security"),
                    Group(
                        DeltaTheme.Row(Icons.Bolt, "Connection", "Delta's address and pairing", _connectionStatus, () => Section("connection")),
                        DeltaTheme.Row(Icons.Lock, "Devices and security", "Your devices, and which can open what your spaces send", onTap: () => Navigation.PushAsync(new Sealing.EncryptionPage())),
                        DeltaTheme.Row(Icons.Refresh, "Reset your password", "For Delta's website, when you've forgotten it", onTap: () => Navigation.PushAsync(new ResetPasswordPage())),
                        DeltaTheme.Row(Icons.Watch, "Watch", "Pair your watch with this phone", onTap: () => Section("watch"))),
                    DeltaTheme.SectionLabel("History and advanced"),
                    Group(
                        DeltaTheme.Row(Icons.History, "History", "What you and Delta changed, and undoing it", onTap: () => Navigation.PushAsync(new HistoryPage(_delta))),
                        DeltaTheme.Row(Icons.Work, "Desks", "Each looks over one part of your life every day", onTap: () => Navigation.PushAsync(new DesksPage(_delta))),
                        DeltaTheme.Row(Icons.Lightbulb, "What it learned", "The weekly tidying, how hard it thinks, and what it learns from",
                            onTap: () => Navigation.PushAsync(new LearningPage(_delta))),
                        DeltaTheme.Row(Icons.Settings, "Advanced", "Where the home is, search, and checks across spaces",
                            onTap: () => Navigation.PushAsync(new DeltaSettingsPage(_delta, "advanced")))),
                    DeltaTheme.SectionLabel("This phone"),
                    Group(
                        DeltaTheme.Row(Icons.Inbox, "Sources", "Contacts, SMS, texts and voicemail", onTap: () => Section("sources")),
                        DeltaTheme.Row(Icons.Bell, "Reminders", "Location and people", onTap: () => Section("reminders")),
                        DeltaTheme.Row(Icons.Today, "Today screen", "Weather app", onTap: () => Section("today")),
                        DeltaTheme.Row(Icons.Voice, "Voice", "Speaking replies and microphones", onTap: () => Section("voice")),
                        DeltaTheme.Row(Icons.CloudOff, "Offline", "Answering and changes without Delta", onTap: () => Section("offline")),
                        DeltaTheme.Row(Icons.Refresh, "Updates", $"Version {PhoneUpdates.Running}: new versions come from Delta, signed with its key",
                            onTap: () => UpdatesAsync(services.GetRequiredService<PhoneUpdates>()))),
                },
            },
        };
    }

    /// <summary>Each workspace, opening its page.</summary>
    private async Task LoadWorkspacesAsync()
    {
        IReadOnlyList<WorkspaceInfo> list;
        HostInfo host;
        bool approved;
        try
        {
            list = await _delta.GetWorkspacesAsync();
            host = await _delta.GetHostAsync().ContinueWith(t => t.IsCompletedSuccessfully ? t.Result : new HostInfo(false, null, []));
            approved = await Sealing.Sealed.StatusAsync().ContinueWith(t => t.IsCompletedSuccessfully && t.Result.Approved);
        }
        catch (Exception)
        {
            _workspaces.Children.Clear();
            _workspaces.Children.Add(DeltaTheme.Secondary("Couldn't reach Delta.", 13));
            return;
        }
        _workspaces.Children.Clear();
        if (list.Count == 0)
        {
            _workspaces.Children.Add(DeltaTheme.Secondary(host.Running && approved ? "None yet." : "None yet. Add one on Delta's website (Settings → Spaces).", 13));
        }
        foreach (var w in list)
        {
            if (_workspaces.Children.Count > 0)
            {
                _workspaces.Children.Add(DeltaTheme.Divider());
            }
            var name = w.Name;
            var chip = !w.Approved ? DeltaTheme.Chip("Waiting", DeltaTheme.WarningSoft, DeltaTheme.Warning)
                : w.Online ? DeltaTheme.Chip("Connected", DeltaTheme.SuccessSoft, DeltaTheme.Success)
                : DeltaTheme.Chip("Out of touch", DeltaTheme.WarningSoft, DeltaTheme.Warning);
            var open = (string?)w.Settings["out"] == "full";
            if (host.StateOf(name) is { } hosted && hosted != "running")
            {
                chip = DeltaTheme.Chip(char.ToUpperInvariant(hosted[0]) + hosted[1..], DeltaTheme.WarningSoft, DeltaTheme.Warning);
            }
            _workspaces.Children.Add(DeltaTheme.Row(open ? Icons.Eye : Icons.Lock, Workspaces.Name(name),
                open ? "Open: Delta can read what's in it" : "Sealed: Delta sees only an outline", chip, () => Navigation.PushAsync(new Sealing.WorkspacePage(name))));
        }
        // Delta Host, on the server: a workspace added there, and every one updated to Delta's version, signed by this phone.
        if (host.Running && approved)
        {
            _workspaces.Children.Add(DeltaTheme.Divider());
            _workspaces.Children.Add(DeltaTheme.Row(Icons.Add, "Add a space on the server", "Delta Host installs and pairs it. For another machine, use the website.",
                onTap: AddOnServerAsync));
            if (host.Workspaces.Count > 0 && host.Server)
            {
                _workspaces.Children.Add(DeltaTheme.Divider());
                _workspaces.Children.Add(DeltaTheme.Row(Icons.Refresh, "Update the server's spaces",
                    $"Each gets the app Delta runs now{(host.Version is { } v ? $" ({v})" : "")}", onTap: UpdateOnServerAsync));
            }
        }
    }

    private async Task AddOnServerAsync()
    {
        var name = (await DisplayPromptAsync("Add a space", "Its name: lowercase letters, digits and dashes (work, club).", "Create", "Cancel",
            maxLength: 32, keyboard: Keyboard.Plain))?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(name))
        {
            return;
        }
        try
        {
            await Sealing.Sealed.AskHostAsync("create", name);
        }
        catch (Exception ex)
        {
            await DisplayAlert("Delta Host", $"Couldn't create it: {ex.Message}", "OK");
            return;
        }
        await Navigation.PushAsync(new Sealing.WorkspacePage(name));
    }

    private async Task UpdateOnServerAsync()
    {
        if (!await DisplayAlert("Update the server's spaces?", "Each one stops, gets the app Delta runs now, and starts again if it was running.", "Update", "Cancel"))
        {
            return;
        }
        try
        {
            await Sealing.Sealed.AskHostAsync("update", null);
            await DisplayAlert("Delta Host", "Updated.", "OK");
        }
        catch (Exception ex)
        {
            await DisplayAlert("Delta Host", $"Couldn't update them: {ex.Message}", "OK");
        }
        await LoadWorkspacesAsync();
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        if (!_settings.IsPaired)
        {
            _connectionStatus.Content = DeltaTheme.Chip("Not paired", DeltaTheme.WarningSoft, DeltaTheme.Warning);
            return;
        }
        _ = LoadWorkspacesAsync();
        try
        {
            await _delta.GetDeltaSettingsAsync();  // throws when Delta can't be reached
            _connectionStatus.Content = DeltaTheme.Chip("Online", DeltaTheme.SuccessSoft, DeltaTheme.Success);
            await _delta.GetPagePlacesAsync(fresh: true);  // the workspaces the pages can be read in, as they are now
        }
        catch (Exception)
        {
            _connectionStatus.Content = DeltaTheme.Chip("Offline", DeltaTheme.DangerSoft, DeltaTheme.Danger);
        }
    }
}
