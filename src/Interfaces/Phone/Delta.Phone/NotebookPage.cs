using Microsoft.Maui.Controls.Shapes;
using Delta.Phone.Assistant;
using Tone = Delta.Phone.DeltaTheme.Tone;

namespace Delta.Phone;

/// <summary>
/// Delta's Notebook (after Cortana's): what Delta knows about you and what it remembers, behind an
/// "Facts / Past chats / Habits" switch; your rules are the same page, opened from Settings. What Delta learns on its own waits at the top of About you
/// or How I work ("Delta suggests": keep, edit or no) and is used only once kept. How I work: the rules Delta
/// follows in every conversation; + adds one there. About you: favorites (always in Delta's mind) and everything else
/// (recalled when relevant), each fact a card; the star favorites or unfavorites it, tapping opens its
/// sheet (edit, favorite, forget). Memories: the topics Delta filed away, grouped by when, each with an
/// icon for what it was about; tapping opens its sheet (summary, facts to keep in About you, open
/// items, edit, forget). + adds a fact; search covers both. Facts Delta extracts never reach About
/// you without you keeping them, except what you said or did plainly: that's kept, listed for a week, with Undo.
/// The desks and the people Delta knows have their own pages (<see cref="DesksPage"/>, <see cref="PeoplePage"/>).
/// </summary>
public sealed class NotebookPage : ContentPage
{
    private readonly DeltaClient _delta;
    private readonly Label _aboutLabel = DeltaTheme.SegmentLabel();
    private readonly Label _memoriesLabel = DeltaTheme.SegmentLabel();
    private readonly Border _aboutTab;
    private readonly Border _memoriesTab;
    private readonly Label _patternsLabel = DeltaTheme.SegmentLabel();
    private readonly Border _patternsTab;
    private List<PatternItem> _patterns = [];
    private List<SuggestionItem> _suggestions = [];
    private List<AutoKeptItem> _autoKept = [];
    private List<LessonItem> _lessons = [];
    private List<TuningItem> _tuning = [];
    private List<RoutineItem> _routines = [];
    private readonly Border _searchBar;
    private readonly Entry _search;
    private readonly VerticalStackLayout _list = new() { Spacing = 10, Padding = new Thickness(16, 4, 16, 110) };
    private List<NotebookFact> _facts = [];
    private List<NotebookFact> _houseFacts = [];
    private string? _house;
    private List<NotebookMemory> _memories = [];
    private string _view;
    private string? _error;
    private CancellationTokenSource? _searchDelay;

    /// <param name="rules">Only how Delta works for you (Settings → Your rules): what it follows, and what it does on a schedule.</param>
    /// <param name="tuning">Only what Delta tunes about itself (from What it learned).</param>
    public NotebookPage(DeltaClient delta, bool rules = false, bool tuning = false)
    {
        _delta = delta;
        _view = tuning ? "tuning" : rules ? "how" : "about";
        Title = tuning ? "Delta's own settings" : rules ? "Your rules" : "Memory";
        this.Styled();
        ToolbarItems.Add(new ToolbarItem
        {
            Text = "Search",
            IconImageSource = DeltaTheme.IconSource(Icons.Search, 24, DeltaTheme.TextSecondary),
            Command = new Command(ToggleSearch),
        });
        // What Delta learned about the people you deal with.
        if (!rules && !tuning)
        {
            ToolbarItems.Add(new ToolbarItem
            {
                Text = "People",
                IconImageSource = DeltaTheme.IconSource(Icons.People, 24, DeltaTheme.TextSecondary),
                Command = new Command(async () => await Navigation.PushAsync(new PeoplePage(_delta))),
            });
        }

        _search = new Entry { Placeholder = rules ? "Search your rules" : "Search facts and past chats", FontSize = 15, BackgroundColor = Colors.Transparent, VerticalOptions = LayoutOptions.Center }
            .Themed(Entry.TextColorProperty, DeltaTheme.Text).Themed(Entry.PlaceholderColorProperty, DeltaTheme.TextMuted);
        _search.TextChanged += (_, _) => SearchSoon();
        var searchRow = new Grid { ColumnDefinitions = [new ColumnDefinition(GridLength.Auto), new ColumnDefinition(GridLength.Star)], ColumnSpacing = 8 };
        searchRow.Add(DeltaTheme.Icon(Icons.Search, 20, DeltaTheme.TextMuted), 0, 0);
        searchRow.Add(_search, 1, 0);
        _searchBar = DeltaTheme.Field(searchRow);
        _searchBar.Margin = new Thickness(16, 8, 16, 0);
        _searchBar.IsVisible = false;

        _aboutTab = DeltaTheme.SegmentTab(_aboutLabel, () => Switch("about"));
        _memoriesTab = DeltaTheme.SegmentTab(_memoriesLabel, () => Switch("memories"));
        _patternsTab = DeltaTheme.SegmentTab(_patternsLabel, () => Switch("patterns"));
        foreach (var label in new[] { _aboutLabel, _memoriesLabel, _patternsLabel })
        {
            label.FontSize = 13;
            label.LineBreakMode = LineBreakMode.TailTruncation;
        }
        var segment = DeltaTheme.Segment(_aboutTab, _memoriesTab, _patternsTab);
        segment.IsVisible = !rules && !tuning;
        segment.Margin = new Thickness(16, 10, 16, 6);

        var fab = DeltaTheme.ActionButton(Icons.Add, () => _view == "how" ? AddLessonAsync() : AddFactAsync(), 56);
        fab.HorizontalOptions = LayoutOptions.End;
        fab.VerticalOptions = LayoutOptions.End;
        fab.Margin = new Thickness(16);
        var body = new Grid();
        _list.Children.Add(new LoadingView());  // until the first load
        body.Add(new ScrollView { Content = _list });
        body.Add(fab);

        var root = new Grid { RowDefinitions = [new RowDefinition(GridLength.Auto), new RowDefinition(GridLength.Auto), new RowDefinition(GridLength.Star)] };
        root.Add(_searchBar, 0, 0);
        root.Add(segment, 0, 1);
        root.Add(body, 0, 2);
        Content = root;
        StyleTabs();
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        await LoadAsync();
    }

    private string Query => _search.Text?.Trim() ?? "";

    private async Task LoadAsync()
    {
        try
        {
            var (facts, memories, house, houseFacts) = await _delta.GetNotebookAsync(Query.Length > 0 ? Query : null);
            _facts = facts.ToList();
            (_house, _houseFacts) = (house, [.. houseFacts]);
            _memories = memories.ToList();
            _error = null;
            if (house is not null)
            {
                try
                {
                    _houseFacts = [.. await _delta.GetHouseFactsAsync(house)];
                }
                catch (Exception)
                {
                    // Its workspace can't be reached: Delta's own copy stays.
                }
            }
            try
            {
                _patterns = (await _delta.GetPatternsAsync()).ToList();
            }
            catch (Exception)
            {
                _patterns = [];  // an older Delta without patterns
            }
            try
            {
                var (waiting, autoKept) = await _delta.GetSuggestionsAsync();
                (_suggestions, _autoKept) = ([.. waiting], [.. autoKept]);
                _lessons = (await _delta.GetLessonsAsync()).ToList();
                _ = OpenWorkspaceSuggestionsAsync();
            }
            catch (Exception)
            {
                (_suggestions, _autoKept) = ([], []);  // an older Delta that doesn't learn on its own yet
                _lessons = [];
            }
            try
            {
                _tuning = (await _delta.GetTuningAsync()).ToList();
                _routines = (await _delta.GetRoutinesAsync()).ToList();
            }
            catch (Exception)
            {
                _tuning = [];  // an older Delta that doesn't tune itself yet
                _routines = [];
            }
        }
        catch (Exception ex)
        {
            _error = $"Couldn't reach Delta: {ex.Message}";
        }
        Render();
    }

    private void ToggleSearch()
    {
        _searchBar.IsVisible = !_searchBar.IsVisible;
        if (_searchBar.IsVisible)
        {
            _search.Focus();
        }
        else if (Query.Length > 0)
        {
            _search.Text = "";
        }
    }

    /// <summary>Searches a moment after typing stops (memories are searched by Delta).</summary>
    private void SearchSoon()
    {
        _searchDelay?.Cancel();
        var cts = _searchDelay = new CancellationTokenSource();
        Dispatcher.DispatchDelayed(TimeSpan.FromMilliseconds(400), async () =>
        {
            if (!cts.IsCancellationRequested)
            {
                await LoadAsync();
            }
        });
    }

    private void Switch(string view)
    {
        _view = view;
        StyleTabs();
        Render();
    }

    private void StyleTabs()
    {
        DeltaTheme.SetSegment(_aboutTab, _aboutLabel, _view == "about");
        DeltaTheme.SetSegment(_memoriesTab, _memoriesLabel, _view == "memories");
        DeltaTheme.SetSegment(_patternsTab, _patternsLabel, _view == "patterns");
    }

    private void Render()
    {
        var facts = Query.Length == 0 ? _facts : _facts.Where(f => f.Text.Contains(Query, StringComparison.OrdinalIgnoreCase)).ToList();
        // A dot where Delta has something it would like to keep.
        _aboutLabel.Text = _suggestions.Any(x => !x.IsHowIWork) ? "Facts •" : "Facts";
        _memoriesLabel.Text = "Past chats";
        _patternsLabel.Text = "Habits";
        _list.Children.Clear();
        if (_error is not null)
        {
            _list.Children.Add(Note(_error));
            return;
        }
        if (_view == "patterns")
        {
            RenderPatterns();
            return;
        }
        if (_view == "tuning")
        {
            RenderTuning();
            return;
        }
        if (_view == "how")
        {
            RenderHow();
            return;
        }
        if (_view == "about")
        {
            var favorites = facts.Where(f => f.Pinned).ToList();
            var others = facts.Where(f => !f.Pinned).ToList();
            // What Delta suggests about how it works is kept with the rules; that something waits there is said here too.
            if (_suggestions.Count(x => x.IsHowIWork) is > 0 and var rules)
            {
                _list.Children.Add(DeltaTheme.Card(DeltaTheme.Row(Icons.Lightbulb, rules == 1 ? "Delta suggests a rule" : $"Delta suggests {rules} rules",
                    "For how it works for you", onTap: () => Navigation.PushAsync(new NotebookPage(_delta, rules: true)))));
            }
            AddSuggested(lessons: false);
            AddAutoKept();
            if (facts.Count == 0)
            {
                _list.Children.Add(Note(Query.Length > 0 ? "No facts match." : "Nothing yet. Tap + to add something Delta should know about you."));
                AddHouse();
                return;
            }
            _list.Children.Add(DeltaTheme.SectionLabel("Favorites · always in mind"));
            if (favorites.Count == 0)
            {
                _list.Children.Add(Note("Tap a star to keep a fact always in Delta's mind."));
            }
            foreach (var fact in favorites)
            {
                _list.Children.Add(FactCard(fact));
            }
            if (others.Count > 0)
            {
                _list.Children.Add(DeltaTheme.SectionLabel("Everything else · recalled when relevant"));
                foreach (var fact in others)
                {
                    _list.Children.Add(FactCard(fact));
                }
            }
            AddHouse();
            return;
        }
        if (_memories.Count == 0)
        {
            _list.Children.Add(Note(Query.Length > 0 ? "No past chats match." : "No past chats yet. Topics are filed away when the subject changes or you start a new topic."));
            return;
        }
        string? group = null;
        foreach (var memory in _memories.OrderByDescending(m => m.Started))
        {
            var g = Query.Length > 0 ? "Results" : Group(memory.Started.LocalDateTime.Date);
            if (g != group)
            {
                group = g;
                _list.Children.Add(DeltaTheme.SectionLabel(g));
            }
            _list.Children.Add(MemoryCard(memory));
        }
    }

    /// <summary>This week, Last week, then the month (and year, if not this one).</summary>
    private static string Group(DateTime day)
    {
        var today = DateTime.Today;
        var weekStart = today.AddDays(-(((int)today.DayOfWeek + 6) % 7));  // Monday
        if (day >= weekStart)
        {
            return "This week";
        }
        if (day >= weekStart.AddDays(-7))
        {
            return "Last week";
        }
        return day.Year == today.Year ? day.ToString("MMMM") : day.ToString("MMMM yyyy");
    }

    // ---- Patterns ----------------------------------------------------------------------------

    /// <summary>
    /// What Delta has noticed the user does regularly (when they pay bills, who they're in touch with, habits). Tapping one
    /// hides it from view (or shows it again): Delta still uses it as a baseline, it just won't mention it.
    /// </summary>
    private void RenderPatterns()
    {
        // The chosen workspace's habits (and Delta's own, marked).
        _list.Children.Add(new WorkspacePicker(_delta, () => _ = LoadAsync()));
        var shown = Query.Length == 0 ? _patterns : _patterns.Where(p => p.Text.Contains(Query, StringComparison.OrdinalIgnoreCase)).ToList();
        if (shown.Count == 0)
        {
            _list.Children.Add(Note(Query.Length > 0 ? "No habits match." : "Nothing yet. Habits show up once Delta has seen something happen a few times."));
            return;
        }
        _list.Children.Add(Note("What Delta has noticed you do regularly. It uses these to spot what's late, unusual or about to miss a deadline. Tap one to hide it."));
        // The ones Delta isn't sure of, asked about first: a yes means it relies on them, a no means it stops using them.
        var thin = shown.Where(p => p.Thin).ToList();
        if (thin.Count > 0)
        {
            _list.Children.Add(DeltaTheme.SectionLabel("Is this right?"));
            foreach (var p in thin)
            {
                var buttons = new Grid { ColumnDefinitions = [new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Star)], ColumnSpacing = 8, Margin = new Thickness(0, 4, 0, 0) };
                buttons.Add(DeltaTheme.SheetButton(Icons.Close, "No", false, () => VerdictAsync(p, false)), 0, 0);
                buttons.Add(DeltaTheme.SheetButton(Icons.Check, "Yes", true, () => VerdictAsync(p, true)), 1, 0);
                _list.Children.Add(new Border
                {
                    Padding = new Thickness(14, 12),
                    StrokeThickness = 1,
                    Stroke = DeltaTheme.TopLight(0.08f),
                    StrokeShape = new RoundRectangle { CornerRadius = 18 },
                    BackgroundColor = DeltaTheme.Surface.Dark,
                    Content = new VerticalStackLayout
                    {
                        Spacing = 6,
                        Children =
                        {
                            new Label { Text = p.Text, FontSize = 15, FontAttributes = FontAttributes.Bold, LineBreakMode = LineBreakMode.WordWrap }.Themed(Label.TextColorProperty, DeltaTheme.Text),
                            DeltaTheme.Secondary($"{(p.Delta ? "Delta’s · " : "")}Seen {p.Support}×", 12),
                            buttons,
                        },
                    },
                });
            }
            _list.Children.Add(DeltaTheme.SectionLabel("Habits"));
        }
        foreach (var p in shown.Where(p => !p.Thin))
        {
            var title = new Label { Text = p.Text, FontSize = 15, FontAttributes = FontAttributes.Bold, LineBreakMode = LineBreakMode.WordWrap }
                .Themed(Label.TextColorProperty, p.Hidden ? DeltaTheme.TextMuted : DeltaTheme.Text);
            var sub = DeltaTheme.Secondary($"{(p.Delta ? "Delta’s · " : "")}Seen {p.Support}× · {(p.Verdict == "yes" ? "you said it's right" : $"{p.Confidence:P0} regular")}{(p.Hidden ? " · hidden" : "")}", 12);
            var card = DeltaTheme.Card(new VerticalStackLayout { Spacing = 3, Children = { title, sub } }, async () =>
            {
                try
                {
                    await _delta.HidePatternAsync(p.Key, !p.Hidden, p.Delta);
                    _patterns[_patterns.IndexOf(p)] = p with { Hidden = !p.Hidden };
                    Render();
                }
                catch (Exception ex)
                {
                    await DisplayAlert("Couldn't change it", ex.Message, "OK");
                }
            });
            _list.Children.Add(card);
        }
    }

    private async Task VerdictAsync(PatternItem p, bool right)
    {
        try
        {
            await _delta.PatternVerdictAsync(p.Key, right, p.Delta);
            _patterns[_patterns.IndexOf(p)] = p with { Thin = false, Verdict = right ? "yes" : "no", Hidden = p.Hidden || !right };
            Render();
        }
        catch (Exception ex)
        {
            await DisplayAlert("Couldn't save that", ex.Message, "OK");
        }
    }

    private static Label Note(string text) =>
        new Label { Text = text, FontSize = 14, Margin = new Thickness(6, 4, 6, 8), LineBreakMode = LineBreakMode.WordWrap }
            .Themed(Label.TextColorProperty, DeltaTheme.TextSecondary);

    // ---- What Delta learned on its own, and How I work -----------------------------------

    /// <summary>"Delta suggests": what the nightly reflection proposed, at the top of About you or How I work.</summary>
    private void AddSuggested(bool lessons)
    {
        var waiting = Query.Length > 0 ? [] : _suggestions.Where(x => x.IsHowIWork == lessons).ToList();
        if (waiting.Count == 0)
        {
            return;
        }
        _list.Children.Add(DeltaTheme.SectionLabel("Delta suggests · used only if you keep it"));
        foreach (var suggestion in waiting)
        {
            _list.Children.Add(SuggestionCard(suggestion));
        }
    }

    /// <summary>What Delta was sure enough of to keep by itself this week: tap one to undo it.</summary>
    private void AddAutoKept()
    {
        if (Query.Length > 0 || _autoKept.Count == 0)
        {
            return;
        }
        _list.Children.Add(DeltaTheme.SectionLabel("Kept this week · tap to undo"));
        _list.Children.Add(Note("You said or did these plainly enough that Delta kept them without asking."));
        foreach (var kept in _autoKept)
        {
            var sub = string.Join(" · ", new[] { kept.Created == DateTimeOffset.MinValue ? "" : $"{kept.Created.LocalDateTime:MMM d}", kept.Why }.Where(x => x.Length > 0));
            var card = DeltaTheme.Card(new VerticalStackLayout { Spacing = 3, Children = { DeltaTheme.Body(kept.Text), DeltaTheme.Secondary(sub, 12) } }, async () =>
            {
                if (await DeltaSheet.ConfirmAsync("Undo this?", $"Delta stops knowing \"{kept.Text}\", and won't suggest it again.", "Undo", Icons.Undo))
                {
                    await RunAsync(() => _delta.UndoAutoKeptAsync(kept.Id));
                }
            });
            card.Padding = new Thickness(14, 12);
            _list.Children.Add(card);
        }
    }

    /// <summary>A Sealed workspace's suggestions say what they are once the phone opens their cards.</summary>
    private async Task OpenWorkspaceSuggestionsAsync()
    {
        var changed = false;
        foreach (var s in _suggestions.Where(x => x.Card is not null && x.Text.Length == 0).ToList())
        {
            var card = await Delta.Phone.Sealing.Sealed.OpenAsync(s.Card!);
            if (card.Error is null && card.Title is { Length: > 0 } title && _suggestions.IndexOf(s) is var i and >= 0)
            {
                _suggestions[i] = s with
                {
                    Text = title, Why = card.Fields.FirstOrDefault(f => f.Label == "Detail").Value ?? "",
                    Value = card.Fields.FirstOrDefault(f => f.Label == "Value").Value,  // a question about one of your details: its answer
                };
                changed = true;
            }
        }
        if (changed)
        {
            Render();
        }
    }

    private static string KindText(SuggestionItem s) => s.Kind switch
    {
        "person" => "Someone in your life",
        "preference" => "A preference",
        "default" => "How you usually want it",
        "lesson" => "A rule",
        "tuning" => "A change to how Delta works · measured",
        "routine" => "A routine Delta would run for you",
        "detail" => "Your details",
        "autonomyUpgrade" => "How far Delta may go by itself",
        _ => "About you",
    } + (s.Workspace is { } w ? $" · {Workspaces.Name(w)}" : "") + (s.Confidence == "medium" ? " · a guess" : "");

    private View SuggestionCard(SuggestionItem s)
    {
        var title = s.Upgrade is { Title.Length: > 0 } step
            ? $"{step.Title}\n{GoalForm.TitleOf(ActionForm.Tiers, step.From)} → {GoalForm.TitleOf(ActionForm.Tiers, step.To)}" : s.Text;
        var what = new Label { Text = title.Length > 0 ? title : $"Something {Workspaces.Name(s.Workspace ?? "")} learned…", FontSize = 16, FontAttributes = FontAttributes.Bold, LineBreakMode = LineBreakMode.WordWrap }
            .Themed(Label.TextColorProperty, DeltaTheme.Text);
        var why = new Label { Text = s.Why, FontSize = 13, LineBreakMode = LineBreakMode.WordWrap }.Themed(Label.TextColorProperty, DeltaTheme.TextMuted);
        var buttons = new Grid
        {
            ColumnDefinitions = [new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Star)],
            ColumnSpacing = 8,
            Margin = new Thickness(0, 4, 0, 0),
        };
        // A measured setting, or how far Delta may go, is switched or left as is; only rules can be reworded.
        var editable = (!s.IsTuning && !s.IsRoutine && !s.IsUpgrade) || s.Setting == "ExtractionGuidance";
        buttons.Add(DeltaTheme.SheetButton(Icons.Close, s.IsTuning || s.IsUpgrade ? "Leave" : s.IsRoutine ? "No thanks" : "No", false, () => AnswerAsync(s, false, null)), 0, 0);
        if (editable)
        {
            buttons.Add(DeltaTheme.SheetButton(Icons.Edit, "Edit", false, () => { EditSuggestion(s); return Task.CompletedTask; }), 1, 0);
        }
        // A workspace's question about one of your details is kept in who you are, never in the workspace alone.
        var keep = s.IsDetail && s.Gid is not null
            ? DeltaTheme.SheetButton(Icons.Check, "Yes", true, () => ShareAsync(s, s.Value ?? ""))
            : DeltaTheme.SheetButton(Icons.Check, s.IsTuning ? "Switch" : s.IsUpgrade ? "Let it" : s.IsDetail ? "Yes" : "Keep", true, () => AnswerAsync(s, true, null));
        buttons.Add(keep, editable ? 2 : 1, 0);
        if (!editable)
        {
            Grid.SetColumnSpan(keep, 2);
        }
        if (s.IsDetail && s.Gid is not null)
        {
            keep.IsEnabled = s.Value is { Length: > 0 };
        }
        else if (s.Gid is not null)
        {
            // A workspace's: kept there, or everywhere (in Delta's own too, which every workspace receives as its settings allow).
            if (s.Text.Length == 0)
            {
                keep.IsEnabled = false;
            }
            else
            {
                buttons.RowDefinitions = [new RowDefinition(GridLength.Auto), new RowDefinition(GridLength.Auto)];
                buttons.RowSpacing = 8;
                var everywhere = DeltaTheme.SheetButton(Icons.Check, "Keep in every space", false, () => ShareAsync(s, s.Text));
                buttons.Add(everywhere, 0, 1);
                Grid.SetColumnSpan(everywhere, 3);
            }
        }
        return new Border
        {
            Padding = new Thickness(14, 12),
            StrokeThickness = 1,
            Stroke = DeltaTheme.TopLight(0.08f),
            StrokeShape = new RoundRectangle { CornerRadius = 18 },
            BackgroundColor = DeltaTheme.Surface.Dark,
            Content = new VerticalStackLayout
            {
                Spacing = 6,
                Children = { DeltaTheme.Chip(KindText(s), DeltaTheme.ChipFill, DeltaTheme.ChipInk), what, why, buttons },
            },
        };
    }

    /// <summary>Keeps it (in the user's words, if changed) or turns it down; the card goes at once and comes back on failure.</summary>
    private async Task AnswerAsync(SuggestionItem s, bool keep, string? text)
    {
        _suggestions.Remove(s);
        Render();
        try
        {
            if (s.Gid is { } gid)
            {
                await _delta.AnswerWorkspaceSuggestionAsync(gid, keep, text);
                return;  // kept in the workspace: nothing of Delta's changed
            }
            await _delta.AnswerSuggestionAsync(s.Id, keep, text);
            if (keep)
            {
                await LoadAsync();
            }
        }
        catch (Exception ex)
        {
            _suggestions.Add(s);
            Render();
            await DisplayAlert("Couldn't save that", ex.Message, "OK");
        }
    }

    /// <summary>Keeps a workspace's suggestion there and in Delta's own, for every workspace (the text is the user's, from this phone).</summary>
    private async Task ShareAsync(SuggestionItem s, string text)
    {
        _suggestions.Remove(s);
        Render();
        try
        {
            await _delta.ShareSuggestionAsync(s.Gid!, text);
            await LoadAsync();
        }
        catch (Exception ex)
        {
            _suggestions.Add(s);
            Render();
            await DisplayAlert("Couldn't save that", ex.Message, "OK");
        }
    }

    private void EditSuggestion(SuggestionItem s)
    {
        if (s.IsDetail)
        {
            EditDetail(s);
            return;
        }
        var editor = TextBox(s.Text, s.IsLesson ? "What Delta should do" : "Something Delta should know about you");
        DeltaSheet.ShowContent(close => new VerticalStackLayout
        {
            Spacing = 12,
            Children =
            {
                DeltaSheet.Title("In your words"),
                DeltaTheme.Field(editor),
                DeltaTheme.SheetButton(Icons.Check, "Keep it like this", true, async () =>
                {
                    var text = editor.Text?.Trim() ?? "";
                    if (text.Length == 0)
                    {
                        editor.Focus();
                        return;
                    }
                    close();
                    await AnswerAsync(s, true, text);
                }),
                s.Gid is null ? new ContentView() : DeltaTheme.SheetButton(Icons.Check, "Keep in every space", false, async () =>
                {
                    var text = editor.Text?.Trim() ?? "";
                    if (text.Length == 0)
                    {
                        editor.Focus();
                        return;
                    }
                    close();
                    await ShareAsync(s, text);
                }),
            },
        });
    }

    /// <summary>
    /// A question about one of your details, answered as it should be, on one line ("PO Box 118, Ridgeview, CO 80000"): Delta
    /// reads it as that kind of detail. A workspace's is kept in who you are, for every workspace.
    /// </summary>
    private void EditDetail(SuggestionItem s)
    {
        var editor = TextBox(s.Value ?? "", "As it should be");
        DeltaSheet.ShowContent(close => new VerticalStackLayout
        {
            Spacing = 12,
            Children =
            {
                DeltaSheet.Title(s.Text),
                DeltaTheme.Field(editor),
                DeltaTheme.SheetButton(Icons.Check, "Keep it like this", true, async () =>
                {
                    var text = editor.Text?.Trim() ?? "";
                    if (text.Length == 0)
                    {
                        editor.Focus();
                        return;
                    }
                    close();
                    await (s.Gid is null ? AnswerAsync(s, true, text) : ShareAsync(s, text));
                }),
            },
        });
    }

    /// <summary>How I work: rules Delta follows in every conversation (kept from its suggestions, or added with +).</summary>
    private void RenderHow()
    {
        AddSuggested(lessons: true);
        var shown = Query.Length == 0 ? _lessons : _lessons.Where(l => l.Text.Contains(Query, StringComparison.OrdinalIgnoreCase)).ToList();
        if (shown.Count == 0)
        {
            _list.Children.Add(Note(Query.Length > 0 ? "No rules match."
                : "Rules Delta follows in every conversation. Tap + to add one, or tell Delta \"from now on…\" in Chat."));
        }
        else
        {
            _list.Children.Add(DeltaTheme.SectionLabel("Rules Delta follows"));
        }
        foreach (var lesson in Enumerable.Reverse(shown))
        {
            var text = new VerticalStackLayout
            {
                Spacing = 3,
                Children =
                {
                    new Label { Text = lesson.Text, FontSize = 15, LineBreakMode = LineBreakMode.WordWrap }.Themed(Label.TextColorProperty, DeltaTheme.Text),
                    new Label { Text = LessonSource(lesson), FontSize = 12 }.Themed(Label.TextColorProperty, DeltaTheme.TextMuted),
                },
            };
            var card = DeltaTheme.Card(text, () => { LessonSheet(lesson); return Task.CompletedTask; });
            card.Padding = new Thickness(14, 12);
            card.StrokeShape = new RoundRectangle { CornerRadius = 20 };
            _list.Children.Add(card);
        }
        RenderRoutines();
    }

    /// <summary>Routines Delta runs for the user (kept from habits it noticed): tap one to stop it.</summary>
    private void RenderRoutines()
    {
        if (Query.Length > 0 || _routines.Count == 0)
        {
            return;
        }
        _list.Children.Add(DeltaTheme.SectionLabel("On a schedule · tap to stop"));
        _list.Children.Add(new WorkspacePicker(_delta, () => _ = LoadAsync()));
        foreach (var (id, text, delta) in _routines)
        {
            var card = DeltaTheme.Card(new Label { Text = delta ? $"{text} (Delta’s)" : text, FontSize = 15, LineBreakMode = LineBreakMode.WordWrap }.Themed(Label.TextColorProperty, DeltaTheme.Text),
                async () =>
                {
                    if (await DeltaSheet.ConfirmAsync("Stop this routine?", text, "Stop", Icons.Delete))
                    {
                        await RunAsync(() => _delta.RemoveRoutineAsync(id, delta));
                    }
                });
            card.Padding = new Thickness(14, 12);
            _list.Children.Add(card);
        }
    }

    /// <summary>
    /// Delta's own settings: what it may tune about itself, as each is now and how it last changed. Tapping one Delta (or
    /// the user) changed offers to undo it.
    /// </summary>
    private void RenderTuning()
    {
        if (_tuning.Count == 0)
        {
            return;
        }
        _list.Children.Add(Note("Delta changes when it sends nudges and briefs by itself (and says so in the brief); anything else it measures first and asks you."));
        _list.Children.Add(DeltaTheme.SheetButton(Icons.Refresh, "Run tuning now", false, RunTuningAsync));
        foreach (var t in _tuning)
        {
            var text = new VerticalStackLayout
            {
                Spacing = 3,
                Children =
                {
                    new Label { Text = $"{t.Name}: {t.Shown}", FontSize = 15, LineBreakMode = LineBreakMode.WordWrap }.Themed(Label.TextColorProperty, DeltaTheme.Text),
                    new Label { Text = t.Changed + (t.CanUndo ? " · tap to undo" : ""), FontSize = 12, LineBreakMode = LineBreakMode.WordWrap }
                        .Themed(Label.TextColorProperty, DeltaTheme.TextMuted),
                    new Label { Text = $"Last tried: {t.Tried}", FontSize = 12, LineBreakMode = LineBreakMode.WordWrap, IsVisible = t.Tried.Length > 0 }
                        .Themed(Label.TextColorProperty, DeltaTheme.TextMuted),
                },
            };
            var card = DeltaTheme.Card(text, async () =>
            {
                if (t.CanUndo && await DeltaSheet.ConfirmAsync("Undo this change?",
                    $"{t.Name} goes back to {t.Was}. Delta won't make this change again for a while.", "Undo", Icons.Undo))
                {
                    await RunAsync(() => _delta.UndoTuningAsync(t.Key));
                }
            });
            card.Padding = new Thickness(14, 12);
            card.StrokeShape = new RoundRectangle { CornerRadius = 20 };
            _list.Children.Add(card);
        }
    }

    private async Task RunTuningAsync()
    {
        IReadOnlyList<string> report = [];
        if (await GoalUi.TryAsync("Couldn't run it", async () => report = await _delta.RunTuningAsync()))
        {
            await LoadAsync();
            await DeltaSheet.NoticeAsync("What Delta looked at", report.Count > 0 ? string.Join("\n", report) : "Nothing to go on yet.");
        }
    }

    private static string LessonSource(LessonItem lesson) =>
        (lesson.SuggestionId is not null || lesson.SharedFrom is not null ? "You kept this from Delta" : "You added this")
        + (lesson.Created == DateTimeOffset.MinValue ? "" : $" · {lesson.Created.LocalDateTime:MMM d}");

    private void LessonSheet(LessonItem lesson)
    {
        var editor = TextBox(lesson.Text, "What Delta should do");
        DeltaSheet.ShowContent(close =>
        {
            var actions = new Grid { ColumnDefinitions = [new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Star)], ColumnSpacing = 8 };
            actions.Add(DeltaTheme.SheetButton(Icons.Delete, "Delete", false, async () =>
            {
                close();
                if (await DeltaSheet.ConfirmAsync("Delete this rule?", lesson.Text, "Delete", Icons.Delete))
                {
                    await RunAsync(() => _delta.DeleteLessonAsync(lesson.Id));
                }
            }), 0, 0);
            actions.Add(DeltaTheme.SheetButton(Icons.Check, "Save", true, async () =>
            {
                var text = editor.Text?.Trim() ?? "";
                close();
                if (text.Length > 0 && text != lesson.Text)
                {
                    await RunAsync(() => _delta.UpdateLessonAsync(lesson.Id, text));
                }
            }), 1, 0);
            return new VerticalStackLayout
            {
                Spacing = 12,
                Children =
                {
                    DeltaSheet.Title("Rule"),
                    DeltaTheme.Field(editor),
                    new Label { Text = LessonSource(lesson) + " · followed in every conversation", FontSize = 12, Margin = new Thickness(4, 0) }
                        .Themed(Label.TextColorProperty, DeltaTheme.TextMuted),
                    actions,
                    HistoryPage.Button(this, _delta, "lesson", $"{lesson.Id}", lesson.Text, close: close),
                },
            };
        });
    }

    private Task AddLessonAsync()
    {
        var entry = TextBox("", "Something Delta should always (or never) do");
        DeltaSheet.ShowContent(close => new VerticalStackLayout
        {
            Spacing = 12,
            Children =
            {
                DeltaSheet.Title("Add to Your rules"),
                DeltaTheme.Field(entry),
                DeltaTheme.SheetButton(Icons.Add, "Add", true, async () =>
                {
                    var text = entry.Text?.Trim() ?? "";
                    if (text.Length == 0)
                    {
                        entry.Focus();
                        return;
                    }
                    close();
                    await RunAsync(() => _delta.AddLessonAsync(text));
                }),
            },
        });
        Dispatcher.DispatchDelayed(TimeSpan.FromMilliseconds(250), () => entry.Focus());
        return Task.CompletedTask;
    }

    // ---- About you ---------------------------------------------------------------------

    /// <summary>The facts about the house, which everyone it's shared with sees.</summary>
    private void AddHouse()
    {
        if (_house is null)
        {
            return;
        }
        var facts = _houseFacts.Where(f => Query.Length == 0 || f.Text.Contains(Query, StringComparison.OrdinalIgnoreCase)).ToList();
        if (facts.Count == 0 && Query.Length > 0)
        {
            return;
        }
        _list.Children.Add(DeltaTheme.SectionLabel(Workspaces.SharedWith(_house, "lists") is { } with ? $"About the house · {with}" : "About the house"));
        if (facts.Count == 0)
        {
            _list.Children.Add(Note("Nothing yet. Tap + to add something, or open a fact of yours to move it here."));
        }
        foreach (var fact in facts)
        {
            _list.Children.Add(FactCard(fact));
        }
    }

    private Task PinAsync(NotebookFact fact) => fact.House is null ? _delta.SetPinnedAsync(fact.Id, !fact.Pinned) : _delta.PinHouseFactAsync(fact, !fact.Pinned);

    private View FactCard(NotebookFact fact)
    {
        var star = Star(fact.Pinned, 22);
        var starHost = new ContentView { WidthRequest = 36, HeightRequest = 36, VerticalOptions = LayoutOptions.Start, Margin = new Thickness(-6, -6, 0, -6), Content = star };
        var starTap = new TapGestureRecognizer();
        starTap.Tapped += async (_, _) => await RunAsync(() => PinAsync(fact));
        starHost.GestureRecognizers.Add(starTap);

        var text = new VerticalStackLayout
        {
            Spacing = 3,
            VerticalOptions = LayoutOptions.Center,
            Children =
            {
                new Label { Text = fact.Text, FontSize = 15, LineBreakMode = LineBreakMode.WordWrap }.Themed(Label.TextColorProperty, DeltaTheme.Text),
                new Label { Text = SourceLine(fact), FontSize = 12 }.Themed(Label.TextColorProperty, DeltaTheme.TextMuted),
            },
        };
        var grid = new Grid { ColumnDefinitions = [new ColumnDefinition(GridLength.Auto), new ColumnDefinition(GridLength.Star)], ColumnSpacing = 8 };
        grid.Add(starHost, 0, 0);
        grid.Add(text, 1, 0);
        var card = DeltaTheme.Card(grid, () => { FactSheet(fact); return Task.CompletedTask; });
        card.Padding = new Thickness(14, 12);
        card.StrokeShape = new RoundRectangle { CornerRadius = 20 };
        return card;
    }

    /// <summary>A star: filled amber for a favorite, outlined and muted otherwise.</summary>
    private static Label Star(bool on, double size)
    {
        Label star = on ? new FilledIcon() : new Label();
        star.Text = Icons.Star;
        star.FontFamily = DeltaTheme.IconFont;
        star.FontSize = size;
        star.HorizontalOptions = LayoutOptions.Center;
        star.VerticalOptions = LayoutOptions.Center;
        star.TextColor = on ? DeltaTheme.Warning.Dark : DeltaTheme.TextMuted.Dark;
        return star;
    }

    private static string SourceLine(NotebookFact fact)
    {
        var when = fact.Created == DateTimeOffset.MinValue ? "" : $" · {fact.Created.LocalDateTime:MMM d}";
        return (fact.House is not null ? Workspaces.SharedWith(fact.House, "lists") ?? Workspaces.Name(fact.House)
            : fact.TopicId is not null ? "Kept from a chat"
            : fact.SuggestionId is not null ? "You kept this from Delta"
            : fact.SharedFrom is not null ? "Delta noted" : "You added") + when;
    }

    private void FactSheet(NotebookFact fact)
    {
        var editor = TextBox(fact.Text, fact.House is null ? "Something Delta should know about you" : "Something about the house");
        DeltaSheet.ShowContent(close =>
        {
            var actions = new Grid
            {
                ColumnDefinitions = [new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Star)],
                RowDefinitions = [new RowDefinition(GridLength.Auto), new RowDefinition(GridLength.Auto)],
                ColumnSpacing = 8,
                RowSpacing = 8,
            };
            var save = DeltaTheme.SheetButton(Icons.Check, "Save", true, async () =>
            {
                var text = editor.Text?.Trim() ?? "";
                close();
                if (text.Length > 0 && text != fact.Text)
                {
                    await RunAsync(() => fact.House is null ? _delta.UpdateFactAsync(fact.Id, text) : _delta.UpdateHouseFactAsync(fact, text));
                }
            });
            actions.Add(save, 0, 0);
            Grid.SetColumnSpan(save, 2);
            actions.Add(DeltaTheme.SheetButton(Icons.Star, fact.Pinned ? "Unfavorite" : "Favorite", false, async () =>
            {
                close();
                await RunAsync(() => PinAsync(fact));
            }), 0, 1);
            actions.Add(DeltaTheme.SheetButton(Icons.Delete, "Forget", false, async () =>
            {
                close();
                if (await DeltaSheet.ConfirmAsync(fact.House is null ? "Forget this?" : "Forget this for everyone?", fact.Text, "Forget", Icons.Delete))
                {
                    await RunAsync(() => fact.House is null ? _delta.DeleteFactAsync(fact.Id) : _delta.DeleteHouseFactAsync(fact));
                }
            }), 1, 1);
            var sheet = new VerticalStackLayout
            {
                Spacing = 12,
                Children =
                {
                    DeltaSheet.Title(fact.House is not null ? "About the house" : fact.Pinned ? "Favorite fact" : "Fact"),
                    DeltaTheme.Field(editor),
                    new Label { Text = SourceLine(fact) + (fact.Pinned ? " · always in Delta's mind" : " · recalled when relevant"), FontSize = 12, Margin = new Thickness(4, 0) }
                        .Themed(Label.TextColorProperty, DeltaTheme.TextMuted),
                    actions,
                },
            };
            if (fact.House is null)
            {
                if (_house is not null)
                {
                    sheet.Children.Add(DeltaTheme.SheetButton(Icons.Home, "Make it the house's", false, async () =>
                    {
                        close();
                        if (await DeltaSheet.ConfirmAsync("Share this with the house?", $"{fact.Text}\n\nIt leaves About you, and everyone the house's lists are shared with sees it.", "Share", Icons.Home))
                        {
                            await RunAsync(() => _delta.MoveFactToHouseAsync(fact.Id));
                        }
                    }));
                }
                sheet.Children.Add(HistoryPage.Button(this, _delta, "fact", $"{fact.Id}", fact.Text, close: close));
            }
            return sheet;
        });
    }

    private Task AddFactAsync()
    {
        var favorite = false;
        var favLabel = DeltaTheme.SegmentLabel("★ Favorite");
        var otherLabel = DeltaTheme.SegmentLabel("Everything else");
        Border? favTab = null, otherTab = null;
        void Style()
        {
            DeltaTheme.SetSegment(favTab!, favLabel, favorite);
            DeltaTheme.SetSegment(otherTab!, otherLabel, !favorite);
        }
        favTab = DeltaTheme.SegmentTab(favLabel, () => { favorite = true; Style(); });
        otherTab = DeltaTheme.SegmentTab(otherLabel, () => { favorite = false; Style(); });
        Style();
        var entry = TextBox("", _house is null ? "Something Delta should know about you" : "Something Delta should know");
        // About you unless the user says it's the house's: that one others see.
        var forHouse = false;
        var youLabel = DeltaTheme.SegmentLabel("About you");
        var houseLabel = DeltaTheme.SegmentLabel("The house");
        Border? youTab = null, houseTab = null;
        void Whose(bool house)
        {
            forHouse = house;
            DeltaTheme.SetSegment(youTab!, youLabel, !house);
            DeltaTheme.SetSegment(houseTab!, houseLabel, house);
        }
        youTab = DeltaTheme.SegmentTab(youLabel, () => Whose(false));
        houseTab = DeltaTheme.SegmentTab(houseLabel, () => Whose(true));
        Whose(false);
        var whose = DeltaTheme.Segment(youTab, houseTab);
        whose.IsVisible = _house is not null;
        DeltaSheet.ShowContent(close => new VerticalStackLayout
        {
            Spacing = 12,
            Children =
            {
                DeltaSheet.Title(_house is null ? "Add to About you" : "Add a fact"),
                DeltaTheme.Field(entry),
                whose,
                DeltaTheme.Segment(favTab!, otherTab!),
                DeltaTheme.SheetButton(Icons.Add, "Add", true, async () =>
                {
                    var text = entry.Text?.Trim() ?? "";
                    if (text.Length == 0)
                    {
                        entry.Focus();
                        return;
                    }
                    close();
                    await RunAsync(async () =>
                    {
                        if (forHouse)
                        {
                            await _delta.AddHouseFactAsync(_house!, text, favorite);
                            return;
                        }
                        var id = await _delta.AddFactAsync(text);
                        if (favorite && id is { } newId)
                        {
                            await _delta.SetPinnedAsync(newId, true);
                        }
                    });
                    Switch("about");
                }),
            },
        });
        Dispatcher.DispatchDelayed(TimeSpan.FromMilliseconds(250), () => entry.Focus());
        return Task.CompletedTask;
    }

    // ---- Memories ------------------------------------------------------------------------

    private View MemoryCard(NotebookMemory memory)
    {
        var (icon, tone) = CategoryLook(memory.Category);
        var text = new VerticalStackLayout
        {
            Spacing = 2,
            Children =
            {
                new Label { Text = memory.Title, FontSize = 15, FontAttributes = FontAttributes.Bold, LineBreakMode = LineBreakMode.TailTruncation }.Themed(Label.TextColorProperty, DeltaTheme.Text),
                new Label { Text = memory.Started.LocalDateTime.ToString("ddd, MMM d"), FontSize = 12 }.Themed(Label.TextColorProperty, DeltaTheme.TextMuted),
                new Label { Text = memory.Summary, FontSize = 13, MaxLines = 2, LineBreakMode = LineBreakMode.TailTruncation, Margin = new Thickness(0, 2, 0, 0) }
                    .Themed(Label.TextColorProperty, DeltaTheme.TextSecondary),
            },
        };
        var pills = new HorizontalStackLayout { Spacing = 6, Margin = new Thickness(0, 6, 0, 0) };
        if (memory.Facts.Count > 0)
        {
            pills.Children.Add(Pill(Icons.Lightbulb, memory.Facts.Count == 1 ? "1 fact" : $"{memory.Facts.Count} facts"));
        }
        if (memory.OpenItems.Count > 0)
        {
            pills.Children.Add(Pill(Icons.Loops, $"{memory.OpenItems.Count} open"));
        }
        if (pills.Children.Count > 0)
        {
            text.Children.Add(pills);
        }
        var grid = new Grid { ColumnDefinitions = [new ColumnDefinition(GridLength.Auto), new ColumnDefinition(GridLength.Star)], ColumnSpacing = 12 };
        grid.Add(DeltaTheme.Badge(icon, tone, 38), 0, 0);
        grid.Add(text, 1, 0);
        var card = DeltaTheme.Card(grid, () => { MemorySheet(memory); return Task.CompletedTask; });
        card.Padding = new Thickness(14, 12);
        card.StrokeShape = new RoundRectangle { CornerRadius = 20 };
        return card;
    }

    private static View Pill(string icon, string text) => new Border
    {
        Padding = new Thickness(8, 2),
        StrokeThickness = 0,
        StrokeShape = new RoundRectangle { CornerRadius = 10 },
        BackgroundColor = DeltaTheme.ChipFill.Dark,
        Content = new HorizontalStackLayout
        {
            Spacing = 4,
            Children =
            {
                new Label { Text = icon, FontFamily = DeltaTheme.IconFont, FontSize = 13, TextColor = DeltaTheme.ChipInk.Dark, VerticalOptions = LayoutOptions.Center },
                new Label { Text = text, FontSize = 11, FontAttributes = FontAttributes.Bold, TextColor = DeltaTheme.ChipInk.Dark, VerticalOptions = LayoutOptions.Center },
            },
        },
    };

    private void MemorySheet(NotebookMemory memory)
    {
        DeltaSheet.ShowContent(close =>
        {
            var content = new VerticalStackLayout
            {
                Spacing = 10,
                Children =
                {
                    new VerticalStackLayout
                    {
                        Spacing = 2,
                        Children =
                        {
                            new Label { Text = memory.Title, FontSize = 19, FontAttributes = FontAttributes.Bold, LineBreakMode = LineBreakMode.WordWrap }.Themed(Label.TextColorProperty, DeltaTheme.Text),
                            new Label { Text = memory.Started.LocalDateTime.ToString("dddd, MMM d · h:mm tt"), FontSize = 12 }.Themed(Label.TextColorProperty, DeltaTheme.TextMuted),
                        },
                    },
                    new Label { Text = memory.Summary, FontSize = 14, LineBreakMode = LineBreakMode.WordWrap }.Themed(Label.TextColorProperty, DeltaTheme.TextSecondary),
                },
            };
            if (memory.Facts.Count > 0)
            {
                content.Children.Add(DeltaTheme.SectionLabel("Facts"));
                foreach (var fact in memory.Facts)
                {
                    content.Children.Add(FactLine(memory, fact));
                }
            }
            if (memory.OpenItems.Count > 0)
            {
                content.Children.Add(DeltaTheme.SectionLabel("Open"));
                foreach (var item in memory.OpenItems)
                {
                    content.Children.Add(Line(Icons.Open, item, null));
                }
            }
            var actions = new Grid { ColumnDefinitions = [new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Star)], ColumnSpacing = 8, Margin = new Thickness(0, 6, 0, 0) };
            actions.Add(DeltaTheme.SheetButton(Icons.Edit, "Edit", true, () => { close(); EditMemory(memory); return Task.CompletedTask; }), 0, 0);
            actions.Add(DeltaTheme.SheetButton(Icons.Delete, "Forget", false, async () =>
            {
                close();
                if (await DeltaSheet.ConfirmAsync("Forget this chat?", "Delta forgets it, and the conversation it came from is gone for good. What Delta kept of it stays in History until you erase it there.", "Forget", Icons.Delete))
                {
                    await RunAsync(() => _delta.DeleteMemoryAsync(memory.Id));
                }
            }), 1, 0);
            content.Children.Add(actions);
            content.Children.Add(HistoryPage.Button(this, _delta, "memory", $"{memory.Id}", memory.Title, close: close));
            return content;
        });
    }

    /// <summary>A memory's fact, with Keep (adds it to About you) or Kept.</summary>
    private View FactLine(NotebookMemory memory, string fact)
    {
        var kept = _facts.Any(f => f.Text.Equals(fact, StringComparison.OrdinalIgnoreCase));
        var keep = new Label { Text = kept ? "Kept" : "Keep", FontSize = 13, FontAttributes = FontAttributes.Bold, VerticalOptions = LayoutOptions.Center, Padding = new Thickness(10, 6, 2, 6) };
        keep.TextColor = kept ? DeltaTheme.TextMuted.Dark : DeltaTheme.Accent.Dark;
        if (!kept)
        {
            var tap = new TapGestureRecognizer();
            tap.Tapped += async (_, _) =>
            {
                if (keep.Text == "Kept")
                {
                    return;
                }
                keep.Text = "Kept";
                keep.TextColor = DeltaTheme.TextMuted.Dark;
                try
                {
                    await _delta.AddFactAsync(fact, memory.Id);
                    var (facts, _, _, _) = await _delta.GetNotebookAsync(Query.Length > 0 ? Query : null);
                    _facts = facts.ToList();
                    Render();
                }
                catch (Exception)
                {
                    keep.Text = "Keep";
                    keep.TextColor = DeltaTheme.Accent.Dark;
                }
            };
            keep.GestureRecognizers.Add(tap);
        }
        return Line(Icons.Lightbulb, fact, keep);
    }

    private static View Line(string icon, string text, View? trailing)
    {
        var grid = new Grid
        {
            ColumnDefinitions = [new ColumnDefinition(GridLength.Auto), new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Auto)],
            ColumnSpacing = 10,
        };
        grid.Add(new Label { Text = icon, FontFamily = DeltaTheme.IconFont, FontSize = 17, TextColor = DeltaTheme.TextMuted.Dark, VerticalOptions = LayoutOptions.Start, Margin = new Thickness(0, 1, 0, 0) }, 0, 0);
        grid.Add(new Label { Text = text, FontSize = 14, LineBreakMode = LineBreakMode.WordWrap, VerticalOptions = LayoutOptions.Center }.Themed(Label.TextColorProperty, DeltaTheme.Text), 1, 0);
        if (trailing is not null)
        {
            grid.Add(trailing, 2, 0);
        }
        return new Border
        {
            Padding = new Thickness(12, 9),
            StrokeThickness = 0,
            StrokeShape = new RoundRectangle { CornerRadius = 14 },
            BackgroundColor = Color.FromArgb("#222A5A"),
            Content = grid,
        };
    }

    private void EditMemory(NotebookMemory memory)
    {
        Entry TitleEntry() => new Entry { Text = memory.Title, FontSize = 16, FontAttributes = FontAttributes.Bold, BackgroundColor = Colors.Transparent }
            .Themed(Entry.TextColorProperty, DeltaTheme.Text);
        Editor Box(string text, string placeholder) => new Editor { Text = text, Placeholder = placeholder, FontSize = 14, AutoSize = EditorAutoSizeOption.TextChanges, BackgroundColor = Colors.Transparent }
            .Themed(Editor.TextColorProperty, DeltaTheme.Text).Themed(Editor.PlaceholderColorProperty, DeltaTheme.TextMuted);
        var title = TitleEntry();
        var summary = Box(memory.Summary, "Summary");
        summary.MinimumHeightRequest = 72;
        var facts = new PillEditor(memory.Facts, "Add a fact", Icons.Lightbulb);
        var open = new PillEditor(memory.OpenItems, "Add an open item", Icons.Open);
        DeltaSheet.ShowContent(close => new VerticalStackLayout
        {
            Spacing = 10,
            Children =
            {
                DeltaSheet.Title("Edit past chat"),
                DeltaTheme.Field(title),
                DeltaTheme.SectionLabel("Summary"),
                DeltaTheme.Field(summary),
                DeltaTheme.SectionLabel("Facts"),
                facts,
                DeltaTheme.SectionLabel("Open"),
                open,
                DeltaTheme.SheetButton(Icons.Check, "Save", true, async () =>
                {
                    close();
                    await RunAsync(() => _delta.UpdateMemoryAsync(memory with
                    {
                        Title = title.Text?.Trim() is { Length: > 0 } t ? t : memory.Title,
                        Summary = summary.Text?.Trim() ?? "",
                        Facts = facts.Items,
                        OpenItems = open.Items,
                    }));
                }),
            },
        });
    }

    /// <summary>A multi-line text box (about three lines to start; grows as you type; Enter is a new line).</summary>
    private static Editor TextBox(string text, string placeholder) => new Editor
    {
        Text = text,
        Placeholder = placeholder,
        FontSize = 16,
        AutoSize = EditorAutoSizeOption.TextChanges,
        MinimumHeightRequest = 96,
        BackgroundColor = Colors.Transparent,
        MaxLength = 500,
    }.Themed(Editor.TextColorProperty, DeltaTheme.Text).Themed(Editor.PlaceholderColorProperty, DeltaTheme.TextMuted);

    /// <summary>The icon for what a memory was about.</summary>
    private static (string Icon, Tone Tone) CategoryLook(string? category) => category switch
    {
        "schedule" => (Icons.Event, DeltaTheme.Blue),
        "weather" => (Icons.Today, DeltaTheme.Amber),
        "travel" => (Icons.Flight, DeltaTheme.Purple),
        "email" => (Icons.Mail, DeltaTheme.Amber),
        "messages" => (Icons.Sms, DeltaTheme.Teal),
        "people" => (Icons.People, DeltaTheme.Pink),
        "home" => (Icons.Home, DeltaTheme.Green),
        "shopping" => (Icons.Shopping, DeltaTheme.Pink),
        "food" => (Icons.Restaurant, DeltaTheme.Amber),
        "health" => (Icons.Health, DeltaTheme.Green),
        "work" => (Icons.Work, DeltaTheme.Blue),
        "money" => (Icons.Money, DeltaTheme.Green),
        "media" => (Icons.Movie, DeltaTheme.Purple),
        "tech" => (Icons.Devices, DeltaTheme.Blue),
        "places" => (Icons.Place, DeltaTheme.Teal),
        "reminders" => (Icons.Alarm, DeltaTheme.Amber),
        "photos" => (Icons.Camera, DeltaTheme.Teal),
        _ => (Icons.Lightbulb, DeltaTheme.Blue),
    };

    private async Task RunAsync(Func<Task> action)
    {
        try
        {
            await action();
            await LoadAsync();
        }
        catch (Exception ex)
        {
            await DisplayAlert("Couldn't save", ex.Message, "OK");
        }
    }
}

/// <summary>
/// A list edited as pills: ✕ removes one, tapping one puts it in the box below to edit (✓ saves it),
/// typing in the box and + (or Enter) adds one.
/// </summary>
internal sealed class PillEditor : VerticalStackLayout
{
    private readonly List<string> _items;
    private readonly FlexLayout _pills = new() { Wrap = Microsoft.Maui.Layouts.FlexWrap.Wrap };
    private readonly Entry _entry;
    private readonly Label _actionIcon;
    private readonly string _icon;
    private int? _editing;

    public PillEditor(IEnumerable<string> items, string placeholder, string icon)
    {
        _items = items.ToList();
        _icon = icon;
        Spacing = 8;
        _entry = new Entry { Placeholder = placeholder, FontSize = 15, BackgroundColor = Colors.Transparent, ReturnType = ReturnType.Done, VerticalOptions = LayoutOptions.Center }
            .Themed(Entry.TextColorProperty, DeltaTheme.Text).Themed(Entry.PlaceholderColorProperty, DeltaTheme.TextMuted);
        _entry.Completed += (_, _) => Commit();
        _actionIcon = new Label { Text = Icons.Add, FontFamily = DeltaTheme.IconFont, FontSize = 22, TextColor = DeltaTheme.ActionInk.Dark,
            HorizontalOptions = LayoutOptions.Center, VerticalOptions = LayoutOptions.Center };
        var action = new Border
        {
            WidthRequest = 40,
            HeightRequest = 40,
            StrokeThickness = 1,
            Stroke = DeltaTheme.TopLight(0.45f),
            StrokeShape = new RoundRectangle { CornerRadius = 14 },
            BackgroundColor = DeltaTheme.Action.Dark,
            VerticalOptions = LayoutOptions.Center,
            Content = _actionIcon,
        };
        var tap = new TapGestureRecognizer();
        tap.Tapped += (_, _) => Commit();
        action.GestureRecognizers.Add(tap);
        var row = new Grid { ColumnDefinitions = [new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Auto)], ColumnSpacing = 8 };
        row.Add(DeltaTheme.Field(_entry), 0, 0);
        row.Add(action, 1, 0);
        Children.Add(_pills);
        Children.Add(row);
        Render();
    }

    public List<string> Items
    {
        get
        {
            Commit();  // something typed but not added yet still counts
            return _items.ToList();
        }
    }

    private void Commit()
    {
        var text = _entry.Text?.Trim() ?? "";
        if (text.Length > 0)
        {
            if (_editing is { } i && i < _items.Count)
            {
                _items[i] = text;
            }
            else
            {
                _items.Add(text);
            }
        }
        _editing = null;
        _entry.Text = "";
        _actionIcon.Text = Icons.Add;
        Render();
    }

    private void Render()
    {
        _pills.Children.Clear();
        for (var i = 0; i < _items.Count; i++)
        {
            _pills.Children.Add(Pill(i));
        }
        _pills.IsVisible = _items.Count > 0;
    }

    private View Pill(int index)
    {
        var editing = _editing == index;
        var text = new Label { Text = _items[index], FontSize = 13, FontAttributes = FontAttributes.Bold, LineBreakMode = LineBreakMode.WordWrap, VerticalOptions = LayoutOptions.Center,
            TextColor = editing ? DeltaTheme.ActionInk.Dark : DeltaTheme.ChipInk.Dark };
        var remove = new Label { Text = Icons.Close, FontFamily = DeltaTheme.IconFont, FontSize = 16, VerticalOptions = LayoutOptions.Center, Padding = new Thickness(6, 4, 0, 4),
            TextColor = editing ? DeltaTheme.ActionInk.Dark : DeltaTheme.TextMuted.Dark };
        var grid = new Grid { ColumnDefinitions = [new ColumnDefinition(GridLength.Auto), new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Auto)], ColumnSpacing = 6 };
        grid.Add(new Label { Text = _icon, FontFamily = DeltaTheme.IconFont, FontSize = 15, VerticalOptions = LayoutOptions.Center,
            TextColor = editing ? DeltaTheme.ActionInk.Dark : DeltaTheme.ChipInk.Dark }, 0, 0);
        grid.Add(text, 1, 0);
        grid.Add(remove, 2, 0);
        var pill = new Border
        {
            Padding = new Thickness(12, 6, 8, 6),
            Margin = new Thickness(0, 0, 8, 8),
            StrokeThickness = 1,
            Stroke = DeltaTheme.TopLight(editing ? 0.45f : 0.07f),
            StrokeShape = new RoundRectangle { CornerRadius = 16 },
            Shadow = new Shadow { Brush = Colors.Black, Opacity = 0.3f, Radius = 10, Offset = new Point(0, 4) },
            BackgroundColor = editing ? DeltaTheme.Action.Dark : DeltaTheme.ChipFill.Dark,
            Content = grid,
        };
        var edit = new TapGestureRecognizer();
        edit.Tapped += (_, _) =>
        {
            _editing = index;
            _entry.Text = _items[index];
            _actionIcon.Text = Icons.Check;
            Render();
            _entry.Focus();
        };
        text.GestureRecognizers.Add(edit);
        var drop = new TapGestureRecognizer();
        drop.Tapped += (_, _) =>
        {
            _items.RemoveAt(index);
            if (_editing == index)
            {
                _editing = null;
                _entry.Text = "";
                _actionIcon.Text = Icons.Add;
            }
            else if (_editing > index)
            {
                _editing--;
            }
            Render();
        };
        remove.GestureRecognizers.Add(drop);
        return pill;
    }
}
