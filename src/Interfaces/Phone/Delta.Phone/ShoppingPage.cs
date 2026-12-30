using System.Text.Json.Nodes;
using Microsoft.Maui.Controls.Shapes;
using Delta.Phone.Assistant;

namespace Delta.Phone;

/// <summary>
/// Shopping: Delta's shopping list grouped by where you'd get each thing (a store you pinned it to, else the kind of store
/// that sells it), what you usually buy by now, and what you bought lately (one tap puts it back). Tap the circle when you've
/// got something; tap the item to change how much, add a note, or say which store. It works with no signal (in a store):
/// changes are kept on the phone and sync when Delta answers. The groups are Delta's, so the app, the website and chat agree.
/// </summary>
public sealed class ShoppingPage : ContentPage
{
    private readonly DeltaClient _delta;
    private readonly VerticalStackLayout _content = new() { Padding = new Thickness(16, 4, 16, 110), Spacing = 10 };
    private readonly Entry _add = new() { Placeholder = "Add something: \"2 lbs ground beef\"", FontSize = 16, ReturnType = ReturnType.Done };
    private readonly Label _undoText = new Label { FontSize = 14, VerticalOptions = LayoutOptions.Center, LineBreakMode = LineBreakMode.TailTruncation }
        .Themed(Label.TextColorProperty, DeltaTheme.Text);
    private readonly Border _undoBar;
    private Func<Task>? _undo;
    private CancellationTokenSource? _undoTimer;
    private JsonObject? _data;
    private JsonObject? _mine;  // the user's own list beside the house's: only they see it
    private Dictionary<string, string> _until = [];
    private DateTimeOffset? _saved;

    public ShoppingPage(DeltaClient delta)
    {
        _delta = delta;
        Title = "Shopping";
        this.Styled();

        _add.Completed += async (_, _) => await AddAsync();
        var addRow = new Grid { ColumnDefinitions = [new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Auto)], ColumnSpacing = 10 };
        addRow.Add(DeltaTheme.Field(_add), 0, 0);
        addRow.Add(DeltaTheme.ActionButton(Icons.Add, AddAsync, 48), 1, 0);

        _content.Children.Add(new LoadingView());
        var refresh = new RefreshView { Content = new ScrollView { Content = _content } };
        refresh.Refreshing += async (_, _) =>
        {
            await LoadAsync();
            refresh.IsRefreshing = false;
        };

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
            Margin = new Thickness(16, 0, 16, 16),
            Padding = new Thickness(18, 6, 6, 6),
            VerticalOptions = LayoutOptions.End,
            StrokeThickness = 1,
            Stroke = DeltaTheme.TopLight(0.1f),
            StrokeShape = new RoundRectangle { CornerRadius = 18 },
            Shadow = new Shadow { Brush = Colors.Black, Opacity = 0.45f, Radius = 18, Offset = new Point(0, 8) },
            BackgroundColor = Color.FromArgb("#2A3270"),
            Content = undoGrid,
        };

        var root = new Grid { RowDefinitions = [new RowDefinition(GridLength.Auto), new RowDefinition(GridLength.Star)] };
        root.Add(new ContentView { Padding = new Thickness(16, 8, 16, 6), Content = addRow }, 0, 0);
        root.Add(refresh, 0, 1);
        root.Add(_undoBar, 0, 1);
        Content = root;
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
            _data = await _delta.GetShoppingAsync();
            var saved = _delta.LastSavedAt;
            _mine = await _delta.GetOwnShoppingAsync();
            _until = _mine is null ? [] : await _delta.HiddenUntilAsync();
            _saved = saved;
        }
        catch (Exception ex)
        {
            _content.Children.Clear();
            _content.Children.Add(TripUi.Note($"Couldn't reach Delta, and there's no list saved on the phone yet: {ex.Message}"));
            return;
        }
        Render();
    }

    private void Render()
    {
        _content.Children.Clear();
        if (_saved is { } saved)
        {
            _content.Children.Add(TripUi.Note($"Delta can't be reached: this is the list from {saved.LocalDateTime:ddd h:mm tt}. " +
                "What you change here syncs when it's back."));
        }
        if (Workspaces.SharedWith(_delta.Places?.House, "shopping") is { } shared)
        {
            _content.Children.Add(DeltaTheme.Secondary(shared));
        }
        var groups = (_data?["groups"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        if (groups.Count == 0)
        {
            _content.Children.Add(TripUi.Note("Nothing on the list. Add things above, or tell Delta (\"put milk on the list\"). " +
                "When you're at a store that sells something on it, Delta reminds you."));
        }
        foreach (var group in groups)
        {
            var items = (group["items"] as JsonArray ?? []).OfType<JsonObject>().ToList();
            if (items.Count == 0)
            {
                continue;
            }
            AddItems((string?)group["title"] ?? "", items, (string?)_data?["in"]);
        }
        var mine = (_mine?["groups"] as JsonArray ?? []).OfType<JsonObject>().SelectMany(g => (g["items"] as JsonArray ?? []).OfType<JsonObject>()).ToList();
        if (mine.Count > 0)
        {
            AddItems("Only you see these", mine, (string?)_mine?["in"]);
        }

        var again = (_data?["buyAgain"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        if (again.Count > 0)
        {
            _content.Children.Add(DeltaTheme.SectionLabel("Usually bought by now"));
            var stack = new VerticalStackLayout { Spacing = 0 };
            foreach (var a in again)
            {
                var name = (string?)a["name"] ?? "";
                var quantity = (string?)a["quantity"] ?? "";
                var store = (string?)a["store"] ?? "";
                var sub = $"About every {(int?)a["everyDays"]} days · last {(int?)a["daysSince"]} days ago" + (store.Length > 0 ? $" · {store}" : "");
                stack.Children.Add(SideRow(quantity.Length > 0 ? $"{name} ({quantity})" : name, sub,
                    DeltaTheme.IconButton(Icons.Add, () => RunAsync(() => _delta.AddShoppingAsync(name, NullIfEmpty(quantity), null, NullIfEmpty(store)))),
                    DeltaTheme.IconButton(Icons.Close, () => RunAsync(() => _delta.DismissShoppingAsync((string?)a["key"] ?? name, (int?)a["everyDays"] ?? 7)))));
            }
            _content.Children.Add(Padded(DeltaTheme.Card(stack)));
        }

        var recent = (_data?["recent"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        if (recent.Count > 0)
        {
            _content.Children.Add(DeltaTheme.SectionLabel("Bought lately"));
            var stack = new VerticalStackLayout { Spacing = 0 };
            foreach (var r in recent.Take(12))
            {
                var name = (string?)r["name"] ?? "";
                var quantity = (string?)r["quantity"] ?? "";
                var store = (string?)r["store"] ?? "";
                var when = DateTimeOffset.TryParse((string?)r["doneAt"], out var at) ? Ago(at) : "";
                stack.Children.Add(SideRow((string?)r["text"] ?? name, when + (store.Length > 0 ? $" · {store}" : ""),
                    DeltaTheme.IconButton(Icons.Add, () => RunAsync(() => _delta.AddShoppingAsync(name, NullIfEmpty(quantity), null, NullIfEmpty(store))))));
            }
            _content.Children.Add(Padded(DeltaTheme.Card(stack)));
        }
    }

    private void AddItems(string title, List<JsonObject> items, string? of)
    {
        _content.Children.Add(DeltaTheme.SectionLabel(title));
        var stack = new VerticalStackLayout { Spacing = 0 };
        for (var i = 0; i < items.Count; i++)
        {
            if (i > 0)
            {
                stack.Children.Add(DeltaTheme.Divider());
            }
            stack.Children.Add(ItemRow(items[i], of));
        }
        var card = DeltaTheme.Card(stack);
        card.Padding = new Thickness(8, 4, 12, 4);
        _content.Children.Add(card);
    }

    // ---- rows ---------------------------------------------------------------------------

    private View ItemRow(JsonObject item, string? of)
    {
        var id = (long?)item["id"] ?? 0;
        var name = (string?)item["name"] ?? "";
        var sub = string.Join(" · ", new[] { (string?)item["quantity"], (string?)item["note"], _until.GetValueOrDefault($"{of}:shopping:{id}"),
            item["hidden"] is { } from ? Workspaces.SharedWith(of, "shopping", from) : null }.Where(s => !string.IsNullOrEmpty(s)));
        var store = (string?)item["store"] ?? "";

        var check = new Label
        {
            Text = Icons.Open, FontFamily = DeltaTheme.IconFont, FontSize = 26, WidthRequest = 44, HeightRequest = 44,
            HorizontalTextAlignment = TextAlignment.Center, VerticalTextAlignment = TextAlignment.Center,
        }.Themed(Label.TextColorProperty, DeltaTheme.TextMuted);
        var checkTap = new TapGestureRecognizer();
        checkTap.Tapped += async (_, _) =>
        {
            check.Text = Icons.Check;
            check.TextColor = DeltaTheme.Success.Dark;
            await SetStatusAsync(id, name, "bought", of);
        };
        check.GestureRecognizers.Add(checkTap);

        var text = new VerticalStackLayout { Spacing = 1, VerticalOptions = LayoutOptions.Center, Padding = new Thickness(0, 10) };
        text.Children.Add(new Label { Text = name, FontSize = 15, FontAttributes = FontAttributes.Bold, LineBreakMode = LineBreakMode.WordWrap }
            .Themed(Label.TextColorProperty, DeltaTheme.Text));
        if (sub.Length > 0)
        {
            text.Children.Add(DeltaTheme.Secondary(sub, 13));
        }
        var grid = new Grid
        {
            ColumnDefinitions = [new ColumnDefinition(GridLength.Auto), new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Auto)],
            ColumnSpacing = 6,
        };
        grid.Add(check, 0, 0);
        grid.Add(text, 1, 0);
        if (store.Length > 0)
        {
            grid.Add(DeltaTheme.Chip(store, DeltaTheme.ChipFill, DeltaTheme.ChipInk), 2, 0);
        }
        var tap = new TapGestureRecognizer();
        tap.Tapped += (_, _) => OpenSheet(item, of);
        text.GestureRecognizers.Add(tap);
        return grid;
    }

    private static View SideRow(string title, string sub, params View[] buttons)
    {
        var text = new VerticalStackLayout { Spacing = 1, VerticalOptions = LayoutOptions.Center, Padding = new Thickness(4, 8) };
        text.Children.Add(DeltaTheme.Body(title, 15));
        if (sub.Length > 0)
        {
            text.Children.Add(DeltaTheme.Secondary(sub, 12));
        }
        var grid = new Grid { ColumnSpacing = 0 };
        grid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
        grid.Add(text, 0, 0);
        for (var i = 0; i < buttons.Length; i++)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
            grid.Add(buttons[i], i + 1, 0);
        }
        return grid;
    }

    private static Border Padded(Border card)
    {
        card.Padding = new Thickness(12, 4, 4, 4);
        return card;
    }

    // ---- the item's sheet -------------------------------------------------------------------

    private void OpenSheet(JsonObject item, string? of)
    {
        var id = (long?)item["id"] ?? 0;
        Entry Input(string? value, string placeholder) => new Entry { Text = value ?? "", Placeholder = placeholder, FontSize = 16 };
        var name = Input((string?)item["name"], "What is it?");
        var quantity = Input((string?)item["quantity"], "How much (2 lbs, a dozen…)");
        var note = Input((string?)item["note"], "Note (the oat kind, for the party…)");
        var store = Input((string?)item["store"], "Only from (any store)");
        var stores = (_data?["stores"] as JsonArray ?? []).Select(s => (string?)s).OfType<string>().ToList();

        DeltaSheet.ShowContent(close =>
        {
            var stack = new VerticalStackLayout { Spacing = 12 };
            stack.Children.Add(DeltaSheet.Title((string?)item["name"] ?? "Item"));
            stack.Children.Add(DeltaTheme.Field(name));
            stack.Children.Add(DeltaTheme.Field(quantity));
            stack.Children.Add(DeltaTheme.Field(note));
            stack.Children.Add(DeltaTheme.Field(store));
            if (stores.Count > 0)
            {
                var chips = new FlexLayout { Wrap = Microsoft.Maui.Layouts.FlexWrap.Wrap };
                foreach (var s in stores.Take(8))
                {
                    var chip = DeltaTheme.SuggestionChip(s, () => { store.Text = s; return Task.CompletedTask; });
                    chip.Margin = new Thickness(0, 0, 8, 8);
                    chips.Children.Add(chip);
                }
                stack.Children.Add(chips);
            }
            var buttons = new Grid { ColumnDefinitions = [new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Star)], ColumnSpacing = 8, RowSpacing = 8 };
            var save = DeltaTheme.SheetButton(Icons.Check, "Save", true, async () =>
            {
                if (string.IsNullOrWhiteSpace(name.Text))
                {
                    name.Focus();
                    return;
                }
                close();
                await RunAsync(() => _delta.EditShoppingAsync(id, name.Text, quantity.Text ?? "", note.Text ?? "", store.Text ?? "", of));
            });
            buttons.Add(save, 0, 0);
            Grid.SetColumnSpan(save, 2);
            buttons.Add(DeltaTheme.SheetButton(Icons.Check, "Got it", false, async () =>
            {
                close();
                await SetStatusAsync(id, (string?)item["name"] ?? "", "bought", of);
            }), 0, 1);
            buttons.Add(DeltaTheme.SheetButton(Icons.Delete, "Take it off", false, async () =>
            {
                close();
                await SetStatusAsync(id, (string?)item["name"] ?? "", "removed", of);
            }), 1, 1);
            stack.Children.Add(buttons);
            if (id > 0 && of is not null && _mine is not null)
            {
                var gid = $"{of}:shopping:{id}";
                var called = (string?)item["name"] ?? "";
                stack.Children.Add(of == (string?)_mine["in"]
                    ? DeltaTheme.SheetButton(Icons.People, "Put it on the shared list", false, async () =>
                    {
                        close();
                        try
                        {
                            await _delta.HideAsync(gid, null, null, true);
                            await LoadAsync();
                        }
                        catch (Exception ex)
                        {
                            await DisplayAlert("Couldn't share it", ex.Message, "OK");
                        }
                    })
                    : DeltaTheme.SheetButton(Icons.Hide, item["hidden"] is null ? "Hide from someone" : "Change who sees it", false, () =>
                    {
                        close();
                        return HideUi.OpenAsync(_delta, gid, called, LoadAsync);
                    }));
            }
            if (id > 0 && (of ?? _delta.ChosenWorkspace) is { } where)
            {
                stack.Children.Add(HistoryPage.Button(this, _delta, "shopping", $"{id}", (string?)item["name"] ?? "", where, close));
            }
            return stack;
        });
    }

    // ---- changes ----------------------------------------------------------------------

    private async Task AddAsync()
    {
        var text = _add.Text?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            _add.Focus();
            return;
        }
        _add.Text = "";
        await RunAsync(() => _delta.AddShoppingAsync(text));
        _add.Focus();
    }

    private async Task SetStatusAsync(long id, string name, string status, string? of)
    {
        await RunAsync(() => _delta.SetShoppingStatusAsync(id, status, of));
        ShowUndo(status == "bought" ? $"Got {name}" : $"Took {name} off", () => RunAsync(() => _delta.SetShoppingStatusAsync(id, "open", of)));
    }

    /// <summary>A change (through the journal: it's kept on the phone if Delta can't be reached), then the list again.</summary>
    private async Task RunAsync(Func<Task> change)
    {
        try
        {
            await change();
        }
        catch (Exception ex) when (!DeltaClient.IsUnreachable(ex, default))
        {
            await DisplayAlert("Couldn't save", ex.Message, "OK");
        }
        catch
        {
            // kept on the phone; it syncs when Delta answers
        }
        await LoadAsync();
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
        await undo();
    }

    private static string? NullIfEmpty(string s) => s.Length > 0 ? s : null;

    private static string Ago(DateTimeOffset at)
    {
        var days = (DateTime.Today - at.LocalDateTime.Date).Days;
        return days switch { <= 0 => "Today", 1 => "Yesterday", < 7 => at.LocalDateTime.ToString("dddd"), _ => at.LocalDateTime.ToString("MMM d") };
    }
}
