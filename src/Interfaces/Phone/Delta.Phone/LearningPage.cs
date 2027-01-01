using System.Globalization;
using System.Text.Json.Nodes;
using Delta.Phone.Assistant;

namespace Delta.Phone;

/// <summary>
/// What Delta learned (Settings, Delta): the weekly tidying and what it set aside, how hard Delta thinks about each kind of
/// question, the words it knows its tools by, and what learning may use today. The same as the website's Learning page.
/// </summary>
public sealed class LearningPage : ContentPage
{
    private readonly DeltaClient _delta;
    private readonly VerticalStackLayout _tidying = new() { Spacing = 10 };
    private readonly VerticalStackLayout _budget = new() { Spacing = 10 };
    private readonly VerticalStackLayout _kinds = new() { Spacing = 10 };
    private readonly VerticalStackLayout _phrases = new() { Spacing = 10 };
    private JsonObject? _routing;
    private bool _allKinds;
    private bool _allPhrases;
    private int _loading;

    public LearningPage(DeltaClient delta)
    {
        _delta = delta;
        Title = "What it learned";
        this.Styled();
        _tidying.Children.Add(new LoadingView());
        var refresh = new RefreshView
        {
            Content = new ScrollView
            {
                Content = new VerticalStackLayout
                {
                    Padding = new Thickness(16, 8, 16, 40), Spacing = 10,
                    Children =
                    {
                        DeltaTheme.SectionLabel("The weekly tidying"),
                        TripUi.Note("Once a week Delta goes over what it remembers: facts a newer one replaced, what you told a desk about something that's over, " +
                            "rules that say the same. Nothing is deleted. What you bring back stays."),
                        _tidying,
                        DeltaTheme.SectionLabel("How hard it thinks"),
                        TripUi.Note("Where its answers keep going wrong Delta steps up by itself, and back down once they go well. Choose for a kind of question and it keeps to that."),
                        _kinds,
                        DeltaTheme.SectionLabel("Words it knows its tools by"),
                        TripUi.Note("When Delta had to look for a tool, it remembers the words you used, so the next time it has the tool ready."),
                        _phrases,
                        DeltaTheme.SectionLabel("What learning may use today"),
                        TripUi.Note("Background reading and learning share a daily budget. Learning pauses first, so there's always some left for what can't wait."),
                        _budget,
                        DeltaTheme.Card(DeltaTheme.Row(Icons.Settings, "Delta's own settings", "What it tunes about itself, and undoing it",
                            onTap: () => Navigation.PushAsync(new NotebookPage(_delta, tuning: true)))),
                        DeltaTheme.SectionLabel("What it learns from"),
                        DeltaTheme.Card(DeltaTheme.Row(Icons.History, "What you did with it", "What you kept, turned down, corrected or marked wrong, and what failed",
                            onTap: () => Navigation.PushAsync(new LearningLogPage(_delta)))),
                    },
                },
            },
        };
        refresh.Refreshing += async (_, _) =>
        {
            await LoadAsync();
            refresh.IsRefreshing = false;
        };
        Content = refresh;
    }

    /// <summary>Also back from a run, or a phrase's history.</summary>
    protected override async void OnAppearing()
    {
        base.OnAppearing();
        await LoadAsync();
    }

    private async Task LoadAsync()
    {
        var mine = ++_loading;
        await Task.WhenAll(LoadTidyingAsync(mine), LoadRoutingAsync(mine));
    }

    private static string Why(Exception ex) => DeltaClient.IsUnreachable(ex, default) ? "Delta can't be reached. This shows when it's back." : $"Couldn't load it: {ex.Message}";

    private static void Say(Layout where, string text)
    {
        where.Children.Clear();
        where.Children.Add(TripUi.Note(text));
    }

    // ---- the weekly tidying, and the budget ------------------------------------------------------------------------

    private async Task LoadTidyingAsync(int mine)
    {
        Everywhere found;
        try
        {
            found = await _delta.GetEverywhereAsync("/learning/curation");
        }
        catch (Exception ex)
        {
            if (mine == _loading)
            {
                Say(_tidying, Why(ex));
                _budget.Children.Clear();
            }
            return;
        }
        if (mine != _loading)
        {
            return;
        }
        _tidying.Children.Clear();
        if (found.Lost.Count > 0)
        {
            _tidying.Children.Add(TripUi.Note($"{string.Join(", ", found.Lost.Select(ActionForm.PlaceName))} didn't answer, so what's there isn't shown."));
        }
        foreach (var run in LearningForm.Runs(found.Found))
        {
            _tidying.Children.Add(DeltaTheme.Card(new VerticalStackLayout
            {
                Spacing = 2,
                Children = { DeltaTheme.Body(ActionForm.Capital((string?)run.Item["summary"] ?? "")), DeltaTheme.Secondary(TidyingPage.Where(run)) },
            }, () => Navigation.PushAsync(new TidyingPage(_delta, run))));
        }
        if (LearningForm.Quiet(found.Found) is { } quiet)
        {
            _tidying.Children.Add(TripUi.Note(quiet));
        }
        foreach (var next in LearningForm.Nexts(found.Found))
        {
            _tidying.Children.Add(TripUi.Note(next));
        }
        foreach (var place in found.Found)
        {
            if ((string?)place.Item["failed"] is { Length: > 0 } failed)
            {
                _tidying.Children.Add(TripUi.Note($"{ActionForm.PlaceName(place.Place)}: {failed}"));
            }
        }
        foreach (var place in found.Found)
        {
            var name = ActionForm.PlaceName(place.Place);
            _tidying.Children.Add((bool?)place.Item["running"] == true ? TripUi.Note($"Tidying {name} now. Pull down to see how it went.")
                : DeltaTheme.SheetButton(Icons.Refresh, found.Found.Count > 1 ? $"Tidy {name} now" : "Tidy now", false, () => TidyAsync(place.Place, name)));
        }

        _budget.Children.Clear();
        foreach (var place in found.Found)
        {
            if (place.Item["budget"] is not JsonObject budget)
            {
                continue;
            }
            var (share, paused, says) = LearningForm.Budget(budget);
            _budget.Children.Add(DeltaTheme.Card(new VerticalStackLayout
            {
                Spacing = 6,
                Children =
                {
                    DeltaTheme.Body(ActionForm.PlaceName(place.Place)),
                    new ProgressBar { Progress = share, ProgressColor = paused ? DeltaTheme.Warning.Dark : DeltaTheme.Action.Dark },
                    DeltaTheme.Secondary(says),
                },
            }));
        }
    }

    private async Task TidyAsync(string place, string name)
    {
        JsonObject? done = null;
        if (await GoalUi.TryAsync("Couldn't tidy", async () => done = await _delta.ActionAsync(place, HttpMethod.Post, "/learning/curation/run", [])))
        {
            await DeltaSheet.NoticeAsync(name, (bool?)done?["running"] == true ? "Still going. What it does shows here when it's done."
                : $"{ActionForm.Capital((string?)done?["summary"] ?? "Done")}.");
        }
        await LoadAsync();
    }

    // ---- how hard it thinks, and the words -------------------------------------------------------------------------

    private async Task LoadRoutingAsync(int mine)
    {
        try
        {
            var routing = await _delta.RoutingAsync(HttpMethod.Get);
            if (mine == _loading)
            {
                _routing = routing;
                DrawKinds();
                DrawPhrases();
            }
        }
        catch (Exception ex)
        {
            if (mine == _loading)
            {
                Say(_kinds, Why(ex));
                _phrases.Children.Clear();
            }
        }
    }

    private void DrawKinds()
    {
        var routing = _routing!;
        Say(_kinds, (bool?)routing["strongerApplies"] == true ? $"Delta answers with {(string?)routing["model"]}. The stronger model is {(string?)routing["stronger"]}."
            : $"Delta answers with {(string?)routing["model"]}, and there's no stronger one it steps up to from there.");
        var effort = (bool?)routing["effortApplies"] != false;
        if (!effort)
        {
            _kinds.Children.Add(TripUi.Note("It's a model of your own, which can't be told how hard to think. What you chose for the others is kept for when you go back to one."));
        }
        var shown = LearningForm.Asked(routing, _allKinds);
        foreach (var kind in shown)
        {
            var stack = new VerticalStackLayout
            {
                Spacing = 4, Children = { DeltaTheme.Body(LearningForm.KindTitle((string?)kind["kind"])), DeltaTheme.Secondary(LearningForm.Says(kind, effort)) },
            };
            if (LearningForm.Whose(kind) is { } whose)
            {
                stack.Children.Add(DeltaTheme.Chip(whose, DeltaTheme.ChipFill, DeltaTheme.ChipInk));
            }
            _kinds.Children.Add(DeltaTheme.Card(stack, () =>
            {
                Choose(kind);
                return Task.CompletedTask;
            }));
        }
        var rest = LearningForm.Asked(routing, true).Count - shown.Count;
        if (rest > 0 || _allKinds)
        {
            _kinds.Children.Add(DeltaTheme.SuggestionChip(_allKinds ? "Only what you ask about" : $"Show {rest} more", () =>
            {
                _allKinds = !_allKinds;
                DrawKinds();
                return Task.CompletedTask;
            }));
        }
    }

    /// <summary>How a kind of question is answered: a tap on an effort or a model is the user's choice from then on.</summary>
    private void Choose(JsonObject kind) => DeltaSheet.ShowContent(close =>
    {
        var (name, effort, tier) = ((string?)kind["kind"] ?? "", (string?)kind["effort"] ?? "low", (string?)kind["tier"] ?? "default");
        var stack = new VerticalStackLayout { Spacing = 10, Children = { DeltaSheet.Title(LearningForm.KindTitle(name)), DeltaTheme.Secondary(ActionForm.Capital((string?)kind["covers"] ?? "")) } };

        // Only what's chosen is sent: the rest stays as it is by then.
        View Option(string title, bool on, string field, string value) => DeltaTheme.Row(on ? Icons.Check : Icons.Open, title, null, null, async () =>
        {
            close();
            await ChangeAsync(() => _delta.RoutingAsync(HttpMethod.Put, $"/rules/{name}", new JsonObject { [field] = value }));
        });

        if ((bool?)_routing?["effortApplies"] != false)
        {
            stack.Children.Add(DeltaTheme.SectionLabel("How hard to think"));
            foreach (var (key, title) in LearningForm.Efforts)
            {
                stack.Children.Add(Option(title, key == effort, "effort", key));
            }
        }
        if ((bool?)_routing?["strongerApplies"] == true || tier == "strong")
        {
            stack.Children.Add(DeltaTheme.SectionLabel("Which model answers"));
            foreach (var (key, title) in LearningForm.Models)
            {
                stack.Children.Add(Option(title, key == tier, "tier", key));
            }
        }
        if ((bool?)kind["pinned"] == true)
        {
            stack.Children.Add(DeltaTheme.SheetButton(Icons.Undo, "Let Delta decide", false, async () =>
            {
                close();
                await ChangeAsync(() => _delta.RoutingAsync(HttpMethod.Delete, $"/rules/{name}"));
            }));
        }
        return stack;
    });

    private async Task ChangeAsync(Func<Task> change)
    {
        await GoalUi.TryAsync("Couldn't change it", change);
        await LoadRoutingAsync(_loading);
    }

    private void DrawPhrases()
    {
        var all = GoalForm.Items(_routing!["phrases"]);
        _phrases.Children.Clear();
        if (all.Count == 0)
        {
            _phrases.Children.Add(TripUi.Note("None yet: it has found every tool without looking."));
        }
        foreach (var p in _allPhrases ? all : all.Take(6))
        {
            var (phrase, tool, hits) = ((string?)p["phrase"] ?? "", (string?)p["toolName"] ?? "", (int?)p["hits"] ?? 0);
            var last = ActionForm.Time(p["lastSeen"])?.ToLocalTime().ToString("MMM d", CultureInfo.CurrentCulture);
            _phrases.Children.Add(DeltaTheme.Card(new VerticalStackLayout
            {
                Spacing = 2,
                Children = { DeltaTheme.Body($"“{phrase}” → {LearningForm.Words(tool)}"), DeltaTheme.Secondary($"{hits} time{(hits == 1 ? "" : "s")}, last {last}") },
            }, async () =>
            {
                if (await DeltaSheet.ConfirmAsync($"Forget “{phrase}”?", $"Delta won't have {LearningForm.Words(tool)} ready for it, until it learns it again. You can put it back from History.", "Forget", Icons.Close))
                {
                    await ChangeAsync(() => _delta.RoutingAsync(HttpMethod.Delete, "/phrases", new JsonObject { ["phrase"] = phrase, ["tool"] = tool }));
                }
            }));
        }
        if (all.Count > 6)
        {
            _phrases.Children.Add(DeltaTheme.SuggestionChip(_allPhrases ? "Show fewer" : $"Show all {all.Count}", () =>
            {
                _allPhrases = !_allPhrases;
                DrawPhrases();
                return Task.CompletedTask;
            }));
        }
    }
}

/// <summary>One time the weekly tidying ran: what it set aside, why, and bringing it back.</summary>
public sealed class TidyingPage : ContentPage
{
    private readonly DeltaClient _delta;
    private readonly Placed _run;
    private readonly VerticalStackLayout _items = new() { Spacing = 10 };

    public TidyingPage(DeltaClient delta, Placed run)
    {
        (_delta, _run) = (delta, run);
        Title = "The weekly tidying";
        this.Styled();
        _items.Children.Add(new LoadingView());
        Content = new ScrollView
        {
            Content = new VerticalStackLayout
            {
                Padding = new Thickness(16, 8, 16, 40), Spacing = 10,
                Children = { DeltaTheme.Heading(ActionForm.Capital((string?)run.Item["summary"] ?? ""), 18), DeltaTheme.Secondary(Where(run)), _items },
            },
        };
    }

    public static string Where(Placed run) =>
        $"{ActionForm.PlaceName(run.Place)} · {ActionForm.Time(run.Item["time"])?.ToLocalTime().ToString("MMM d, h:mm tt", CultureInfo.CurrentCulture)}";

    private string Path => $"/learning/curation/{(long?)_run.Item["id"]}";

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        await LoadAsync();
    }

    private async Task LoadAsync()
    {
        JsonObject? run = null;
        if (!await GoalUi.TryAsync("Couldn't load it", async () => run = await _delta.ActionAsync(_run.Place, HttpMethod.Get, Path)))
        {
            return;
        }
        _items.Children.Clear();
        foreach (var item in GoalForm.Items(run!["items"]))
        {
            var stack = new VerticalStackLayout
            {
                Spacing = 4,
                Children = { DeltaTheme.Secondary(LearningForm.About(item)), DeltaTheme.Body((string?)item["text"] ?? "What it said was deleted.") },
            };
            if ((string?)item["by"] is { Length: > 0 } by)
            {
                stack.Children.Add(DeltaTheme.Secondary($"Now: {by}"));
            }
            if ((string?)item["why"] is { Length: > 0 } why)
            {
                stack.Children.Add(DeltaTheme.Secondary($"Why: {why}"));
            }
            var state = (string?)item["state"];
            stack.Children.Add(DeltaTheme.Chip(LearningForm.State(state), DeltaTheme.ChipFill, DeltaTheme.ChipInk));
            if ((bool?)item["back"] == true)
            {
                stack.Children.Add(DeltaTheme.SheetButton(Icons.Undo, state == "removed" ? "Bring back the old ones" : "Bring back", false, async () =>
                {
                    await GoalUi.TryAsync("Couldn't bring it back", () => _delta.ActionAsync(_run.Place, HttpMethod.Post, $"{Path}/restore",
                        new JsonObject { ["kind"] = (string?)item["kind"], ["id"] = (long?)item["id"] }));
                    await LoadAsync();
                }));
            }
            else if (state == "waiting")
            {
                stack.Children.Add(TripUi.Note("Answer it in Settings, under Your rules."));
            }
            _items.Children.Add(DeltaTheme.Card(stack));
        }
    }
}

/// <summary>What the user did with what Delta produced, from every place, newest first: what it learns from.</summary>
public sealed class LearningLogPage : ContentPage
{
    private readonly DeltaClient _delta;
    private readonly ChoiceField _kind = new("Everything") { ItemsSource = ["Everything", .. LearningForm.Kinds.Select(k => k.Title)], SelectedIndex = 0 };
    private readonly VerticalStackLayout _list = new() { Spacing = 10 };
    private readonly View _more;
    private IReadOnlyList<string> _places = [];
    private LearningLog? _log;
    private Label? _lost;
    private int _starting;

    public LearningLogPage(DeltaClient delta)
    {
        _delta = delta;
        Title = "What you did with it";
        this.Styled();
        _more = DeltaTheme.SheetButton(Icons.ExpandMore, "Show earlier", false, ShowAsync);
        _more.IsVisible = false;
        _kind.SelectedIndexChanged += async (_, _) => await StartAsync();
        Content = new ScrollView { Content = new VerticalStackLayout { Padding = new Thickness(16, 8, 16, 40), Spacing = 10, Children = { _kind, _list, _more } } };
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        if (_log is null)
        {
            await StartAsync();
        }
    }

    private async Task StartAsync()
    {
        var mine = ++_starting;
        _log = null;
        _list.Children.Clear();
        _list.Children.Add(new LoadingView());
        _more.IsVisible = false;
        try
        {
            _places = ["", .. (await _delta.GetPagePlacesAsync(true))?.List.Select(p => p.Name) ?? []];
        }
        catch (Exception ex)
        {
            if (mine != _starting)
            {
                return;
            }
            _list.Children.Clear();
            _list.Children.Add(TripUi.Note(DeltaClient.IsUnreachable(ex, default) ? "Delta can't be reached. This shows when it's back." : $"Couldn't load it: {ex.Message}"));
            return;
        }
        if (mine != _starting)
        {
            return;  // another kind was chosen meanwhile
        }
        var kind = _kind.SelectedIndex > 0 ? $"&kind={LearningForm.Kinds[_kind.SelectedIndex - 1].Key}" : "";
        _log = new LearningLog(_places, async (place, before) =>
            GoalForm.Items((await _delta.ActionAsync(place, HttpMethod.Get, $"/learning/log?take=20{kind}{(before is { } id ? $"&before={id}" : "")}"))["entries"]));
        await ShowAsync();
    }

    private async Task ShowAsync()
    {
        var log = _log!;
        var next = await log.NextAsync();
        if (log != _log)
        {
            return;  // another kind was chosen meanwhile
        }
        foreach (var loading in _list.Children.OfType<LoadingView>().ToList())
        {
            _list.Children.Remove(loading);
        }
        foreach (var entry in next)
        {
            var (title, sub, signal) = LearningForm.Entry(entry, _places.Count > 1);
            _list.Children.Add(DeltaTheme.Card(new VerticalStackLayout
            {
                Spacing = 4, Children = { DeltaTheme.Body(title), DeltaTheme.Secondary(sub), DeltaTheme.Chip(signal, DeltaTheme.ChipFill, DeltaTheme.ChipInk) },
            }));
        }
        if (_lost is not null)
        {
            _list.Children.Remove(_lost);
            _lost = null;
        }
        if (log.Lost.Count > 0)
        {
            _lost = TripUi.Note($"{string.Join(", ", log.Lost.Select(ActionForm.PlaceName))} didn't answer, so what's there is missing. Show earlier tries again.");
            _list.Children.Add(_lost);
        }
        if (_list.Children.Count == 0)
        {
            _list.Children.Add(TripUi.Note("Nothing yet."));
        }
        _more.IsVisible = log.More;
    }
}
