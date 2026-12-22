using System.Text.Json.Nodes;
using Delta.Phone.Assistant;

namespace Delta.Phone;

/// <summary>
/// Desks (from the Notebook): the specialists that look over one part of your life each day, and the brief each goes by. A desk
/// belongs to where it runs: Delta's own (the daily review) and each workspace's, together here. The same as the website's Desks tab.
/// </summary>
public sealed class DesksPage : ContentPage
{
    private readonly DeltaClient _delta;
    private readonly VerticalStackLayout _content = new() { Padding = new Thickness(16, 8, 16, 40), Spacing = 10 };

    public DesksPage(DeltaClient delta)
    {
        _delta = delta;
        Title = "Desks";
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
        Everywhere found;
        try
        {
            found = await _delta.GetEverywhereAsync("/specialists");
        }
        catch (Exception ex)
        {
            _content.Children.Clear();
            _content.Children.Add(TripUi.Note(DeltaClient.IsUnreachable(ex, default) ? "Delta can't be reached. This shows when it's back." : $"Couldn't load it: {ex.Message}"));
            return;
        }
        _content.Children.Clear();
        _content.Children.Add(TripUi.Note("Each desk looks over one part of your life every day and says what it finds. Delta may draft a better brief for one from " +
            "what you tell it and how you rate its findings; nothing changes until you say so."));
        if (found.Lost.Count > 0)
        {
            _content.Children.Add(TripUi.Note($"{string.Join(", ", found.Lost.Select(ActionForm.PlaceName))} didn't answer, so what's there isn't shown."));
        }
        foreach (var desk in NotebookForm.On(found.Found))
        {
            var stack = new VerticalStackLayout
            {
                Spacing = 4,
                Children =
                {
                    DeltaTheme.Body((string?)desk.Item["title"] ?? "", 16).Apply(l => l.FontAttributes = FontAttributes.Bold),
                    DeltaTheme.Secondary(NotebookForm.Says(desk)),
                },
            };
            if (desk.Item["proposal"] is JsonObject)
            {
                stack.Children.Add(DeltaTheme.Chip("A change waits", DeltaTheme.ChipOn, DeltaTheme.ChipOnInk));
            }
            else if ((bool?)desk.Item["changed"] == true)
            {
                stack.Children.Add(DeltaTheme.Chip("Changed", DeltaTheme.ChipFill, DeltaTheme.ChipInk));
            }
            _content.Children.Add(DeltaTheme.Card(stack, () => Navigation.PushAsync(new DeskPage(_delta, desk))));
        }
        var off = NotebookForm.Off(found.Found);
        if (off.Count > 0)
        {
            _content.Children.Add(DeltaTheme.SectionLabel("Not on"));
            _content.Children.Add(TripUi.Note(string.Join("\n", off) + "\nTurn one on in the workspace's settings, on Delta's website."));
        }
    }
}

/// <summary>
/// One desk: the change to its brief that waits (what goes and what's new), its brief to edit, and what you told it. The brief's
/// box stays while the rest is read again, so what's being typed is never lost; nothing of it is saved until Save.
/// </summary>
public sealed class DeskPage : ContentPage, IKeepsTyping
{
    private readonly DeltaClient _delta;
    private readonly string _place;
    private readonly string _name;
    private readonly Editor _brief;
    private readonly VerticalStackLayout _above = new() { Spacing = 10 };
    private readonly VerticalStackLayout _below = new() { Spacing = 10 };
    private readonly ScrollView _scroll;
    private JsonObject _desk;
    private int _least = 80;

    /// <summary>The brief as it was last filled in: typed over when it differs.</summary>
    private string _shown;

    public DeskPage(DeltaClient delta, Placed desk)
    {
        _delta = delta;
        _place = desk.Place;
        _desk = desk.Item;
        _name = (string?)desk.Item["name"] ?? "";
        Title = (string?)desk.Item["title"] ?? "Desk";
        this.Styled();
        _shown = NotebookForm.Flowing((string?)_desk["brief"]);
        _brief = GoalUi.TextBox(_shown, "What to look for, and what to leave out", 8000);
        SemanticProperties.SetDescription(_brief, "Its brief");
        _scroll = new ScrollView
        {
            Content = new VerticalStackLayout
            {
                Padding = new Thickness(16, 8, 16, 40), Spacing = 10,
                Children =
                {
                    DeltaTheme.Secondary(NotebookForm.Says(desk)), _above, DeltaTheme.SectionLabel("Its brief"), DeltaTheme.Field(_brief),
                    DeltaTheme.SheetButton(Icons.Check, "Save the brief", true, SaveAsync), _below,
                },
            },
        };
        Content = _scroll;
        Draw();
    }

    private string Typed => (_brief.Text ?? "").ReplaceLineEndings("\n").Trim();

    private bool Typing => Typed != _shown;

    public bool Unsaved => Typing;

    private string DeskPath => $"/specialists/{Uri.EscapeDataString(_name)}";

    /// <summary>Also back from its history, where the brief or a note may have been put back.</summary>
    protected override async void OnAppearing()
    {
        base.OnAppearing();
        await LoadAsync();
    }

    private async Task LoadAsync()
    {
        JsonObject? now = null;
        if (!await GoalUi.TryAsync("Couldn't load it", async () =>
            {
                var all = await _delta.ActionAsync(_place, HttpMethod.Get, "/specialists");
                _least = (int?)all["minBrief"] ?? _least;
                now = GoalForm.Items(all["desks"]).FirstOrDefault(d => (string?)d["name"] == _name);
            }) || now is null)
        {
            return;
        }
        var typing = Typing;
        _desk = now;
        if (!typing)
        {
            _brief.Text = _shown = NotebookForm.Flowing((string?)_desk["brief"]);
        }
        Draw();
    }

    /// <summary>Does something to the desk, and shows what came of it, whether or not it worked.</summary>
    private async Task DoAsync(string failed, HttpMethod method, string path, JsonObject? body = null)
    {
        await GoalUi.TryAsync(failed, () => _delta.ActionAsync(_place, method, path, body));
        await LoadAsync();
    }

    /// <summary>The brief is about to become another one: asks first (without <paramref name="ask"/>, only when something typed would go).</summary>
    private async Task ReplaceAsync(string title, string says, string ok, HttpMethod method, string path, JsonObject? body = null, bool ask = true)
    {
        var typing = Typing;
        if ((ask || typing) && !await DeltaSheet.ConfirmAsync(title, says + (typing ? " What you typed is lost." : ""), ok, Icons.Undo))
        {
            return;
        }
        if (await GoalUi.TryAsync("Couldn't change it", () => _delta.ActionAsync(_place, method, path, body)))
        {
            _brief.Text = _shown;  // nothing typed any more: the new brief is filled in
        }
        await LoadAsync();
    }

    private async Task SaveAsync()
    {
        var typed = Typed;
        if (typed == _shown)
        {
            return;
        }
        if (typed.Length < _least)
        {
            await DeltaSheet.NoticeAsync("A little more", $"A brief needs at least {_least} characters: say what to look for and what to leave out.");
            return;
        }
        if (await GoalUi.TryAsync("Couldn't save it", () => _delta.ActionAsync(_place, HttpMethod.Put, $"{DeskPath}/brief", new JsonObject { ["brief"] = typed })))
        {
            _shown = typed;
            await LoadAsync();
            await DeltaSheet.NoticeAsync("Saved", "The desk goes by it from its next look.");
        }
    }

    private void Draw()
    {
        _above.Children.Clear();
        _below.Children.Clear();
        var notes = GoalForm.Items(_desk["notes"]);
        var absorbs = (_desk["proposal"]?["absorbs"] as JsonArray ?? []).Select(i => (long?)i).ToHashSet();
        if (_desk["proposal"] is JsonObject proposal)
        {
            _above.Children.Add(Proposal(proposal, absorbs.Count));
        }

        if ((bool?)_desk["canUndo"] == true)
        {
            _below.Children.Add(DeltaTheme.SheetButton(Icons.Undo, "Go back one", false, () => ReplaceAsync("Go back to the brief before this one?",
                "Notes of yours that were folded into this one count again.", "Go back", HttpMethod.Post, $"{DeskPath}/undo")));
        }
        if ((bool?)_desk["changed"] == true)
        {
            _below.Children.Add(DeltaTheme.SheetButton(Icons.Refresh, "The one it came with", false, () => ReplaceAsync("Go back to the brief it came with?",
                "The one it has now is kept: \"Go back one\" brings it back. Notes of yours that were folded into it count again.", "Go back", HttpMethod.Delete, $"{DeskPath}/brief")));
        }
        _below.Children.Add(HistoryPage.Button(this, _delta, "deskBrief", _name, $"{Title}'s brief", _place));
        if (_desk["proposal"] is not JsonObject)
        {
            _below.Children.Add(DeltaTheme.SheetButton(Icons.Lightbulb, "Look for a better brief now", false, TuneAsync));
        }

        _below.Children.Add(DeltaTheme.SectionLabel("What you told it"));
        var used = notes.Where(n => (bool?)n["active"] == true).ToList();
        if (used.Count == 0)
        {
            _below.Children.Add(TripUi.Note("Nothing now. Answer one of its findings, or tell Delta in Chat, and it's kept here."));
        }
        foreach (var n in used)
        {
            _below.Children.Add(Note(n, true, absorbs.Contains((long?)n["id"])));
        }
        var aside = notes.Where(n => (bool?)n["active"] != true).ToList();
        if (aside.Count > 0)
        {
            _below.Children.Add(DeltaTheme.SectionLabel("Set aside"));
        }
        foreach (var n in aside)
        {
            _below.Children.Add(Note(n, false, false));
        }
    }

    private View Proposal(JsonObject proposal, int absorbs)
    {
        var id = (long?)proposal["id"] ?? 0;
        var change = new Label { FontSize = 14, LineBreakMode = LineBreakMode.WordWrap };
        void DrawChange(bool whole)
        {
            var text = new FormattedString();
            foreach (var (how, words) in NotebookForm.Changes((string?)_desk["brief"], (string?)proposal["brief"], whole))
            {
                text.Spans.Add(new Span
                {
                    Text = words,
                    TextColor = DeltaTheme.Current(how switch { Kept.Gone => DeltaTheme.TextMuted, Kept.Added => DeltaTheme.Success, _ => DeltaTheme.Text }),
                    TextDecorations = how == Kept.Gone ? TextDecorations.Strikethrough : TextDecorations.None,
                });
            }
            change.FormattedText = text;
        }
        DrawChange(false);
        var all = new Switch();
        all.Toggled += (_, e) => DrawChange(e.Value);
        var why = (string?)proposal["why"] ?? "";
        if (absorbs > 0)
        {
            why = $"{why} It takes in {(absorbs == 1 ? "one of the notes below, which is" : $"{absorbs} of the notes below, which are")} then set aside.".Trim();
        }
        var path = $"/specialists/proposals/{id}";
        var buttons = new Grid { ColumnDefinitions = [new ColumnDefinition(GridLength.Star), new ColumnDefinition(GridLength.Star)], ColumnSpacing = 8 };
        buttons.Add(DeltaTheme.SheetButton(Icons.Close, "Leave it", false,
            () => DoAsync("Couldn't save that", HttpMethod.Post, path, new JsonObject { ["keep"] = false })), 0, 0);
        buttons.Add(DeltaTheme.SheetButton(Icons.Check, "Use it", true, () => ReplaceAsync("Use Delta's brief?", "You're in the middle of changing this brief.",
            "Use Delta's", HttpMethod.Post, path, new JsonObject { ["keep"] = true }, ask: false)), 1, 0);
        return DeltaTheme.Card(new VerticalStackLayout
        {
            Spacing = 10,
            Children =
            {
                DeltaTheme.Chip("Delta suggests a change to its brief", DeltaTheme.ChipFill, DeltaTheme.ChipInk),
                DeltaTheme.Body((string?)proposal["summary"] ?? "", 16).Apply(l => l.FontAttributes = FontAttributes.Bold),
                DeltaTheme.Secondary(why), change, DeltaTheme.SwitchRow(all, "Show all of it"), buttons,
            },
        });
    }

    private View Note(JsonObject n, bool used, bool taken)
    {
        var id = (long?)n["id"] ?? 0;
        var (text, said) = ((string?)n["note"] ?? "", (string?)n["said"] ?? "");
        var about = string.Join(" · ", new[]
        {
            ActionForm.Time(n["created"]) is { } at ? $"{at.LocalDateTime:MMM d}" : null,
            (string?)n["aboutTitle"] is { Length: > 0 } title ? $"about \"{title}\"" : null,
            said.Length > 0 && said != text ? $"you said \"{said}\"" : null,
            taken ? "taken in by the change above" : null,
            (bool?)n["old"] == true ? "over a year old, so it's no longer read" : null,
        }.OfType<string>());
        var body = DeltaTheme.Body(text);
        if (!used)
        {
            body.Themed(Label.TextColorProperty, DeltaTheme.TextMuted);
        }
        return DeltaTheme.Card(new VerticalStackLayout { Spacing = 3, Children = { body, DeltaTheme.Secondary(about) } }, () =>
        {
            DeltaSheet.ShowContent(close => new VerticalStackLayout
            {
                Spacing = 12,
                Children =
                {
                    DeltaSheet.Title("What you told it"), DeltaTheme.Body(text),
                    DeltaTheme.SheetButton(used ? Icons.Hide : Icons.Undo, used ? "Set aside" : "Use it again", !used, async () =>
                    {
                        close();
                        await DoAsync("Couldn't change it", HttpMethod.Post, $"/specialists/notes/{id}/{(used ? "retire" : "restore")}");
                    }).Apply(b => b.IsVisible = used || (bool?)n["old"] != true),
                    DeltaTheme.SheetButton(Icons.Delete, "Delete", false, async () =>
                    {
                        close();
                        if (await DeltaSheet.ConfirmAsync("Delete this note?", $"The desk forgets \"{text}\". You can bring it back from History.", "Delete", Icons.Delete))
                        {
                            await DoAsync("Couldn't delete it", HttpMethod.Delete, $"/specialists/notes/{id}");
                        }
                    }),
                },
            });
            return Task.CompletedTask;
        });
    }

    private async Task TuneAsync()
    {
        JsonObject answer = [];
        if (!await GoalUi.TryAsync("Couldn't look", async () =>
                answer = await _delta.ActionAsync(_place, HttpMethod.Post, $"/specialists/tune?force=true&desk={Uri.EscapeDataString(_name)}")))
        {
            return;
        }
        await LoadAsync();
        if (_desk["proposal"] is JsonObject)
        {
            await _scroll.ScrollToAsync(0, 0, true);
            return;
        }
        await DeltaSheet.NoticeAsync(Title, NotebookForm.Report(answer["report"]) is { Length: > 0 } said ? said : "Nothing to change.");
    }
}
