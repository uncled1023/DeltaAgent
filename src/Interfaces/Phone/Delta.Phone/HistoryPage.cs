using System.Text.Json.Nodes;
using Delta.Phone.Assistant;

namespace Delta.Phone;

/// <summary>
/// History: what you and Delta changed, newest first, with who, when and why, and putting it back. The same as the website's
/// History page. With an item (from the screen that edits it, or tapped here), only that item's, and erasing it for good.
/// </summary>
public sealed class HistoryPage : ContentPage
{
    private readonly DeltaClient _delta;
    private readonly string _item;
    private readonly FlexLayout _filters = new() { Wrap = Microsoft.Maui.Layouts.FlexWrap.Wrap };
    private readonly VerticalStackLayout _list = new() { Spacing = 10 };
    private readonly DeltaButton _more = new("Show earlier", false, Icons.History) { IsVisible = false };
    private readonly View _erase;
    private readonly List<ChangePart> _parts = [];
    private readonly Dictionary<string, string> _asked = [];
    private ChangeFilter _filter;
    private string? _edge;
    private readonly ChoiceField _what = new("Everything") { ItemsSource = ["Everything"], SelectedIndex = 0 };
    private readonly ChoiceField _where = new("Everywhere") { ItemsSource = ["Everywhere"], SelectedIndex = 0 };
    private readonly Entry _search = new() { Placeholder = "Search by name", FontSize = 16, ReturnType = ReturnType.Search };
    private readonly DateField _until = new("Up to") { Latest = DateOnly.FromDateTime(DateTime.Today) };
    private IReadOnlyList<(string Key, string Title)> _kinds = [];
    private IReadOnlyList<string> _places = [];
    private int _loading;
    private int _typed;

    /// <summary>Something was put back or erased here: the screen it was opened from reads its item again.</summary>
    public bool Changed { get; private set; }

    /// <param name="item">One item's history: its kind and id as the log has them, and where it is ("": Delta's own).</param>
    /// <param name="name">What the item is called.</param>
    public HistoryPage(DeltaClient delta, ChangeFilter? item = null, string name = "")
    {
        _delta = delta;
        _filter = item ?? new ChangeFilter();
        _item = name;
        Title = "History";
        this.Styled();

        _erase = DeltaTheme.SheetButton(Icons.Delete, "Erase for good…", false, () =>
        {
            Erase();
            return Task.CompletedTask;
        });
        _erase.IsVisible = false;
        _more.Clicked += async (_, _) =>
        {
            _more.IsEnabled = false;
            await LoadAsync(earlier: true);
            _more.IsEnabled = true;
        };
        _list.Children.Add(new LoadingView());
        var stack = new VerticalStackLayout { Padding = new Thickness(16, 8, 16, 40), Spacing = 10 };
        if (item is null)
        {
            stack.Children.Add(DeltaTheme.Secondary("Undo puts something back as it was. That shows here too, so you can change your mind again."));
            stack.Children.Add(_filters);
            DrawFilters();
            var choices = new Grid { ColumnDefinitions = [new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Star)], ColumnSpacing = 8 };
            choices.Add(_what, 0, 0);
            choices.Add(_where, 1, 0);
            stack.Children.Add(DeltaTheme.Field(_search));
            stack.Children.Add(choices);
            stack.Children.Add(_until);
            _search.TextChanged += async (_, _) =>
            {
                var mine = ++_typed;
                await Task.Delay(300);  // still typing
                if (mine == _typed)
                {
                    await FilterAsync(_filter with { Text = _search.Text?.Trim() ?? "" });
                }
            };
            _what.SelectedIndexChanged += async (_, _) => await FilterAsync(_filter with { Kind = _what.SelectedIndex > 0 ? _kinds[_what.SelectedIndex - 1].Key : "" });
            _where.SelectedIndexChanged += async (_, _) => await FilterAsync(_filter with { Place = _where.SelectedIndex > 0 ? _places[_where.SelectedIndex - 1] : null });
            _until.Changed += async (_, _) => await FilterAsync(_filter with { Until = _until.Day });
        }
        else if (name.Length > 0)
        {
            stack.Children.Add(DeltaTheme.Body(name, 18).Apply(l => l.FontAttributes = FontAttributes.Bold));
        }
        stack.Children.Add(_list);
        stack.Children.Add(_more);
        stack.Children.Add(_erase);
        var refresh = new RefreshView { Content = new ScrollView { Content = stack } };
        refresh.Refreshing += async (_, _) =>
        {
            await LoadAsync();
            refresh.IsRefreshing = false;
        };
        Content = refresh;
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        await LoadAsync();
        if (_filter.Item.Length == 0 && _kinds.Count == 0)
        {
            await LoadChoicesAsync();
        }
    }

    /// <summary>The History button an item's editor has. <paramref name="close"/>: the sheet it's on.</summary>
    /// <param name="place">The workspace it's in ("": Delta's own).</param>
    public static View Button(Page from, DeltaClient delta, string kind, string item, string name, string place = "", System.Action? close = null) =>
        DeltaTheme.SheetButton(Icons.History, "History", false, () =>
        {
            close?.Invoke();
            return from.Navigation.PushAsync(new HistoryPage(delta, new ChangeFilter(Kind: kind, Item: item, Place: place), name));
        });

    /// <summary>What there is to choose from: the kinds logged, and where.</summary>
    private async Task LoadChoicesAsync()
    {
        _kinds = await _delta.GetChangeKindsAsync();
        _what.ItemsSource = ["Everything", .. _kinds.Select(k => k.Title)];
        _places = ["", .. _delta.Places?.List.Select(p => p.Name) ?? []];
        _where.ItemsSource = ["Everywhere", .. _places.Select(p => p.Length == 0 ? "Delta itself" : Workspaces.Name(p))];
        _where.IsVisible = _places.Count > 1;
    }

    private async Task FilterAsync(ChangeFilter filter)
    {
        if (filter != _filter)
        {
            _filter = filter;
            await LoadAsync();
        }
    }

    private void DrawFilters()
    {
        _filters.Children.Clear();
        foreach (var (key, title) in ChangeForm.By)
        {
            var on = key == _filter.By;
            var chip = DeltaTheme.Chip(title, on ? DeltaTheme.ChipOn : DeltaTheme.ChipFill, on ? DeltaTheme.ChipOnInk : DeltaTheme.ChipInk);
            chip.Margin = new Thickness(0, 0, 8, 8);
            chip.Padding = new Thickness(14, 8);
            GoalUi.OnTap(chip, async () =>
            {
                _filter = _filter with { By = key };
                DrawFilters();
                await LoadAsync();
            });
            _filters.Children.Add(chip);
        }
    }

    private async Task LoadAsync(bool earlier = false)
    {
        var mine = ++_loading;
        ChangePage page;
        try
        {
            page = await _delta.GetChangesAsync(_filter, earlier ? _edge : null);
        }
        catch (Exception ex)
        {
            if (mine != _loading)
            {
                return;
            }
            var why = DeltaClient.IsUnreachable(ex, default) ? "Delta can't be reached. History shows when it's back." : $"Couldn't load it: {ex.Message}";
            if (earlier)
            {
                await DeltaSheet.NoticeAsync("Couldn't show earlier", why);
                return;
            }
            _list.Children.Clear();
            _list.Children.Add(TripUi.Note(why));
            (_more.IsVisible, _erase.IsVisible) = (false, false);
            return;
        }
        if (mine != _loading)
        {
            return;  // another filter was chosen since
        }
        if (!earlier)
        {
            _parts.Clear();
        }
        _parts.AddRange(page.Parts);
        _edge = page.Edge;
        _more.IsVisible = _edge is not null;
        var cards = ChangeForm.Cards(_parts, _edge);
        _erase.IsVisible = _filter.Item.Length > 0 && cards.SelectMany(c => c.Changes).Any(c => (string?)c.Change["kind"] == _filter.Kind && (bool?)c.Change["erasable"] == true);
        Draw(cards, page.Lost);

        // What was asked in chat: Delta has the conversations. The changes stand without it.
        var chats = cards.Where(c => (string?)c.Said["by"] is "asked" or "guest" && !_asked.ContainsKey(c.Id)).Select(c => c.Id).ToList();
        if (chats.Count == 0)
        {
            return;
        }
        try
        {
            foreach (var (group, words) in await _delta.GetAskedAsync(chats))
            {
                _asked[group] = (string?)words ?? "";
            }
        }
        catch (Exception)
        {
            return;
        }
        if (mine == _loading)
        {
            Draw(cards, page.Lost);
        }
    }

    private void Draw(List<ChangeCard> cards, IReadOnlyList<string> lost)
    {
        _list.Children.Clear();
        if (lost.Count > 0)
        {
            _list.Children.Add(TripUi.Note($"{string.Join(", ", lost.Select(Workspaces.Name))} didn't answer, so what changed there isn't shown."));
        }
        if (cards.Count == 0)
        {
            _list.Children.Add(TripUi.Note(_filter.Item.Length > 0 ? "Nothing has changed since Delta began keeping history." : "Nothing here."));
        }
        var today = DateOnly.FromDateTime(DateTime.Today);
        DateOnly? shown = null;
        foreach (var card in cards)
        {
            var day = DateOnly.FromDateTime(card.At.LocalDateTime);
            if (day != shown)
            {
                _list.Children.Add(DeltaTheme.SectionLabel(day == today ? "Today" : GoalForm.Words(day, today)));
                shown = day;
            }
            _list.Children.Add(CardView(card, today));
        }
    }

    private Border CardView(ChangeCard card, DateOnly today)
    {
        var stack = new VerticalStackLayout { Spacing = 6 };
        stack.Children.Add(DeltaTheme.Body(ChangeForm.Who(card.Said)).Apply(l => l.FontAttributes = FontAttributes.Bold));
        var why = _asked.TryGetValue(card.Id, out var asked) && asked.Length > 0 ? $"“{asked}”" : card.Why;
        stack.Children.Add(DeltaTheme.Secondary($"{card.At.LocalDateTime:h:mm tt}{(why.Length > 0 ? $" · {why}" : "")}"));
        var changes = card.Changes.ToList();
        foreach (var (place, change) in changes)
        {
            stack.Children.Add(ChangeView(place, change, today));
        }
        if (card.More > 0)
        {
            stack.Children.Add(DeltaTheme.Secondary($"and {card.More} more"));
        }
        if (_filter.Whole && changes.Count(c => ChangeForm.Undoable(c.Change)) > 1)
        {
            stack.Children.Add(DeltaTheme.SheetButton(Icons.Undo, "Undo all", false,
                () => UndoAsync([.. card.Parts.Select(p => (Func<bool, Task<JsonObject>>)(force => _delta.UndoChangesAsync(p.Place, card.Id, force)))], null)));
        }
        return DeltaTheme.Card(stack);
    }

    private Grid ChangeView(string place, JsonObject change, DateOnly today)
    {
        var name = ChangeForm.Name(change);
        var undone = (bool?)change["undone"] == true;
        var text = new VerticalStackLayout { Spacing = 2, VerticalOptions = LayoutOptions.Center };
        var where = place.Length > 0 && _delta.Places?.List.Count > 1 ? $" · {Workspaces.Name(place)}" : "";
        text.Children.Add(DeltaTheme.Secondary($"{ChangeForm.Did(change)}{(undone ? ", undone since" : "")}{where}"));
        if (name.Length > 0 && _filter.Item.Length == 0)
        {
            text.Children.Add(DeltaTheme.Body(name));
        }
        foreach (var field in GoalForm.Items(change["fields"]))
        {
            text.Children.Add(DeltaTheme.Secondary(ChangeForm.Field(field, (string?)change["action"], today))
                .Themed(Label.TextColorProperty, undone ? DeltaTheme.TextMuted : DeltaTheme.Text));
        }
        if ((string?)change["fixed"] is { } why && !undone)
        {
            text.Children.Add(DeltaTheme.Secondary(why).Themed(Label.TextColorProperty, DeltaTheme.TextMuted));
        }
        var (kind, item) = ((string?)change["kind"] ?? "", (string?)change["itemId"] ?? "");
        if (_filter.Item.Length == 0 && (string?)change["action"] != "erased" && kind != "settings")
        {
            GoalUi.OnTap(text, () => Navigation.PushAsync(new HistoryPage(_delta, new ChangeFilter(Kind: kind, Item: item, Place: place), name)));
        }
        var row = new Grid { ColumnDefinitions = [new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Auto)], ColumnSpacing = 8, Padding = new Thickness(0, 6, 0, 0) };
        row.Add(text, 0, 0);
        if (ChangeForm.Undoable(change))
        {
            var undo = DeltaTheme.IconButton(Icons.Undo, () => UndoAsync([force => _delta.UndoChangeAsync(place, (long?)change["id"] ?? 0, force)], (string?)change["note"]));
            undo.VerticalOptions = LayoutOptions.Start;
            SemanticProperties.SetDescription(undo, $"Undo: {ChangeForm.Did(change)} {name}");
            row.Add(undo, 1, 0);
        }
        return row;
    }

    /// <summary>Puts back what each call does (one for each place); one that changed since is asked about first.</summary>
    private async Task UndoAsync(List<Func<bool, Task<JsonObject>>> calls, string? note)
    {
        var done = 0;
        var left = new List<string>();
        foreach (var call in calls)
        {
            try
            {
                JsonObject answer;
                try
                {
                    answer = await call(false);
                }
                catch (DeltaRefusedException ex) when (ex.Answer["conflicts"] is JsonArray { Count: > 0 } conflicts)
                {
                    if (!await DeltaSheet.ConfirmAsync("It has changed since", $"{string.Join("\n", conflicts.Select(c => (string?)c))}\n\nUndo it anyway? What it is now is in the history too.",
                            "Undo anyway", Icons.Undo))
                    {
                        continue;
                    }
                    answer = await call(true);
                }
                done += (int?)answer["done"] ?? 0;
                left.AddRange((answer["left"] as JsonArray ?? []).Select(l => (string?)l).OfType<string>());
            }
            catch (Exception ex)
            {
                left.Add(DeltaClient.IsUnreachable(ex, default) ? "Delta can't be reached. Try again when it's back." : ex.Message);
            }
        }
        if (done > 0)
        {
            Changed = true;
            await LoadAsync();
        }
        if (left.Count > 0 || (done > 0 && note is { Length: > 0 }))
        {
            await DeltaSheet.NoticeAsync(done > 0 ? "Undone" : "Couldn't undo it", string.Join("\n", left.Take(3).Append(done > 0 ? note : null).OfType<string>()));
        }
    }

    private void Erase() => DeltaSheet.ShowContent(close =>
    {
        async Task Do(bool keepItem)
        {
            close();
            if (!await GoalUi.TryAsync("Couldn't erase it", () => _delta.EraseAsync(_filter.Place ?? "", _filter.Kind, _filter.Item, keepItem)))
            {
                return;
            }
            Changed = true;
            await Navigation.PopAsync();
        }
        return new VerticalStackLayout
        {
            Spacing = 12,
            Children =
            {
                DeltaSheet.Title("Erase for good?"),
                DeltaTheme.Secondary("This can't be undone. History will say only that something was erased. What's already in Delta's backups, and copies elsewhere (the email it came from, a chat about it), isn't touched."),
                DeltaTheme.SheetButton(Icons.History, "Only its history", false, () => Do(keepItem: true)),
                DeltaTheme.SheetButton(Icons.Delete, _item.Length > 0 ? $"“{_item}” and its history" : "It and its history", false, () => Do(keepItem: false)),
            },
        };
    });
}
