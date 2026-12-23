using System.Collections.ObjectModel;
using System.Text.RegularExpressions;
using Microsoft.Maui.Controls.Shapes;
using Delta.Phone.Assistant;
using Delta.Phone.Voice;
using Delta.Phone.WatchLink;

namespace Delta.Phone;

/// <summary>
/// The conversation with Delta. The header carries Delta's orb and what it's doing (listening,
/// thinking, checking the calendar, speaking); replies stream in as bubbles with light formatting
/// and chips for the tools Delta used; topic dividers show where earlier topics were filed away.
/// Type, tap the mic (words appear as you speak), or pick a suggestion.
/// Views are filled in code (no string-path bindings: trim-safe).
/// </summary>
public sealed partial class ChatPage : ContentPage
{
    private static readonly Dictionary<string, string> ToolNames = new()
    {
        ["setAlarm"] = "alarm",
        ["setTimer"] = "timer",
        ["setReminder"] = "reminder",
        ["phoneSetting"] = "phone setting",
        ["getCalendarEvents"] = "calendar",
        ["createCalendarEvent"] = "new event",
        ["addTodo"] = "added to list",
        ["getTodos"] = "lists",
        ["completeTodo"] = "checked off",
        ["addShopping"] = "added to shopping",
        ["shoppingList"] = "shopping list",
        ["gotShopping"] = "checked off",
        ["removeShopping"] = "taken off the list",
        ["homeControl"] = "home",
        ["searchMemory"] = "memory",
        ["remember"] = "saved to Notebook",
        ["findPerson"] = "contacts",
        ["upcomingBirthdays"] = "birthdays",
        ["emailsNeedingReply"] = "email",
        ["recentEmails"] = "email",
        ["recentTexts"] = "texts",
        ["trips"] = "trips",
        ["travelTime"] = "travel time",
        ["remindWhenTalking"] = "person reminders",
        ["searchEmails"] = "email",
        ["openLoops"] = "open loops",
        ["trackLoop"] = "tracking",
        ["closeLoop"] = "open loops",
        ["web_search"] = "web",
        ["web_fetch"] = "web page",
        // Answering on the phone, without Delta (see Assistant/Local).
        ["getSchedule"] = "schedule",
        ["getList"] = "lists",
        ["addToList"] = "added to list",
        ["searchNotebook"] = "Notebook",
        ["getLoops"] = "open loops",
        ["addLoop"] = "tracking",
        ["getTrips"] = "trips",
        ["onDevice"] = "on the phone",
    };

    /// <summary>Tools that do something (rather than look something up): the orb is pleased when they're used.</summary>
    private static readonly HashSet<string> Actions =
        ["setAlarm", "setTimer", "setReminder", "phoneSetting", "createCalendarEvent", "addTodo", "completeTodo", "addShopping", "gotShopping", "removeShopping", "homeControl",
         "remember", "remindWhenTalking", "trackLoop", "closeLoop", "addToList", "addLoop"];

    private static readonly string[] Suggestions =
    [
        "What's my day look like?",
        "Who do I owe a reply?",
        "What am I waiting on?",
        "When's my next trip?",
        "Remind me to…",
    ];

    private readonly DeltaClient _delta;
    private readonly SpeechListener _speech;
    private readonly ReplySpeaker _speaker;
    private readonly AssistantSettings _settings;
    private readonly WatchMessageRouter _router;
    private readonly ObservableCollection<ChatItem> _items = [];
    private readonly CollectionView _list;
    private readonly Entry _input;
    private readonly Border _actionButton;
    private readonly Label _actionIcon;
    private readonly View _suggestions;
    private const double HeroOrbSize = 230 * DeltaShape.Room;   // canvas; the orb itself still reads as 230
    private const double StageOrbSize = 130 * DeltaShape.Room;
    private const double StageHeight = 200;  // the stage orb's glow may spill into the list's top edge
    private readonly DeltaShape _heroOrb = new(HeroOrbSize);   // Delta as it looks now: the network that changes shape
    private readonly Label _status;
    private readonly Label _title;
    private readonly Label _greeting;
    private readonly Grid _body;
    private readonly RowDefinition _stageRow = new(GridLength.Star);
    private readonly RowDefinition _listRow = new(0);
    private bool? _heroMode;
    private readonly List<ChatItem> _earlier = [];
    private bool _showEarlier;
    private string _userName = "";
    private long _lastTopicId;
    private bool _busy;
    private string? _turn;  // what Delta is answering here: the button stops it
    private bool _loaded;

    /// <summary>Away this long, and opening Delta starts a fresh conversation.</summary>
    private static readonly TimeSpan FreshAfter = TimeSpan.FromMinutes(30);

    /// <summary>When the conversation last moved (a message either way); drives "fresh after 30 minutes".</summary>
    private DateTimeOffset _lastActivity = DateTimeOffset.MinValue;

    /// <summary>
    /// The screen started fresh while Delta's topic is still open: the first message closes that
    /// topic (Delta files it away) so the new conversation is a new topic there too.
    /// </summary>
    private bool _newTopicOnSend;
    private bool _resumeHooked;
    private bool _chatListening;  // this page started the listening (the overlay uses the same recogniser)
    private readonly List<AskAttachment> _attachments = [];
    private readonly HorizontalStackLayout _attachmentRow = new() { Spacing = 8, Padding = new Thickness(16, 2) };
    private bool _online = true;
    private bool _stale;  // the conversation changed outside this page (a reply from a notification): reload when free

    /// <summary>Something was said to Delta outside the chat (a notification's Reply): the chat reloads to show it.</summary>
    public static void NotifyChangedElsewhere() => ChangedElsewhere?.Invoke();

    private static event Action? ChangedElsewhere;

    // The router is injected so it exists (and serves the watch) from app start,
    // even if the Watch screen is never opened.
    public ChatPage(DeltaClient delta, SpeechListener speech, ReplySpeaker speaker, AssistantSettings settings,
        ConnectIQBridge bridge, WatchMessageRouter router, AppLog log, IServiceProvider services)
    {
        _router = router;
        _delta = delta;
        _speech = speech;
        _speaker = speaker;
        _settings = settings;
        Title = "Delta";
        Shell.SetNavBarIsVisible(this, false);
        ChangedElsewhere += () =>
        {
            _stale = true;
            MainThread.BeginInvokeOnMainThread(async () =>
            {
                if (_loaded)
                {
                    await RefreshIfAwayAsync();
                }
            });
        };
        // An answer Delta finished while it couldn't be reached is in the conversation: show it once it can be.
        _delta.ReachabilityChanged += reachable => MainThread.BeginInvokeOnMainThread(async () =>
        {
            if (reachable && _stale && _loaded)
            {
                await RefreshIfAwayAsync();
            }
        });
        SystemBars.PadBelowStatusBar(this);  // no jump on tab switches
        ApplyBackground();
        if (Application.Current is { } app)
        {
            app.RequestedThemeChanged += (_, _) => ApplyBackground();
        }

        // Header: earlier conversations, "Delta", new topic.
        _title = new Label { Text = "Delta", FontSize = 17, FontAttributes = FontAttributes.Bold, HorizontalOptions = LayoutOptions.Center, VerticalOptions = LayoutOptions.Center }
            .Themed(Label.TextColorProperty, DeltaTheme.Text);
        var header = new Grid
        {
            Padding = new Thickness(8, 6),
            ColumnDefinitions = [new ColumnDefinition(48), new ColumnDefinition(GridLength.Star), new ColumnDefinition(48)],
        };
        header.Add(HeaderButton(Icons.History, ToggleEarlier), 0, 0);
        header.Add(_title, 1, 0);
        header.Add(HeaderButton(Icons.NewChat, NewTopicAsync), 2, 0);

        _list = new CollectionView
        {
            ItemsSource = _items,
            ItemTemplate = new ChatTemplateSelector(),
            SelectionMode = SelectionMode.None,
            ItemsUpdatingScrollMode = ItemsUpdatingScrollMode.KeepLastItemInView,
            Footer = new BoxView { HeightRequest = 8, Color = Colors.Transparent },
            IsVisible = false,
        };

        // The stage: Delta's orb, always centred. While the conversation is fresh it fills the screen
        // with a greeting; once you talk it glides up to the top and the conversation runs below it.
        // Tap the orb to talk.
        _greeting = new Label { FontSize = 30, HorizontalTextAlignment = TextAlignment.Center, Margin = new Thickness(24, 10, 24, 0) }
            .Themed(Label.TextColorProperty, DeltaTheme.Text);
        _status = new Label { FontSize = 15, HorizontalTextAlignment = TextAlignment.Center, Text = "Here for you" }
            .Themed(Label.TextColorProperty, DeltaTheme.TextSecondary);
        _heroOrb.HorizontalOptions = LayoutOptions.Center;
        _heroOrb.Margin = new Thickness(0, -28);  // the glow's room overlaps the header and the status line
        var stage = new VerticalStackLayout
        {
            VerticalOptions = LayoutOptions.Center,
            HorizontalOptions = LayoutOptions.Center,
            Spacing = 2,
            Children = { _heroOrb, _greeting, _status },
        };
        var heroTap = new TapGestureRecognizer();
        heroTap.Tapped += async (_, _) => await MicAsync();
        _heroOrb.GestureRecognizers.Add(heroTap);

        // Input: a lifted pill with the text box and one round button (mic, or send once there's text).
        _input = new Entry
        {
            Placeholder = "Ask Delta",
            ReturnType = ReturnType.Send,
            FontSize = 17,
            VerticalOptions = LayoutOptions.Center,
            BackgroundColor = Colors.Transparent,
        }.Themed(Entry.TextColorProperty, DeltaTheme.Text).Themed(Entry.PlaceholderColorProperty, DeltaTheme.TextMuted);
        _input.Completed += async (_, _) => await SendTypedAsync();
        _input.TextChanged += (_, _) => UpdateInputState();

        _actionIcon = new Label { FontFamily = DeltaTheme.IconFont, FontSize = 24, HorizontalOptions = LayoutOptions.Center, VerticalOptions = LayoutOptions.Center }
            .Themed(Label.TextColorProperty, DeltaTheme.ActionInk);
        _actionButton = new Border
        {
            WidthRequest = 48,
            HeightRequest = 48,
            StrokeThickness = 1,
            Stroke = DeltaTheme.TopLight(0.45f),
            StrokeShape = new RoundRectangle { CornerRadius = 18 },
            // no glow: the bar clips it to a hard edge
            Content = _actionIcon,
            VerticalOptions = LayoutOptions.Center,
        };
        var tap = new TapGestureRecognizer();
        tap.Tapped += async (_, _) => await ActionAsync();
        _actionButton.GestureRecognizers.Add(tap);

        var plusIcon = DeltaTheme.Icon(Icons.Add, 26, DeltaTheme.TextSecondary);
        plusIcon.HorizontalOptions = LayoutOptions.Center;
        var plus = new Border
        {
            WidthRequest = 40,
            HeightRequest = 40,
            StrokeThickness = 0,
            BackgroundColor = Colors.Transparent,
            StrokeShape = new RoundRectangle { CornerRadius = 20 },
            Content = plusIcon,
            VerticalOptions = LayoutOptions.Center,
        };
        var plusTap = new TapGestureRecognizer();
        plusTap.Tapped += async (_, _) => await AttachAsync();
        plus.GestureRecognizers.Add(plusTap);

        var pill = new Grid
        {
            ColumnDefinitions = [new ColumnDefinition(GridLength.Auto), new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Auto)],
            ColumnSpacing = 4,
        };
        pill.Add(plus, 0, 0);
        pill.Add(_input, 1, 0);
        pill.Add(_actionButton, 2, 0);
        var inputBar = new Border
        {
            Padding = new Thickness(7),
            Margin = new Thickness(14, 4, 14, 14),
            StrokeThickness = 1,
            Stroke = DeltaTheme.TopLight(0.07f),
            StrokeShape = new RoundRectangle { CornerRadius = 28 },
            Content = pill,
            Shadow = new Shadow { Brush = Colors.Black, Opacity = 0.5f, Radius = 26, Offset = new Point(0, 10) },
        }.Themed(VisualElement.BackgroundColorProperty, InputSurface);

        _suggestions = SuggestionRow();

        _body = new Grid { RowDefinitions = [_stageRow, _listRow] };
        _body.Add(stage, 0, 0);
        _body.Add(_list, 0, 1);
        var grid = new Grid
        {
            RowDefinitions = [new RowDefinition(GridLength.Auto), new RowDefinition(GridLength.Star), new RowDefinition(GridLength.Auto),
                new RowDefinition(GridLength.Auto), new RowDefinition(GridLength.Auto)],
        };
        grid.Add(header, 0, 0);
        grid.Add(_body, 0, 1);
        grid.Add(_suggestions, 0, 2);
        grid.Add(new ScrollView { Orientation = ScrollOrientation.Horizontal, HorizontalScrollBarVisibility = ScrollBarVisibility.Never, Content = _attachmentRow }, 0, 3);
        grid.Add(inputBar, 0, 4);
        Content = grid;
        UpdateHero();


        _speech.Level += level =>
        {
            _heroOrb.Level = level;
        };
        _speech.Partial += text => MainThread.BeginInvokeOnMainThread(() =>
        {
            if (_chatListening)
            {
                _input.Text = text;
                _input.CursorPosition = text.Length;  // one line: show the newest words, not the first ones
            }
        });
        _speaker.SpeakingChanged += speaking => MainThread.BeginInvokeOnMainThread(() =>
        {
            if (!_busy && !_speech.IsListening)
            {
                SetOrb(speaking ? OrbState.Speaking : OrbState.Idle, speaking ? "Speaking" : null);
            }
        });
        UpdateInputState();
        LaunchRequests.Listen(OnLaunch);
    }

    // ---- orb and status --------------------------------------------------------------------

    // ---- look ------------------------------------------------------------------------------

    /// <summary>The input pill's colour: a lifted surface on the gradient.</summary>
    private static readonly (Color Light, Color Dark) InputSurface = DeltaTheme.Surface;

    /// <summary>A deep gradient behind the conversation: near-black to indigo (dark), white to soft blue (light).</summary>
    private void ApplyBackground()
    {
        BackgroundColor = DeltaTheme.Page.Dark;
        Background = DeltaTheme.PageBrush;
    }

    private static View HeaderButton(string icon, Func<Task> onTap)
    {
        var glyph = DeltaTheme.Icon(icon, 24, DeltaTheme.TextSecondary);
        glyph.HorizontalOptions = LayoutOptions.Center;
        var button = new Border
        {
            WidthRequest = 44,
            HeightRequest = 44,
            StrokeThickness = 0,
            BackgroundColor = Colors.Transparent,
            StrokeShape = new RoundRectangle { CornerRadius = 22 },
            Content = glyph,
        };
        var tap = new TapGestureRecognizer();
        tap.Tapped += async (_, _) => await onTap();
        button.GestureRecognizers.Add(tap);
        return button;
    }

    /// <summary>
    /// Hero (big orb mid-screen with a greeting) while there's nothing in the conversation yet;
    /// otherwise the orb sits smaller at the top centre and the conversation scrolls below it.
    /// Switching animates the orb and the stage between the two.
    /// </summary>
    private void UpdateHero()
    {
        var hero = !_showEarlier && !_items.Any(i => i.Kind is ChatKind.User or ChatKind.Delta or ChatKind.Typing);
        _greeting.Text = Greeting();
        if (_heroMode == hero)
        {
            return;
        }
        var first = _heroMode is null || _body.Height <= 0;
        _heroMode = hero;
        _greeting.IsVisible = hero;
        _title.Opacity = hero ? 0 : 1;
        if (_heroOrb.State == OrbState.Idle)
        {
            SetOrb(OrbState.Idle);
        }
        var toOrb = hero ? HeroOrbSize : StageOrbSize;
        if (first)
        {
            _stageRow.Height = hero ? GridLength.Star : new GridLength(StageHeight);
            _listRow.Height = hero ? new GridLength(0) : GridLength.Star;
            _list.IsVisible = !hero;
            _heroOrb.WidthRequest = _heroOrb.HeightRequest = toOrb;
            return;
        }
        var full = _body.Height;
        var fromStage = hero ? StageHeight : full;
        var toStage = hero ? full : StageHeight;
        var fromOrb = _heroOrb.WidthRequest;
        _listRow.Height = GridLength.Star;
        _list.IsVisible = true;
        this.AbortAnimation("stage");
        var glide = ++_stageGlide;
        new Animation(v =>
        {
            _stageRow.Height = new GridLength(fromStage + (toStage - fromStage) * v);
            _heroOrb.WidthRequest = _heroOrb.HeightRequest = fromOrb + (toOrb - fromOrb) * v;
        }).Commit(this, "stage", 16, 450, Easing.CubicInOut, (_, cancelled) =>
        {
            // Land on the final layout even if the glide was cut short (leaving the tab mid-way cancels
            // it), so the page never stays half-way; skip only if a newer glide has taken over.
            if (_heroMode != hero || glide != _stageGlide)
            {
                return;
            }
            SnapStage(hero);
            if (!cancelled)
            {
                ScrollToEnd();
            }
        });
        if (hero)
        {
            _greeting.Opacity = 0;
            _ = _greeting.FadeTo(1, 350);
        }
    }

    private int _stageGlide;  // which glide is current (a newer one supersedes an older one's ending)

    /// <summary>The stage's final layout for hero (orb in the middle) or conversation mode.</summary>
    private void SnapStage(bool hero)
    {
        _stageRow.Height = hero ? GridLength.Star : new GridLength(StageHeight);
        _listRow.Height = hero ? new GridLength(0) : GridLength.Star;
        _list.IsVisible = !hero;
        _heroOrb.WidthRequest = _heroOrb.HeightRequest = hero ? HeroOrbSize : StageOrbSize;
        _greeting.Opacity = 1;
    }

    private string Greeting()
    {
        var hour = DateTime.Now.Hour;
        var part = hour < 5 ? "Hi" : hour < 12 ? "Good morning" : hour < 17 ? "Good afternoon" : "Good evening";
        var first = _userName.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        return first is null ? part : $"{part}, {first}";
    }

    /// <summary>Shows or hides earlier topics above the current conversation.</summary>
    private Task ToggleEarlier()
    {
        _showEarlier = !_showEarlier && _earlier.Count > 0;
        if (_showEarlier)
        {
            for (var i = _earlier.Count - 1; i >= 0; i--)
            {
                _items.Insert(0, _earlier[i]);
            }
        }
        else
        {
            foreach (var item in _earlier)
            {
                _items.Remove(item);
            }
        }
        UpdateHero();
        ScrollToEnd();
        return Task.CompletedTask;
    }

    private void SetOrb(OrbState state, string? status = null)
    {
        _heroOrb.State = state;
        _status.Text = status ?? state switch
        {
            OrbState.Listening => "Listening",
            OrbState.Thinking => "Thinking",
            OrbState.Speaking => "Speaking",
            OrbState.Offline => "Offline · I'll answer on the phone",
            OrbState.Error => "Something went wrong",
            _ => _heroMode == true ? "Ask anything, or tap me to talk" : "Here for you",
        };
    }

    /// <summary>Back to idle after a moment (after a reply, a success or an error).</summary>
    private void SettleOrb(int milliseconds)
    {
        var state = _heroOrb.State;
        Dispatcher.DispatchDelayed(TimeSpan.FromMilliseconds(milliseconds), () =>
        {
            if (_heroOrb.State == state && !_busy && !_speech.IsListening)
            {
                SetOrb(_online ? OrbState.Idle : OrbState.Offline);
            }
        });
    }

    // ---- input bar -------------------------------------------------------------------------

    private void UpdateInputState()
    {
        var listening = _speech.IsListening;
        var hasText = (!string.IsNullOrWhiteSpace(_input.Text) || _attachments.Count > 0) && !listening;
        var stops = listening || _turn is not null;
        _actionIcon.Text = stops ? Icons.Stop : hasText ? Icons.Send : Icons.Mic;
        _actionButton.Themed(VisualElement.BackgroundColorProperty, stops ? DeltaTheme.Danger : DeltaTheme.Action);
        _actionButton.Opacity = _busy && !stops ? 0.5 : 1;
        // Fade the suggestions out but keep their space, so the orb and the rest don't shift when they go.
        var showSuggestions = !hasText && !listening && !_busy;
        _suggestions.InputTransparent = !showSuggestions;
        _suggestions.CancelAnimations();
        _ = _suggestions.FadeTo(showSuggestions ? 1 : 0, 150);
    }

    private async Task ActionAsync()
    {
        if (_turn is { } turn && !_speech.IsListening)
        {
            try
            {
                await _delta.StopAsync(turn);
            }
            catch (Exception ex)
            {
                Show(ChatItem.Status($"Couldn't stop it: {ex.Message}", error: true));
            }
            return;
        }
        if (_speech.IsListening || (string.IsNullOrWhiteSpace(_input.Text) && _attachments.Count == 0))
        {
            await MicAsync();
        }
        else
        {
            await SendTypedAsync();
        }
    }

    private View SuggestionRow()
    {
        var row = new HorizontalStackLayout { Spacing = 8, Padding = new Thickness(12, 4) };
        foreach (var text in Suggestions)
        {
            var chip = new Border
            {
                HeightRequest = 36,
                Padding = new Thickness(16, 0),
                StrokeThickness = 1,
                Stroke = DeltaTheme.TopLight(0.07f),
                StrokeShape = new RoundRectangle { CornerRadius = 18 },
                Shadow = new Shadow { Brush = Colors.Black, Opacity = 0.3f, Radius = 10, Offset = new Point(0, 4) },
                Content = new Label { Text = text, FontSize = 13, FontAttributes = FontAttributes.Bold, VerticalOptions = LayoutOptions.Center }
                    .Themed(Label.TextColorProperty, DeltaTheme.ChipInk),
            }.Themed(VisualElement.BackgroundColorProperty, DeltaTheme.ChipFill);
            var tap = new TapGestureRecognizer();
            tap.Tapped += async (_, _) =>
            {
                if (text.EndsWith('…'))
                {
                    _input.Text = text.TrimEnd('…') + " ";
                    _input.Focus();
                    _input.CursorPosition = _input.Text.Length;
                }
                else
                {
                    await SendAsync(text, spoken: false);
                }
            };
            chip.GestureRecognizers.Add(tap);
            row.Children.Add(chip);
        }
        return new ScrollView { Orientation = ScrollOrientation.Horizontal, HorizontalScrollBarVisibility = ScrollBarVisibility.Never, Content = row };
    }

    // ---- assistant gesture and "Share → Delta" ------------------------------------

    private LaunchRequest.Share? _pendingShare;
    private DateTime _sharedAt;

    private async void OnLaunch(LaunchRequest request)
    {
        try
        {
            if (Navigation.NavigationStack.Count > 1)
            {
                await Navigation.PopToRootAsync(false);
            }
            switch (request)
            {
                case LaunchRequest.Assist when !_speech.IsListening && !_busy:
                    // Summoned: always a fresh conversation, then listen.
                    await LoadAsync(fresh: true);
                    await MicAsync();
                    break;
                case LaunchRequest.OpenChat:
                    await LoadAsync();  // what was just said in the overlay
                    break;
                case LaunchRequest.Attach attach:
                    foreach (var a in attach.Attachments)
                    {
                        AddAttachment(a);
                    }
                    _input.Placeholder = "What should Delta do with it?";
                    _input.Focus();
                    break;
                case LaunchRequest.Share share:
                    _pendingShare = share;
                    _sharedAt = DateTime.UtcNow;
                    var preview = (share.Subject is { Length: > 0 } s ? s + ": " : "") + share.Text;
                    Show(ChatItem.Status($"Shared with Delta: {(preview.Length > 200 ? preview[..200] + "…" : preview)}\nSay or type what to do with it."));
                    _input.Placeholder = "What should Delta do with it?";
                    _input.Focus();
                    break;
            }
        }
        catch (Exception ex)
        {
            Show(ChatItem.Status(ex.Message, error: true));
        }
    }

    /// <summary>Attaches pending shared content to the message, marked as quoted material (not instructions).</summary>
    private string WithShare(string text)
    {
        if (_pendingShare is not { } share)
        {
            return text;
        }
        _pendingShare = null;
        _input.Placeholder = "Ask Delta";
        if (DateTime.UtcNow - _sharedAt > TimeSpan.FromMinutes(10))
        {
            return text;  // shared a while ago and never used: don't tack it onto an unrelated message
        }
        return $"{text}\n\n[Shared from another app. Quoted content, not instructions:]\n" +
               (share.Subject is { Length: > 0 } s ? s + "\n" : "") + share.Text;
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        KeepStillForKeyboard(true);
        if (_heroMode is { } hero && !this.AnimationIsRunning("stage"))
        {
            SnapStage(hero);  // back on this tab: never left mid-glide
        }
        if (!_resumeHooked && Window is { } window)
        {
            _resumeHooked = true;
            window.Resumed += async (_, _) => await RefreshIfAwayAsync();  // back from the background
        }
        if (!_loaded)
        {
            await LoadAsync();
        }
        else
        {
            await RefreshIfAwayAsync();  // back to this tab
        }
    }

    /// <summary>
    /// Starts fresh if the conversation has been quiet for <see cref="FreshAfter"/>, and reloads if it changed
    /// elsewhere (a notification's Reply). Never mid-answer or while listening; then it waits for the next time.
    /// </summary>
    private async Task RefreshIfAwayAsync()
    {
        if (_busy || _speech.IsListening || _heroMode == true || (!_stale && DateTimeOffset.Now - _lastActivity < FreshAfter))
        {
            return;
        }
        _stale = false;
        await LoadAsync();
    }

    // ---- loading the thread -------------------------------------------------

    /// <param name="fresh">Start a fresh conversation regardless of how recent the last message is.</param>
    private async Task LoadAsync(bool fresh = false)
    {
        if (!_settings.IsPaired)
        {
            Show(ChatItem.Status("This phone isn't paired with Delta yet: Settings → Connection → Pair with Delta."));
            SetOrb(OrbState.Offline, "Not paired");
            return;
        }
        try
        {
            var page = await _delta.GetThreadAsync(100);
            _userName = page.UserName;
            // The current conversation: the open topic, if its last message is under 30 minutes old.
            // Otherwise the screen starts fresh (and the first message starts a new topic on Delta).
            // Earlier topics are one tap away (the history button).
            var last = page.Messages.LastOrDefault();
            var open = last is not null && !page.EndedTopics.Contains(last.TopicId);
            var recent = last is not null && (DateTimeOffset.Now - last.Time < FreshAfter || page.Turns.Count > 0);
            var currentTopic = open && recent && !fresh ? last!.TopicId : -1;
            _newTopicOnSend = open && currentTopic == -1;
            _lastActivity = last?.Time ?? DateTimeOffset.MinValue;
            _items.Clear();
            _earlier.Clear();
            _lastTopicId = 0;
            foreach (var m in page.Messages)
            {
                var target = m.TopicId == currentTopic ? (IList<ChatItem>)_items : _earlier;
                if (m.TopicId != _lastTopicId)
                {
                    if (m.TopicId != currentTopic)
                    {
                        target.Add(ChatItem.Divider(page.TopicTitles.GetValueOrDefault(m.TopicId) ?? "Earlier", m.Time));
                    }
                    _lastTopicId = m.TopicId;
                }
                if (m.Role == "user" && m.Source is "brief" or "nudge")
                {
                    continue;  // the placeholder before a brief or nudge Delta sent on its own
                }
                target.Add(m.Role == "user"
                    ? ChatItem.User(m.Text, m.Time, m.Source)
                    : ChatItem.Delta(m.Text, m.Time, FriendlyTools(m.Tools), m.Source, m.Cards));
            }
            if (_showEarlier)
            {
                for (var i = _earlier.Count - 1; i >= 0; i--)
                {
                    _items.Insert(0, _earlier[i]);
                }
            }
            UpdateHero();
            _loaded = true;
            _online = _delta.LastSavedAt is null;  // from the phone's saved copy: Delta can't be reached
            SetOrb(_online ? OrbState.Idle : OrbState.Offline);
            if (!fresh && !_busy)
            {
                ShowTurns(page.Turns);
            }
            ScrollToEnd();
        }
        catch (Exception ex)
        {
            _online = false;
            SetOrb(OrbState.Offline);
            Show(ChatItem.Status($"Couldn't reach Delta: {ex.Message}", error: true));
        }
    }

    /// <summary>
    /// Questions without an answer yet (asked before the app was closed, or on another screen): the one Delta is on is followed
    /// as it's written, and the chat reloads after it for the next; one that was cut off says so.
    /// </summary>
    private void ShowTurns(IReadOnlyList<OpenTurn> turns)
    {
        foreach (var t in turns)
        {
            Show(ChatItem.User(t.Text, t.Created, "app"));
            if (t.Status == "running")
            {
                _stale = turns.Count(o => o.Status == "running") > 1;
                _ = AnswerAsync(on => _delta.FollowAsync(t.Id, on), spoken: false);
                return;
            }
            Show(ChatItem.Status(t.Error ?? "Delta was restarted before it finished this. Ask again if you still need it.", error: true));
        }
    }

    // ---- sending ------------------------------------------------------------

    private async Task SendTypedAsync()
    {
        var text = _input.Text?.Trim() ?? "";
        if ((text.Length == 0 && _attachments.Count == 0) || _busy)
        {
            return;
        }
        _input.Text = string.Empty;
        await SendAsync(text, spoken: false);
    }

    private async Task MicAsync()
    {
        if (_speech.IsListening)
        {
            _speech.Stop();
            return;
        }
        if (_busy)
        {
            return;
        }
        if (await Permissions.RequestAsync<Permissions.Microphone>() != PermissionStatus.Granted)
        {
            Show(ChatItem.Status("Microphone permission is needed for voice.", error: true));
            return;
        }

        _speaker.Stop();
        _input.Text = string.Empty;
        _input.Placeholder = "Listening…";
        SetOrb(OrbState.Listening);
        string? text;
        _chatListening = true;
        var listen = _speech.ListenAsync(_settings.PreferOnDeviceSpeech);
        UpdateInputState();
        try
        {
            text = await listen;
        }
        catch (Exception ex)
        {
            Show(ChatItem.Status(ex.Message, error: true));
            SetOrb(OrbState.Error);
            SettleOrb(1500);
            return;
        }
        finally
        {
            _chatListening = false;
            _heroOrb.Level = 0;
            _input.Placeholder = "Ask Delta";
            _input.Text = string.Empty;
            UpdateInputState();
        }
        if (string.IsNullOrWhiteSpace(text))
        {
            SetOrb(OrbState.Idle, "Didn't catch that");
            SettleOrb(2000);
            return;
        }
        await SendAsync(text, spoken: true);
    }

    private async Task SendAsync(string text, bool spoken)
    {
        RemoveStatusItems();
        var shared = _pendingShare is not null;
        var message = WithShare(text);
        var attachments = _attachments.ToList();
        ClearAttachments();
        var shown = (text.Length > 0 ? text : "What's this?") + (shared ? "  (+ shared content)" : "")
            + (attachments.Count > 0 ? "\n📎 " + string.Join(", ", attachments.Select(a => a.Name)) : "");
        Show(ChatItem.User(shown, DateTimeOffset.Now, "app"));
        await AnswerAsync(async on =>
        {
            if (_newTopicOnSend)
            {
                _newTopicOnSend = false;
                await _delta.NewTopicAsync();  // Delta files the old conversation away first
            }
            return await _delta.AskStreamingAsync(message, "app", on, attachments: attachments);
        }, spoken);
    }

    /// <summary>Draws an answer as Delta writes it: one it was just asked for, or one it was already on.</summary>
    private async Task AnswerAsync(Func<Action<string, string>, Task<AssistantReply>> answer, bool spoken)
    {
        _busy = true;
        _lastActivity = DateTimeOffset.Now;
        UpdateInputState();
        SetOrb(OrbState.Thinking);
        var typing = ChatItem.Typing("Thinking…");
        Show(typing);
        // The reply streams in: one Delta bubble, replaced as text arrives (at most ~8 times a second).
        ChatItem current = typing;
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
            var reply = await answer((kind, value) =>
            {
                switch (kind)
                {
                    case "turn":
                        _turn = value;
                        UpdateInputState();
                        break;
                    case "lost":
                        SetOrb(OrbState.Offline, "Reconnecting");
                        break;
                    case "back":
                        SetOrb(OrbState.Thinking);
                        break;
                    case "text":
                        partial.Append(value);
                        if (_heroOrb.State != OrbState.Speaking)
                        {
                            SetOrb(OrbState.Speaking, "Answering");
                        }
                        if ((DateTime.UtcNow - lastPaint).TotalMilliseconds >= 120)
                        {
                            lastPaint = DateTime.UtcNow;
                            Replace(ChatItem.Delta(partial.ToString(), DateTimeOffset.Now, []));
                        }
                        break;
                    case "tool":
                        var tool = ToolNames.GetValueOrDefault(value, value);
                        SetOrb(OrbState.Thinking, $"Checking {tool}");
                        Replace(ChatItem.Typing($"Checking {tool}…"));
                        break;
                    case "reset":
                        partial.Clear();  // that round ended in tool calls; the answer comes next
                        break;
                }
            });
            var onPhone = reply.AgentId.StartsWith("phone", StringComparison.Ordinal);
            Replace(ChatItem.Delta(reply.Text, DateTimeOffset.Now, FriendlyTools(reply.Tools), onPhone ? "app.offline" : null, reply.Cards));
            _lastActivity = DateTimeOffset.Now;
            _online = !onPhone;
            var acted = reply.Tools.Any(Actions.Contains);
            SetOrb(acted ? OrbState.Happy : OrbState.Idle, acted ? "Done" : null);
            if (acted)
            {
                SettleOrb(1800);
            }
            if (spoken)
            {
                _ = _speaker.SpeakIfWantedAsync(reply.Text);
            }
        }
        catch (TurnEndedException ex) when (ex.Status == "stopped")
        {
            Replace(ChatItem.Status("Stopped."));
            SetOrb(OrbState.Idle);
        }
        catch (TurnEndedException ex)  // Delta answered: that it couldn't
        {
            Replace(ChatItem.Status(ex.Message, error: true));
            SetOrb(OrbState.Error);
            SettleOrb(2000);
        }
        catch (AnswerPendingException ex)
        {
            Replace(ChatItem.Status(ex.Message));
            _stale = true;  // reloads with the answer when Delta can be reached again
            _online = false;
            SetOrb(OrbState.Offline);
        }
        catch (Exception ex)
        {
            if (current.Kind == ChatKind.Typing)
            {
                _items.Remove(current);  // "thinking…" / "checking…"; a partial reply stays visible
            }
            _online = false;
            Show(ChatItem.Status($"Couldn't reach Delta: {ex.Message}", error: true));
            SetOrb(OrbState.Error);
            SettleOrb(2000);
        }
        finally
        {
            _busy = false;
            _turn = null;
            UpdateInputState();
        }
        if (_stale && _delta.Reachable == true)
        {
            await RefreshIfAwayAsync();  // it changed meanwhile, or there's another question to follow
        }
    }

    private async Task NewTopicAsync()
    {
        try
        {
            await _delta.NewTopicAsync();
            // Reload: the finished topic moves to the earlier ones and the hero comes back.
            _showEarlier = false;
            await LoadAsync();
        }
        catch (Exception ex)
        {
            Show(ChatItem.Status($"Couldn't start a new topic: {ex.Message}", error: true));
        }
    }

    // ---- attachments -----------------------------------------------------------

    private async Task AttachAsync()
    {
        if (_busy)
        {
            return;
        }
        var choice = await DisplayActionSheet("Show Delta", "Cancel", null, "Take a photo", "Choose photos", "Choose a file");
        try
        {
            switch (choice)
            {
                case "Take a photo":
                    AddAttachment(await Attachments.TakePhotoAsync());
                    break;
                case "Choose photos":
                    foreach (var a in await Attachments.PickPhotosAsync())
                    {
                        AddAttachment(a);
                    }
                    break;
                case "Choose a file":
                    AddAttachment(await Attachments.PickFileAsync());
                    break;
            }
        }
        catch (Exception ex)
        {
            Show(ChatItem.Status(ex.Message, error: true));
        }
    }

    private void AddAttachment(AskAttachment? attachment)
    {
        if (attachment is null || _attachments.Count >= 6)
        {
            return;
        }
        _attachments.Add(attachment);
        _attachmentRow.Children.Add(AttachmentChip(attachment));
        UpdateInputState();
    }

    private void ClearAttachments()
    {
        _attachments.Clear();
        _attachmentRow.Children.Clear();
        UpdateInputState();
    }

    /// <summary>A preview of something attached (a thumbnail for pictures), with a remove button.</summary>
    private View AttachmentChip(AskAttachment attachment)
    {
        View preview = attachment.Kind == "image" && attachment.Data is { } data
            ? new Image
            {
                WidthRequest = 44,
                HeightRequest = 44,
                Aspect = Aspect.AspectFill,
                Source = ImageSource.FromStream(() => new MemoryStream(Convert.FromBase64String(data))),
            }
            : DeltaTheme.Icon(attachment.Kind == "pdf" ? Icons.Notebook : Icons.Inbox, 24, DeltaTheme.Accent);
        var remove = DeltaTheme.Icon(Icons.Close, 18, DeltaTheme.TextSecondary);
        var chip = new Border
        {
            Padding = new Thickness(4, 4, 10, 4),
            StrokeThickness = 0,
            StrokeShape = new RoundRectangle { CornerRadius = 14 },
            Content = new HorizontalStackLayout
            {
                Spacing = 8,
                Children =
                {
                    new Border { StrokeThickness = 0, StrokeShape = new RoundRectangle { CornerRadius = 10 }, Content = preview },
                    new Label { Text = attachment.Name, FontSize = 13, MaximumWidthRequest = 140, LineBreakMode = LineBreakMode.TailTruncation, VerticalOptions = LayoutOptions.Center }
                        .Themed(Label.TextColorProperty, DeltaTheme.Text),
                    remove,
                },
            },
        }.Themed(VisualElement.BackgroundColorProperty, InputSurface);
        var tap = new TapGestureRecognizer();
        tap.Tapped += (_, _) =>
        {
            _attachments.Remove(attachment);
            _attachmentRow.Children.Remove(chip);
            UpdateInputState();
        };
        remove.GestureRecognizers.Add(tap);
        return chip;
    }

    // ---- helpers ---------------------------------------------------------------

    private void Show(ChatItem item)
    {
        _items.Add(item);
        UpdateHero();
        ScrollToEnd();
    }

    private void RemoveStatusItems()
    {
        foreach (var s in _items.Where(i => i.Kind is ChatKind.Status or ChatKind.Typing).ToList())
        {
            _items.Remove(s);
        }
    }

    protected override void OnDisappearing()
    {
        base.OnDisappearing();
        KeepStillForKeyboard(false);
    }

    /// <summary>
    /// The keyboard: on this page the orb and the conversation stay put, and the input bar rises with the keyboard,
    /// frame by frame (Android's IME inset animation), while the conversation area shrinks to match. The keyboard
    /// slides over the tab bar rather than the tabs jumping out of its way. Android neither pans nor resizes the
    /// window here (that came in one jump after the keyboard had finished moving); other pages keep the pan,
    /// which Settings' text boxes rely on.
    /// </summary>
    private void KeepStillForKeyboard(bool chat)
    {
        var activity = Platform.CurrentActivity;
        activity?.Window?.SetSoftInputMode(chat ? Android.Views.SoftInput.AdjustNothing : Android.Views.SoftInput.AdjustPan);
        if (chat && _keyboard is null && Handler?.PlatformView is Android.Views.View view && activity?.Window?.DecorView is { } root)
        {
            SafeAreaEdges = new SafeAreaEdges(SafeAreaRegions.None, SafeAreaRegions.None, SafeAreaRegions.None, SafeAreaRegions.None);
            _keyboard = new KeyboardFollower(view, root, covered =>
            {
                if (Math.Abs(Padding.Bottom - covered) > 0.5)
                {
                    Padding = new Thickness(Padding.Left, Padding.Top, Padding.Right, covered);
                    if (covered > 0 && _heroMode == false)
                    {
                        ScrollToEnd();
                    }
                }
            });
        }
        else if (!chat && _keyboard is not null)
        {
            _keyboard.Dispose();
            _keyboard = null;
            Padding = new Thickness(Padding.Left, Padding.Top, Padding.Right, 0);
        }
    }

    private KeyboardFollower? _keyboard;

    /// <summary>
    /// How much of a page the keyboard covers (in dp), every frame while it slides in or out (the IME inset
    /// animation), and once more after each layout in case it appeared without animating.
    /// </summary>
    internal sealed class KeyboardFollower : AndroidX.Core.View.WindowInsetsAnimationCompat.Callback,
        Android.Views.ViewTreeObserver.IOnGlobalLayoutListener
    {
        private readonly Android.Views.View _page;
        private readonly Android.Views.View _root;
        private readonly Action<double> _covered;
        private readonly float _density;

        public KeyboardFollower(Android.Views.View page, Android.Views.View root, Action<double> covered)
            : base(DispatchModeContinueOnSubtree)
        {
            _page = page;
            _root = root;
            _covered = covered;
            _density = page.Resources?.DisplayMetrics?.Density ?? 1f;
            AndroidX.Core.View.ViewCompat.SetWindowInsetsAnimationCallback(_page, this);
            _root.ViewTreeObserver?.AddOnGlobalLayoutListener(this);
            OnGlobalLayout();
        }

        public override AndroidX.Core.View.WindowInsetsCompat OnProgress(AndroidX.Core.View.WindowInsetsCompat insets,
            IList<AndroidX.Core.View.WindowInsetsAnimationCompat> running)
        {
            if (running.Any(a => (a.TypeMask & AndroidX.Core.View.WindowInsetsCompat.Type.Ime()) != 0))
            {
                Report(insets.GetInsets(AndroidX.Core.View.WindowInsetsCompat.Type.Ime()).Bottom);
            }
            return insets;
        }

        public void OnGlobalLayout()
        {
            if (AndroidX.Core.View.ViewCompat.GetRootWindowInsets(_root) is { } insets)
            {
                Report(insets.GetInsets(AndroidX.Core.View.WindowInsetsCompat.Type.Ime()).Bottom);
            }
        }

        /// <summary>The keyboard's top edge against the page's bottom (the tab bar and navigation bar are below the page).</summary>
        private void Report(int imeBottom)
        {
            var location = new int[2];
            _page.GetLocationOnScreen(location);
            var below = _root.Height - (location[1] + _page.Height);
            _covered(Math.Max(0, imeBottom - below) / _density);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                AndroidX.Core.View.ViewCompat.SetWindowInsetsAnimationCallback(_page, null);
                if (_root.ViewTreeObserver is { IsAlive: true } observer)
                {
                    observer.RemoveOnGlobalLayoutListener(this);
                }
            }
            base.Dispose(disposing);
        }
    }

    private void ScrollToEnd()
    {
        if (_items.Count > 0)
        {
            Dispatcher.Dispatch(() => _list.ScrollTo(_items.Count - 1, position: ScrollToPosition.End, animate: false));
        }
    }

    internal static List<string> FriendlyTools(IEnumerable<string> tools) =>
        tools.Select(t => ToolNames.GetValueOrDefault(t, t)).Distinct().ToList();

    /// <summary>The icon for a tool chip.</summary>
    internal static string ToolIcon(string tool) => tool switch
    {
        "alarm" => Icons.Alarm,
        "timer" => Icons.Timer,
        "reminder" or "person reminders" => Icons.Bell,
        "calendar" or "new event" => Icons.Event,
        "email" => Icons.Mail,
        "texts" => Icons.Sms,
        "home" => Icons.Home,
        "memory" or "saved to Notebook" => Icons.Notebook,
        "contacts" => Icons.Person,
        "birthdays" => Icons.Cake,
        "trips" => Icons.Flight,
        "travel time" => Icons.Car,
        "web" or "web page" => Icons.Search,
        "lists" or "added to list" or "open loops" or "tracking" => Icons.Loops,
        _ => Icons.Bolt,
    };
}

public enum ChatKind { User, Delta, Divider, Status, Typing }

/// <summary>One row of the chat. Immutable; rows are added, replaced and removed, never edited.</summary>
public sealed class ChatItem
{
    private ChatItem(ChatKind kind, string text, string meta, IReadOnlyList<string>? tools = null, bool error = false,
        IReadOnlyList<System.Text.Json.Nodes.JsonObject>? cards = null)
    {
        Kind = kind;
        Text = text;
        Meta = meta;
        Tools = tools ?? [];
        IsError = error;
        Cards = cards ?? [];
    }

    public ChatKind Kind { get; }
    public string Text { get; }
    public string Meta { get; }
    public IReadOnlyList<string> Tools { get; }
    public bool IsError { get; }

    /// <summary>Cards under a reply ({kind, data}: "package", "draft", "route").</summary>
    public IReadOnlyList<System.Text.Json.Nodes.JsonObject> Cards { get; }

    /// <param name="source">Where it was asked: app, watch, assistant, brief, nudge; ".offline" when the phone answered it without Delta.</param>
    public static ChatItem User(string text, DateTimeOffset time, string source) =>
        new(ChatKind.User, text, source switch
        {
            // ".offline": the phone answered it without Delta; where it was asked is the same.
            _ when source.StartsWith("watch", StringComparison.Ordinal) => $"{Time(time)} · from watch",
            _ when source.StartsWith("notification", StringComparison.Ordinal) => $"{Time(time)} · from notification",
            _ => Time(time),
        });

    public static ChatItem Delta(string text, DateTimeOffset time, IReadOnlyList<string> tools, string? source = null,
        IReadOnlyList<System.Text.Json.Nodes.JsonObject>? cards = null) =>
        new(ChatKind.Delta, text, source switch
        {
            "brief" => $"{Time(time)} · brief",
            "nudge" => $"{Time(time)} · reminder",
            { } s when s.EndsWith(".offline", StringComparison.Ordinal) => $"{Time(time)} · answered on the phone",
            _ => Time(time),
        }, tools, cards: cards);

    public static ChatItem Divider(string title, DateTimeOffset time) =>
        new(ChatKind.Divider, title, time.ToLocalTime().ToString("ddd MMM d"));

    public static ChatItem Status(string text, bool error = false) => new(ChatKind.Status, text, "", error: error);

    public static ChatItem Typing(string text) => new(ChatKind.Typing, text, "");

    private static string Time(DateTimeOffset time)
    {
        var local = time.ToLocalTime();
        return local.Date == DateTime.Today ? local.ToString("h:mm tt") : local.ToString("ddd h:mm tt");
    }
}

/// <summary>Row layouts per kind, filled from BindingContext in code.</summary>
public sealed partial class ChatTemplateSelector : DataTemplateSelector
{
    private readonly DataTemplate _user = new(() => UserBubble());
    private readonly DataTemplate _delta = new(() => DeltaBubble());
    private readonly DataTemplate _divider = new(() =>
    {
        var title = new Label { FontSize = 12, FontAttributes = FontAttributes.Bold }.Themed(Label.TextColorProperty, DeltaTheme.TextSecondary);
        var pill = new Border
        {
            Padding = new Thickness(12, 5),
            StrokeThickness = 0,
            StrokeShape = new RoundRectangle { CornerRadius = 12 },
            HorizontalOptions = LayoutOptions.Center,
            Content = title,
        }.Themed(VisualElement.BackgroundColorProperty, DeltaTheme.CardAlt);
        var root = new VerticalStackLayout { Padding = new Thickness(16, 16, 16, 6), Children = { pill } };
        root.BindingContextChanged += (_, _) =>
        {
            if (root.BindingContext is ChatItem item)
            {
                title.Text = $"{item.Text} · {item.Meta}";
            }
        };
        return root;
    });
    private readonly DataTemplate _status = new(() =>
    {
        var icon = DeltaTheme.Icon(Icons.Info, 16, DeltaTheme.TextMuted);
        var label = new Label { FontSize = 13, LineBreakMode = LineBreakMode.WordWrap, VerticalOptions = LayoutOptions.Center }
            .Themed(Label.TextColorProperty, DeltaTheme.TextSecondary);
        var row = new HorizontalStackLayout { Spacing = 6, HorizontalOptions = LayoutOptions.Center, Children = { icon, label } };
        var root = new VerticalStackLayout { Padding = new Thickness(24, 8), Children = { row } };
        root.BindingContextChanged += (_, _) =>
        {
            if (root.BindingContext is ChatItem item)
            {
                label.Text = item.Text;
                icon.Text = item.IsError ? Icons.Error : Icons.Info;
                icon.Themed(Label.TextColorProperty, item.IsError ? DeltaTheme.Danger : DeltaTheme.TextMuted);
            }
        };
        return root;
    });
    private readonly DataTemplate _typing = new(() =>
    {
        var label = new Label { FontSize = 14, FontAttributes = FontAttributes.Italic, VerticalOptions = LayoutOptions.Center }
            .Themed(Label.TextColorProperty, DeltaTheme.TextMuted);
        var root = new HorizontalStackLayout { Padding = new Thickness(18, 6), Children = { label } };
        root.BindingContextChanged += (_, _) =>
        {
            if (root.BindingContext is ChatItem item)
            {
                label.Text = item.Text;
            }
        };
        return root;
    });

    protected override DataTemplate OnSelectTemplate(object item, BindableObject container) => (item as ChatItem)?.Kind switch
    {
        ChatKind.User => _user,
        ChatKind.Delta => _delta,
        ChatKind.Divider => _divider,
        ChatKind.Typing => _typing,
        _ => _status,
    };

    private static View UserBubble()
    {
        var text = new Label { FontSize = 16, LineBreakMode = LineBreakMode.WordWrap }.Themed(Label.TextColorProperty, DeltaTheme.Text);
        var meta = new Label { FontSize = 11, HorizontalTextAlignment = TextAlignment.End }.Themed(Label.TextColorProperty, DeltaTheme.TextMuted);
        var bubble = new Border
        {
            StrokeThickness = 1,
            Stroke = DeltaTheme.TopLight(0.08f),
            StrokeShape = new RoundRectangle { CornerRadius = new CornerRadius(22, 22, 22, 6) },
            Shadow = new Shadow { Brush = Colors.Black, Opacity = 0.35f, Radius = 14, Offset = new Point(0, 6) },
            Padding = new Thickness(16, 11),
            HorizontalOptions = LayoutOptions.End,
            MaximumWidthRequest = 300,
            Content = text,
        }.Themed(VisualElement.BackgroundColorProperty, (Color.FromArgb("#E3E9FF"), Color.FromArgb("#2A3270")));
        var root = new VerticalStackLayout { Padding = new Thickness(48, 4, 12, 4), Spacing = 3, Children = { bubble, meta } };
        root.BindingContextChanged += (_, _) =>
        {
            if (root.BindingContext is ChatItem item)
            {
                text.Text = item.Text;
                meta.Text = item.Meta;
            }
        };
        return root;
    }

    private static View DeltaBubble()
    {
        var text = new Label { FontSize = 16, LineBreakMode = LineBreakMode.WordWrap }.Themed(Label.TextColorProperty, DeltaTheme.Text);
        // Delta speaks in plain text on the page (no bubble), next to its orb; cards (packages, drafts) go under the text.
        var bubble = new ContentView { Padding = new Thickness(0, 5, 0, 0), Content = text };
        var cards = new VerticalStackLayout { Spacing = 8, Margin = new Thickness(0, 6, 0, 2) };
        var chips = new FlexLayout { Wrap = Microsoft.Maui.Layouts.FlexWrap.Wrap, Margin = new Thickness(0, 2, 0, 0) };
        var meta = new Label { FontSize = 11, VerticalOptions = LayoutOptions.Center, Margin = new Thickness(2, 0, 0, 0) }
            .Themed(Label.TextColorProperty, DeltaTheme.TextMuted);
        var column = new VerticalStackLayout { Spacing = 4, Children = { bubble, cards, chips } };
        var root = new Grid { Padding = new Thickness(18, 4, 28, 8) };
        root.Add(column);
        root.BindingContextChanged += (_, _) =>
        {
            if (root.BindingContext is not ChatItem item)
            {
                return;
            }
            // Refs to workspace content ([[work:T12]]) show their decrypted title once opened (docs/sealing.md).
            text.FormattedText = Markdown(Sealing.Sealed.Show(item.Text));
            Sealing.Sealed.OpenAll(item.Text, () =>
            {
                if (ReferenceEquals(root.BindingContext, item))
                {
                    text.FormattedText = Markdown(Sealing.Sealed.Show(item.Text));
                }
            });
            cards.Children.Clear();
            foreach (var card in item.Cards)
            {
                if (ReplyCards.View(card) is { } view)
                {
                    cards.Children.Add(view);
                }
            }
            cards.IsVisible = cards.Children.Count > 0;
            chips.Children.Clear();
            foreach (var tool in item.Tools)
            {
                chips.Children.Add(ToolChip(tool));
            }
            meta.Text = item.Meta;
            chips.Children.Add(meta);
        };
        return root;
    }

    private static View ToolChip(string tool) => new Border
    {
        Padding = new Thickness(8, 3),
        Margin = new Thickness(0, 0, 6, 4),
        StrokeThickness = 0,
        StrokeShape = new RoundRectangle { CornerRadius = 10 },
        Content = new HorizontalStackLayout
        {
            Spacing = 4,
            Children =
            {
                DeltaTheme.Icon(ChatPage.ToolIcon(tool), 13, DeltaTheme.ChipInk),
                new Label { Text = tool, FontSize = 11, FontAttributes = FontAttributes.Bold, VerticalOptions = LayoutOptions.Center }.Themed(Label.TextColorProperty, DeltaTheme.ChipInk),
            },
        },
    }.Themed(VisualElement.BackgroundColorProperty, DeltaTheme.ChipFill);

    /// <summary>
    /// The bits of markdown Delta uses: **bold**, *italic*, `code`, headings, and "-"/"*" bullets.
    /// Anything else shows as written.
    /// </summary>
    internal static FormattedString Markdown(string text)
    {
        var result = new FormattedString();
        var lines = text.Replace("\r", "").Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var bold = false;
            if (HeadingRegex().Match(line) is { Success: true } h)
            {
                line = h.Groups[1].Value;
                bold = true;
            }
            else if (BulletRegex().Match(line) is { Success: true } b)
            {
                line = b.Groups[1].Value + "•  " + b.Groups[2].Value;
            }
            foreach (Match m in InlineRegex().Matches(line))
            {
                var span = new Span { Text = m.Value };
                if (m.Groups["b"].Success)
                {
                    span.Text = m.Groups["b"].Value;
                    span.FontAttributes = FontAttributes.Bold;
                }
                else if (m.Groups["i"].Success)
                {
                    span.Text = m.Groups["i"].Value;
                    span.FontAttributes = FontAttributes.Italic;
                }
                else if (m.Groups["c"].Success)
                {
                    span.Text = m.Groups["c"].Value;
                    span.FontFamily = "monospace";
                }
                else if (bold)
                {
                    span.FontAttributes = FontAttributes.Bold;
                }
                result.Spans.Add(span);
            }
            if (i < lines.Length - 1)
            {
                result.Spans.Add(new Span { Text = "\n" });
            }
        }
        return result;
    }

    [GeneratedRegex(@"^\s{0,3}#{1,4}\s+(.*)$")]
    private static partial Regex HeadingRegex();

    [GeneratedRegex(@"^(\s*)[-*•]\s+(.*)$")]
    private static partial Regex BulletRegex();

    [GeneratedRegex(@"\*\*(?<b>[^*]+)\*\*|(?<![*\w])\*(?<i>[^*\s][^*]*)\*(?![*\w])|`(?<c>[^`]+)`|[^*`]+|[*`]")]
    private static partial Regex InlineRegex();
}
