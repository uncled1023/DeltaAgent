using System.Globalization;
using System.Text.Json.Nodes;
using Delta.Phone.Assistant;
using Tone = Delta.Phone.DeltaTheme.Tone;

namespace Delta.Phone;

/// <summary>
/// The home screen: a glance at what matters now, from Delta's /api/today, laid out like Google's
/// and Samsung's daily briefs. Alerts, a weather hero with the next hours, an
/// "up next" timeline, metric tiles (owe / waiting / replies), who needs you (with avatars), the
/// next trip with a countdown, upcoming plans, "when you talk to" reminders, and today's brief as
/// separate items with category badges. Cards open their tab. Pull down to refresh.
/// </summary>
public sealed class TodayPage : ContentPage
{
    private readonly DeltaClient _delta;
    private readonly IServiceProvider _services;
    private readonly VerticalStackLayout _content = new() { Padding = new Thickness(16, 8, 16, 28), Spacing = 14 };
    private readonly RefreshView _refresh;
    private DateTime _loaded = DateTime.MinValue;
    private Window? _watched;

    // What's asked for by itself, once Today is up: what waits for your tap in every place, and whether you're free at your PC.
    private Everywhere? _waiting;
    private JsonObject? _presence;
    private int _asking;
    private DateTime _liveAt = DateTime.MinValue, _moved = DateTime.MinValue;
    private string _drawn = "";
    private IDispatcherTimer? _pc;
    private bool _showing;
    private Border? _waitingCard;
    private ContentView? _presenceSlot;

    public TodayPage(DeltaClient delta, IServiceProvider services)
    {
        _delta = delta;
        _services = services;
        Title = "Today";
        Shell.SetNavBarIsVisible(this, false);
        SystemBars.PadBelowStatusBar(this);  // no jump on tab switches
        this.Styled();
        _content.Children.Add(new LoadingView());  // until the first load
        _refresh = new RefreshView { Content = new ScrollView { Content = _content } };
        _refresh.Themed(RefreshView.RefreshColorProperty, DeltaTheme.Accent);
        _refresh.Refreshing += async (_, _) => await LoadAsync();
        Content = DeltaTheme.WithAmbient(_refresh);
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        _showing = true;
        // Coming back to the app (unlocking, switching back) doesn't make the page "appear" again,
        // so also refresh then: otherwise a load that finished while the page had no window (the
        // app started behind the lock screen) left the spinner up until you changed tabs.
        Watch();
        WatchThePc();
        await LoadIfStaleAsync();
    }

    protected override void OnDisappearing()
    {
        _showing = false;
        _pc?.Stop();
        base.OnDisappearing();
    }

    private void Watch()
    {
        if (Window is { } window && window != _watched)
        {
            _watched = window;
            window.Activated += async (_, _) =>
            {
                WatchThePc();
                await LoadIfStaleAsync();
            };
            window.Stopped += (_, _) => _pc?.Stop();
        }
    }

    /// <summary>Asks each minute whether you're free at your PC, while this is on screen, as the website does.</summary>
    private void WatchThePc()
    {
        if (!_showing)
        {
            return;
        }
        if (_pc is null)
        {
            _pc = Dispatcher.CreateTimer();
            _pc.Interval = TimeSpan.FromMinutes(1);
            _pc.Tick += async (_, _) =>
            {
                var mine = _asking;
                var presence = await Quietly(() => _delta.GetPresenceAsync());
                if (mine == _asking && Attached)
                {
                    _presence = presence;
                    ShowPresence();
                }
            };
        }
        _pc.Start();
    }

    private async Task LoadIfStaleAsync()
    {
        if (DateTime.UtcNow - _loaded > TimeSpan.FromMinutes(2))
        {
            await LoadAsync();
        }
        else
        {
            _ = LoadLiveAsync();  // always: it's decided on Actions, and on the website
        }
    }

    /// <summary>What waits and your PC, by themselves: a workspace that takes a while doesn't hold Today up. Nothing of them is kept
    /// from before when Delta can't be reached: an old one could be approved already.</summary>
    private async Task LoadLiveAsync()
    {
        var mine = ++_asking;
        var presence = Quietly(() => _delta.GetPresenceAsync());
        var waiting = Quietly(() => _delta.GetEverywhereAsync("/actions"));
        await Task.WhenAll(presence, waiting);
        if (mine != _asking || !Attached)
        {
            return;
        }
        (_presence, _waiting, _liveAt) = (await presence, await waiting, DateTime.UtcNow);
        ShowLive();
        _ = AgainOnceSentAsync(mine);  // not waited for: "Do it" ends when the queue is here
    }

    /// <summary>A message counting down is gone within ten seconds of its end.</summary>
    private async Task AgainOnceSentAsync(int mine)
    {
        if (_waiting is { } found && ActionForm.Queue(found.Found).FirstOrDefault() is { } first && ActionForm.Going(first.Item) && ActionForm.Time(first.Item["executeAt"]) is { } goes)
        {
            var left = goes - DateTimeOffset.Now + TimeSpan.FromSeconds(10);
            await Task.Delay(left > TimeSpan.FromSeconds(5) ? left : TimeSpan.FromSeconds(5));
            if (mine == _asking && Attached)
            {
                await LoadLiveAsync();
            }
        }
    }

    private static async Task<T?> Quietly<T>(Func<Task<T>> ask) where T : class
    {
        try
        {
            return await ask();
        }
        catch (Exception ex)
        {
            Android.Util.Log.Warn("Delta", $"Today: {ex.Message}");  // Today itself says so when Delta can't be reached
            return null;
        }
    }

    /// <summary>Still on screen? (Android can destroy the window while a request is in flight.)</summary>
    private bool Attached => Handler?.MauiContext is not null && Window is not null;

    /// <summary>
    /// Waits (briefly) for the page to get its window. On a cold start the saved copy (Delta unreachable)
    /// comes back before the page is attached; dropping it then left the loading orb up until a tab change.
    /// </summary>
    private async Task<bool> WhenAttachedAsync()
    {
        var attached = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Check(object? sender, EventArgs e)
        {
            if (Attached)
            {
                attached.TrySetResult(true);
            }
        }
        void OnProperty(object? sender, System.ComponentModel.PropertyChangedEventArgs e) => Check(sender, e);
        Loaded += Check;
        HandlerChanged += Check;
        PropertyChanged += OnProperty;
        try
        {
            Check(this, EventArgs.Empty);
            await Task.WhenAny(attached.Task, Task.Delay(TimeSpan.FromSeconds(15)));
            if (Attached)
            {
                Watch();
            }
            return Attached;
        }
        finally
        {
            Loaded -= Check;
            HandlerChanged -= Check;
            PropertyChanged -= OnProperty;
        }
    }

    private async Task LoadAsync()
    {
        JsonObject? today = null;
        string? error = null;
        if (DateTime.UtcNow - _liveAt > TimeSpan.FromMinutes(1))
        {
            (_presence, _waiting) = (null, null);  // too old to draw: what waited could be done already
        }
        var notPaired = false;
        try
        {
            var sharing = _delta.GetPagePlacesAsync(fresh: true);  // who things are shared with now, for every page
            today = await _delta.GetTodayAsync(LocationReporter.Latest);
            await sharing;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            notPaired = ex is NotPairedException;
        }
        if (!Attached && !await WhenAttachedAsync())
        {
            return;  // never shown: _loaded stays as it was, so it loads again when the page is back
        }
        try
        {
            _content.Children.Clear();
            if (today is not null)
            {
                // Delta's words for when it answered ("Good night", "Tomorrow", "in 20 min"), brought up to now: a saved
                // copy (Delta unreachable) can be hours old.
                Render(TodayAging.At(today, DateTime.Now), _delta.LastSavedAt);
                _loaded = DateTime.UtcNow;
                // A Sealed workspace's events and loops: opened here, and drawn again. The widget (on the lock screen too)
                // shows only those whose workspace's content may be spoken; the phone's offline copy stays as Delta sent it.
                var savedAt = _delta.LastSavedAt;
                var forWidget = (JsonObject)today.DeepClone();
                await Sealing.Sealed.OpenCardsAsync(forWidget, glance: true);
                Widget.DeltaWidgetUpdater.Publish(Platform.AppContext, forWidget, savedAt);  // the home and lock screen widget
                var opened = (JsonObject)today.DeepClone();
                if (await Sealing.Sealed.OpenCardsAsync(opened))
                {
                    _content.Children.Clear();
                    Render(TodayAging.At(opened, DateTime.Now), savedAt);
                }
            }
            else
            {
                _content.Children.Add(Header(null));
                _content.Children.Add(Banner(Icons.Warning, notPaired ? "Not paired with Delta" : "Can't reach Delta", error, DeltaTheme.Amber, null));
            }
            _refresh.IsRefreshing = false;
            _ = LoadLiveAsync();
        }
        catch (Exception ex)
        {
            Android.Util.Log.Warn("Delta", $"Today screen: {ex.Message}");  // never crash the app over a card
        }
    }

    /// <param name="savedAt">When the phone saved this copy, if it's from the phone's copy because Delta can't be reached.</param>
    private void Render(JsonObject t, DateTimeOffset? savedAt)
    {
        _content.Children.Add(Header(t));
        if (savedAt is { } saved)
        {
            // Say so: otherwise an old copy looks like today's and nothing explains what's missing.
            var local = saved.ToLocalTime();
            var when = local.Date == DateTime.Today ? local.ToString("h:mm tt", CultureInfo.CurrentCulture)
                : local.Date == DateTime.Today.AddDays(-1) ? $"yesterday at {local.ToString("h:mm tt", CultureInfo.CurrentCulture)}"
                : local.ToString("ddd MMM d, h:mm tt", CultureInfo.CurrentCulture);
            _content.Children.Add(Banner(Icons.Warning, "Can't reach Delta", $"Showing what it said at {when}. Pull down to try again.",
                DeltaTheme.Amber, null));
        }
        foreach (var alert in t["alerts"] as JsonArray ?? [])
        {
            // Alerts with a target (a settings section, or a workspace's connectors) can be fixed from there; others just inform.
            var target = (string?)alert?["target"];
            Func<Task>? fix = target switch
            {
                null => null,
                "workspace" when (string?)alert?["workspace"] is { Length: > 0 } workspace =>
                    () => Navigation.PushAsync(new Sealing.WorkspaceConnectorsPage(workspace)),
                "workspace" => null,
                _ => () => Navigation.PushAsync(SettingsPage.For(_services, target)),
            };
            _content.Children.Add(Banner(Icons.Warning, (string?)alert?["title"] ?? "",
                (string?)alert?["note"] ?? (fix is null ? null : "Tap to fix"), DeltaTheme.Amber, fix));
        }
        if (t["weather"] is JsonObject weather)
        {
            _content.Children.Add(WeatherCard(weather, () => WeatherApps.OpenAsync(_services.GetRequiredService<AssistantSettings>().WeatherApp)));
        }
        if (t["wellness"] is JsonObject wellness)
        {
            var low = (bool?)wellness["low"] == true;
            _content.Children.Add(DeltaTheme.Card(Tappable(Item(DeltaTheme.Badge(Icons.Health, low ? DeltaTheme.Amber : DeltaTheme.Green),
                low ? "Low recovery today" : "How you recovered", (string?)wellness["note"]), "delta://wellness")));
        }
        _waitingCard = DeltaTheme.Card(new VerticalStackLayout()).Apply(c => c.IsVisible = false);
        _content.Children.Add(_waitingCard);
        _drawn = "";
        ShowLive();
        _content.Children.Add(UpNextCard(t["events"] as JsonArray ?? [], () => Navigation.PushAsync(new SchedulePage(_delta))));
        if (t["counts"] is JsonObject counts)
        {
            _content.Children.Add(Metrics(counts));
        }
        if (t["needsYou"] is JsonArray { Count: > 0 } needs)
        {
            _content.Children.Add(NeedsYouCard(needs));
        }
        if (t["goals"] is JsonArray { Count: > 0 } goals)
        {
            _content.Children.Add(GoalsCard([.. goals.OfType<JsonObject>()]));
        }
        if (t["noticed"] is JsonArray { Count: > 0 } noticed)
        {
            _content.Children.Add(NoticedCard(noticed));
        }
        if (t["trip"] is JsonObject trip)
        {
            _content.Children.Add(TripCard(trip));
        }
        if (t["packages"] is JsonArray { Count: > 0 } packages)
        {
            _content.Children.Add(PackagesCard(packages));
        }
        if (t["plans"] is JsonArray { Count: > 0 } plans)
        {
            var list = Section("Coming up");
            foreach (var p in plans)
            {
                list.Children.Add(Tappable(Item(DeltaTheme.Badge(KindIcon((string?)p?["kind"]), DeltaTheme.Purple), (string?)p?["title"] ?? "", (string?)p?["when"]),
                    (string?)p?["link"] ?? "delta://trips"));
            }
            _content.Children.Add(DeltaTheme.Card(list));
        }
        if (t["talkTo"] is JsonArray { Count: > 0 } talk)
        {
            var list = Section("When you talk to");
            foreach (var r in talk)
            {
                list.Children.Add(Tappable(Item(DeltaTheme.Avatar((string?)r?["person"] ?? "?"), (string?)r?["person"] ?? "", (string?)r?["what"]),
                    (string?)r?["link"] ?? "delta://loops"));
            }
            _content.Children.Add(DeltaTheme.Card(list));
        }
    }

    // ---- waiting for you, and goals this week ---------------------------------------------------

    /// <summary>Draws what was last asked for into the page as it is now.</summary>
    private void ShowLive()
    {
        ShowPresence();
        ShowWaiting();
    }

    private void ShowPresence()
    {
        if (_presenceSlot is { } slot)
        {
            var says = TodayForm.AtThePc(_presence);
            var tone = (bool?)_presence?["holdingNonUrgent"] == true ? DeltaTheme.Amber : (string?)_presence?["state"] == "available" ? DeltaTheme.Green : DeltaTheme.Purple;
            slot.Content = says is null ? null : DeltaTheme.Chip(says, tone.Soft, tone.Strong);
            slot.IsVisible = says is not null;
        }
    }

    private void ShowWaiting()
    {
        if (_waitingCard is not { } card)
        {
            return;
        }
        var queue = _waiting is { } found ? ActionForm.Queue(found.Found) : [];
        var lost = _waiting?.Lost.Select(ActionForm.PlaceName).ToList() ?? [];
        // The same as before stays as it is, and one that changed can't take a tap meant for what was there.
        var now = string.Join("\n", queue.Select(q => $"{q.Place} {q.Item.ToJsonString()}").Concat(lost).Prepend("drawn"));
        if (now == _drawn)
        {
            return;
        }
        (_moved, _drawn) = (DateTime.UtcNow, now);
        card.IsVisible = queue.Count > 0 || lost.Count > 0;
        if (!card.IsVisible)
        {
            return;
        }
        var list = Section("Waiting for you");
        foreach (var at in queue.Take(TodayForm.Waiting))
        {
            list.Children.Add(WaitingRow(at));
        }
        if (lost.Count > 0)
        {
            list.Children.Add(DeltaTheme.Secondary($"{string.Join(", ", lost)} didn't answer, so anything waiting there isn't shown.", 12));
        }
        if (queue.Count > TodayForm.Waiting)
        {
            list.Children.Add(DeltaTheme.SuggestionChip($"See all {queue.Count}", () => SourceLinks.OpenAsync("delta://actions")));
        }
        card.Content = list;
    }

    /// <summary>One thing to approve. A message is read before it's sent, so that opens Actions, where all of it is.</summary>
    private View WaitingRow(Placed at)
    {
        var (place, a) = at;
        var going = ActionForm.Going(a);
        var says = TodayForm.Says(a);
        var where = ActionForm.PlaceName(place) + (going ? " · goes by itself in a moment" : "");
        var row = Tappable(Item(DeltaTheme.Badge(ActionsPage.KindIcon((string?)a["kind"]), going ? DeltaTheme.Amber : DeltaTheme.Blue),
            (string?)a["title"] ?? "", says.Length > 0 ? $"{says}\n{where}" : where), "delta://actions");
        var act = TodayForm.CanDoHere(a)
            ? DeltaTheme.SheetButton(Icons.Check, "Do it", false, async () =>
            {
                if (DateTime.UtcNow - _moved < TimeSpan.FromMilliseconds(600))
                {
                    return;
                }
                await GoalUi.TryAsync("Couldn't do it", () => _delta.ActionAsync(place, HttpMethod.Post, $"/actions/{(long?)a["id"] ?? 0}/approve"));
                await LoadLiveAsync();
            })
            : DeltaTheme.SheetButton(Icons.ExpandMore, going ? "Look" : "Read it", false, () => SourceLinks.OpenAsync("delta://actions"));
        var grid = new Grid { ColumnDefinitions = [new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Auto)], ColumnSpacing = 8 };
        act.VerticalOptions = LayoutOptions.Center;
        grid.Add(row, 0, 0);
        grid.Add(act, 1, 0);
        return grid;
    }

    /// <summary>The milestones due within a week, and those already late.</summary>
    private static Border GoalsCard(IReadOnlyList<JsonObject> goals)
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        var list = Section("Goals this week");
        foreach (var m in goals.Take(TodayForm.Goals))
        {
            list.Children.Add(Tappable(Item(DeltaTheme.Badge(Icons.Goals, TodayForm.Late(m, today) ? DeltaTheme.Amber : DeltaTheme.Green),
                (string?)m["title"] ?? "", TodayForm.Due(m, today)), $"delta://goals/{(long?)m["goalId"] ?? 0}"));
        }
        if (goals.Count > TodayForm.Goals)
        {
            list.Children.Add(DeltaTheme.SuggestionChip($"See all {goals.Count}", () => SourceLinks.OpenAsync("delta://goals")));
        }
        return DeltaTheme.Card(list);
    }

    // ---- header and ask bar ------------------------------------------------------------------

    /// <summary>The date and greeting (Settings lives in More).</summary>
    private View Header(JsonObject? t)
    {
        var text = new VerticalStackLayout
        {
            Spacing = 2,
            Children =
            {
                DeltaTheme.Secondary((string?)t?["date"] ?? DateTime.Now.ToString("dddd, MMMM d"), 14),
                new Label { Text = t is null ? "Hello" : $"{(string?)t["greeting"]}, {(string?)t["name"]}", FontSize = 30, FontAttributes = FontAttributes.Bold }
                    .Themed(Label.TextColorProperty, DeltaTheme.Text),
            },
        };
        _presenceSlot = new ContentView { IsVisible = false, HorizontalOptions = LayoutOptions.Start, Margin = new Thickness(0, 4, 0, 0) };
        text.Children.Add(_presenceSlot);
        // Delta's read of the day (from the morning brief, or the evening wrap-up once it's out), and anything in it no
        // card below shows (a birthday, a travel heads-up, a note).
        if (t?["brief"] is JsonObject brief && (string?)brief["blurb"] is { Length: > 0 } blurb)
        {
            text.Children.Add(new Label { Text = blurb, FontSize = 16, LineHeight = 1.2, Margin = new Thickness(0, 8, 0, 0) }
                .Themed(Label.TextColorProperty, DeltaTheme.TextSecondary));
            foreach (var item in (brief["items"] as JsonArray ?? []).OfType<JsonObject>())
            {
                text.Children.Add(Tappable(BriefRow(item), (string?)item["link"]).Apply(r => r.Margin = new Thickness(0, 10, 0, 0)));
            }
            // Each Sealed workspace's own part, opened here if this phone is approved.
            foreach (var part in (brief["parts"] as JsonArray ?? []).Select(p => (string?)p).OfType<string>())
            {
                if (ReplyCards.View(new JsonObject { ["kind"] = "sealed", ["data"] = new JsonObject { ["id"] = part, ["ref"] = part } }) is { } card)
                {
                    card.Margin = new Thickness(0, 10, 0, 0);
                    text.Children.Add(card);
                }
            }
            if ((string?)brief["kind"] == "evening")
            {
                // The evening review: what's open, each with Done / Later / Not a thing.
                text.Children.Add(DeltaTheme.SuggestionChip("Review: done, later or not a thing", () => SourceLinks.OpenAsync("delta://review"))
                    .Apply(c => { c.Margin = new Thickness(0, 12, 0, 0); c.HorizontalOptions = LayoutOptions.Start; }));
            }
        }
        text.Padding = new Thickness(4, 18, 4, 0);
        return text;
    }

    private static View Banner(string icon, string title, string? note, Tone tone, Func<Task>? onTap)
    {
        var text = new VerticalStackLayout { Spacing = 0, VerticalOptions = LayoutOptions.Center };
        text.Children.Add(new Label { Text = title, FontSize = 15, FontAttributes = FontAttributes.Bold }.Themed(Label.TextColorProperty, tone.Strong));
        if (!string.IsNullOrEmpty(note))
        {
            text.Children.Add(DeltaTheme.Secondary(note, 12));
        }
        var grid = new Grid { ColumnDefinitions = [new ColumnDefinition(GridLength.Auto), new ColumnDefinition(GridLength.Star)], ColumnSpacing = 12 };
        grid.Add(DeltaTheme.Icon(icon, 24, tone.Strong), 0, 0);
        grid.Add(text, 1, 0);
        return DeltaTheme.Card(grid, onTap, tone.Soft);
    }

    // ---- weather -------------------------------------------------------------------------------

    private static View WeatherCard(JsonObject w, Func<Task> open)
    {
        var unit = "°";
        var top = new Grid { ColumnDefinitions = [new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Auto)] };
        var left = new VerticalStackLayout
        {
            Spacing = 0,
            Children =
            {
                new Label { Text = $"{w["temperature"]}{unit}", FontSize = 52, FontAttributes = FontAttributes.Bold, Margin = new Thickness(0, -6, 0, -4) }
                    .Themed(Label.TextColorProperty, DeltaTheme.Blue.Strong),
                DeltaTheme.Body((string?)w["text"] ?? "", 16),
                DeltaTheme.Secondary(w["high"] is null ? "" : $"High {w["high"]}{unit} · Low {w["low"]}{unit}", 13),
            },
        };
        top.Add(left, 0, 0);
        top.Add(DeltaTheme.Icon(WeatherIcon((string?)w["condition"], (bool?)w["isDay"]), 64, DeltaTheme.Blue.Strong).Apply(l => l.VerticalOptions = LayoutOptions.Center), 1, 0);

        var stack = new VerticalStackLayout { Spacing = 14 };
        if ((string?)w["place"] is { Length: > 0 } place)
        {
            stack.Children.Add(new HorizontalStackLayout
            {
                Spacing = 4,
                Margin = new Thickness(0, 0, 0, -8),
                Children =
                {
                    DeltaTheme.Icon(Icons.Place, 16, DeltaTheme.Blue.Strong),
                    new Label { Text = place, FontSize = 13, FontAttributes = FontAttributes.Bold, VerticalOptions = LayoutOptions.Center }
                        .Themed(Label.TextColorProperty, DeltaTheme.Blue.Strong),
                },
            });
        }
        stack.Children.Add(top);
        if (w["hourly"] is JsonArray { Count: > 0 } hourly)
        {
            var hours = new Grid { ColumnSpacing = 4 };
            for (var i = 0; i < hourly.Count; i++)
            {
                hours.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
                var h = hourly[i];
                hours.Add(new VerticalStackLayout
                {
                    Spacing = 4,
                    Children =
                    {
                        DeltaTheme.Secondary((string?)h?["time"] ?? "", 12).Apply(l => l.HorizontalTextAlignment = TextAlignment.Center),
                        DeltaTheme.Icon(WeatherIcon((string?)h?["condition"], (bool?)h?["isDay"]), 22, DeltaTheme.Blue.Strong).Apply(l => l.HorizontalTextAlignment = TextAlignment.Center),
                        DeltaTheme.Body($"{h?["temperature"]}{unit}", 14).Apply(l => l.HorizontalTextAlignment = TextAlignment.Center),
                    },
                }, i, 0);
            }
            stack.Children.Add(hours);
        }
        var card = DeltaTheme.Card(stack, open, DeltaTheme.Blue.Soft);
        card.Padding = new Thickness(20, 18);
        card.StrokeShape = new Microsoft.Maui.Controls.Shapes.RoundRectangle { CornerRadius = 28 };
        return card;
    }

    // ---- up next ---------------------------------------------------------------------------------

    private static View UpNextCard(JsonArray events, Func<Task> openSchedule)
    {
        var list = Section("Up next");
        // "See all": the next two weeks, from every source.
        var header = new Grid { ColumnDefinitions = [new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Auto)] };
        var heading = (View)list.Children[0];
        list.Children.RemoveAt(0);
        header.Add(heading, 0, 0);
        var all = new Label { Text = "See all", FontSize = 14, FontAttributes = FontAttributes.Bold, VerticalOptions = LayoutOptions.Center, Padding = new Thickness(12, 4, 0, 4) }
            .Themed(Label.TextColorProperty, DeltaTheme.Accent);
        var tap = new TapGestureRecognizer();
        tap.Tapped += async (_, _) => await openSchedule();
        all.GestureRecognizers.Add(tap);
        header.Add(all, 1, 0);
        list.Children.Insert(0, header);
        if (events.Count == 0)
        {
            list.Children.Add(DeltaTheme.Secondary("Nothing on the calendar today or tomorrow.", 14));
        }
        foreach (var e in events)
        {
            var time = new VerticalStackLayout
            {
                WidthRequest = 66,
                Spacing = 0,
                Children =
                {
                    DeltaTheme.Body((string?)e?["time"] ?? "", 14).Apply(l => l.FontAttributes = FontAttributes.Bold),
                    DeltaTheme.Secondary((string?)e?["day"] ?? "", 12),
                },
            };
            var bar = new BoxView { WidthRequest = 4, CornerRadius = 2, VerticalOptions = LayoutOptions.Fill }.Themed(BoxView.ColorProperty, DeltaTheme.Accent);
            var detail = new VerticalStackLayout { Spacing = 2, VerticalOptions = LayoutOptions.Center };
            detail.Children.Add(DeltaTheme.Body((string?)e?["title"] ?? "", 15));
            var sub = string.Join(" · ", new[] { e is JsonObject o ? Workspaces.Of(o, "calendars") ?? "" : "", (string?)e?["end"] is { Length: > 0 } end ? $"until {end}" : "", (string?)e?["location"] ?? "" }.Where(s => s.Length > 0));
            if (sub.Length > 0)
            {
                detail.Children.Add(DeltaTheme.Secondary(sub, 12));
            }
            if ((string?)e?["relative"] is { Length: > 0 } rel)
            {
                detail.Children.Add(DeltaTheme.Chip(rel, DeltaTheme.AccentSoft, DeltaTheme.Accent).Apply(c => c.Margin = new Thickness(0, 4, 0, 0)));
            }
            var row = new Grid
            {
                ColumnDefinitions = [new ColumnDefinition(GridLength.Auto), new ColumnDefinition(GridLength.Auto), new ColumnDefinition(GridLength.Star)],
                ColumnSpacing = 12,
            };
            row.Add(time, 0, 0);
            row.Add(bar, 1, 0);
            row.Add(detail, 2, 0);
            list.Children.Add(Tappable(row, (string?)e?["link"]));
        }
        return DeltaTheme.Card(list);
    }

    // ---- what needs you ------------------------------------------------------------------------

    private static View Metrics(JsonObject counts)
    {
        var grid = new Grid
        {
            ColumnDefinitions = [new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Star)],
            ColumnSpacing = 10,
        };
        Task Loops() => AppShell.GoToTabAsync("loops");
        grid.Add(DeltaTheme.Metric($"{counts["owe"]}", "You owe", DeltaTheme.Amber, Loops), 0, 0);
        grid.Add(DeltaTheme.Metric($"{counts["waiting"]}", "Waiting on", DeltaTheme.Purple, Loops), 1, 0);
        grid.Add(DeltaTheme.Metric($"{counts["replies"]}", "To reply", DeltaTheme.Teal, Loops), 2, 0);
        return grid;
    }

    private View NeedsYouCard(JsonArray items)
    {
        var list = Section("Needs you");
        foreach (var i in items)
        {
            var person = (string?)i?["person"];
            View lead = person is { Length: > 0 } ? DeltaTheme.Avatar(person) : DeltaTheme.Badge(Icons.Done, DeltaTheme.Amber);
            var row = Item(lead, (string?)i?["title"] ?? "", (string?)i?["note"]);
            if ((bool?)i?["urgent"] == true && row is Grid g)
            {
                g.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
                g.Add(DeltaTheme.Chip("Overdue", DeltaTheme.DangerSoft, DeltaTheme.Danger), 2, 0);
            }
            // Its loop, by global id when it has one (another workspace's has only that).
            if (i is JsonObject item && ((long?)item["id"] is not null || (string?)item["gid"] is not null))
            {
                var loopId = new LoopRef((long?)item["id"] ?? 0, (string?)item["gid"]);
                var tap = new TapGestureRecognizer();
                tap.Tapped += (_, _) => OpenNeed(item, loopId, row);
                row.GestureRecognizers.Add(tap);
                row.BackgroundColor = Colors.Transparent;
                list.Children.Add(row);
            }
            else
            {
                list.Children.Add(Tappable(row, (string?)i?["link"] ?? "delta://loops"));
            }
        }
        return DeltaTheme.Card(list);
    }

    /// <summary>
    /// Something that needs you (a loop, or an email waiting on a reply, through its loop): open where it came from, or settle
    /// it here as on Loops. Done or won't do on an email's loop settles the email too, so it leaves Needs you and To reply.
    /// </summary>
    private void OpenNeed(JsonObject item, LoopRef loopId, View row)
    {
        async Task Settle(string status, string done)
        {
            try
            {
                await _delta.SetLoopStatusAsync(loopId, status);
                row.IsVisible = false;
                Android.Widget.Toast.MakeText(Platform.AppContext, done, Android.Widget.ToastLength.Short)?.Show();
            }
            catch (Exception ex)
            {
                await DisplayAlert("Couldn't update it", ex.Message, "OK");
            }
        }
        var email = (string?)item["kind"] == "email";
        var items = new List<DeltaSheet.Item>();
        if ((string?)item["link"] is { Length: > 0 } link)
        {
            items.Add(new(Icons.OpenInNew, DeltaTheme.Blue, email ? "Open the email" : "Open", "Where it came from", () => SourceLinks.OpenAsync(link)));
        }
        items.Add(new(Icons.Done, DeltaTheme.Green, email ? "Replied" : "Done", email ? "I've answered it" : "I've handled it", () => Settle("done", "Marked done.")));
        items.Add(new(Icons.Block, DeltaTheme.Gray, email ? "No reply needed" : "Won't do", email ? "It doesn't need an answer from me" : "Not doing this one",
            () => Settle("wontDo", email ? "Won't ask about it again." : "Marked won't do.")));
        DeltaSheet.Show((string?)item["title"] ?? "", items);
    }

    // ---- what Delta noticed ------------------------------------------------------------------------

    /// <summary>
    /// What the watchtower noticed across email, calendar, texts and home, best first. Tapping one opens its sheet: where it
    /// came from, and whether it was worth telling (Delta weighs each kind by these answers).
    /// </summary>
    private View NoticedCard(JsonArray items)
    {
        var list = Section("Delta noticed");
        foreach (var i in items.OfType<JsonObject>())
        {
            var (icon, tone) = NoticedStyle((string?)i["kind"] ?? "");
            var detail = string.Join(" · ", new[] { Workspaces.Of(i, (string?)i["area"]), (string?)i["detail"] }.Where(x => !string.IsNullOrEmpty(x)));
            var row = Item(DeltaTheme.Badge(icon, tone), (string?)i["title"] ?? "", detail.Length > 0 ? detail : null);
            if ((string?)i["when"] is { Length: > 0 } when && row is Grid g)
            {
                var urgent = (string?)i["severity"] == "urgent";
                g.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
                g.Add(DeltaTheme.Chip(when, urgent ? DeltaTheme.DangerSoft : tone.Soft, urgent ? DeltaTheme.Danger : tone.Strong)
                    .Apply(c => c.VerticalOptions = LayoutOptions.Start), 2, 0);
            }
            var tap = new TapGestureRecognizer();
            tap.Tapped += (_, _) => OpenNoticed(i, row);
            row.GestureRecognizers.Add(tap);
            row.BackgroundColor = Colors.Transparent;
            list.Children.Add(row);
        }
        return DeltaTheme.Card(list);
    }

    internal static (string Icon, Tone Tone) NoticedStyle(string kind) => kind switch
    {
        "scheduleConflict" or "awayConflict" => (Icons.EventBusy, DeltaTheme.Amber),
        "tripLodging" or "deliveryAway" or "travel" => (Icons.Luggage, DeltaTheme.Teal),
        "birthday" => (Icons.Cake, DeltaTheme.Pink),
        "people" or "theirNeed" or "theirClash" => (Icons.People, DeltaTheme.Pink),
        "unansweredText" => (Icons.Sms, DeltaTheme.Blue),
        "money" or "finance" or "budget" or "cashPlan" => (Icons.Money, DeltaTheme.Green),
        "homeBattery" or "homeSafety" or "homeOpen" or "homeAwayLights" => (Icons.Home, DeltaTheme.Purple),
        _ => (Icons.Lightbulb, DeltaTheme.Gray),
    };

    /// <summary>One noticed thing: open where it came from, or say what it was worth.</summary>
    private void OpenNoticed(JsonObject item, View row)
    {
        var id = (long?)item["id"] ?? 0;
        var title = (string?)item["title"] ?? "";
        async Task React(string action, string done)
        {
            // Rated: it stays on the card. Done, dismissed or muted: it goes.
            row.IsVisible = action is "useful" or "notUseful";
            await _delta.ReactToInsightAsync(id, action, (string?)item["gid"]);
            Android.Widget.Toast.MakeText(Platform.AppContext, done, Android.Widget.ToastLength.Short)?.Show();
        }
        var items = new List<DeltaSheet.Item>();
        if ((string?)item["link"] is { Length: > 0 } link)
        {
            items.Add(new(Icons.OpenInNew, DeltaTheme.Blue, "Open", "Where it came from", () => SourceLinks.OpenAsync(link)));
        }
        if ((string?)item["card"] is { Length: > 0 } card)
        {
            // A Sealed workspace's side of it: opened here (this phone only), never sent anywhere.
            var workspace = Workspaces.Name(card.Split(':')[0]);
            items.Add(new(Icons.Lock, DeltaTheme.Purple, $"What {workspace} says", "Its side of it, on your devices only", async () =>
            {
                var opened = await Sealing.Sealed.OpenAsync(card);
                await DisplayAlert(opened.Title ?? workspace,
                    opened.Error ?? string.Join("\n", new[] { opened.Body }.Concat(opened.Fields.Select(f => $"{f.Label}: {f.Value}")).Where(x => !string.IsNullOrEmpty(x))),
                    "OK");
            }));
        }
        items.Add(new(Icons.Check, DeltaTheme.Green, "Done", "I've handled it", () => React("done", "Marked done.")));
        items.Add(new(Icons.Star, DeltaTheme.Amber, "Useful", "More like this", () => React("useful", "Thanks. Delta will keep these coming.")));
        items.Add(new(Icons.Block, DeltaTheme.Gray, "Not useful", "Fewer like this", () => React("notUseful", "Got it. Fewer like this.")));
        items.Add(new(Icons.Close, DeltaTheme.Purple, "Dismiss", "Hide it until something changes", () => React("dismiss", "Dismissed.")));
        if ((bool?)item["correctable"] == true)
        {
            items.Add(new(Icons.Edit, DeltaTheme.Blue, "Correct…", "Tell it what it got wrong or should know", async () =>
            {
                var text = await DisplayPromptAsync("Correct this", title, "Save", "Cancel", "e.g. the other four have annual passes", 1000);
                if (string.IsNullOrWhiteSpace(text))
                {
                    return;
                }
                try
                {
                    var desk = await _delta.CorrectInsightAsync(id, (string?)item["gid"], text.Trim());
                    Android.Widget.Toast.MakeText(Platform.AppContext, desk is null ? "Told it. It's looking again." : $"Told the {desk}. It's looking again.",
                        Android.Widget.ToastLength.Short)?.Show();
                }
                catch (Exception ex)
                {
                    await DisplayAlert("Couldn't save it", ex.Message, "OK");
                }
            }));
        }
        if (id != 0 || (string?)item["gid"] is not null)  // another workspace's by its gid (the chat is Delta's)
        {
            var notice = (string?)item["gid"] ?? id.ToString(System.Globalization.CultureInfo.InvariantCulture);
            items.Add(new(Icons.Chat, DeltaTheme.Teal, "Talk to Delta about it", "Say what's wrong, what it should know, or what to do", () =>
                Navigation.PushAsync(new NoticeChatPage(_delta, notice, title, (string?)item["detail"], (string?)item["when"], LoadAsync))));
        }
        items.Add(new(Icons.Delete, DeltaTheme.Pink, "Don't tell me again", "About this one, ever", () => React("mute", "Delta won't mention it again.")));
        DeltaSheet.Show(title, items);
    }

    // ---- trips ---------------------------------------------------------------------------------

    /// <summary>
    /// Packages that matter today: waiting at the post office (with the last day), arriving today or tomorrow, a problem, or
    /// delivered today. Each opens its page; the heading opens them all.
    /// </summary>
    private static View PackagesCard(JsonArray packages)
    {
        var cards = packages.OfType<JsonObject>().ToList();
        var waiting = cards.Count(c => (bool?)c["waiting"] == true);
        var head = new Grid { ColumnDefinitions = [new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Auto)] };
        head.Add(new Label { Text = "Packages", FontSize = 17, FontAttributes = FontAttributes.Bold }.Themed(Label.TextColorProperty, DeltaTheme.Text), 0, 0);
        head.Add(DeltaTheme.Secondary(waiting > 0 ? $"{waiting} at the post office" : "See all", 13), 1, 0);
        var list = new VerticalStackLayout { Spacing = 14, Children = { Tappable(head, "delta://packages") } };
        foreach (var c in cards)
        {
            var row = new Grid { ColumnDefinitions = [new ColumnDefinition(GridLength.Auto), new ColumnDefinition(GridLength.Star)], ColumnSpacing = 12 };
            row.Add(DeltaTheme.Badge((bool?)c["waiting"] == true ? Icons.Mailbox : Icons.Shipping,
                (string?)c["tone"] is "bad" or "warn" ? DeltaTheme.Amber : DeltaTheme.Teal), 0, 0);
            var text = new VerticalStackLayout { Spacing = 4, VerticalOptions = LayoutOptions.Center };
            text.Children.Add(DeltaTheme.Body((string?)c["title"] + ((string?)c["subtitle"] is { Length: > 0 } s ? $" · {s}" : ""), 15)
                .Apply(l => { l.MaxLines = 1; l.LineBreakMode = LineBreakMode.TailTruncation; }));
            text.Children.Add(PackageUi.Chip(c));
            row.Add(text, 1, 0);
            list.Children.Add(Tappable(row, (string?)c["link"] ?? "delta://packages"));
        }
        return DeltaTheme.Card(list);
    }

    private static View TripCard(JsonObject trip)
    {
        var when = (string?)trip["when"] ?? "";
        var (number, unit) = when.StartsWith("In ", StringComparison.Ordinal) && when.EndsWith(" days", StringComparison.Ordinal)
            ? (when[3..^5], "days")
            : (when, "");
        var countdown = new VerticalStackLayout
        {
            WidthRequest = 72,
            Spacing = -4,
            VerticalOptions = LayoutOptions.Center,
            Children =
            {
                new Label { Text = number, FontSize = unit.Length > 0 ? 40 : 18, FontAttributes = FontAttributes.Bold, HorizontalTextAlignment = TextAlignment.Center }
                    .Themed(Label.TextColorProperty, DeltaTheme.Accent),
                DeltaTheme.Secondary(unit, 12).Apply(l => l.HorizontalTextAlignment = TextAlignment.Center),
            },
        };
        var info = new VerticalStackLayout
        {
            Spacing = 2,
            VerticalOptions = LayoutOptions.Center,
            Children =
            {
                new Label { Text = "NEXT TRIP", FontSize = 11, FontAttributes = FontAttributes.Bold, CharacterSpacing = 0.8 }.Themed(Label.TextColorProperty, DeltaTheme.TextSecondary),
                new Label { Text = ((string?)trip["title"] ?? "").Replace("Trip to ", ""), FontSize = 22, FontAttributes = FontAttributes.Bold }.Themed(Label.TextColorProperty, DeltaTheme.Text),
                DeltaTheme.Secondary((string?)trip["dates"] ?? "", 14),
            },
        };
        var top = new Grid { ColumnDefinitions = [new ColumnDefinition(GridLength.Auto), new ColumnDefinition(GridLength.Star)], ColumnSpacing = 14 };
        top.Add(countdown, 0, 0);
        top.Add(info, 1, 0);

        var chips = new FlexLayout { Wrap = Microsoft.Maui.Layouts.FlexWrap.Wrap, Margin = new Thickness(0, 6, 0, 0) };
        foreach (var h in trip["highlights"] as JsonArray ?? [])
        {
            // The app's raised chips (like the suggestion chips): chip indigo, lit top edge, soft shadow.
            chips.Children.Add(new Border
            {
                HeightRequest = 34,
                Padding = new Thickness(12, 0, 14, 0),
                Margin = new Thickness(0, 0, 8, 10),
                StrokeThickness = 1,
                Stroke = DeltaTheme.TopLight(0.07f),
                StrokeShape = new Microsoft.Maui.Controls.Shapes.RoundRectangle { CornerRadius = 17 },
                Shadow = new Shadow { Brush = Colors.Black, Opacity = 0.3f, Radius = 10, Offset = new Point(0, 4) },
                Content = new HorizontalStackLayout
                {
                    Spacing = 6,
                    VerticalOptions = LayoutOptions.Center,
                    Children =
                    {
                        DeltaTheme.Icon(KindIcon((string?)h?["kind"]), 16, DeltaTheme.ChipInk),
                        new Label { Text = (string?)h?["title"] ?? "", FontSize = 13, FontAttributes = FontAttributes.Bold, VerticalOptions = LayoutOptions.Center }
                            .Themed(Label.TextColorProperty, DeltaTheme.ChipInk),
                    },
                },
            }.Themed(VisualElement.BackgroundColorProperty, DeltaTheme.ChipFill));
        }
        return DeltaTheme.Card(new VerticalStackLayout { Spacing = 8, Children = { top, chips } }, () => AppShell.GoToTabAsync("trips"));
    }

    // ---- the brief -------------------------------------------------------------------------------

    /// <summary>A brief item: its badge, a bold title, the specifics underneath, and when as a chip.</summary>
    private static View BriefRow(JsonObject item)
    {
        var (icon, tone) = BriefStyle((string?)item["category"] ?? "note");
        var text = new VerticalStackLayout { Spacing = 2, VerticalOptions = LayoutOptions.Center };
        text.Children.Add(new Label { Text = (string?)item["title"] ?? "", FontSize = 15, FontAttributes = FontAttributes.Bold }
            .Themed(Label.TextColorProperty, DeltaTheme.Text));
        if ((string?)item["detail"] is { Length: > 0 } detail)
        {
            text.Children.Add(DeltaTheme.Secondary(detail, 13));
        }
        var row = new Grid
        {
            ColumnDefinitions = [new ColumnDefinition(GridLength.Auto), new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Auto)],
            ColumnSpacing = 12,
        };
        row.Add(DeltaTheme.Badge(icon, tone, 34).Apply(b => b.VerticalOptions = LayoutOptions.Start), 0, 0);
        row.Add(text, 1, 0);
        if ((string?)item["when"] is { Length: > 0 } when)
        {
            row.Add(DeltaTheme.Chip(when, tone.Soft, tone.Strong).Apply(c => { c.VerticalOptions = LayoutOptions.Start; c.Margin = new Thickness(0, 2, 0, 0); }), 2, 0);
        }
        return row;
    }

    /// <summary>A brief item's icon and colour by category (also the marker colour in Delta's notifications).</summary>
    internal static (string Icon, Tone Tone) BriefStyle(string category) => category switch
    {
        "schedule" => (Icons.Event, DeltaTheme.Blue),
        "owe" => (Icons.Done, DeltaTheme.Amber),
        "waiting" => (Icons.Hourglass, DeltaTheme.Purple),
        "reply" => (Icons.Mail, DeltaTheme.Teal),
        "shopping" => (Icons.Shopping, DeltaTheme.Green),
        "birthday" => (Icons.Cake, DeltaTheme.Pink),
        "travel" => (Icons.Luggage, DeltaTheme.Teal),
        "weather" => (Icons.PartlyCloudy, DeltaTheme.Blue),
        _ => (Icons.Lightbulb, DeltaTheme.Gray),
    };

    // ---- building blocks ----------------------------------------------------------------------------

    private static VerticalStackLayout Section(string title) => new()
    {
        Spacing = 14,
        Children = { new Label { Text = title, FontSize = 17, FontAttributes = FontAttributes.Bold }.Themed(Label.TextColorProperty, DeltaTheme.Text) },
    };

    /// <summary>Tapping the row opens where it came from (the email, the conversation, the calendar...).</summary>
    private static View Tappable(View row, string? link)
    {
        if (string.IsNullOrEmpty(link))
        {
            return row;
        }
        var tap = new TapGestureRecognizer();
        tap.Tapped += async (_, _) =>
        {
            await row.FadeTo(0.5, 60);
            await row.FadeTo(1, 120);
            await SourceLinks.OpenAsync(link);
        };
        row.GestureRecognizers.Add(tap);
        // A transparent background makes the whole row (gaps included) take the tap.
        row.BackgroundColor = Colors.Transparent;
        return row;
    }

    /// <summary>A leading badge/avatar, a title and an optional second line.</summary>
    private static View Item(View lead, string title, string? note, double size = 15)
    {
        var text = new VerticalStackLayout { Spacing = 1, VerticalOptions = LayoutOptions.Center };
        text.Children.Add(DeltaTheme.Body(title, size));
        if (!string.IsNullOrEmpty(note))
        {
            text.Children.Add(DeltaTheme.Secondary(note, 12));
        }
        var grid = new Grid { ColumnDefinitions = [new ColumnDefinition(GridLength.Auto), new ColumnDefinition(GridLength.Star)], ColumnSpacing = 12 };
        grid.Add(lead, 0, 0);
        grid.Add(text, 1, 0);
        return grid;
    }

    public static string KindIcon(string? kind) => kind switch
    {
        "flight" => Icons.Flight,
        "hotel" => Icons.Hotel,
        "car" => Icons.Car,
        "train" or "bus" => Icons.Train,
        "restaurant" => Icons.Restaurant,
        "event" => Icons.Ticket,
        "appointment" => Icons.Event,
        "meeting" => Icons.Groups,
        "errand" => Icons.Schedule,
        "calendar" => Icons.Event,
        _ => Icons.Place,
    };

    /// <param name="isDay">Daylight at that place and hour (Open-Meteo); null = guess from the clock.</param>
    public static string WeatherIcon(string? condition, bool? isDay = null) => condition switch
    {
        "sunny" => Icons.Sunny,
        "clear-night" => Icons.ClearNight,
        "partlycloudy" => (isDay ?? DateTime.Now.Hour is >= 6 and < 17) ? Icons.PartlyCloudy : Icons.PartlyCloudyNight,
        "cloudy" => Icons.Cloud,
        "rainy" => Icons.Rainy,
        "pouring" => Icons.RainyHeavy,
        "snowy" or "snowy-rainy" or "hail" => Icons.Snowy,
        "lightning" or "lightning-rainy" => Icons.Thunderstorm,
        "fog" => Icons.Foggy,
        "windy" or "windy-variant" => Icons.Windy,
        _ => Icons.Cloud,
    };
}

internal static class ViewExtensions
{
    /// <summary>Tweak a view inline: <c>label.Apply(l => l.Margin = …)</c>.</summary>
    public static T Apply<T>(this T view, Action<T> change)
    {
        change(view);
        return view;
    }
}
