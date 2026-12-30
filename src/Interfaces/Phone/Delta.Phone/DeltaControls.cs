using Microsoft.Maui.Controls.Shapes;

namespace Delta.Phone;

/// <summary>
/// Delta's button (the design's Button): a rounded indigo slab, periwinkle with dark ink for the one
/// main action, soft indigo with light ink for the rest, an optional icon before the label. Disabled
/// shows at 40%. Same API as MAUI's Button where pages use it: Text, Clicked, IsEnabled.
/// </summary>
public sealed class DeltaButton : Border
{
    private readonly Label _label;

    public event EventHandler? Clicked;

    public DeltaButton(string text, bool primary = false, string? icon = null, bool compact = false)
    {
        var ink = primary ? DeltaTheme.ActionInk.Dark : DeltaTheme.ChipInk.Dark;
        HeightRequest = compact ? 36 : 48;
        Padding = new Thickness(compact ? 16 : 20, 0);
        StrokeThickness = 1;
        Stroke = DeltaTheme.TopLight(primary ? 0.45f : 0.07f);
        StrokeShape = new RoundRectangle { CornerRadius = compact ? 18 : 16 };
        BackgroundColor = primary ? DeltaTheme.Action.Dark : DeltaTheme.ChipFill.Dark;
        HorizontalOptions = compact ? LayoutOptions.Start : LayoutOptions.Fill;
        VerticalOptions = LayoutOptions.Center;
        _label = new Label
        {
            Text = text, FontSize = compact ? 14 : 15, FontAttributes = FontAttributes.Bold, TextColor = ink,
            VerticalOptions = LayoutOptions.Center, LineBreakMode = LineBreakMode.TailTruncation,
        };
        var row = new HorizontalStackLayout { Spacing = 8, HorizontalOptions = LayoutOptions.Center, VerticalOptions = LayoutOptions.Center };
        if (icon is not null)
        {
            row.Children.Add(new Label { Text = icon, FontFamily = DeltaTheme.IconFont, FontSize = 20, TextColor = ink, VerticalOptions = LayoutOptions.Center });
        }
        row.Children.Add(_label);
        Content = row;
        var tap = new TapGestureRecognizer();
        tap.Tapped += (_, _) =>
        {
            if (IsEnabled)
            {
                Clicked?.Invoke(this, EventArgs.Empty);
            }
        };
        GestureRecognizers.Add(tap);
    }

    public string Text
    {
        get => _label.Text;
        set => _label.Text = value;
    }

    protected override void OnPropertyChanged(string? propertyName = null)
    {
        base.OnPropertyChanged(propertyName);
        if (propertyName == nameof(IsEnabled))
        {
            Opacity = IsEnabled ? 1 : 0.4;
        }
    }
}

/// <summary>
/// A choice on a Midnight field (the current one and a dropdown arrow); tapping it opens a Delta
/// sheet of the choices instead of Android's stock list dialog. Same API as MAUI's Picker where
/// pages use it: Title, ItemsSource, SelectedIndex, SelectedIndexChanged.
/// </summary>
public sealed class ChoiceField : ContentView
{
    private readonly Label _value;
    private IList<string> _items = [];
    private int _selected = -1;

    public event EventHandler? SelectedIndexChanged;

    public ChoiceField(string title)
    {
        Title = title;
        _value = new Label { FontSize = 16, VerticalOptions = LayoutOptions.Center, LineBreakMode = LineBreakMode.TailTruncation };
        var row = new Grid { ColumnDefinitions = [new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Auto)], ColumnSpacing = 8 };
        row.Add(_value, 0, 0);
        row.Add(DeltaTheme.Icon(Icons.ExpandMore, 22, DeltaTheme.TextSecondary), 1, 0);
        var field = DeltaTheme.Field(row);
        field.Padding = new Thickness(16, 0, 12, 0);
        Content = field;
        var tap = new TapGestureRecognizer();
        tap.Tapped += (_, _) => Open();
        GestureRecognizers.Add(tap);
        Show();
    }

    public string Title { get; set; }

    public IList<string> ItemsSource
    {
        get => _items;
        set
        {
            _items = value;
            Show();
        }
    }

    public int SelectedIndex
    {
        get => _selected;
        set
        {
            if (value == _selected)
            {
                return;
            }
            _selected = value;
            Show();
            SelectedIndexChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private void Show()
    {
        var chosen = _selected >= 0 && _selected < _items.Count;
        _value.Text = chosen ? _items[_selected] : Title;
        _value.TextColor = chosen ? DeltaTheme.Text.Dark : DeltaTheme.TextMuted.Dark;
    }

    private void Open()
    {
        if (!IsEnabled || _items.Count == 0)
        {
            return;
        }
        DeltaSheet.Show(Title, [.. _items.Select((item, i) => new DeltaSheet.Item(
            i == _selected ? Icons.Check : Icons.Open, i == _selected ? DeltaTheme.Blue : DeltaTheme.Gray, item, null,
            () =>
            {
                SelectedIndex = i;
                return Task.CompletedTask;
            }))], chevrons: false);
    }
}

/// <summary>
/// Which workspace a page is for (the engine's pages: notes, money, habits, the message bridges): "In Personal", and with
/// more than one that serves its pages, a choice, the same on every such page (<see cref="Assistant.DeltaClient.ChooseWorkspace"/>).
/// <paramref name="changed"/> reloads the page it's on; <paramref name="area"/> is the part of a shared workspace it shows, to say who else sees it.
/// </summary>
public sealed class WorkspacePicker : ContentView
{
    private readonly Assistant.DeltaClient _delta;
    private readonly Action? _changed;
    private readonly string? _area;
    private bool _rendering;

    public WorkspacePicker(Assistant.DeltaClient delta, Action? changed = null, string? area = null)
    {
        _area = area;
        _delta = delta;
        _changed = changed;
        Margin = new Thickness(6, 0, 0, 4);
        Loaded += async (_, _) =>
        {
            Assistant.DeltaClient.WorkspaceChanged += OnChanged;
            await _delta.GetPagePlacesAsync();
            Render();
        };
        Unloaded += (_, _) => Assistant.DeltaClient.WorkspaceChanged -= OnChanged;
    }

    private void OnChanged() => MainThread.BeginInvokeOnMainThread(() =>
    {
        Render();
        _changed?.Invoke();
    });

    private void Render()
    {
        var places = _delta.Places;
        var chosen = _delta.ChosenWorkspace;
        var shared = Assistant.Workspaces.SharedWith(chosen, _area);
        if (places is null || places.List.Count <= 1)
        {
            Content = chosen is null ? null : DeltaTheme.Secondary($"In {Title(chosen)}{(shared is null ? "" : $" · {shared}")}");
            return;
        }
        var names = places.List.Select(p => p.Name).ToList();
        var picker = new Picker
        {
            Title = "Workspace",
            ItemsSource = places.List.Select(p => $"In {Title(p.Name)}{(p.Online ? "" : " (out of touch)")}").ToList(),
            SelectedIndex = Math.Max(0, names.IndexOf(chosen ?? "")),
            FontSize = 14,
        }.Themed(Picker.TextColorProperty, DeltaTheme.TextSecondary);
        picker.SelectedIndexChanged += (_, _) =>
        {
            if (!_rendering && picker.SelectedIndex >= 0 && names[picker.SelectedIndex] != _delta.ChosenWorkspace)
            {
                _delta.ChooseWorkspace(names[picker.SelectedIndex]);
            }
        };
        _rendering = true;
        Content = shared is null ? picker : new VerticalStackLayout { Children = { picker, DeltaTheme.Secondary(shared) } };
        _rendering = false;
    }

    public static string Title(string w) => w.Length <= 4 ? w.ToUpperInvariant() : char.ToUpperInvariant(w[0]) + w[1..];
}
