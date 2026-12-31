using System.Text.Json.Nodes;
using Delta.Phone.Assistant;

namespace Delta.Phone;

/// <summary>
/// What's coming, by day (at least two weeks, and on until there are 15 or so things; today always): your calendar, appointments and plans Delta found in email, texts and voicemail, and
/// a trip's flights, check-ins and check-outs (each thing once). A booking opens its page; a calendar event opens the
/// calendar on that day. Opened from Today's "Up next". Pull down to refresh.
/// </summary>
public sealed class SchedulePage : ContentPage
{
    private const int Days = 14;
    private const int Items = 15;
    private const int More = 30;  // "Look 30 more days"
    private const int MaxDays = 366;
    private readonly DeltaClient _delta;
    private readonly VerticalStackLayout _content = new() { Padding = new Thickness(16, 8, 16, 28), Spacing = 10 };
    private readonly RefreshView _refresh;
    private bool _loaded;
    private int _days = Days;  // at least this many days (grows with "look further")
    private int _items = Items;

    public SchedulePage(DeltaClient delta)
    {
        _delta = delta;
        Title = "Schedule";
        this.Styled();
        _content.Children.Add(new LoadingView());
        _refresh = new RefreshView { Content = new ScrollView { Content = _content } };
        _refresh.Themed(RefreshView.RefreshColorProperty, DeltaTheme.Accent);
        _refresh.Refreshing += async (_, _) => await LoadAsync();
        Content = _refresh;
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        if (!_loaded)
        {
            await LoadAsync();
        }
    }

    private async Task LoadAsync()
    {
        JsonObject? data = null;
        string? error = null;
        try
        {
            data = await _delta.GetScheduleAsync(_days, _items);
            _loaded = true;
            await Sealing.Sealed.OpenCardsAsync(data);  // a Sealed workspace's events, on an approved phone
        }
        catch (Exception ex)
        {
            error = $"Couldn't reach Delta: {ex.Message}";
        }
        _refresh.IsRefreshing = false;
        _content.Children.Clear();
        if (error is not null)
        {
            _content.Children.Add(TripUi.Note(error));
            return;
        }
        var days = (data?["days"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        var covered = (int?)data?["covered"] ?? _days;
        if (days.Count == 0)
        {
            _content.Children.Add(TripUi.Note($"Nothing found from {(string?)data?["from"]} to {(string?)data?["to"]}."));
        }
        foreach (var day in days)
        {
            _content.Children.Add(DeltaTheme.SectionLabel((string?)day["label"] ?? ""));
            var list = new VerticalStackLayout { Spacing = 14 };
            foreach (var item in (day["items"] as JsonArray ?? []).OfType<JsonObject>())
            {
                list.Children.Add(Row(item));
            }
            if (list.Children.Count == 0)
            {
                list.Children.Add(DeltaTheme.Secondary("Nothing scheduled.", 14));
            }
            var card = DeltaTheme.Card(list);
            card.Padding = new Thickness(16, 14);
            _content.Children.Add(card);
        }
        // How far it looked, and further on request.
        if (days.Count > 0)
        {
            _content.Children.Add(DeltaTheme.Secondary($"Showing {(string?)data?["from"]} to {(string?)data?["to"]}", 12)
                .Apply(l => { l.HorizontalOptions = LayoutOptions.Center; l.Margin = new Thickness(0, 10, 0, 0); }));
        }
        if (covered < MaxDays)
        {
            var further = DeltaTheme.SheetButton(Icons.DateRange, $"Look {More} more days", false, async () =>
            {
                _days = Math.Min(covered + More, MaxDays);
                _items = 0;  // exactly that range now
                await LoadAsync();
            });
            further.Margin = new Thickness(0, 4, 0, 0);
            _content.Children.Add(further);
        }
    }

    private View Row(JsonObject e)
    {
        var kind = (string?)e["kind"] ?? "";
        var past = (bool?)e["past"] == true;
        var time = new VerticalStackLayout
        {
            WidthRequest = 66,
            Spacing = 0,
            VerticalOptions = LayoutOptions.Center,
            Children = { DeltaTheme.Body((string?)e["time"] ?? "", 14).Apply(l => l.FontAttributes = FontAttributes.Bold) },
        };
        if ((string?)e["end"] is { Length: > 0 } end)
        {
            time.Children.Add(DeltaTheme.Secondary($"to {end}", 12));
        }
        var detail = new VerticalStackLayout { Spacing = 2, VerticalOptions = LayoutOptions.Center };
        detail.Children.Add(DeltaTheme.Body((string?)e["title"] ?? "", 15).Apply(l => l.LineBreakMode = LineBreakMode.TailTruncation));
        var sub = string.Join(" · ", new[] { Workspaces.Of(e, "calendars") ?? "", (string?)e["location"] ?? "", (string?)e["source"] is "calendar" ? "" : TripUi.SourceLine(e) }
            .Where(s => s.Length > 0));
        if (sub.Length > 0)
        {
            detail.Children.Add(DeltaTheme.Secondary(sub, 12).Apply(l => l.LineBreakMode = LineBreakMode.TailTruncation));
        }
        var row = new Grid
        {
            ColumnDefinitions = [new ColumnDefinition(GridLength.Auto), new ColumnDefinition(GridLength.Auto), new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Auto)],
            ColumnSpacing = 12,
            Opacity = past ? 0.5 : 1,  // already happened today
        };
        row.Add(time, 0, 0);
        row.Add(DeltaTheme.Badge(TodayPage.KindIcon(kind), TripUi.KindTone(kind), 36), 1, 0);
        row.Add(detail, 2, 0);
        // An event others at home see can be hidden from them (a booking has it on its own page).
        if ((string?)e["gid"] is { } gid && (e["seen"] is not null || Workspaces.SharedWith((string?)e["workspace"], "calendars") is not null))
        {
            row.Add(DeltaTheme.IconButton(Icons.Hide, () => HideUi.OpenAsync(_delta, gid, (string?)e["title"] ?? "", LoadAsync)), 3, 0);
        }

        var id = DeltaClient.BookingKey(e);
        var link = (string?)e["link"];
        if (id is not null || link is { Length: > 0 })
        {
            var tap = new TapGestureRecognizer();
            tap.Tapped += async (_, _) =>
            {
                if (id is not null)
                {
                    await Navigation.PushAsync(new BookingPage(_delta, id, kind));
                }
                else
                {
                    await SourceLinks.OpenAsync(link!);
                }
            };
            row.GestureRecognizers.Add(tap);
        }
        return row;
    }
}
