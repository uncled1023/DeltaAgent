using System.Text.Json.Nodes;
using Microsoft.Maui.Controls.Shapes;
using Delta.Phone.Assistant;

namespace Delta.Phone;

/// <summary>
/// People (from the Notebook): everyone Delta has learned something about from texts and email, with how many facts it
/// noticed that wait for the user's OK. Tapping one opens their page.
/// </summary>
public sealed class PeoplePage : ContentPage
{
    private readonly DeltaClient _delta;
    private readonly VerticalStackLayout _content = new() { Padding = new Thickness(16, 8, 16, 28), Spacing = 10 };

    public PeoplePage(DeltaClient delta)
    {
        _delta = delta;
        Title = "People";
        this.Styled();
        _content.Children.Add(new LoadingView());
        Content = new ScrollView { Content = _content };
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        await LoadAsync();
    }

    private async Task LoadAsync()
    {
        JsonObject? data;
        JsonArray matches = [];
        try
        {
            data = await _delta.GetPeopleAsync();
            if ((int?)data?["matches"] > 0)
            {
                matches = await _delta.GetPersonMatchesAsync();
            }
        }
        catch (Exception ex)
        {
            _content.Children.Clear();
            _content.Children.Add(TripUi.Note($"Couldn't reach Delta: {ex.Message}"));
            return;
        }
        _content.Children.Clear();
        _content.Children.Add(TripUi.Note("What Delta has learned about the people you deal with, from your texts and email, in every workspace. It uses " +
            "this when you talk to them, when you plan something with them, and for birthdays. Facts it notices wait for your OK."));
        if ((bool?)data?["sharing"] == true)
        {
            _content.Children.Add(DeltaTheme.SheetButton(Icons.People, "Share from your contacts", false, () => Navigation.PushAsync(new PeopleSharePage(_delta))));
        }
        var offered = matches.OfType<JsonObject>().ToList();
        if (offered.Count > 0)
        {
            _content.Children.Add(DeltaTheme.SectionLabel("The same person? · the same name, nothing else in common"));
        }
        foreach (var m in offered)
        {
            var (a, b) = ((string?)m["a"] ?? "", (string?)m["b"] ?? "");
            async Task Decide(bool same)
            {
                try
                {
                    await _delta.AnswerPersonMatchAsync(a, b, same);
                }
                catch (Exception ex)
                {
                    await DisplayAlert("Couldn't save that", ex.Message, "OK");
                    return;
                }
                await LoadAsync();
            }
            var buttons = new Grid { ColumnDefinitions = [new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Star)], ColumnSpacing = 8, Margin = new Thickness(0, 4, 0, 0) };
            buttons.Add(DeltaTheme.SheetButton(Icons.Close, "Two people", false, () => Decide(false)), 0, 0);
            buttons.Add(DeltaTheme.SheetButton(Icons.Check, "Same person", true, () => Decide(true)), 1, 0);
            _content.Children.Add(DeltaTheme.Card(new VerticalStackLayout
            {
                Spacing = 6,
                Children =
                {
                    new Label { Text = $"{(string?)m["nameA"]} ({Workspaces.Name((string?)m["workspaceA"] ?? "")}) and {(string?)m["nameB"]} ({Workspaces.Name((string?)m["workspaceB"] ?? "")})",
                        FontSize = 15, LineBreakMode = LineBreakMode.WordWrap }.Themed(Label.TextColorProperty, DeltaTheme.Text),
                    buttons,
                },
            }));
        }
        var people = (data?["people"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        if (people.Count == 0)
        {
            _content.Children.Add(TripUi.Note("Nothing yet. Each night Delta reads the day's texts and email and notes what's worth remembering."));
        }
        foreach (var p in people)
        {
            var name = (string?)p["person"] ?? "";
            var pending = (int?)p["pending"] ?? 0;
            var line = string.Join(" · ", new[]
            {
                (int?)p["facts"] is > 0 and var f ? $"{f} known" : null,
                (int?)p["now"] is > 0 and var n ? $"{n} going on" : null,
                pending > 0 ? $"{pending} new to check" : null,
                (string?)p["seen"],
                p["workspaces"] is JsonArray ws && ws.Count > 0 ? string.Join(", ", ws.Select(w => Workspaces.Name((string?)w ?? ""))) : null,
            }.OfType<string>());
            var grid = new Grid { ColumnDefinitions = [new ColumnDefinition(GridLength.Auto), new ColumnDefinition(GridLength.Star)], ColumnSpacing = 12 };
            grid.Add(DeltaTheme.Avatar(name), 0, 0);
            grid.Add(new VerticalStackLayout
            {
                Spacing = 2,
                VerticalOptions = LayoutOptions.Center,
                Children =
                {
                    new Label { Text = name, FontSize = 15, FontAttributes = FontAttributes.Bold }.Themed(Label.TextColorProperty, DeltaTheme.Text),
                    new Label { Text = line, FontSize = 12, IsVisible = line.Length > 0 }.Themed(Label.TextColorProperty, pending > 0 ? DeltaTheme.Accent : DeltaTheme.TextMuted),
                },
            }, 1, 0);
            IReadOnlyList<string>? where = p["workspaces"] is JsonArray known ? [.. known.Select(w => (string?)w).OfType<string>()] : null;
            _content.Children.Add(DeltaTheme.Card(grid, () => Navigation.PushAsync(new PersonPage(_delta, name, where, (string?)p["gid"]))));
        }
        // The people others at home share with the user, as much as they were given.
        if (PersonSharing.Theirs(data) is { Count: > 0 } theirs)
        {
            _content.Children.Add(DeltaTheme.SectionLabel("Shared with you"));
            foreach (var (name, lines) in theirs)
            {
                var stack = new VerticalStackLayout { Spacing = 2, Children = { new Label { Text = name, FontSize = 15, FontAttributes = FontAttributes.Bold }.Themed(Label.TextColorProperty, DeltaTheme.Text) } };
                lines.ForEach(l => stack.Children.Add(DeltaTheme.Secondary(l, 13)));
                _content.Children.Add(DeltaTheme.Card(stack));
            }
        }
    }
}

/// <summary>
/// One person: what Delta noticed (keep or no), what's kept (tap to forget), what's going on, who they're related to and how they
/// communicate (<see cref="PersonParts"/>), how you're in touch. Read in a
/// workspace that knows them (<see cref="DeltaClient.PersonWorkspacesAsync"/>), chosen at the top when there's more than one;
/// what the others know comes from Delta.
/// </summary>
public sealed class PersonPage : ContentPage
{
    private readonly DeltaClient _delta;
    private readonly string _name;
    private readonly IReadOnlyList<string>? _workspaces;
    private readonly string? _gid;
    private string? _where;
    private readonly VerticalStackLayout _content = new() { Padding = new Thickness(16, 8, 16, 28), Spacing = 10 };

    /// <param name="workspaces">The workspaces that know them (the people list's); null: Delta's own engine's.</param>
    /// <param name="gid">Their global id, when they're the user's to share at home.</param>
    public PersonPage(DeltaClient delta, string name, IReadOnlyList<string>? workspaces = null, string? gid = null)
    {
        _gid = gid;
        _delta = delta;
        _name = name;
        _workspaces = workspaces;
        Title = name.Split(' ')[0];
        this.Styled();
        ToolbarItems.Add(new ToolbarItem
        {
            Text = "Add",
            IconImageSource = DeltaTheme.IconSource(Icons.Add, 24, DeltaTheme.TextSecondary),
            Command = new Command(AddFact),
        });
        _content.Children.Add(new LoadingView());
        Content = new ScrollView { Content = _content };
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        await LoadAsync();
    }

    private async Task LoadAsync()
    {
        JsonObject? p;
        JsonObject? share;
        IReadOnlyList<string> choices;
        try
        {
            choices = await _delta.PersonWorkspacesAsync(_workspaces);
            _where = _where is { } chosen && choices.Contains(chosen) ? chosen : choices.FirstOrDefault();
            p = _where is not null ? await _delta.GetPersonAsync(_name, _where)
                : new JsonObject { ["person"] = _name, ["pending"] = new JsonArray(), ["facts"] = new JsonArray(), ["now"] = new JsonArray() };
            if (p is not null && p["elsewhere"] is null)
            {
                p["elsewhere"] = await _delta.GetPersonElsewhereAsync(_name, _where);
            }
            share = _gid is null ? null : await _delta.GetPersonShareAsync(_gid);
        }
        catch (Exception ex)
        {
            _content.Children.Clear();
            _content.Children.Add(TripUi.Note($"Couldn't reach Delta: {ex.Message}"));
            return;
        }
        _content.Children.Clear();
        if (p is null)
        {
            return;
        }
        var relation = (string?)p["relation"];
        _content.Children.Add(new Label { Text = (string?)p["person"] + (relation is { Length: > 0 } r ? $" · your {Words.Of(r)}" : ""), FontSize = 21, FontAttributes = FontAttributes.Bold }
            .Themed(Label.TextColorProperty, DeltaTheme.Text));
        if (share is not null && PersonSharing.With(share).Count > 0)
        {
            if (PersonSharing.Seen(share) is { } seen)
            {
                _content.Children.Add(DeltaTheme.Secondary($"{seen}.", 13));
            }
            _content.Children.Add(PersonShareUi.Button(_delta, _gid!, share, LoadAsync));
        }
        if (choices.Count > 1)
        {
            var chips = new FlexLayout { Wrap = Microsoft.Maui.Layouts.FlexWrap.Wrap };
            foreach (var workspace in choices)
            {
                var chip = DeltaTheme.SuggestionChip((workspace == _where ? "✓ " : "") + ActionForm.PlaceName(workspace), async () =>
                {
                    _where = workspace;
                    await LoadAsync();
                });
                chip.Margin = new Thickness(0, 0, 6, 6);
                chips.Children.Add(chip);
            }
            _content.Children.Add(chips);
        }

        var pending = (p["pending"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        if (pending.Count > 0)
        {
            _content.Children.Add(DeltaTheme.SectionLabel("Delta noticed · used only if you keep it"));
            foreach (var n in pending)
            {
                var id = (long?)n["id"] ?? 0;
                var buttons = new Grid { ColumnDefinitions = [new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Star)], ColumnSpacing = 8, Margin = new Thickness(0, 4, 0, 0) };
                buttons.Add(DeltaTheme.SheetButton(Icons.Close, "No", false, () => RunAsync(() => _delta.AnswerPersonFactAsync(id, false, _where))), 0, 0);
                buttons.Add(DeltaTheme.SheetButton(Icons.Check, "Keep", true, () => RunAsync(() => _delta.AnswerPersonFactAsync(id, true, _where))), 1, 0);
                _content.Children.Add(new Border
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
                            DeltaTheme.Chip((string?)n["topic"] ?? "", DeltaTheme.ChipFill, DeltaTheme.ChipInk),
                            new Label { Text = (string?)n["text"] ?? "", FontSize = 16, FontAttributes = FontAttributes.Bold, LineBreakMode = LineBreakMode.WordWrap }
                                .Themed(Label.TextColorProperty, DeltaTheme.Text),
                            new Label { Text = (string?)n["why"] ?? "", FontSize = 13, LineBreakMode = LineBreakMode.WordWrap }.Themed(Label.TextColorProperty, DeltaTheme.TextMuted),
                            buttons,
                        },
                    },
                });
            }
        }

        _content.Children.Add(DeltaTheme.SectionLabel("Known · tap to forget"));
        var facts = (p["facts"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        if (facts.Count == 0)
        {
            _content.Children.Add(TripUi.Note("Nothing kept yet. Tap + to add something."));
        }
        foreach (var f in facts)
        {
            _content.Children.Add(NoteCard(f, null));
        }
        var now = (p["now"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        if (now.Count > 0)
        {
            _content.Children.Add(DeltaTheme.SectionLabel("Going on lately"));
            foreach (var n in now)
            {
                _content.Children.Add(NoteCard(n, (string?)n["ask"] is { Length: > 0 } ask ? $"Worth asking: {ask}" : null));
            }
        }
        // Only a workspace whose pages open here has these to give (an older one doesn't say).
        if (_where is { } where)
        {
            var person = (string?)p["person"] ?? _name;
            List<View> together =
            [
                .. p["relations"] is JsonArray ? PersonParts.Relations(this, _delta, p, person, where, LoadAsync) : [],
                .. p["style"] is JsonObject style ? PersonParts.Style(this, _delta, style, person, where, LoadAsync) : [],
            ];
            together.ForEach(_content.Children.Add);
        }
        var needs = (p["needs"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        if (needs.Count > 0)
        {
            _content.Children.Add(DeltaTheme.SectionLabel("Usually needs from you · tap if it's wrong"));
            foreach (var n in needs)
            {
                var id = (long?)n["id"] ?? 0;
                var text = (string?)n["text"] ?? "";
                var card = DeltaTheme.Card(new Label { Text = text, FontSize = 15, LineBreakMode = LineBreakMode.WordWrap }.Themed(Label.TextColorProperty, DeltaTheme.Text),
                    async () =>
                    {
                        if (await DeltaSheet.ConfirmAsync("Not right?", $"Delta stops thinking they usually need {(string?)n["need"]}.", "Not right", Icons.Delete))
                        {
                            await RunAsync(() => _delta.RemovePersonNeedAsync(id, _where));
                        }
                    });
                card.Padding = new Thickness(14, 12);
                _content.Children.Add(card);
            }
        }
        // What the other workspaces know of them: in plain from an Open one; from a Sealed one only how much (its notes are on your devices).
        foreach (var w in (p["elsewhere"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var lines = (w["known"] as JsonArray ?? []).Select(x => "• " + (string?)x)
                .Concat((w["goingOn"] as JsonArray ?? []).Select(x => "• Lately: " + (string?)x)).ToList();
            var notes = ((int?)w["facts"] ?? 0) + ((int?)w["now"] ?? 0);
            var emails = (int?)w["emails"] ?? 0;
            var hint = string.Join(" · ", new[]
            {
                (bool?)w["sealed"] == true && notes > 0 ? $"{notes} note(s), on your devices only" : null,
                emails > 0 ? $"{emails} email(s) from them in 90 days" : null,
            }.OfType<string>());
            var stack = new VerticalStackLayout { Spacing = 8 };
            if (lines.Count > 0)
            {
                stack.Children.Add(new Label { Text = string.Join("\n", lines), FontSize = 14, LineBreakMode = LineBreakMode.WordWrap }.Themed(Label.TextColorProperty, DeltaTheme.TextSecondary));
            }
            if (hint.Length > 0)
            {
                stack.Children.Add(new Label { Text = hint, FontSize = 12 }.Themed(Label.TextColorProperty, DeltaTheme.TextMuted));
            }
            // A Sealed workspace's: what it keeps about them, opened here if this phone is approved.
            if ((string?)w["card"] is { Length: > 0 } card
                && ReplyCards.View(new JsonObject { ["kind"] = "sealed", ["data"] = new JsonObject { ["id"] = card, ["ref"] = card } }) is { } sealedView)
            {
                stack.Children.Add(sealedView);
            }
            if (stack.Children.Count > 0)
            {
                _content.Children.Add(DeltaTheme.SectionLabel($"In {Workspaces.Name((string?)w["workspace"] ?? "")}"));
                _content.Children.Add(DeltaTheme.Card(stack));
            }
        }
        foreach (var (title, key) in new[] { ("How you two are in touch", "howYouWork"), ("Open between you", "between") })
        {
            var lines = (p[key] as JsonArray ?? []).Select(x => (string?)x ?? "").Where(x => x.Length > 0).ToList();
            if (lines.Count > 0)
            {
                _content.Children.Add(DeltaTheme.SectionLabel(title));
                _content.Children.Add(DeltaTheme.Card(new VerticalStackLayout
                {
                    Spacing = 8,
                    Children = { new Label { Text = string.Join("\n", lines.Select(l => "• " + l)), FontSize = 14, LineBreakMode = LineBreakMode.WordWrap }
                        .Themed(Label.TextColorProperty, DeltaTheme.TextSecondary) },
                }));
            }
        }
    }

    private View NoteCard(JsonObject n, string? sub)
    {
        var id = (long?)n["id"] ?? 0;
        var text = (string?)n["text"] ?? "";
        var stack = new VerticalStackLayout { Spacing = 3 };
        stack.Children.Add(new Label { Text = text, FontSize = 15, LineBreakMode = LineBreakMode.WordWrap }.Themed(Label.TextColorProperty, DeltaTheme.Text));
        if (sub is not null)
        {
            stack.Children.Add(new Label { Text = sub, FontSize = 12, LineBreakMode = LineBreakMode.WordWrap }.Themed(Label.TextColorProperty, DeltaTheme.Accent));
        }
        var card = DeltaTheme.Card(stack, () =>
        {
            DeltaSheet.ShowContent(close =>
            {
                var sheet = new VerticalStackLayout
                {
                    Spacing = 12,
                    Children =
                    {
                        DeltaSheet.Title("Note"), DeltaTheme.Body(text),
                        DeltaTheme.SheetButton(Icons.Delete, "Forget this", false, async () =>
                        {
                            close();
                            await RunAsync(() => _delta.ForgetPersonNoteAsync(id, _where));
                        }),
                    },
                };
                if (_where is { } where)
                {
                    sheet.Children.Add(HistoryPage.Button(this, _delta, "personNote", $"{id}", text, where, close));
                }
                return sheet;
            });
            return Task.CompletedTask;
        });
        card.Padding = new Thickness(14, 12);
        return card;
    }

    private async void AddFact()
    {
        if (_where is null)
        {
            await DisplayAlert(_name.Split(' ')[0], "Only an encrypted workspace knows them: add it there.", "OK");
            return;
        }
        var text = await DisplayPromptAsync(_name.Split(' ')[0], "Something Delta should remember about them", "Add", "Cancel", maxLength: 200);
        if (!string.IsNullOrWhiteSpace(text))
        {
            await RunAsync(() => _delta.AddPersonFactAsync(_name, text.Trim(), _where));
        }
    }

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
