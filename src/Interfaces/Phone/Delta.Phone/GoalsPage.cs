using System.Text.Json.Nodes;
using Delta.Phone.Assistant;

namespace Delta.Phone;

/// <summary>
/// Goals: what you're working toward, how each is going this week, and "Right now", Delta's picture of your life this week.
/// Tap a goal for its details, milestones and links (<see cref="GoalPage"/>); tap a part of "Right now" to change it: Delta
/// leaves what you change alone until you let it update it again. The same as the website's Goals page.
/// </summary>
public sealed class GoalsPage : ContentPage
{
    private static readonly (string Key, string Title)[] Filters = [.. GoalForm.Statuses, ("", "All")];

    private static readonly (string Key, string Title, string Hint)[] ProfileFields =
    [
        ("activePriorities", "Active priorities", "What matters most right now."),
        ("currentLoad", "Current load", "How full things are: work, family, energy."),
        ("decisionHeuristics", "How you decide", "Rules of thumb Delta should follow when it chooses for you."),
        ("communicationPreferences", "How you like to be told things", "Length, tone, when to interrupt."),
    ];

    private readonly DeltaClient _delta;
    private readonly FlexLayout _filters = new() { Wrap = Microsoft.Maui.Layouts.FlexWrap.Wrap };
    private readonly VerticalStackLayout _goals = new() { Spacing = 10 };
    private readonly VerticalStackLayout _profile = new() { Spacing = 10 };
    private string _filter = "active";
    private int _loading;

    public GoalsPage(DeltaClient delta)
    {
        _delta = delta;
        Title = "Goals";
        this.Styled();
        ToolbarItems.Add(new ToolbarItem("New goal", null, NewGoal) { IconImageSource = DeltaTheme.IconSource(Icons.Add, 24) });

        _goals.Children.Add(new LoadingView());
        var refresh = new RefreshView
        {
            Content = new ScrollView
            {
                Content = new VerticalStackLayout { Padding = new Thickness(16, 8, 16, 40), Spacing = 10, Children = { _filters, _goals, _profile } },
            },
        };
        refresh.Refreshing += async (_, _) =>
        {
            await LoadAsync();
            refresh.IsRefreshing = false;
        };
        Content = refresh;
        DrawFilters();
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        await LoadAsync();
    }

    private Task LoadAsync() => Task.WhenAll(LoadGoalsAsync(), LoadProfileAsync());

    // ---- goals ----------------------------------------------------------------------------

    private void DrawFilters()
    {
        _filters.Children.Clear();
        foreach (var (key, title) in Filters)
        {
            var on = key == _filter;
            var chip = DeltaTheme.Chip(title, on ? DeltaTheme.ChipOn : DeltaTheme.ChipFill, on ? DeltaTheme.ChipOnInk : DeltaTheme.ChipInk);
            chip.Margin = new Thickness(0, 0, 8, 8);
            chip.Padding = new Thickness(14, 8);
            GoalUi.OnTap(chip, async () =>
            {
                _filter = key;
                DrawFilters();
                await LoadGoalsAsync();
            });
            _filters.Children.Add(chip);
        }
    }

    private async Task LoadGoalsAsync()
    {
        var mine = ++_loading;
        JsonObject data;
        try
        {
            data = await _delta.GetGoalsAsync(_filter);
        }
        catch (Exception ex)
        {
            if (mine == _loading)
            {
                _goals.Children.Clear();
                _goals.Children.Add(TripUi.Note($"Couldn't load your goals: {ex.Message}"));
            }
            return;
        }
        if (mine != _loading)
        {
            return;  // another filter was chosen since
        }
        _goals.Children.Clear();
        if (_delta.LastSavedAt is { } saved)
        {
            _goals.Children.Add(TripUi.Note($"Delta can't be reached: these are your goals from {saved.LocalDateTime:ddd h:mm tt}."));
        }
        var goals = GoalForm.Items(data["goals"]);
        var review = GoalForm.Items(data["review"]).ToDictionary(r => (long?)r["goalId"] ?? 0);
        if (goals.Count == 0)
        {
            _goals.Children.Add(TripUi.Note(_filter == "active"
                ? "No goals yet. Add one with +, or tell Delta (\"I want to run a half marathon in April\"). It keeps track of the milestones and checks in each week."
                : "Nothing here."));
        }
        foreach (var goal in goals)
        {
            var id = (long?)goal["id"] ?? 0;
            _goals.Children.Add(GoalCard(goal, review.GetValueOrDefault(id), GoalSharing.Seen(data, id)));
        }
        if (GoalSharing.Theirs(data) is { Count: > 0 } theirs)
        {
            _goals.Children.Add(DeltaTheme.SectionLabel("Shared with you"));
            theirs.ForEach(g => _goals.Children.Add(GoalShareUi.Theirs(_delta, g, LoadGoalsAsync)));
        }
    }

    private View GoalCard(JsonObject goal, JsonObject? review, string? seen)
    {
        var today = DateOnly.FromDateTime(DateTime.Today);
        var stack = new VerticalStackLayout { Spacing = 4 };
        var head = new Grid { ColumnDefinitions = [new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Auto)], ColumnSpacing = 8 };
        head.Add(DeltaTheme.Body((string?)goal["title"] ?? "", 16).Apply(l => l.FontAttributes = FontAttributes.Bold), 0, 0);
        var status = (string?)goal["status"];
        if (status != "active")
        {
            head.Add(DeltaTheme.Chip(GoalForm.TitleOf(GoalForm.Statuses, status), DeltaTheme.ChipFill, DeltaTheme.ChipInk), 1, 0);
        }
        else if ((string?)goal["priority"] is { } priority and not "normal")
        {
            var high = priority == "high";
            head.Add(DeltaTheme.Chip(GoalForm.TitleOf(GoalForm.Priorities, priority), high ? DeltaTheme.WarningSoft : DeltaTheme.ChipFill,
                high ? DeltaTheme.Warning : DeltaTheme.ChipInk), 1, 0);
        }
        stack.Children.Add(head);
        if ((string?)goal["why"] is { Length: > 0 } why)
        {
            stack.Children.Add(DeltaTheme.Secondary(why));
        }
        if (GoalForm.Day(goal["targetDate"]) is { } target)
        {
            stack.Children.Add(DeltaTheme.Secondary($"By {GoalForm.Words(target, today)} ({GoalForm.HowFar(target, today)})"));
        }
        var (done, total) = GoalForm.Progress(goal);
        if (total > 0)
        {
            var bar = new Grid { ColumnDefinitions = [new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Auto)], ColumnSpacing = 10, Margin = new Thickness(0, 4) };
            bar.Add(new ProgressBar { Progress = (double)done / total, ProgressColor = DeltaTheme.Success.Dark, VerticalOptions = LayoutOptions.Center }, 0, 0);
            bar.Add(DeltaTheme.Secondary($"{done}/{total}"), 1, 0);
            stack.Children.Add(bar);
        }
        if (review is not null)
        {
            foreach (var late in GoalForm.Items(review["overdue"]))
            {
                stack.Children.Add(DeltaTheme.Secondary($"{(string?)late["title"]} was due {(GoalForm.Day(late["due"]) is { } was ? GoalForm.Words(was, today) : "")}")
                    .Themed(Label.TextColorProperty, DeltaTheme.Warning));
            }
            if (review["next"] is JsonObject next)
            {
                stack.Children.Add(DeltaTheme.Secondary($"Next: {(string?)next["title"]}{(GoalForm.Day(next["due"]) is { } by ? $", by {GoalForm.Words(by, today)}" : "")}"));
            }
            if ((bool?)review["stalled"] == true)
            {
                stack.Children.Add(DeltaTheme.Secondary("No change in two weeks"));
            }
        }
        if (seen is not null)
        {
            stack.Children.Add(DeltaTheme.Secondary(seen));
        }
        return DeltaTheme.Card(stack, () => Navigation.PushAsync(new GoalPage(_delta, goal)));
    }

    private void NewGoal()
    {
        var title = new Entry { Placeholder = "Run a half marathon", FontSize = 16, MaxLength = 200 };
        var why = GoalUi.TextBox("", "Why it matters (optional)", 1000);
        var target = new DateField("Target date");
        // Chips, not a ChoiceField: that opens a sheet of its own, over this one.
        var priority = "normal";
        var chips = new FlexLayout { Wrap = Microsoft.Maui.Layouts.FlexWrap.Wrap };
        void DrawPriorities()
        {
            chips.Children.Clear();
            foreach (var (key, name) in GoalForm.Priorities)
            {
                var on = key == priority;
                var chip = DeltaTheme.Chip($"{name} priority", on ? DeltaTheme.ChipOn : DeltaTheme.ChipFill, on ? DeltaTheme.ChipOnInk : DeltaTheme.ChipInk);
                chip.Margin = new Thickness(0, 0, 8, 8);
                chip.Padding = new Thickness(12, 8);
                GoalUi.OnTap(chip, () =>
                {
                    priority = key;
                    DrawPriorities();
                    return Task.CompletedTask;
                });
                chips.Children.Add(chip);
            }
        }
        DrawPriorities();
        DeltaSheet.ShowContent(close => new VerticalStackLayout
        {
            Spacing = 12,
            Children =
            {
                DeltaSheet.Title("New goal"), DeltaTheme.Field(title), DeltaTheme.Field(why), target, chips,
                DeltaTheme.SheetButton(Icons.Check, "Add goal", true, async () =>
                {
                    if (string.IsNullOrWhiteSpace(title.Text))
                    {
                        title.Focus();
                        return;
                    }
                    JsonObject? made = null;
                    if (!await GoalUi.TryAsync("Couldn't add it", async () => made = await _delta.AddGoalAsync(new JsonObject
                    {
                        ["title"] = title.Text.Trim(), ["why"] = why.Text?.Trim() ?? "", ["targetDate"] = GoalForm.Iso(target.Day), ["priority"] = priority,
                    })))
                    {
                        return;  // the sheet stays, with what was typed
                    }
                    close();
                    await Navigation.PushAsync(new GoalPage(_delta, made!));
                }),
            },
        });
    }

    // ---- right now --------------------------------------------------------------------------

    private async Task LoadProfileAsync()
    {
        try
        {
            Render(await _delta.GetLifeProfileAsync());
        }
        catch (Exception ex)
        {
            _profile.Children.Clear();
            _profile.Children.Add(TripUi.Note($"Couldn't load \"Right now\": {ex.Message}"));
        }
    }

    private void Render(JsonObject profile)
    {
        _profile.Children.Clear();
        _profile.Children.Add(DeltaTheme.SectionLabel("Right now"));
        _profile.Children.Add(DeltaTheme.Secondary(DateTimeOffset.TryParse((string?)profile["refreshed"], out var at)
            ? $"Delta's picture of your life this week, from {at.LocalDateTime:ddd, MMM d}. Change anything: what you change, it leaves alone."
            : "Delta's picture of your life this week. It writes this from what it learns; you can fill it in yourself."));
        var yours = (profile["userEditedFields"] as JsonArray ?? []).Select(f => (string?)f).ToHashSet();
        var stack = new VerticalStackLayout { Spacing = 0 };
        foreach (var (key, title, hint) in ProfileFields)
        {
            if (stack.Children.Count > 0)
            {
                stack.Children.Add(DeltaTheme.Divider());
            }
            var text = (string?)profile[key] ?? "";
            var row = new VerticalStackLayout { Spacing = 2, Padding = new Thickness(0, 12) };
            var head = new Grid { ColumnDefinitions = [new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Auto)], ColumnSpacing = 8 };
            head.Add(DeltaTheme.Secondary(title), 0, 0);
            if (yours.Contains(key))
            {
                head.Add(DeltaTheme.Chip("Changed by you", DeltaTheme.WarningSoft, DeltaTheme.Warning), 1, 0);
            }
            row.Children.Add(head);
            row.Children.Add(text.Length > 0 ? DeltaTheme.Body(text) : DeltaTheme.Body(hint).Themed(Label.TextColorProperty, DeltaTheme.TextMuted));
            GoalUi.OnTap(row, () =>
            {
                EditProfile(key, title, hint, text, yours.Contains(key));
                return Task.CompletedTask;
            });
            stack.Children.Add(row);
        }
        _profile.Children.Add(DeltaTheme.Card(stack));
        var again = new DeltaButton("Refresh now", false, Icons.Refresh);
        again.Clicked += async (_, _) =>
        {
            again.IsEnabled = false;
            await GoalUi.TryAsync("Couldn't refresh it", async () => Render(await _delta.RefreshLifeProfileAsync()));
            again.IsEnabled = true;
        };
        _profile.Children.Add(again);
        _profile.Children.Add(DeltaTheme.SheetButton(Icons.History, "History", false,
            () => Navigation.PushAsync(new HistoryPage(_delta, new ChangeFilter(Kind: "lifeProfile", Item: "1", Place: ""), "Right now"))));
    }

    private void EditProfile(string key, string title, string hint, string text, bool yours)
    {
        var box = GoalUi.TextBox(text, hint, 600);
        DeltaSheet.ShowContent(close =>
        {
            async Task Do(Func<Task<JsonObject>> change)
            {
                if (await GoalUi.TryAsync("Couldn't save it", async () => Render(await change())))
                {
                    close();
                }
            }
            var stack = new VerticalStackLayout { Spacing = 12, Children = { DeltaSheet.Title(title), DeltaTheme.Field(box) } };
            stack.Children.Add(DeltaTheme.SheetButton(Icons.Check, "Save", true, async () =>
            {
                var now = box.Text?.Trim() ?? "";
                if (now == text)
                {
                    close();
                    return;
                }
                await Do(() => _delta.SetLifeProfileAsync(key, now));
            }));
            if (yours)
            {
                stack.Children.Add(DeltaTheme.SheetButton(Icons.Undo, "Let Delta update it", false, () => Do(() => _delta.ReleaseLifeProfileAsync(key))));
            }
            return stack;
        });
    }
}

/// <summary>
/// One goal: its details, milestones (tap the circle when one's done) and the things linked to it. The details are drawn once
/// and saved with Save, so ticking a milestone never loses what you're typing; milestones and links save as you tap.
/// </summary>
public sealed class GoalPage : ContentPage, IKeepsTyping
{
    private readonly DeltaClient _delta;
    private readonly long _id;
    private readonly VerticalStackLayout _milestones = new() { Spacing = 10 };
    private readonly VerticalStackLayout _links = new() { Spacing = 10 };

    /// <summary>Sharing it at home, while there's someone to share with.</summary>
    private readonly VerticalStackLayout _share = new();
    private readonly Entry _step = new() { Placeholder = "Add a milestone", FontSize = 16, MaxLength = 200, ReturnType = ReturnType.Done };
    private JsonObject _goal;

    /// <summary>The goal as the details were filled in from: what counts as changed is judged against this, not a later answer.</summary>
    private JsonObject _shown;

    /// <summary>Its history, while that's open: what's put back or erased there changes what's shown here.</summary>
    private HistoryPage? _history;

    /// <summary>Whether the details were changed and not saved.</summary>
    private Func<bool> _unsaved = () => false;

    public bool Unsaved => _unsaved();

    public GoalPage(DeltaClient delta, JsonObject goal)
    {
        _delta = delta;
        _goal = _shown = goal;
        _id = (long?)goal["id"] ?? 0;
        Title = "Goal";
        this.Styled();

        var title = new Entry { Text = (string?)goal["title"], Placeholder = "What is it?", FontSize = 16, MaxLength = 200 };
        var why = GoalUi.TextBox((string?)goal["why"] ?? "", "", 1000);
        var target = new DateField("Target date") { Day = GoalForm.Day(goal["targetDate"]) };
        var priority = GoalUi.Choice("Priority", GoalForm.Priorities, (string?)goal["priority"]);
        var status = GoalUi.Choice("Status", GoalForm.Statuses, (string?)goal["status"]);
        var notes = GoalUi.TextBox((string?)goal["notes"] ?? "", "Anything else Delta should keep in mind", 4000);
        var choices = new Grid { ColumnDefinitions = [new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Star)], ColumnSpacing = 8 };
        choices.Add(priority, 0, 0);
        choices.Add(status, 1, 0);
        JsonObject Changes() => GoalForm.Changes(_shown, title.Text ?? "", why.Text ?? "", target.Day, GoalForm.Priorities[priority.SelectedIndex].Key,
            GoalForm.Statuses[status.SelectedIndex].Key, notes.Text ?? "");
        _unsaved = () => Changes().Count > 0;
        var saved = DeltaTheme.Status();
        var save = DeltaTheme.SheetButton(Icons.Check, "Save", true, async () =>
        {
            if (string.IsNullOrWhiteSpace(title.Text))
            {
                title.Focus();
                return;
            }
            var changes = Changes();
            if (changes.Count == 0)
            {
                saved.Text = "Nothing to save.";
                return;
            }
            saved.Text = "";
            await DoAsync("Couldn't save it", () => _delta.ChangeGoalAsync(_id, changes), () =>
            {
                var now = (JsonObject)_shown.DeepClone();
                foreach (var (key, value) in changes)
                {
                    now[key] = value?.DeepClone();
                }
                _shown = now;
                saved.Text = "Saved.";
            });
        });

        var addRow = new Grid { ColumnDefinitions = [new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Auto)], ColumnSpacing = 10 };
        addRow.Add(DeltaTheme.Field(_step), 0, 0);
        addRow.Add(DeltaTheme.ActionButton(Icons.Add, AddStepAsync, 48), 1, 0);
        _step.Completed += async (_, _) => await AddStepAsync();

        Content = new ScrollView
        {
            Content = new VerticalStackLayout
            {
                Padding = new Thickness(16, 8, 16, 40),
                Spacing = 10,
                Children =
                {
                    DeltaTheme.Secondary("Goal"), DeltaTheme.Field(title), DeltaTheme.Secondary("Why it matters"), DeltaTheme.Field(why), target, choices,
                    DeltaTheme.Secondary("Notes"), DeltaTheme.Field(notes), save, saved,
                    DeltaTheme.SectionLabel("Milestones"), _milestones, addRow,
                    DeltaTheme.SectionLabel("Linked"), _links,
                    DeltaTheme.SheetButton(Icons.Add, "Link something", false, () =>
                    {
                        PickLink();
                        return Task.CompletedTask;
                    }),
                    _share,
                    DeltaTheme.SheetButton(Icons.History, "History", false,
                        () => Navigation.PushAsync(_history = new HistoryPage(_delta, new ChangeFilter(Kind: "goal", Item: $"{_id}", Place: ""), (string?)_goal["title"] ?? ""))),
                    DeltaTheme.SheetButton(Icons.Delete, "Delete goal", false, DeleteAsync),
                },
            },
        };
        RenderItems();
    }

    /// <summary>Back from its history: when that changed it, this screen starts again from the goal as it is now.</summary>
    protected override async void OnAppearing()
    {
        base.OnAppearing();
        var changed = _history?.Changed == true;
        _history = null;
        if (!changed)
        {
            await LoadShareAsync();
            return;
        }
        JsonObject? now = null;
        if (!await GoalUi.TryAsync("Couldn't read it again", async () =>
                now = GoalForm.Items((await _delta.GetGoalsAsync(""))["goals"]).FirstOrDefault(g => (long?)g["id"] == _id)))
        {
            return;
        }
        _unsaved = () => false;
        if (now is not null)
        {
            Navigation.InsertPageBefore(new GoalPage(_delta, now), this);
        }
        await Navigation.PopAsync(now is null);  // erased, or its adding undone: back to the list
    }

    private async Task LoadShareAsync()
    {
        var state = await _delta.GetGoalShareAsync(_id);
        _share.Children.Clear();
        if (state is not null && GoalSharing.With(state).Count > 0)
        {
            _share.Children.Add(GoalShareUi.Button(_delta, _id, state, LoadShareAsync));
        }
    }

    /// <summary>A change that answers with the goal as it is now; only the milestones and links are drawn again.</summary>
    private async Task DoAsync(string failed, Func<Task<JsonObject>> change, System.Action? then = null)
    {
        if (await GoalUi.TryAsync(failed, async () => _goal = await change()))
        {
            RenderItems();
            then?.Invoke();
        }
    }

    private void RenderItems()
    {
        _milestones.Children.Clear();
        var steps = GoalForm.Milestones(_goal);
        if (steps.Count == 0)
        {
            _milestones.Children.Add(TripUi.Note("None yet. Break it into steps Delta can check on."));
        }
        else
        {
            var stack = new VerticalStackLayout { Spacing = 0 };
            foreach (var step in steps)
            {
                if (stack.Children.Count > 0)
                {
                    stack.Children.Add(DeltaTheme.Divider());
                }
                stack.Children.Add(StepRow(step));
            }
            var card = DeltaTheme.Card(stack);
            card.Padding = new Thickness(8, 4, 12, 4);
            _milestones.Children.Add(card);
        }

        _links.Children.Clear();
        foreach (var link in GoalForm.Items(_goal["links"]))
        {
            var gid = (string?)link["targetGid"];
            var target = GoalForm.LinkOf(gid);
            var label = (string?)link["label"] is { Length: > 0 } text ? text : gid ?? "";
            _links.Children.Add(DeltaTheme.Card(DeltaTheme.Row(Icons.OpenInNew, label, null,
                DeltaTheme.IconButton(Icons.Close, () => DoAsync("Couldn't unlink it", () => _delta.UnlinkGoalAsync(_id, (long?)link["id"] ?? 0))),
                target is null ? null : () => SourceLinks.OpenAsync(target))));
        }
    }

    // ---- milestones ---------------------------------------------------------------------------

    private View StepRow(JsonObject step)
    {
        var today = DateOnly.FromDateTime(DateTime.Today);
        var id = (long?)step["id"] ?? 0;
        var title = (string?)step["title"] ?? "";
        var status = (string?)step["status"];
        var due = GoalForm.Day(step["due"]);
        var late = status == "open" && due < today;
        var sub = string.Join(" · ", new[]
        {
            due is { } d ? $"{(late ? "was due" : "due")} {GoalForm.Words(d, today)}" : null,
            status is "done" or "skipped" ? status : null,
        }.OfType<string>());

        var check = DeltaTheme.IconButton(status == "done" ? Icons.Check : Icons.Open,
            () => DoAsync("Couldn't save that", () => _delta.SetMilestoneAsync(_id, id, status == "done" ? "open" : "done")));
        SemanticProperties.SetDescription(check, status == "done" ? $"Not done: {title}" : $"Done: {title}");
        var text = new VerticalStackLayout { Spacing = 1, VerticalOptions = LayoutOptions.Center, Padding = new Thickness(0, 10) };
        text.Children.Add(DeltaTheme.Body(title).Themed(Label.TextColorProperty, status == "open" ? DeltaTheme.Text : DeltaTheme.TextSecondary));
        if (sub.Length > 0)
        {
            text.Children.Add(DeltaTheme.Secondary(sub).Themed(Label.TextColorProperty, late ? DeltaTheme.Warning : DeltaTheme.TextSecondary));
        }
        GoalUi.OnTap(text, () =>
        {
            OpenStep(step);
            return Task.CompletedTask;
        });
        var grid = new Grid { ColumnDefinitions = [new ColumnDefinition(GridLength.Auto), new ColumnDefinition(GridLength.Star)], ColumnSpacing = 6 };
        grid.Add(check, 0, 0);
        grid.Add(text, 1, 0);
        return grid;
    }

    private async Task AddStepAsync()
    {
        var text = _step.Text?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            _step.Focus();
            return;
        }
        await DoAsync("Couldn't add it", () => _delta.AddMilestoneAsync(_id, text), () => _step.Text = "");
    }

    private void OpenStep(JsonObject step)
    {
        var id = (long?)step["id"] ?? 0;
        var was = (string?)step["title"] ?? "";
        var skipped = (string?)step["status"] == "skipped";
        var title = new Entry { Text = was, FontSize = 16, MaxLength = 200 };
        var due = new DateField("Due") { Day = GoalForm.Day(step["due"]) };
        DeltaSheet.ShowContent(close => new VerticalStackLayout
        {
            Spacing = 12,
            Children =
            {
                DeltaSheet.Title("Milestone"), DeltaTheme.Field(title), due,
                DeltaTheme.SheetButton(Icons.Check, "Save", true, async () =>
                {
                    if (string.IsNullOrWhiteSpace(title.Text))
                    {
                        title.Focus();
                        return;
                    }
                    await DoAsync("Couldn't save it", () => _delta.ChangeMilestoneAsync(_id, id, title.Text.Trim(), GoalForm.Iso(due.Day)), close);
                }),
                DeltaTheme.SheetButton(skipped ? Icons.Undo : Icons.Snooze, skipped ? "Bring it back" : "Skip it", false,
                    () => DoAsync("Couldn't save that", () => _delta.SetMilestoneAsync(_id, id, skipped ? "open" : "skipped"), close)),
                DeltaTheme.SheetButton(Icons.Delete, "Delete", false, async () =>
                {
                    close();
                    if (await DeltaSheet.ConfirmAsync($"Delete \"{was}\"?", "You can bring it back from the goal's history. To keep it in view, skip it instead.", "Delete", Icons.Delete))
                    {
                        await DoAsync("Couldn't delete it", () => _delta.DeleteMilestoneAsync(_id, id));
                    }
                }),
            },
        });
    }

    // ---- links ------------------------------------------------------------------------------

    private void PickLink()
    {
        var taken = GoalForm.Items(_goal["links"]).Select(l => (string?)l["targetGid"]).ToHashSet();
        var search = new Entry { Placeholder = "Search to-dos, notes, bookings, people", FontSize = 16, ReturnType = ReturnType.Search };
        var list = new VerticalStackLayout { Spacing = 0 };
        var latest = 0;
        DeltaSheet.ShowContent(close =>
        {
            async Task LookAsync()
            {
                var mine = ++latest;
                await Task.Delay(250);  // still typing
                if (mine != latest)
                {
                    return;
                }
                List<JsonObject> found = [];
                string? failed = null;
                try
                {
                    found = [.. GoalForm.Items(await _delta.SearchItemsAsync(search.Text?.Trim() ?? "")).Where(i => !taken.Contains((string?)i["gid"]))];
                }
                catch (Exception ex)
                {
                    failed = $"Couldn't search: {ex.Message}";
                }
                if (mine != latest)
                {
                    return;
                }
                list.Children.Clear();
                if (found.Count == 0)
                {
                    list.Children.Add(TripUi.Note(failed ?? "Nothing matches."));
                }
                foreach (var item in found)
                {
                    var name = (string?)item["title"] ?? "";
                    var sub = string.Join(" · ", new[] { (string?)item["sub"], Workspaces.Name((string?)item["owner"] ?? "personal") }.Where(s => !string.IsNullOrEmpty(s)));
                    list.Children.Add(DeltaTheme.Row(KindIcon((string?)item["kind"]), name, sub, null,
                        () => DoAsync("Couldn't link it", () => _delta.LinkGoalAsync(_id, (string?)item["gid"] ?? "", name), close)));
                }
            }
            search.TextChanged += async (_, _) => await LookAsync();
            _ = LookAsync();
            return new VerticalStackLayout
            {
                Spacing = 12,
                Children = { DeltaSheet.Title("Link something"), DeltaTheme.Field(search), new ScrollView { HeightRequest = 320, Content = list } },
            };
        });
    }

    private static string KindIcon(string? kind) => kind switch
    {
        "loop" => Icons.Loops, "note" => Icons.Note, "booking" => Icons.Trips, "person" => Icons.Person, "package" => Icons.Shipping, _ => Icons.Info,
    };

    private async Task DeleteAsync()
    {
        if (await DeltaSheet.ConfirmAsync($"Delete \"{(string?)_goal["title"]}\"?",
                "Its milestones and links go with it. You can bring it back from History. To keep it in view instead, set it to Dropped or Done.", "Delete", Icons.Delete)
            && await GoalUi.TryAsync("Couldn't delete it", () => _delta.DeleteGoalAsync(_id)))
        {
            _unsaved = () => false;
            await Navigation.PopAsync();
        }
    }
}

/// <summary>A date that may be empty: tap to pick one, the cross to take it away.</summary>
public sealed class DateField : ContentView
{
    private readonly string _title;
    private readonly Label _value = new() { FontSize = 16, VerticalOptions = LayoutOptions.Center };
    private readonly View _clear;
    private DateOnly? _day;

    public DateField(string title)
    {
        _title = title;
        _clear = DeltaTheme.IconButton(Icons.Close, () =>
        {
            Day = null;
            return Task.CompletedTask;
        });
        SemanticProperties.SetDescription(_clear, $"No {title.ToLowerInvariant()}");
        var row = new Grid { ColumnDefinitions = [new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Auto)], MinimumHeightRequest = 44 };
        row.Add(_value, 0, 0);
        row.Add(_clear, 1, 0);
        GoalUi.OnTap(_value, async () =>
        {
            if (await DeltaSheet.PickDateAsync((_day ?? DateOnly.FromDateTime(DateTime.Today)).ToDateTime(TimeOnly.MinValue),
                    Earliest?.ToDateTime(TimeOnly.MinValue), Latest?.ToDateTime(TimeOnly.MinValue)) is { } picked)
            {
                Day = DateOnly.FromDateTime(picked);
            }
        });
        Content = DeltaTheme.Field(row);
        Show();
    }

    /// <summary>The first and last day that can be picked (null: any).</summary>
    public DateOnly? Earliest { get; init; }

    public DateOnly? Latest { get; init; }

    /// <summary>The user picked a day or took it away.</summary>
    public event EventHandler? Changed;

    public DateOnly? Day
    {
        get => _day;
        set
        {
            _day = value;
            Show();
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    private void Show()
    {
        _value.Text = _day is { } day ? $"{_title}: {GoalForm.Words(day, DateOnly.FromDateTime(DateTime.Today))}" : $"{_title}: none";
        _value.TextColor = _day is null ? DeltaTheme.TextMuted.Dark : DeltaTheme.Text.Dark;
        _clear.IsVisible = _day is not null;
    }
}

/// <summary>What both Goals screens use.</summary>
internal static class GoalUi
{
    public static void OnTap(View view, Func<Task> tapped)
    {
        var tap = new TapGestureRecognizer();
        tap.Tapped += async (_, _) => await tapped();
        view.GestureRecognizers.Add(tap);
    }

    /// <summary>Runs a change; says why and answers false when it didn't go through (Delta refused it, or can't be reached).</summary>
    public static async Task<bool> TryAsync(string failed, Func<Task> change)
    {
        try
        {
            await change();
            return true;
        }
        catch (Exception ex)
        {
            await DeltaSheet.NoticeAsync(failed, DeltaClient.IsUnreachable(ex, default) ? "Delta can't be reached. Try again when it's back." : ex.Message);
            return false;
        }
    }

    public static Editor TextBox(string text, string placeholder, int max) => new Editor
    {
        Text = text, Placeholder = placeholder, FontSize = 16, AutoSize = EditorAutoSizeOption.TextChanges, MinimumHeightRequest = 72,
        BackgroundColor = Colors.Transparent, MaxLength = max,
    }.Themed(Editor.TextColorProperty, DeltaTheme.Text).Themed(Editor.PlaceholderColorProperty, DeltaTheme.TextMuted);

    public static ChoiceField Choice(string title, (string Key, string Title)[] choices, string? chosen) => new(title)
    {
        ItemsSource = [.. choices.Select(c => c.Title)],
        SelectedIndex = Math.Max(0, Array.FindIndex(choices, c => c.Key == chosen)),
    };
}
