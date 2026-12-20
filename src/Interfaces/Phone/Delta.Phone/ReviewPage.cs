using Delta.Phone.Assistant;

namespace Delta.Phone;

/// <summary>
/// The evening review (from its quiet notification, delta://review): the evening's line, then what's worth a look:
/// things you owe that are overdue, due soon or new today, people who missed a day they promised, and what Delta noticed.
/// Each row has its buttons: Done, Later… (pick when Delta brings it back) and Not a thing; a settled row leaves the list.
/// </summary>
public sealed class ReviewPage : ContentPage
{
    private readonly DeltaClient _delta;
    private readonly VerticalStackLayout _content = new() { Padding = new Thickness(16, 8, 16, 40), Spacing = 12 };
    private int _left;

    public ReviewPage(DeltaClient delta)
    {
        _delta = delta;
        Title = "Evening review";
        this.Styled();
        _content.Children.Add(new LoadingView());
        var refresh = new RefreshView { Content = new ScrollView { Content = _content } };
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
    }

    private async Task LoadAsync()
    {
        string blurb;
        List<ReviewItem> items;
        try
        {
            (blurb, items) = await _delta.GetReviewAsync();
            // A Sealed workspace's loops: what and who, on an approved phone.
            for (var i = 0; i < items.Count; i++)
            {
                if (items[i].Card is { } card && await Sealing.Sealed.OpenAsync(card) is { Error: null, Title: { Length: > 0 } title } opened)
                {
                    var who = opened.Fields.FirstOrDefault(f => f.Label == "Who").Value;
                    items[i] = items[i] with { Title = title, Person = who is { Length: > 0 } ? who : items[i].Person };
                }
            }
        }
        catch (Exception ex)
        {
            _content.Children.Clear();
            _content.Children.Add(TripUi.Note($"Couldn't reach Delta: {ex.Message}"));
            return;
        }
        _content.Children.Clear();
        if (blurb.Length > 0)
        {
            _content.Children.Add(DeltaTheme.Body(blurb, 16));
        }
        _left = items.Count;
        if (items.Count == 0)
        {
            _content.Children.Add(TripUi.Note("Nothing to look over. 🎉"));
            return;
        }
        foreach (var item in items)
        {
            _content.Children.Add(Row(item));
        }
    }

    private View Row(ReviewItem item)
    {
        var (icon, tone) = TodayPage.BriefStyle(item.Category);
        var text = new VerticalStackLayout { Spacing = 2, VerticalOptions = LayoutOptions.Center };
        text.Children.Add(new Label { Text = item.Title, FontSize = 16, FontAttributes = FontAttributes.Bold }.Themed(Label.TextColorProperty, DeltaTheme.Text));
        if (item.Detail.Length > 0)
        {
            text.Children.Add(DeltaTheme.Secondary(item.Detail, 14).Apply(l => { l.MaxLines = 3; l.LineBreakMode = LineBreakMode.TailTruncation; }));
        }
        if (item.When.Length > 0)
        {
            text.Children.Add(DeltaTheme.Chip(item.When, tone.Soft, tone.Strong).Apply(c => c.Margin = new Thickness(0, 4, 0, 0)));
        }
        var top = new Grid { ColumnDefinitions = [new ColumnDefinition(GridLength.Auto), new ColumnDefinition(GridLength.Star)], ColumnSpacing = 14 };
        top.Add(DeltaTheme.Badge(icon, tone), 0, 0);
        top.Add(text, 1, 0);

        var buttons = new HorizontalStackLayout { Spacing = 8, Margin = new Thickness(0, 10, 0, 0) };
        var stack = new VerticalStackLayout { Spacing = 0, Children = { top, buttons } };
        Border? card = null;
        foreach (var action in item.Actions.Take(3))
        {
            buttons.Children.Add(DeltaTheme.SuggestionChip(action.Label, async () =>
            {
                bool settled;
                if (action.Opens)
                {
                    settled = await LaterSheet.ChooseAsync(_delta, action.Subject, item.Title, via: "review");
                }
                else
                {
                    try
                    {
                        await _delta.ActAsync(action.Subject, action.Id, via: "review");
                        settled = true;
                    }
                    catch (Exception ex)
                    {
                        await DeltaSheet.NoticeAsync("Couldn't reach Delta", $"That wasn't saved: {ex.Message}");
                        settled = false;
                    }
                }
                if (settled && card is not null)
                {
                    _content.Children.Remove(card);
                    if (--_left == 0)
                    {
                        _content.Children.Add(TripUi.Note("All looked over. 🎉"));
                    }
                }
            }));
        }
        card = DeltaTheme.Card(stack, item.Link is { Length: > 0 } link ? () => SourceLinks.OpenAsync(link) : null);
        return card;
    }
}
