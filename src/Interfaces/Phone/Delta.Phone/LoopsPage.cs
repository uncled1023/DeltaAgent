using System.Collections.ObjectModel;
using System.Globalization;
using Microsoft.Maui.Controls.Shapes;
using Delta.Phone.Assistant;
using Tone = Delta.Phone.DeltaTheme.Tone;

namespace Delta.Phone;

/// <summary>
/// Open loops: what you owe people and what you're waiting on, from email, meetings, texts and
/// things you noted. A card per loop, led by a square for where it came from; overdue first. Swipe
/// right for done, left for won't do (with undo). Tap a card for its sheet: who and what, where it
/// came from (opens the email or conversation) with the sentence it came from, and Done, Won't do,
/// Not for me (what Delta got wrong; it learns from it), Snooze and Due date. A line above the list
/// reviews what Delta closed by itself (reopen, or agree). + adds one. Views are filled in code (no
/// string-path bindings: trim-safe).
/// </summary>
public sealed class LoopsPage : ContentPage
{
    private static readonly string[] Filters = ["All", "Email", "Meetings", "Texts", "Noted"];

    private readonly DeltaClient _delta;
    private readonly ObservableCollection<LoopRow> _rows = [];
    private readonly HashSet<long> _quoteChecked = [];
    private readonly Label _mineLabel = DeltaTheme.SegmentLabel();
    private readonly Label _theirsLabel = DeltaTheme.SegmentLabel();
    private readonly Border _mineTab;
    private readonly Border _theirsTab;
    private readonly List<(string Name, Border Chip, Label Text)> _chips = [];
    private readonly Border _searchBar;
    private readonly Entry _search;
    private readonly CollectionView _list;
    private readonly Label _empty = new() { FontSize = 15, HorizontalTextAlignment = TextAlignment.Center, Margin = new Thickness(24, 40) };
    private readonly Border _undoBar;
    private readonly Label _undoText = new() { FontSize = 14, VerticalOptions = LayoutOptions.Center, LineBreakMode = LineBreakMode.TailTruncation };
    private readonly Border _reviewBanner;
    private readonly Label _reviewText = new() { FontSize = 14, VerticalOptions = LayoutOptions.Center, LineBreakMode = LineBreakMode.WordWrap };
    private List<LoopItem> _all = [];
    private List<DeltaClosure> _closures = [];
    private string _direction = "mine";
    private string _filter = "All";
    private Func<Task>? _undo;
    private CancellationTokenSource? _undoTimer;

    public LoopsPage(DeltaClient delta)
    {
        _delta = delta;
        Title = "To-dos";
        Shell.SetNavBarIsVisible(this, false);
        SystemBars.PadBelowStatusBar(this);
        this.Styled();
        _empty.Themed(Label.TextColorProperty, DeltaTheme.TextSecondary);
        _undoText.Themed(Label.TextColorProperty, DeltaTheme.Text);

        // Title, with search.
        var searchButton = DeltaTheme.IconButton(Icons.Search, () =>
        {
            _searchBar!.IsVisible = !_searchBar.IsVisible;
            if (_searchBar.IsVisible)
            {
                _search!.Focus();
            }
            else
            {
                _search!.Text = "";
                _search.Unfocus();
            }
            return Task.CompletedTask;
        });
        var header = new Grid { Padding = new Thickness(20, 14, 10, 0), ColumnDefinitions = [new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Auto)] };
        header.Add(new Label { Text = "To-dos", FontSize = 26, FontAttributes = FontAttributes.Bold, VerticalOptions = LayoutOptions.Center }
            .Themed(Label.TextColorProperty, DeltaTheme.Text), 0, 0);
        header.Add(searchButton, 1, 0);

        _search = new Entry { Placeholder = "Search people and to-dos", FontSize = 15, BackgroundColor = Colors.Transparent, VerticalOptions = LayoutOptions.Center }
            .Themed(Entry.TextColorProperty, DeltaTheme.Text).Themed(Entry.PlaceholderColorProperty, DeltaTheme.TextMuted);
        _search.TextChanged += (_, _) => Render();
        var searchRow = new Grid { ColumnDefinitions = [new ColumnDefinition(GridLength.Auto), new ColumnDefinition(GridLength.Star)], ColumnSpacing = 8 };
        searchRow.Add(DeltaTheme.Icon(Icons.Search, 20, DeltaTheme.TextMuted), 0, 0);
        searchRow.Add(_search, 1, 0);
        _searchBar = DeltaTheme.Field(searchRow);
        _searchBar.Margin = new Thickness(16, 8, 16, 0);
        _searchBar.IsVisible = false;

        // You owe / Waiting on.
        _mineTab = DeltaTheme.SegmentTab(_mineLabel, () => Switch("mine"));
        _theirsTab = DeltaTheme.SegmentTab(_theirsLabel, () => Switch("theirs"));
        var segment = DeltaTheme.Segment(_mineTab, _theirsTab);
        segment.Margin = new Thickness(16, 12, 16, 0);

        // Source chips.
        var chipRow = new HorizontalStackLayout { Spacing = 8, Padding = new Thickness(16, 0) };
        foreach (var name in Filters)
        {
            var text = new Label { Text = name, FontSize = 13, FontAttributes = FontAttributes.Bold, VerticalOptions = LayoutOptions.Center };
            var chip = new Border
            {
                HeightRequest = 34,
                Padding = new Thickness(14, 0),
                StrokeThickness = 1,
                Stroke = DeltaTheme.TopLight(0.07f),
                StrokeShape = new RoundRectangle { CornerRadius = 17 },
                Content = text,
            };
            var tap = new TapGestureRecognizer();
            tap.Tapped += (_, _) => { _filter = name; StyleChips(); Render(); };
            chip.GestureRecognizers.Add(tap);
            _chips.Add((name, chip, text));
            chipRow.Children.Add(chip);
        }
        var chips = new ScrollView { Orientation = ScrollOrientation.Horizontal, HorizontalScrollBarVisibility = ScrollBarVisibility.Never, Content = chipRow, Margin = new Thickness(0, 12, 0, 4) };

        // What Delta closed by itself (it learned from a correction): a line to review them.
        _reviewText.Themed(Label.TextColorProperty, DeltaTheme.Text);
        var reviewGrid = new Grid { ColumnDefinitions = [new ColumnDefinition(GridLength.Auto), new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Auto)], ColumnSpacing = 10 };
        reviewGrid.Add(DeltaTheme.Icon(Icons.Lightbulb, 20, DeltaTheme.Accent), 0, 0);
        reviewGrid.Add(_reviewText, 1, 0);
        reviewGrid.Add(new Label { Text = "Review", FontSize = 14, FontAttributes = FontAttributes.Bold, VerticalOptions = LayoutOptions.Center }
            .Themed(Label.TextColorProperty, DeltaTheme.Accent), 2, 0);
        _reviewBanner = new Border
        {
            IsVisible = false,
            Margin = new Thickness(16, 4, 16, 6),
            Padding = new Thickness(14, 10),
            StrokeThickness = 1,
            Stroke = DeltaTheme.TopLight(0.08f),
            StrokeShape = new RoundRectangle { CornerRadius = 16 },
            BackgroundColor = DeltaTheme.Surface.Dark,
            Content = reviewGrid,
        };
        var reviewTap = new TapGestureRecognizer();
        reviewTap.Tapped += (_, _) => OpenReview();
        _reviewBanner.GestureRecognizers.Add(reviewTap);

        _list = new CollectionView
        {
            ItemsSource = _rows,
            ItemTemplate = new DataTemplate(CardView),
            SelectionMode = SelectionMode.None,
            EmptyView = new LoadingView(),  // until the first load; then _empty
            Footer = new BoxView { HeightRequest = 96, Color = Colors.Transparent },  // room above the + button
        };

        // Undo (after done / won't do / snooze), and the + button above it.
        var undo = new Label { Text = "Undo", FontSize = 14, FontAttributes = FontAttributes.Bold, VerticalOptions = LayoutOptions.Center, Padding = new Thickness(12, 6) }
            .Themed(Label.TextColorProperty, DeltaTheme.Accent);
        var undoTap = new TapGestureRecognizer();
        undoTap.Tapped += async (_, _) => await UndoAsync();
        undo.GestureRecognizers.Add(undoTap);
        var undoGrid = new Grid { ColumnDefinitions = [new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Auto)] };
        undoGrid.Add(_undoText, 0, 0);
        undoGrid.Add(undo, 1, 0);
        _undoBar = new Border
        {
            IsVisible = false,
            Padding = new Thickness(18, 6, 6, 6),
            StrokeThickness = 1,
            Stroke = DeltaTheme.TopLight(0.1f),
            StrokeShape = new RoundRectangle { CornerRadius = 18 },
            Shadow = new Shadow { Brush = Colors.Black, Opacity = 0.45f, Radius = 18, Offset = new Point(0, 8) },
            BackgroundColor = Color.FromArgb("#2A3270"),
            Content = undoGrid,
        };
        var fab = DeltaTheme.ActionButton(Icons.Add, AddAsync, 56);
        fab.HorizontalOptions = LayoutOptions.End;
        var overlay = new VerticalStackLayout
        {
            Spacing = 12,
            Padding = new Thickness(16, 0, 16, 16),
            VerticalOptions = LayoutOptions.End,
            Children = { fab, _undoBar },
        };
        overlay.InputTransparent = false;
        overlay.CascadeInputTransparent = false;

        var body = new Grid();
        body.Add(_list);
        body.Add(overlay);

        var root = new Grid
        {
            RowDefinitions = [new RowDefinition(GridLength.Auto), new RowDefinition(GridLength.Auto), new RowDefinition(GridLength.Auto),
                new RowDefinition(GridLength.Auto), new RowDefinition(GridLength.Auto), new RowDefinition(GridLength.Star)],
        };
        root.Add(header, 0, 0);
        root.Add(_searchBar, 0, 1);
        root.Add(segment, 0, 2);
        root.Add(chips, 0, 3);
        root.Add(_reviewBanner, 0, 4);
        root.Add(body, 0, 5);
        Content = root;
        StyleTabs();
        StyleChips();
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        await LoadAsync();
    }

    private async Task LoadAsync()
    {
        try
        {
            _all = (await _delta.GetLoopsAsync()).ToList();
            Render();
            await OpenCardsAsync();
        }
        catch (Exception ex)
        {
            _rows.Clear();
            _empty.Text = $"Couldn't reach Delta: {ex.Message}";
        }
        if (_list.EmptyView != _empty)
        {
            _list.EmptyView = _empty;
        }
        try
        {
            _closures = (await _delta.GetDeltaClosuresAsync()).ToList();
        }
        catch (Exception)
        {
            _closures = [];  // an older Delta, or unreachable: no banner
        }
        RenderReview();
    }

    /// <summary>
    /// A Sealed workspace's loops say "Something in Work" until this phone opens their sealed cards (only an approved device
    /// can): then they show what and who. One that can't be opened stays as it is.
    /// </summary>
    private async Task OpenCardsAsync()
    {
        var changed = false;
        foreach (var item in _all.Where(l => l.Sealed && l.Card is not null).ToList())
        {
            var card = await Delta.Phone.Sealing.Sealed.OpenAsync(item.Card!);
            if (card.Error is not null || card.Title is not { Length: > 0 } title)
            {
                continue;
            }
            string? Field(string label) => card.Fields.FirstOrDefault(f => f.Label == label).Value is { Length: > 0 } v ? v : null;
            var i = _all.IndexOf(item);
            if (i >= 0)
            {
                _all[i] = item with { What = title, Person = Field("Who") ?? item.Person, Context = Field("From") ?? item.Context };
                changed = true;
            }
        }
        if (changed)
        {
            Render();
        }
    }

    private void RenderReview()
    {
        _reviewBanner.IsVisible = _closures.Count > 0;
        _reviewText.Text = _closures.Count == 1
            ? "Delta closed 1 item it decided isn't yours."
            : $"Delta closed {_closures.Count} items it decided aren't yours.";
    }

    private void Switch(string direction)
    {
        _direction = direction;
        StyleTabs();
        Render();
    }

    private void StyleTabs()
    {
        var mine = _direction == "mine";
        DeltaTheme.SetSegment(_mineTab, _mineLabel, mine);
        DeltaTheme.SetSegment(_theirsTab, _theirsLabel, !mine);
    }

    private void StyleChips()
    {
        foreach (var (name, chip, text) in _chips)
        {
            var on = name == _filter;
            chip.BackgroundColor = on ? DeltaTheme.ChipOn.Dark : DeltaTheme.ChipFill.Dark;
            text.TextColor = on ? DeltaTheme.ChipOnInk.Dark : DeltaTheme.ChipInk.Dark;
        }
    }

    /// <summary>Applies the switch, chip and search; overdue first, then oldest first.</summary>
    private void Render()
    {
        _mineLabel.Text = $"You owe  {_all.Count(l => l.Side == "mine")}";
        _theirsLabel.Text = $"Waiting on  {_all.Count(l => l.Side == "theirs")}";
        var query = _search.Text?.Trim() ?? "";
        var today = DateTime.Today;
        var rows = _all
            .Where(l => l.Side == _direction && Matches(l.Source, _filter)
                && (query.Length == 0 || l.Person.Contains(query, StringComparison.OrdinalIgnoreCase)
                    || l.What.Contains(query, StringComparison.OrdinalIgnoreCase) || l.Context.Contains(query, StringComparison.OrdinalIgnoreCase)))
            .Select(l => new LoopRow(l, today))
            .OrderByDescending(r => r.Overdue)
            .ThenBy(r => r.DueDate ?? DateTime.MaxValue)
            .ThenBy(r => r.Item.Since)
            .ToList();
        _rows.Clear();
        foreach (var row in rows)
        {
            _rows.Add(row);
        }
        _empty.Text = query.Length > 0 ? "Nothing matches." : _direction == "mine" ? "Nothing you owe anyone. 🎉" : "Not waiting on anyone.";
    }

    private static bool Matches(string source, string filter) => filter switch
    {
        "Email" => source is "email" or "emailSent",
        "Meetings" => source == "meeting",
        "Texts" => source is "text" or "voicemail",
        "Noted" => source is "manual" or "whenTalking" or "note",
        _ => true,
    };

    // ---- actions ----------------------------------------------------------------

    /// <param name="reason">For notMine: why it's wrong (Delta learns from it).</param>
    private async Task SetStatusAsync(LoopItem item, string status, string? reason = null)
    {
        if (item.Doing == "both" && status == "done")
        {
            await SetPartAsync(item, status);  // the user's own part: it's done once everyone's is
            return;
        }
        _all.Remove(item);
        Render();
        ShowUndo(status switch { "done" => "Done: ", "notMine" => "Not for you: ", _ => "Won't do: " } + item.What, async () =>
        {
            await _delta.SetLoopStatusAsync(item.Ref, "open");
            _all.Add(item);
            Render();
        });
        try
        {
            if (reason is null)
            {
                await _delta.SetLoopStatusAsync(item.Ref, status);
            }
            else
            {
                await _delta.JudgeLoopAsync(item.Ref, status, reason);
            }
        }
        catch (Exception ex)
        {
            _all.Add(item);
            Render();
            await DisplayAlert("Couldn't update", ex.Message, "OK");
        }
    }

    /// <summary>The user's own part of one that everyone does; the page then shows what's left of it.</summary>
    private async Task SetPartAsync(LoopItem item, string status)
    {
        try
        {
            await _delta.SetLoopStatusAsync(item.Ref, status);
            _all.Remove(item);
            _all.Add(item with { MyPartDone = status == "done", ForMe = status != "done", DoingText = status == "done" ? "Your part is done" : null });
            Render();
        }
        catch (Exception ex)
        {
            await DisplayAlert("Couldn't update", ex.Message, "OK");
        }
    }

    /// <summary>Who does a to-do others at home share: either, one person, or both.</summary>
    private void ChooseDoing(LoopItem item) => DeltaSheet.Show("Who does it?", [.. Workspaces.DoingChoices(item.Workspace).Select(c =>
        new DeltaSheet.Item(Icons.People, DeltaTheme.Blue, c.Text, c.Doing switch
        {
            "either" => "Reminds everyone, until someone does it",
            "both" => "Done once each has done their part",
            _ => "Only they are reminded",
        }, async () =>
        {
            try
            {
                await _delta.SetLoopDoingAsync(item.Ref, c);
                await LoadAsync();
            }
            catch (Exception ex)
            {
                await DisplayAlert("Couldn't change it", ex.Message, "OK");
            }
        }))]);

    /// <summary>Shares one of the user's own: who it's for, and that what it came from stays theirs.</summary>
    private void Share(LoopItem item) => DeltaSheet.ShowContent(close =>
    {
        var home = Workspaces.DoersPlace;
        var picker = new PeoplePicker(Workspaces.People(home, "lists"), all: true);
        var choices = new VerticalStackLayout { Spacing = 10 };
        var with = DeltaTheme.Secondary("", 14);
        void Draw()
        {
            var without = picker.Without;
            with.Text = $"{Workspaces.SharedWith(home, "lists", new System.Text.Json.Nodes.JsonObject { ["from"] = new System.Text.Json.Nodes.JsonArray([.. without.Select(w => (System.Text.Json.Nodes.JsonNode)w)]) }) ?? "Shared at home"}. Whoever sees it can change it too." +
                (HasSource(item.Source) || item.Origins is { Count: > 1 } ? " They get the task and its days, not what it came from." : "");
            choices.Children.Clear();
            if (!picker.Any)
            {
                with.Text = "Pick someone to share it with.";
                return;
            }
            // Only those who see it can do it.
            foreach (var c in Workspaces.DoingChoices(home, without) is { Count: > 0 } some ? some : [new DoingChoice("Share it", "either", null)])
            {
                choices.Children.Add(DeltaTheme.Row(Icons.People, c.Text, onTap: () =>
                {
                    close();
                    return ShareChangeAsync(() => _delta.ShareAsync(item.Gid!, c, without), "Couldn't share it");
                }));
            }
        }
        picker.Changed = Draw;
        Draw();
        var content = new VerticalStackLayout
        {
            Spacing = 10,
            Children =
            {
                DeltaTheme.Heading("Share it: who does it?", 20),
                picker.View, with, choices,
            },
        };
        return content;
    });

    private async Task ShareChangeAsync(Func<Task> change, string couldnt)
    {
        try
        {
            await change();
            await LoadAsync();
        }
        catch (Exception ex)
        {
            await DisplayAlert(couldnt, ex.Message, "OK");
        }
    }

    private async Task SnoozeAsync(LoopItem item, DateTime until)
    {
        _all.Remove(item);
        Render();
        ShowUndo($"Snoozed until {until:ddd, MMM d}", async () =>
        {
            await _delta.SnoozeLoopAsync(item.Ref, null);
            _all.Add(item);
            Render();
        });
        try
        {
            await _delta.SnoozeLoopAsync(item.Ref, until);
        }
        catch (Exception ex)
        {
            _all.Add(item);
            Render();
            await DisplayAlert("Couldn't snooze", ex.Message, "OK");
        }
    }

    private async Task SetDueAsync(LoopItem item, DateTime? due)
    {
        var updated = item with { Due = due?.ToString("yyyy-MM-dd") };
        var i = _all.IndexOf(item);
        if (i >= 0)
        {
            _all[i] = updated;
        }
        Render();
        try
        {
            await _delta.SetLoopDueAsync(item.Ref, due);
        }
        catch (Exception ex)
        {
            if (_all.IndexOf(updated) is var j and >= 0)
            {
                _all[j] = item;
            }
            Render();
            await DisplayAlert("Couldn't set the due date", ex.Message, "OK");
        }
    }

    private async Task SetDeadlineAsync(LoopItem item, DateTime? deadline)
    {
        var updated = item with { Deadline = deadline?.ToString("yyyy-MM-dd") };
        var i = _all.IndexOf(item);
        if (i >= 0)
        {
            _all[i] = updated;
        }
        Render();
        try
        {
            await _delta.SetLoopDeadlineAsync(item.Ref, deadline);
        }
        catch (Exception ex)
        {
            if (_all.IndexOf(updated) is var j and >= 0)
            {
                _all[j] = item;
            }
            Render();
            await DisplayAlert("Couldn't set the deadline", ex.Message, "OK");
        }
    }

    private void ShowUndo(string text, Func<Task> undo)
    {
        _undo = undo;
        _undoText.Text = text;
        _undoBar.IsVisible = true;
        _undoTimer?.Cancel();
        var cts = _undoTimer = new CancellationTokenSource();
        _ = Task.Delay(TimeSpan.FromSeconds(6), cts.Token).ContinueWith(t =>
        {
            if (!t.IsCanceled)
            {
                MainThread.BeginInvokeOnMainThread(() => _undoBar.IsVisible = false);
            }
        }, TaskScheduler.Default);
    }

    private async Task UndoAsync()
    {
        if (_undo is not { } undo)
        {
            return;
        }
        _undo = null;
        _undoBar.IsVisible = false;
        try
        {
            await undo();
        }
        catch (Exception ex)
        {
            await DisplayAlert("Couldn't undo", ex.Message, "OK");
        }
    }

    // ---- the loop's sheet ----------------------------------------------------------

    private void OpenSheet(LoopItem item)
    {
        var row = new LoopRow(item, DateTime.Today);
        DeltaSheet.ShowContent(close =>
        {
            // Who, and how it stands.
            var meta = new HorizontalStackLayout { Spacing = 8 };
            meta.Children.Add(new Label { Text = $"{item.DoingText ?? (item.Direction == "mine" ? "You owe" : "Waiting on")} · {row.Age}", FontSize = 13, VerticalOptions = LayoutOptions.Center }
                .Themed(Label.TextColorProperty, DeltaTheme.TextSecondary));
            if (row.Pill is { } pill)
            {
                meta.Children.Add(PillView(pill, row.PillKind));
            }
            var who = new Grid { ColumnDefinitions = [new ColumnDefinition(GridLength.Auto), new ColumnDefinition(GridLength.Star)], ColumnSpacing = 12 };
            who.Add(DeltaTheme.Avatar(item.Person, 44), 0, 0);
            who.Add(new VerticalStackLayout
            {
                Spacing = 2,
                VerticalOptions = LayoutOptions.Center,
                Children = { new Label { Text = item.Person, FontSize = 17, FontAttributes = FontAttributes.Bold }.Themed(Label.TextColorProperty, DeltaTheme.Text), meta },
            }, 1, 0);

            var ask = new Label { Text = item.What, FontSize = 19, FontAttributes = FontAttributes.Bold, LineBreakMode = LineBreakMode.WordWrap }
                .Themed(Label.TextColorProperty, DeltaTheme.Text);

            var content = new VerticalStackLayout { Spacing = 14, Children = { who, ask } };

            // Where it came from (opens it), and the sentence it came from.
            if (item.Origins is { Count: > 1 } origins)
            {
                // Merged from several places: each one, what it said there, and Separate for one that's another task.
                content.Children.Add(new Label { Text = $"From {origins.Count} places, merged into one", FontSize = 13 }
                    .Themed(Label.TextColorProperty, DeltaTheme.TextMuted));
                foreach (var (origin, i) in origins.Select((o, i) => (o, i)))
                {
                    content.Children.Add(SourceCard(origin, origin.Workspace != item.Workspace));
                    content.Children.Add(new Label { Text = $"“{origin.Quote ?? origin.What}”", FontSize = 13, FontAttributes = FontAttributes.Italic, LineBreakMode = LineBreakMode.WordWrap }
                        .Themed(Label.TextColorProperty, DeltaTheme.TextSecondary));
                    if (i > 0)
                    {
                        content.Children.Add(DeltaTheme.Row(Icons.Undo, "Separate this one", "It's a different task", onTap: async () =>
                        {
                            try
                            {
                                await _delta.SeparateLoopAsync(origin.Ref);
                                close();
                                await LoadAsync();
                            }
                            catch (Exception ex)
                            {
                                await DeltaSheet.NoticeAsync("Couldn't separate it", ex.Message);
                            }
                        }));
                    }
                }
            }
            else if (HasSource(item.Source))
            {
                content.Children.Add(SourceCard(item));
                content.Children.Add(QuoteView(item));
            }
            else
            {
                content.Children.Add(new Label { Text = item.Source == "whenTalking" ? $"For the next time you talk to {item.Person}." : $"You added this on {item.Since.LocalDateTime:MMM d}.", FontSize = 14 }
                    .Themed(Label.TextColorProperty, DeltaTheme.TextSecondary));
            }

            // Actions.
            var actions = new Grid
            {
                ColumnDefinitions = [new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Star)],
                RowDefinitions = [new RowDefinition(GridLength.Auto), new RowDefinition(GridLength.Auto), new RowDefinition(GridLength.Auto),
                    new RowDefinition(GridLength.Auto)],
                ColumnSpacing = 8,
                RowSpacing = 8,
                Margin = new Thickness(0, 4, 0, 0),
            };
            if (Workspaces.DoingChoices(item.Workspace) is { Count: > 0 })
            {
                content.Children.Add(DeltaTheme.Row(Icons.People, "Who does it", item.DoingText ?? "Whoever gets to it", onTap: () => { close(); ChooseDoing(item); return Task.CompletedTask; }));
            }
            if (item.ByMe)
            {
                content.Children.Add(DeltaTheme.Row(Icons.Person, "Stop sharing", "Only you see it again", onTap: () =>
                {
                    close();
                    return ShareChangeAsync(() => _delta.StopSharingAsync(item.Gid!), "Couldn't stop sharing it");
                }));
            }
            else if (!item.Sealed && Workspaces.CanShare(item.Gid))
            {
                content.Children.Add(DeltaTheme.Row(Icons.People, "Share", Workspaces.People(Workspaces.DoersPlace, "lists").Count > 1 ? "With everyone at home, or some of them" : "With everyone at home", onTap: () => { close(); Share(item); return Task.CompletedTask; }));
            }
            if (!item.Sealed && item.Gid is { } hides && Workspaces.DoersPlace is not null)
            {
                content.Children.Add(DeltaTheme.Row(Icons.Hide, "Hide", "From someone at home, or show it to them again", onTap: () =>
                {
                    close();
                    return HideUi.OpenAsync(_delta, hides, item.What, LoadAsync);
                }));
            }
            var doneButton = item.MyPartDone
                ? DeltaTheme.SheetButton(Icons.Undo, "My part isn't done", true, async () => { close(); await SetPartAsync(item, "open"); })
                : DeltaTheme.SheetButton(Icons.Check, "Done", true, async () => { close(); await SetStatusAsync(item, "done"); });
            actions.Add(doneButton, 0, 0);
            Grid.SetColumnSpan(doneButton, 2);
            var wontButton = DeltaTheme.SheetButton(Icons.Block, "Won't do", false, async () => { close(); await SetStatusAsync(item, "wontDo"); });
            var snoozeButton = DeltaTheme.SheetButton(Icons.Snooze, "Snooze", false, () => { close(); ChooseSnooze(item); return Task.CompletedTask; });
            var dueButton = DeltaTheme.SheetButton(Icons.EditCalendar, item.Due is null ? "Set when" : "Change when", false,
                () => { close(); ChooseDue(item); return Task.CompletedTask; });
            var deadlineButton = DeltaTheme.SheetButton(Icons.EventBusy, item.Deadline is null ? "Set a deadline" : "Change deadline", false,
                () => { close(); ChooseDeadline(item); return Task.CompletedTask; });
            if (HasSource(item.Source))
            {
                // Delta made this one from a message: say so when it got it wrong, and it learns.
                actions.Add(wontButton, 0, 1);
                actions.Add(DeltaTheme.SheetButton(Icons.Close, "Not for me", false, () => { close(); ChooseNotMine(item); return Task.CompletedTask; }), 1, 1);
                actions.Add(snoozeButton, 0, 2);
                actions.Add(dueButton, 1, 2);
                actions.Add(deadlineButton, 0, 3);
                Grid.SetColumnSpan(deadlineButton, 2);
            }
            else
            {
                actions.Add(wontButton, 0, 1);
                actions.Add(snoozeButton, 1, 1);
                actions.Add(dueButton, 0, 2);
                actions.Add(deadlineButton, 1, 2);
            }
            content.Children.Add(actions);
            // From the workspace that has it; a Sealed one's history stays there.
            if (DeltaClient.Parts(item.Ref.Gid) is { } at && _delta.Places?.List.Any(p => p.Name == at.Owner) != false)
            {
                content.Children.Add(HistoryPage.Button(this, _delta, "loop", at.Local, item.What, at.Owner, close));
            }
            return content;
        });
    }

    private static bool HasSource(string source) => source is not ("manual" or "whenTalking");

    /// <param name="workspace">Name its workspace (one of a task's places in another workspace).</param>
    private static View SourceCard(LoopItem item, bool workspace = false)
    {
        var (icon, tone) = SourceLook(item.Source);
        var title = item.Context.Length > 0 ? item.Context : SourceName(item.Source);
        var sub = string.Join(" · ", new[] { workspace ? $"In {Workspaces.Name(item.Workspace)}" : "", SourceName(item.Source), item.Account,
            item.Since.LocalDateTime.ToString("MMM d") }.Where(p => p.Length > 0));
        var grid = new Grid
        {
            ColumnDefinitions = [new ColumnDefinition(GridLength.Auto), new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Auto)],
            ColumnSpacing = 12,
        };
        grid.Add(DeltaTheme.Badge(icon, tone, 38), 0, 0);
        grid.Add(new VerticalStackLayout
        {
            Spacing = 1,
            VerticalOptions = LayoutOptions.Center,
            Children =
            {
                new Label { Text = title, FontSize = 14, FontAttributes = FontAttributes.Bold, LineBreakMode = LineBreakMode.TailTruncation }.Themed(Label.TextColorProperty, DeltaTheme.Text),
                new Label { Text = sub, FontSize = 12 }.Themed(Label.TextColorProperty, DeltaTheme.TextMuted),
            },
        }, 1, 0);
        if (item.Link is not null)
        {
            grid.Add(DeltaTheme.Icon(Icons.OpenInNew, 20, DeltaTheme.TextSecondary), 2, 0);
        }
        var card = new Border
        {
            Padding = new Thickness(12),
            StrokeThickness = 0,
            StrokeShape = new RoundRectangle { CornerRadius = 18 },
            BackgroundColor = Color.FromArgb("#222A5A"),
            Content = grid,
        };
        if (item.Link is { } link)
        {
            var tap = new TapGestureRecognizer();
            tap.Tapped += async (_, _) => await SourceLinks.OpenAsync(link);
            card.GestureRecognizers.Add(tap);
        }
        return card;
    }

    /// <summary>The sentence the loop came from, behind an accent bar; found by Delta on first open.</summary>
    private View QuoteView(LoopItem item)
    {
        var text = new Label { FontSize = 14, FontAttributes = FontAttributes.Italic, LineBreakMode = LineBreakMode.WordWrap, VerticalOptions = LayoutOptions.Center };
        var bar = new BoxView { WidthRequest = 3, CornerRadius = 1.5, Color = DeltaTheme.Accent.Dark };
        var view = new Grid { ColumnDefinitions = [new ColumnDefinition(3), new ColumnDefinition(GridLength.Star)], ColumnSpacing = 12, Padding = new Thickness(4, 0) };
        view.Add(bar, 0, 0);
        view.Add(text, 1, 0);

        void ShowQuote(string? quote)
        {
            if (quote is null)
            {
                view.IsVisible = false;
                return;
            }
            text.Text = $"“{quote}”";
            text.TextColor = DeltaTheme.TextSecondary.Dark;
            view.IsVisible = true;
        }

        if (item.Quote is not null || _quoteChecked.Contains(item.Id))
        {
            ShowQuote(item.Quote);
            return view;
        }
        text.Text = "Finding where it came from…";
        text.TextColor = DeltaTheme.TextMuted.Dark;
        _ = Task.Run(async () =>
        {
            string? quote = null;
            try
            {
                quote = await _delta.GetLoopQuoteAsync(item.Original is { } own ? new LoopRef(0, own) : item.Ref);
            }
            catch (Exception)
            {
                // leave it out
            }
            MainThread.BeginInvokeOnMainThread(() =>
            {
                _quoteChecked.Add(item.Id);
                if (quote is not null && _all.IndexOf(item) is var i and >= 0)
                {
                    _all[i] = item with { Quote = quote };
                }
                ShowQuote(quote);
            });
        });
        return view;
    }

    /// <summary>"Not for me": what Delta got wrong. Each answer teaches its extractors (and re-checks similar loops).</summary>
    private void ChooseNotMine(LoopItem item)
    {
        DeltaSheet.Show("What's wrong with it?",
        [
            new(Icons.People, DeltaTheme.Blue, "It was asked of someone else", "You were only on the thread", () => SetStatusAsync(item, "notMine", "someoneElse")),
            new(Icons.Info, DeltaTheme.Teal, "Nothing was really asked", "An FYI, a pitch, an ad, small talk", () => SetStatusAsync(item, "notMine", "noAsk")),
            new(Icons.Undo, DeltaTheme.Purple, "It's the other way round",
                item.Direction == "mine" ? $"{item.Person} owes you this, not you them" : $"You owe this, not {item.Person}",
                () => SetStatusAsync(item, "notMine", "wrongDirection")),
            new(Icons.Bolt, DeltaTheme.Amber, "Just in the moment", "Done then and there; nothing to keep track of",
                () => SetStatusAsync(item, "notMine", "inTheMoment")),
            new(Icons.Block, DeltaTheme.Gray, "Something else", "It shouldn't be a to-do", () => SetStatusAsync(item, "notMine", "other")),
        ]);
    }

    // ---- reviewing what Delta closed by itself ----------------------------------------

    private static string ReasonText(string reason) => reason switch
    {
        "someoneElse" => "Asked of someone else",
        "noAsk" => "Nothing was really asked",
        "wrongDirection" => "The other way round",
        "inTheMoment" => "Just in the moment",
        _ => "Not a real item",
    };

    /// <summary>
    /// What Delta closed by itself, one card each: its reason, and Reopen or "Right, not mine". Both teach it: a
    /// reopened loop is a real one, a confirmed closure a wrong one.
    /// </summary>
    private void OpenReview()
    {
        if (_closures.Count == 0)
        {
            return;
        }
        DeltaSheet.ShowContent(close =>
        {
            var list = new VerticalStackLayout { Spacing = 10 };
            void Fill()
            {
                list.Children.Clear();
                if (_closures.Count == 0)
                {
                    close();
                    return;
                }
                foreach (var closure in _closures.ToList())
                {
                    list.Children.Add(ReviewCard(closure, async keep =>
                    {
                        _closures.Remove(closure);
                        RenderReview();
                        Fill();
                        try
                        {
                            if (keep)
                            {
                                await _delta.JudgeLoopAsync(closure.Item.Ref, "notMine", "confirm");
                            }
                            else
                            {
                                await _delta.JudgeLoopAsync(closure.Item.Ref, "open", "reopened");
                                await LoadAsync();
                            }
                        }
                        catch (Exception ex)
                        {
                            _closures.Add(closure);
                            RenderReview();
                            Fill();
                            await DisplayAlert("Couldn't update", ex.Message, "OK");
                        }
                    }));
                }
            }
            Fill();
            var title = new Label { Text = "Closed by Delta", FontSize = 20, FontAttributes = FontAttributes.Bold }.Themed(Label.TextColorProperty, DeltaTheme.Text);
            var intro = new Label
            {
                Text = "Delta decided these aren't yours. Tell it whether it was right; it learns either way.",
                FontSize = 14,
                LineBreakMode = LineBreakMode.WordWrap,
            }.Themed(Label.TextColorProperty, DeltaTheme.TextSecondary);
            return new VerticalStackLayout
            {
                Spacing = 12,
                Children = { title, intro, new ScrollView { Content = list, MaximumHeightRequest = 520 } },
            };
        });
    }

    private static View ReviewCard(DeltaClosure closure, Func<bool, Task> decide)
    {
        var item = closure.Item;
        var who = new Label
        {
            Text = $"{(item.Direction == "mine" ? "You owe" : "Waiting on")} {item.Person}" + (item.Context.Length > 0 ? $" · {item.Context}" : ""),
            FontSize = 13,
            LineBreakMode = LineBreakMode.TailTruncation,
        }.Themed(Label.TextColorProperty, DeltaTheme.TextSecondary);
        var what = new Label { Text = item.What, FontSize = 16, FontAttributes = FontAttributes.Bold, LineBreakMode = LineBreakMode.WordWrap }
            .Themed(Label.TextColorProperty, DeltaTheme.Text);
        var why = new Label
        {
            Text = ReasonText(closure.Reason) + (closure.Note is { Length: > 0 } note ? $": {note}" : ""),
            FontSize = 13,
            LineBreakMode = LineBreakMode.WordWrap,
        }.Themed(Label.TextColorProperty, DeltaTheme.TextMuted);
        var buttons = new Grid { ColumnDefinitions = [new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Star)], ColumnSpacing = 8 };
        buttons.Add(DeltaTheme.SheetButton(Icons.Undo, "Reopen", false, () => decide(false)), 0, 0);
        buttons.Add(DeltaTheme.SheetButton(Icons.Check, "Right, not mine", true, () => decide(true)), 1, 0);
        return new Border
        {
            Padding = new Thickness(14, 12),
            StrokeThickness = 1,
            Stroke = DeltaTheme.TopLight(0.08f),
            StrokeShape = new RoundRectangle { CornerRadius = 18 },
            BackgroundColor = DeltaTheme.CardAlt.Dark,
            Content = new VerticalStackLayout { Spacing = 6, Children = { who, what, why, buttons } },
        };
    }

    private void ChooseSnooze(LoopItem item)
    {
        var today = DateTime.Today;
        var tomorrow = today.AddDays(1);
        var saturday = Next(DayOfWeek.Saturday);  // on a Saturday: the next one
        var monday = Next(DayOfWeek.Monday);
        DeltaSheet.Show("Snooze until",
        [
            new(Icons.TodayDate, DeltaTheme.Blue, "Tomorrow", tomorrow.ToString("dddd, MMM d"), () => SnoozeAsync(item, tomorrow)),
            new(Icons.Weekend, DeltaTheme.Teal, "This weekend", saturday.ToString("dddd, MMM d"), () => SnoozeAsync(item, saturday)),
            new(Icons.DateRange, DeltaTheme.Purple, "Next week", monday.ToString("dddd, MMM d"), () => SnoozeAsync(item, monday)),
            new(Icons.EditCalendar, DeltaTheme.Amber, "Pick a day…", null, async () =>
            {
                if (await DeltaSheet.PickDateAsync(tomorrow, DateTime.Today) is { } day)
                {
                    await SnoozeAsync(item, day);
                }
            }),
        ]);
    }

    /// <summary>When it's meant to happen.</summary>
    private void ChooseDue(LoopItem item) =>
        ChooseDay("When", item.Due is not null, "No day", day => SetDueAsync(item, day));

    /// <summary>The latest it can happen: only overdue after this.</summary>
    private void ChooseDeadline(LoopItem item) =>
        ChooseDay("Deadline", item.Deadline is not null, "No deadline", day => SetDeadlineAsync(item, day));

    private static void ChooseDay(string title, bool isSet, string clearLabel, Func<DateTime?, Task> set)
    {
        var today = DateTime.Today;
        var friday = today.DayOfWeek == DayOfWeek.Friday ? today : Next(DayOfWeek.Friday);
        var monday = Next(DayOfWeek.Monday);
        var items = new List<DeltaSheet.Item>
        {
            new(Icons.TodayDate, DeltaTheme.Amber, "Today", today.ToString("dddd, MMM d"), () => set(today)),
            new(Icons.Event, DeltaTheme.Blue, "Tomorrow", today.AddDays(1).ToString("dddd, MMM d"), () => set(today.AddDays(1))),
            new(Icons.Event, DeltaTheme.Teal, friday == today ? "Today (Friday)" : "Friday", friday.ToString("dddd, MMM d"), () => set(friday)),
            new(Icons.DateRange, DeltaTheme.Purple, "Next week", monday.ToString("dddd, MMM d"), () => set(monday)),
            new(Icons.EditCalendar, DeltaTheme.Blue, "Pick a day…", null, async () =>
            {
                if (await DeltaSheet.PickDateAsync(today.AddDays(1), today) is { } day)
                {
                    await set(day);
                }
            }),
        };
        if (isSet)
        {
            items.Add(new(Icons.EventBusy, DeltaTheme.Pink, clearLabel, null, () => set(null)));
        }
        DeltaSheet.Show(title, items);
    }

    /// <summary>The next such weekday after today (a week ahead if it's today).</summary>
    private static DateTime Next(DayOfWeek day)
    {
        var days = ((int)day - (int)DateTime.Today.DayOfWeek + 7) % 7;
        return DateTime.Today.AddDays(days == 0 ? 7 : days);
    }

    private Task AddAsync()
    {
        var direction = "mine";
        var mineLabel = DeltaTheme.SegmentLabel("I owe them");
        var theirsLabel = DeltaTheme.SegmentLabel("They owe me");
        Border? mineTab = null, theirsTab = null;
        void Style()
        {
            DeltaTheme.SetSegment(mineTab!, mineLabel, direction == "mine");
            DeltaTheme.SetSegment(theirsTab!, theirsLabel, direction == "theirs");
        }
        mineTab = DeltaTheme.SegmentTab(mineLabel, () => { direction = "mine"; Style(); });
        theirsTab = DeltaTheme.SegmentTab(theirsLabel, () => { direction = "theirs"; Style(); });
        Style();
        var what = new Entry { Placeholder = "What is it?", FontSize = 16, BackgroundColor = Colors.Transparent }
            .Themed(Entry.TextColorProperty, DeltaTheme.Text).Themed(Entry.PlaceholderColorProperty, DeltaTheme.TextMuted);
        var who = new Entry { Placeholder = "Who? (optional)", FontSize = 16, BackgroundColor = Colors.Transparent }
            .Themed(Entry.TextColorProperty, DeltaTheme.Text).Themed(Entry.PlaceholderColorProperty, DeltaTheme.TextMuted);
        // Nobody else sees it unless the user picks who does it.
        var home = Workspaces.DoersPlace;
        var choices = Workspaces.DoingChoices(home);
        var doing = new Picker { Title = "Who does it", FontSize = 16, IsVisible = choices.Count > 0 }.Themed(Picker.TextColorProperty, DeltaTheme.Text);
        doing.Items.Add("Only you see it");
        foreach (var c in choices)
        {
            doing.Items.Add($"{c.Text} ({Workspaces.Name(home!)})");
        }
        doing.SelectedIndex = 0;
        DeltaSheet.ShowContent(close => new VerticalStackLayout
        {
            Spacing = 12,
            Children =
            {
                DeltaSheet.Title("Track something"),
                DeltaTheme.Segment(mineTab!, theirsTab!),
                DeltaTheme.Field(what),
                DeltaTheme.Field(who),
                doing,
                DeltaTheme.SheetButton(Icons.Add, "Add", true, async () =>
                {
                    if (string.IsNullOrWhiteSpace(what.Text))
                    {
                        what.Focus();
                        return;
                    }
                    close();
                    try
                    {
                        if (doing.SelectedIndex > 0)
                        {
                            await _delta.AddSharedLoopAsync(home!, direction, who.Text?.Trim() ?? "", what.Text.Trim(), choices[doing.SelectedIndex - 1]);
                        }
                        else
                        {
                            await _delta.AddLoopAsync(direction, who.Text?.Trim() ?? "", what.Text.Trim());
                        }
                        if (_direction != direction)
                        {
                            Switch(direction);
                        }
                        await LoadAsync();
                    }
                    catch (Exception ex)
                    {
                        await DisplayAlert("Couldn't add", ex.Message, "OK");
                    }
                }),
            },
        });
        Dispatcher.DispatchDelayed(TimeSpan.FromMilliseconds(250), () => what.Focus());
        return Task.CompletedTask;
    }

    // ---- the card ---------------------------------------------------------------------

    private View CardView()
    {
        var badge = new ContentView { VerticalOptions = LayoutOptions.Start };
        var person = new Label { FontSize = 15, FontAttributes = FontAttributes.Bold, LineBreakMode = LineBreakMode.TailTruncation }.Themed(Label.TextColorProperty, DeltaTheme.Text);
        var what = new Label { FontSize = 14, MaxLines = 2, LineBreakMode = LineBreakMode.TailTruncation }.Themed(Label.TextColorProperty, DeltaTheme.Text);
        var meta = new HorizontalStackLayout { Spacing = 8, Margin = new Thickness(0, 4, 0, 0) };
        var text = new VerticalStackLayout { Spacing = 1, Children = { person, what, meta } };
        var grid = new Grid { ColumnDefinitions = [new ColumnDefinition(GridLength.Auto), new ColumnDefinition(GridLength.Star)], ColumnSpacing = 12 };
        grid.Add(badge, 0, 0);
        grid.Add(text, 1, 0);
        var card = new Border
        {
            Padding = new Thickness(14, 12),
            StrokeThickness = 1,
            Stroke = DeltaTheme.TopLight(0.08f),
            StrokeShape = new RoundRectangle { CornerRadius = 22 },
            Shadow = new Shadow { Brush = Colors.Black, Opacity = 0.35f, Radius = 14, Offset = new Point(0, 6) },
            BackgroundColor = DeltaTheme.Surface.Dark,
            Content = grid,
        };

        LoopRow? current = null;
        var tap = new TapGestureRecognizer();
        tap.Tapped += (_, _) => { if (current is not null) OpenSheet(current.Item); };
        card.GestureRecognizers.Add(tap);

        // Swipe right: done; swipe left: won't do.
        var done = new SwipeItemView { Content = SwipeUnder(Icons.Check, "Done", "#173B45", DeltaTheme.Success.Dark, LayoutOptions.Start) };
        done.Invoked += async (_, _) => { if (current is not null) await SetStatusAsync(current.Item, "done"); };
        var wont = new SwipeItemView { Content = SwipeUnder(Icons.Block, "Won't do", "#3E2045", DeltaTheme.Danger.Dark, LayoutOptions.End) };
        wont.Invoked += async (_, _) => { if (current is not null) await SetStatusAsync(current.Item, "wontDo"); };
        var swipe = new SwipeView
        {
            Content = card,
            LeftItems = new SwipeItems { done } ,
            RightItems = new SwipeItems { wont },
            BackgroundColor = Colors.Transparent,
        };
        swipe.LeftItems.Mode = SwipeMode.Execute;
        swipe.RightItems.Mode = SwipeMode.Execute;
        var host = new ContentView { Padding = new Thickness(16, 5), Content = swipe };

        host.BindingContextChanged += (_, _) =>
        {
            current = host.BindingContext as LoopRow;
            if (current is null)
            {
                return;
            }
            var (icon, tone) = SourceLook(current.Item.Source);
            badge.Content = DeltaTheme.Badge(icon, tone, 38);
            person.Text = current.Item.Person;
            what.Text = current.Item.What;
            meta.Children.Clear();
            if (current.Pill is { } pill)
            {
                meta.Children.Add(PillView(pill, current.PillKind));
            }
            meta.Children.Add(new Label { Text = current.Item.Workspace == "personal" ? current.Age : $"{Workspaces.SharedWith(current.Item.Workspace, "lists", current.Item.Hidden) ?? Workspaces.Name(current.Item.Workspace)} · {(current.Item.DoingText is { } does ? $"{does} · " : "")}{current.Age}", FontSize = 12, VerticalOptions = LayoutOptions.Center }.Themed(Label.TextColorProperty, DeltaTheme.TextMuted));
        };
        return host;
    }

    private static View SwipeUnder(string icon, string text, string background, Color ink, LayoutOptions side) => new Border
    {
        StrokeThickness = 0,
        StrokeShape = new RoundRectangle { CornerRadius = 22 },
        BackgroundColor = Color.FromArgb(background),
        Padding = new Thickness(20, 0),
        WidthRequest = 130,
        Content = new HorizontalStackLayout
        {
            Spacing = 6,
            HorizontalOptions = side,
            VerticalOptions = LayoutOptions.Center,
            Children =
            {
                new Label { Text = icon, FontFamily = DeltaTheme.IconFont, FontSize = 20, TextColor = ink, VerticalOptions = LayoutOptions.Center },
                new Label { Text = text, FontSize = 14, FontAttributes = FontAttributes.Bold, TextColor = ink, VerticalOptions = LayoutOptions.Center },
            },
        },
    };

    // ---- small pieces -------------------------------------------------------------------

    private static (string Icon, Tone Tone) SourceLook(string source) => source switch
    {
        "email" => (Icons.Mail, DeltaTheme.Amber),
        "emailSent" => (Icons.Send, DeltaTheme.Blue),
        "meeting" => (Icons.Groups, DeltaTheme.Purple),
        "text" => (Icons.Sms, DeltaTheme.Teal),
        "voicemail" => (Icons.Voicemail, DeltaTheme.Pink),
        "whenTalking" => (Icons.Voice, DeltaTheme.Green),
        _ => (Icons.Note, DeltaTheme.Blue),
    };

    private static string SourceName(string source) => source switch
    {
        "email" => "Email",
        "emailSent" => "You emailed",
        "meeting" => "Meeting",
        "text" => "Text",
        "voicemail" => "Voicemail",
        "note" => "Note",
        _ => "You noted",
    };

    private static View PillView(string text, PillKind kind) => DeltaTheme.Chip(text,
        kind switch { PillKind.Bad => DeltaTheme.DangerSoft, PillKind.Warn => DeltaTheme.WarningSoft, _ => DeltaTheme.ChipFill },
        kind switch { PillKind.Bad => DeltaTheme.Danger, PillKind.Warn => DeltaTheme.Warning, _ => DeltaTheme.ChipInk })
        .Apply(c => { c.Padding = new Thickness(8, 1); });

    private enum PillKind { Plain, Warn, Bad }

    /// <summary>A loop plus its display strings (immutable: rows are replaced, never edited).</summary>
    private sealed class LoopRow
    {
        public LoopRow(LoopItem item, DateTime today)
        {
            Item = item;
            var days = (today - item.Since.ToLocalTime().Date).Days;
            Age = days <= 0 ? "today" : days == 1 ? "yesterday" : $"{days} days";
            // When, until it passes; then the deadline (it rolls on); overdue only past the latest day.
            if (item.Next(today) is ({ } d, var isDeadline))
            {
                var word = isDeadline ? "deadline" : "due";
                var later = !isDeadline && item.Deadline is { } x && d >= today
                    && DateTime.TryParse(x, CultureInfo.InvariantCulture, DateTimeStyles.None, out var by) ? $" · by {by:MMM d}" : "";
                DueDate = d;
                Overdue = d < today;
                (Pill, PillKind) = d < today ? ($"overdue · {d:MMM d}", PillKind.Bad)
                    : d == today ? ($"{word} today{later}", PillKind.Warn)
                    : ($"{word} {d:MMM d}{later}", PillKind.Plain);
            }
            else if (item.Direction == "theirs" && days >= 7)
            {
                // No date: flag waits that have gone quiet for a week (old "you owe" items just sort first).
                Overdue = true;
                (Pill, PillKind) = ("no answer 7+ days", PillKind.Bad);
            }
        }

        public LoopItem Item { get; }
        public bool Overdue { get; }
        public DateTime? DueDate { get; }
        public string Age { get; }
        public string? Pill { get; }
        public PillKind PillKind { get; }
    }
}
