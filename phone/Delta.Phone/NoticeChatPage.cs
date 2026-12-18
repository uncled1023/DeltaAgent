using System.Collections.ObjectModel;
using System.Text.Json.Nodes;
using Delta.Phone.Assistant;
using Microsoft.Maui.Controls.Shapes;

namespace Delta.Phone;

/// <summary>
/// A notice's own chat ("Talk to Delta about it"): the notice as a card at the top, what's been said about it, and a box to
/// say more. It's a thread of its own on Delta, never the main conversation, so the Chat tab doesn't show it, and it picks
/// up where it left off the next time the notice is opened. The same as the website's notice window.
/// </summary>
public sealed class NoticeChatPage : ContentPage
{
    private readonly DeltaClient _delta;
    private readonly string _id;
    private readonly Func<Task>? _changed;
    private readonly ContentView _card = new();
    private readonly ObservableCollection<ChatItem> _items = [];
    private readonly CollectionView _list;
    private readonly Entry _input;
    private readonly Border _send;
    private bool _busy;
    private bool _said;

    /// <param name="id">The notice's global id (any workspace's), or the number of one of Delta's own.</param>
    /// <param name="changed">Called when leaving after something was said (the notice may have changed or gone).</param>
    public NoticeChatPage(DeltaClient delta, string id, string title, string? detail, string? when, Func<Task>? changed = null)
    {
        _delta = delta;
        _id = id;
        _changed = changed;
        Title = "Talk to Delta";
        this.Styled();
        _card.Content = NoticeCard(title, detail, when, null, null);

        _list = new CollectionView
        {
            ItemsSource = _items,
            ItemTemplate = new ChatTemplateSelector(),
            SelectionMode = SelectionMode.None,
            ItemsUpdatingScrollMode = ItemsUpdatingScrollMode.KeepLastItemInView,
            Header = new Label
            {
                Text = "Say what's wrong, what it should know, or what to do with it. This stays here, not in your main chat.",
                FontSize = 13,
                Margin = new Thickness(18, 4, 18, 8),
            }.Themed(Label.TextColorProperty, DeltaTheme.TextMuted),
            Footer = new BoxView { HeightRequest = 8, Color = Colors.Transparent },
        };

        _input = new Entry
        {
            Placeholder = "What should Delta know about it?",
            ReturnType = ReturnType.Send,
            FontSize = 17,
            VerticalOptions = LayoutOptions.Center,
            BackgroundColor = Colors.Transparent,
        }.Themed(Entry.TextColorProperty, DeltaTheme.Text).Themed(Entry.PlaceholderColorProperty, DeltaTheme.TextMuted);
        _input.Completed += async (_, _) => await SendAsync();
        var sendIcon = DeltaTheme.Icon(Icons.Send, 24, DeltaTheme.ActionInk);
        sendIcon.HorizontalOptions = LayoutOptions.Center;
        sendIcon.VerticalOptions = LayoutOptions.Center;
        _send = new Border
        {
            WidthRequest = 48,
            HeightRequest = 48,
            StrokeThickness = 1,
            Stroke = DeltaTheme.TopLight(0.45f),
            StrokeShape = new RoundRectangle { CornerRadius = 18 },
            Content = sendIcon,
            VerticalOptions = LayoutOptions.Center,
        }.Themed(VisualElement.BackgroundColorProperty, DeltaTheme.Action);
        var tap = new TapGestureRecognizer();
        tap.Tapped += async (_, _) => await SendAsync();
        _send.GestureRecognizers.Add(tap);
        var pill = new Grid { ColumnDefinitions = [new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Auto)], ColumnSpacing = 4, Padding = new Thickness(12, 0, 0, 0) };
        pill.Add(_input, 0, 0);
        pill.Add(_send, 1, 0);
        var bar = new Border
        {
            Padding = new Thickness(7),
            Margin = new Thickness(14, 4, 14, 14),
            StrokeThickness = 1,
            Stroke = DeltaTheme.TopLight(0.07f),
            StrokeShape = new RoundRectangle { CornerRadius = 28 },
            Content = pill,
        }.Themed(VisualElement.BackgroundColorProperty, DeltaTheme.Surface);

        // The notice stays in view at the top: the conversation scrolls under it, and the box rises with the keyboard.
        _card.Margin = new Thickness(14, 10, 14, 4);
        var grid = new Grid { RowDefinitions = [new RowDefinition(GridLength.Auto), new RowDefinition(GridLength.Star), new RowDefinition(GridLength.Auto)] };
        grid.Add(_card, 0, 0);
        grid.Add(_list, 0, 1);
        grid.Add(bar, 0, 2);
        Content = grid;
    }

    private ChatPage.KeyboardFollower? _keyboard;

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        // As on the Chat tab: the window neither pans (that pushed the notice off the top) nor jumps; the page makes room.
        var activity = Platform.CurrentActivity;
        activity?.Window?.SetSoftInputMode(Android.Views.SoftInput.AdjustNothing);
        if (_keyboard is null && Handler?.PlatformView is Android.Views.View view && activity?.Window?.DecorView is { } root)
        {
            SafeAreaEdges = new SafeAreaEdges(SafeAreaRegions.None, SafeAreaRegions.Container, SafeAreaRegions.None, SafeAreaRegions.None);  // the keyboard: the follower below
            _keyboard = new ChatPage.KeyboardFollower(view, root, covered =>
            {
                if (Math.Abs(Padding.Bottom - covered) > 0.5)
                {
                    Padding = new Thickness(Padding.Left, Padding.Top, Padding.Right, covered);
                    if (covered > 0)
                    {
                        ScrollToEnd();
                    }
                }
            });
        }
        await LoadAsync(withMessages: _items.Count == 0);
    }

    protected override async void OnDisappearing()
    {
        base.OnDisappearing();
        Platform.CurrentActivity?.Window?.SetSoftInputMode(Android.Views.SoftInput.AdjustPan);
        _keyboard?.Dispose();
        _keyboard = null;
        Padding = new Thickness(Padding.Left, Padding.Top, Padding.Right, 0);
        if (_said && _changed is { } changed && !Navigation.NavigationStack.Contains(this))
        {
            try
            {
                await changed();
            }
            catch (Exception)
            {
                // the page it came from reloads on its own later
            }
        }
    }

    /// <summary>The notice as it is now (it may have been dismissed or marked done), and what's been said about it.</summary>
    private async Task LoadAsync(bool withMessages)
    {
        try
        {
            if (await _delta.GetNoticeTalkAsync(_id) is not { } talk)
            {
                return;
            }
            if (talk["notice"] is JsonObject n)
            {
                _card.Content = NoticeCard((string?)n["title"] ?? "", (string?)n["detail"], (string?)n["when"], (string?)n["from"], (string?)n["status"]);
            }
            if (withMessages && talk["messages"] is JsonArray messages)
            {
                _items.Clear();
                foreach (var m in messages.OfType<JsonObject>())
                {
                    var text = (string?)m["text"] ?? "";
                    var time = DateTimeOffset.TryParse((string?)m["time"], out var t) ? t : DateTimeOffset.Now;
                    _items.Add((string?)m["role"] == "user"
                        ? ChatItem.User(text, time, "app")
                        : ChatItem.Delta(text, time, ChatPage.FriendlyTools((m["tools"] as JsonArray ?? []).Select(t => (string?)t ?? "").Where(t => t.Length > 0)),
                            cards: (m["cards"] as JsonArray)?.OfType<JsonObject>().ToList()));
                }
                ScrollToEnd();
            }
        }
        catch (Exception ex)
        {
            _items.Add(ChatItem.Status($"Couldn't load it: {ex.Message}", error: true));
        }
    }

    private async Task SendAsync()
    {
        var text = _input.Text?.Trim() ?? "";
        if (text.Length == 0 || _busy)
        {
            return;
        }
        _busy = true;
        _input.Text = "";
        _items.Add(ChatItem.User(text, DateTimeOffset.Now, "app"));
        ChatItem current = ChatItem.Typing("Thinking…");
        _items.Add(current);
        ScrollToEnd();
        var partial = new System.Text.StringBuilder();
        var lastPaint = DateTime.MinValue;
        void Replace(ChatItem next)
        {
            var index = _items.IndexOf(current);
            if (index >= 0)
            {
                _items[index] = next;
            }
            else
            {
                _items.Add(next);
            }
            current = next;
            ScrollToEnd();
        }
        try
        {
            var reply = await _delta.AskAboutNoticeAsync(_id, text, (kind, value) => MainThread.BeginInvokeOnMainThread(() =>
            {
                switch (kind)
                {
                    case "text":
                        partial.Append(value);
                        if (DateTime.UtcNow - lastPaint > TimeSpan.FromMilliseconds(120))
                        {
                            lastPaint = DateTime.UtcNow;
                            Replace(ChatItem.Delta(partial.ToString(), DateTimeOffset.Now, []));
                        }
                        break;
                    case "tool":
                        Replace(ChatItem.Typing("Working on it…"));
                        break;
                    case "reset":
                        partial.Clear();
                        break;
                    case "lost":
                        Replace(ChatItem.Typing("Reconnecting…"));
                        break;
                    case "back":
                        Replace(partial.Length > 0 ? ChatItem.Delta(partial.ToString(), DateTimeOffset.Now, []) : ChatItem.Typing("Thinking…"));
                        break;
                }
            }));
            Replace(ChatItem.Delta(reply.Text, DateTimeOffset.Now, ChatPage.FriendlyTools(reply.Tools), cards: reply.Cards));
            _said = true;
            await LoadAsync(withMessages: false);  // dismissed, done, reworded
        }
        catch (Exception ex)
        {
            Replace(ChatItem.Status(ex.Message, error: true));
        }
        finally
        {
            _busy = false;
        }
    }

    private void ScrollToEnd()
    {
        if (_items.Count > 0)
        {
            _list.ScrollTo(_items.Count - 1, position: ScrollToPosition.End, animate: false);
        }
    }

    /// <summary>The notice: where it came from and when, its title and what it said; its state once it's settled.</summary>
    private static View NoticeCard(string title, string? detail, string? when, string? from, string? status)
    {
        var head = string.Join(" · ", new[] { "Delta noticed", from is { Length: > 0 } ? $"from the {from}" : null, when }.Where(s => !string.IsNullOrEmpty(s)));
        var settled = status switch
        {
            null or "active" => null,
            "done" => "Marked done",
            "dismissed" => "Dismissed",
            "muted" => "Muted",
            "resolved" => "No longer showing",
            _ => status,
        };
        var headRow = new HorizontalStackLayout
        {
            Spacing = 6,
            Children =
            {
                DeltaTheme.Icon(Icons.Bolt, 16, DeltaTheme.Accent),
                new Label { Text = head, FontSize = 12, FontAttributes = FontAttributes.Bold, VerticalOptions = LayoutOptions.Center }
                    .Themed(Label.TextColorProperty, DeltaTheme.TextMuted),
            },
        };
        if (settled is not null)
        {
            headRow.Children.Add(DeltaTheme.Chip(settled, DeltaTheme.CardAlt, DeltaTheme.TextSecondary));
        }
        var stack = new VerticalStackLayout
        {
            Spacing = 4,
            Children =
            {
                headRow,
                new Label { Text = title, FontSize = 16, FontAttributes = FontAttributes.Bold, LineBreakMode = LineBreakMode.WordWrap }
                    .Themed(Label.TextColorProperty, DeltaTheme.Text),
            },
        };
        if (detail is { Length: > 0 })
        {
            stack.Children.Add(new Label { Text = detail, FontSize = 14, LineBreakMode = LineBreakMode.WordWrap }
                .Themed(Label.TextColorProperty, DeltaTheme.TextSecondary));
        }
        var accent = new BoxView { WidthRequest = 3, CornerRadius = 2 }.Themed(BoxView.ColorProperty, DeltaTheme.Accent);
        var row = new Grid { ColumnDefinitions = [new ColumnDefinition(3), new ColumnDefinition(GridLength.Star)], ColumnSpacing = 12 };
        row.Add(accent, 0, 0);
        row.Add(stack, 1, 0);
        return new Border
        {
            Padding = new Thickness(12, 12, 14, 12),
            StrokeThickness = 0,
            StrokeShape = new RoundRectangle { CornerRadius = 16 },
            Content = row,
        }.Themed(VisualElement.BackgroundColorProperty, DeltaTheme.CardAlt);
    }
}
