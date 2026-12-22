using Delta.Phone.Assistant;
using Delta.Phone.WatchLink;

namespace Delta.Phone;

/// <summary>
/// The app's frame: bottom tabs Today · Chat · Loops · Trips · More, each with its own navigation
/// stack. Today is the home screen. The assistant gesture and "Share → Delta" switch to Chat.
/// </summary>
public sealed class AppShell : Shell
{
    private readonly IServiceProvider _services;
    private bool _started;

    public AppShell(IServiceProvider services)
    {
        _services = services;
        // Serves the watch from app start, whichever tab is open.
        services.GetRequiredService<WatchMessageRouter>();

        FlyoutBehavior = FlyoutBehavior.Disabled;
        this.Themed(BackgroundColorProperty, DeltaTheme.Page);
        this.Themed(Shell.TabBarBackgroundColorProperty, DeltaTheme.Surface);
        this.Themed(Shell.TabBarForegroundColorProperty, DeltaTheme.Accent);
        this.Themed(Shell.TabBarTitleColorProperty, DeltaTheme.Accent);
        this.Themed(Shell.TabBarUnselectedColorProperty, DeltaTheme.TextMuted);
        this.Themed(Shell.BackgroundColorProperty, DeltaTheme.Page);   // navigation bar
        this.Themed(Shell.ForegroundColorProperty, DeltaTheme.Text);
        this.Themed(Shell.TitleColorProperty, DeltaTheme.Text);

        var tabs = new TabBar();
        tabs.Items.Add(Tab<TodayPage>("Today", Icons.Today, HomeRoute));
        tabs.Items.Add(Tab<ChatPage>("Chat", Icons.Chat, "chat"));
        tabs.Items.Add(Tab<LoopsPage>("Loops", Icons.Loops, "loops"));
        tabs.Items.Add(Tab<TripsPage>("Trips", Icons.Trips, "trips"));
        tabs.Items.Add(new ShellContent
        {
            Title = "More",
            Route = "more",
            Icon = DeltaTheme.IconSource(Icons.More, 24),
            ContentTemplate = new DataTemplate(() => new ContentPage()),  // never shown: More opens a menu
        });
        Items.Add(tabs);
        Navigating += OnNavigating;
    }

    /// <summary>
    /// Tapping More opens the menu over the current screen instead of switching tabs. Switching to
    /// another tab clears every page opened on the tab being left (a trip, a booking, Settings…), so a
    /// tab always opens at its own main page, however it's reached (its button, a card on Today, a
    /// link in a reply, a notification).
    /// </summary>
    private void OnNavigating(object? sender, ShellNavigatingEventArgs e)
    {
        var more = e.Target?.Location.OriginalString.Contains("more", StringComparison.OrdinalIgnoreCase) == true;
        if (!_leaveIt && e.CanCancel && CurrentPage is IKeepsTyping { Unsaved: true }
            && (e.Source is ShellNavigationSource.Pop or ShellNavigationSource.PopToRoot
                || e.Source is ShellNavigationSource.ShellSectionChanged or ShellNavigationSource.ShellItemChanged && !more))
        {
            e.Cancel();
            var (source, target) = (e.Source, e.Target?.Location);
            Dispatcher.Dispatch(() => _ = AskToLeaveAsync(source, target));
            return;
        }
        if (e.Source is not (ShellNavigationSource.ShellSectionChanged or ShellNavigationSource.ShellItemChanged))
        {
            return;
        }
        if (more && e.CanCancel)
        {
            e.Cancel();
            Dispatcher.Dispatch(ShowMoreMenu);
            return;
        }
        if (CurrentItem?.CurrentItem is { } leaving && leaving.Stack.Count > 1)
        {
            _leaving = leaving;
        }
    }

    private bool _leaveIt;

    /// <summary>Leaving a form with something typed and not saved, by the arrow, the back gesture or another tab: asks, then goes on.</summary>
    private async Task AskToLeaveAsync(ShellNavigationSource source, Uri? target)
    {
        if (!await DeltaSheet.ConfirmAsync("Leave without saving?", "What you changed here isn't saved yet.", "Leave", Icons.Arrow))
        {
            return;
        }
        _leaveIt = true;
        try
        {
            if (source == ShellNavigationSource.Pop)
            {
                await CurrentPage.Navigation.PopAsync();
            }
            else if (source == ShellNavigationSource.PopToRoot)
            {
                await CurrentPage.Navigation.PopToRootAsync();
            }
            else if (target is not null)
            {
                await GoToAsync(target);
            }
        }
        finally
        {
            _leaveIt = false;
        }
    }

    private ShellSection? _leaving;

    protected override async void OnNavigated(ShellNavigatedEventArgs args)
    {
        base.OnNavigated(args);
        if (_leaving is { } section && section != CurrentItem?.CurrentItem)
        {
            _leaving = null;
            await section.Navigation.PopToRootAsync(false);
        }
    }

    /// <summary>
    /// Back walks the way you came: off each page opened on this tab (the top bar's arrow does the
    /// same), then from another tab's main page back to Today, and only from Today out of the app.
    /// </summary>
    protected override bool OnBackButtonPressed()
    {
        if (base.OnBackButtonPressed())
        {
            return true;  // a page handled it, or there was a page to go back from
        }
        if (CurrentItem?.CurrentItem?.CurrentItem?.Route is { } route && route != HomeRoute)
        {
            Dispatcher.Dispatch(() => _ = GoToTabAsync(HomeRoute));
            return true;
        }
        return false;
    }

    private const string HomeRoute = "today";

    /// <summary>The tab's own button while it's already open: back to its main page.</summary>
    public static async Task ResetTabAsync(ShellSection section)
    {
        if (section.Stack.Count > 1)
        {
            await section.Navigation.PopToRootAsync(false);
        }
    }

    private void ShowMoreMenu()
    {
        Task Open(Func<Page> page) => CurrentPage?.Navigation.PushAsync(page()) ?? Task.CompletedTask;
        DeltaSheet.Show("More",
        [
            new(Icons.Note, DeltaTheme.Blue, "Notes", "Meetings, conversations, notes, documents and photos you saved", () => Open(() => new NotesPage(_services.GetRequiredService<DeltaClient>()))),
            new(Icons.Shopping, DeltaTheme.Pink, "Shopping", "The list by store, what you usually buy by now", () => Open(() => new ShoppingPage(_services.GetRequiredService<DeltaClient>()))),
            new(Icons.Shipping, DeltaTheme.Amber, "Packages", "On the way, at the post office, today's mail", () => Open(() => new PackagesPage(_services.GetRequiredService<DeltaClient>()))),
            new(Icons.Money, DeltaTheme.Green, "Money", "Cash plan, cards, promotions, what recurs", () => Open(() => new MoneyPage(_services.GetRequiredService<DeltaClient>()))),
            new(Icons.Goals, DeltaTheme.Blue, "Goals", "What you're working toward, and Delta's picture of right now", () => Open(() => new GoalsPage(_services.GetRequiredService<DeltaClient>()))),
            new(Icons.Bolt, DeltaTheme.Amber, "Actions", "What waits for your tap, what Delta may do by itself, playbooks", () => Open(() => new ActionsPage(_services.GetRequiredService<DeltaClient>()))),
            new(Icons.Health, DeltaTheme.Pink, "Wellness", "How you slept and recovered, trends, workouts", () => Open(() => new WellnessPage(_services.GetRequiredService<DeltaClient>()))),
            new(Icons.Notebook, DeltaTheme.Purple, "Notebook", "What Delta knows and remembers", () => Open(() => _services.GetRequiredService<NotebookPage>())),
            new(Icons.History, DeltaTheme.Teal, "History", "What you and Delta changed, and undoing it", () => Open(() => new HistoryPage(_services.GetRequiredService<DeltaClient>()))),
            new(Icons.Watch, DeltaTheme.Teal, "Watch", "Connection and log", () => Open(() => _services.GetRequiredService<MainPage>())),
            new(Icons.Settings, DeltaTheme.Gray, "Settings", "Connection, model, sources, reminders and more", () => Open(() => _services.GetRequiredService<SettingsHomePage>())),
        ]);
    }

    private ShellContent Tab<T>(string title, string icon, string route) where T : Page => new()
    {
        Title = title,
        Route = route,
        Icon = DeltaTheme.IconSource(icon, 24),
        ContentTemplate = new DataTemplate(() => _services.GetRequiredService<T>()),
    };

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        if (!_started)
        {
            _started = true;
            await AppStartup.RunAsync(_services);
        }
    }

    /// <summary>Switch to a tab by route ("chat", "loops"…).</summary>
    public static Task GoToTabAsync(string route) => Current?.GoToAsync($"//{route}") ?? Task.CompletedTask;
}

/// <summary>A page with a form that isn't saved by itself: leaving it with changes asks first (<see cref="AppShell"/>).</summary>
public interface IKeepsTyping
{
    bool Unsaved { get; }
}
