using System.Text.Json.Nodes;
using Delta.Phone.Assistant;

namespace Delta.Phone;

/// <summary>Sharing one of the user's people at home: who sees them, how much, and what they're told besides.</summary>
internal static class PersonShareUi
{
    public static View Button(DeltaClient delta, string gid, JsonObject state, Func<Task> changed) =>
        DeltaTheme.SheetButton(Icons.People, PersonSharing.Seen(state) is null ? "Share at home" : "Change who sees them", false, () =>
        {
            Open(delta, gid, state, changed);
            return Task.CompletedTask;
        });

    private static void Open(DeltaClient delta, string gid, JsonObject state, Func<Task> changed) => DeltaSheet.ShowContent(close =>
    {
        var content = new VerticalStackLayout
        {
            Spacing = 10,
            Children = { DeltaTheme.Heading($"Share {(string?)state["name"]}", 20), DeltaTheme.Secondary("What they see follows your contacts, and stops when you stop it.", 14) },
        };
        AddProblems(content, state);
        var facts = PersonSharing.Facts(state);
        var picks = new List<(string Person, Picker Pick, List<(string Text, Switch On)> Facts)>();
        foreach (var person in PersonSharing.With(state))
        {
            var pick = new Picker
            {
                Title = $"What {person.Name} sees", ItemsSource = PersonSharing.Levels.Select(l => l.Text).ToList(),
                SelectedIndex = Math.Max(0, PersonSharing.Levels.ToList().FindIndex(l => l.Level == person.Level)),
            };
            var told = facts.Select(f => (Text: f, On: new Switch { IsToggled = person.Facts.Contains(f) })).ToList();
            picks.Add((person.Id, pick, told));
            content.Children.Add(DeltaTheme.Secondary($"What {person.Name} sees", 13));
            content.Children.Add(DeltaTheme.Field(pick));
            if (told.Count > 0)
            {
                var more = new VerticalStackLayout { Spacing = 2, IsVisible = pick.SelectedIndex > 0, Children = { DeltaTheme.Secondary($"Also tell {person.Name}:", 13) } };
                told.ForEach(t => more.Children.Add(DeltaTheme.SwitchRow(t.On, t.Text)));
                pick.SelectedIndexChanged += (_, _) => more.IsVisible = pick.SelectedIndex > 0;
                content.Children.Add(more);
            }
        }
        content.Children.Add(DeltaTheme.Secondary(PersonSharing.Hint(state), 12));
        content.Children.Add(DeltaTheme.SheetButton(Icons.Check, "Save", true, async () =>
        {
            close();
            var request = PersonSharing.Request(picks.Select(x => (x.Person, PersonSharing.Levels[Math.Max(0, x.Pick.SelectedIndex)].Level, x.Facts.Where(f => f.On.IsToggled).Select(f => f.Text))));
            await SaveAsync(() => delta.SharePeopleAsync(gid, request));
            await changed();
        }));
        return content;
    });

    /// <summary>Why nobody can be shared, or what isn't up to date at home.</summary>
    public static void AddProblems(Layout content, JsonObject state)
    {
        foreach (var problem in new[] { (string?)state["why"], (string?)state["problem"] is { Length: > 0 } p ? $"Not up to date there: {p}" : null }.OfType<string>())
        {
            content.Children.Add(DeltaTheme.Secondary(problem, 13));
        }
    }

    /// <summary>Whether it was saved; it says so when it's still on its way, or why it wasn't.</summary>
    public static async Task<bool> SaveAsync(Func<Task<bool>> save)
    {
        try
        {
            if (await save())
            {
                await DeltaSheet.NoticeAsync("Saved", "It's on its way; it can take a minute.");
            }
            return true;
        }
        catch (Exception ex)
        {
            await DeltaSheet.NoticeAsync("Couldn't change who sees them", ex.Message);
            return false;
        }
    }
}

/// <summary>What each of the others at home sees of the user's people, all in one list.</summary>
public sealed class PeopleSharePage : ContentPage
{
    private readonly DeltaClient _delta;
    private readonly VerticalStackLayout _content = new() { Padding = new Thickness(16, 8, 16, 28), Spacing = 10 };
    private bool _loaded;

    public PeopleSharePage(DeltaClient delta)
    {
        _delta = delta;
        Title = "Share from your contacts";
        this.Styled();
        _content.Children.Add(new LoadingView());
        Content = new ScrollView { Content = _content };
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        if (_loaded)
        {
            return;  // what's picked stays while the app is out of sight
        }
        var state = await _delta.GetPersonShareAsync(null);
        _content.Children.Clear();
        if (state is null)
        {
            _content.Children.Add(TripUi.Note("Delta can't be reached now."));
            return;
        }
        _loaded = true;
        Show(state);
    }

    private sealed class Row(PersonSharing.Listed of)
    {
        public PersonSharing.Listed Of { get; } = of;

        public string Level { get; set; } = "";
    }

    private void Show(JsonObject state)
    {
        _content.Children.Add(TripUi.Note("Tap someone to share them. Their birthday comes with their name and what they are to you. \"How to reach them\" adds phone numbers, email addresses, nicknames, city and work."));
        PersonShareUi.AddProblems(_content, state);
        var with = PersonSharing.With(state);
        if (with.Count == 0)
        {
            return;
        }
        // For each at home, everyone with what's picked for them: choosing another keeps it.
        var rows = with.Select(w => PersonSharing.All(state, w.Id).Select(p => new Row(p) { Level = p.Level }).ToList()).ToList();
        var search = new Entry { Placeholder = "Search your contacts" };
        var who = new Picker { Title = "For", ItemsSource = with.Select(w => w.Name).ToList(), SelectedIndex = 0 };
        var list = new VerticalStackLayout { Spacing = 2 };
        void Draw()
        {
            list.Children.Clear();
            foreach (var row in rows[Math.Max(0, who.SelectedIndex)].Where(r => PersonSharing.InSight(r.Of, search.Text ?? "", r.Level)).Take(200))
            {
                var level = DeltaTheme.Secondary("", 13);
                level.VerticalOptions = LayoutOptions.Center;
                void Say() => level.Text = row.Level.Length == 0 ? "Not shared" : PersonSharing.Levels.First(l => l.Level == row.Level).Text;
                Say();
                list.Children.Add(DeltaTheme.Row(Icons.People, row.Of.Name, row.Of.Sub.Length > 0 ? row.Of.Sub : null, level, async () =>
                {
                    var said = await DisplayActionSheet($"What {with[Math.Max(0, who.SelectedIndex)].Name} sees of {row.Of.Name}", "Cancel", null, [.. PersonSharing.Levels.Select(l => l.Text)]);
                    if (PersonSharing.Levels.FirstOrDefault(l => l.Text == said) is { Text: not null } picked)
                    {
                        row.Level = picked.Level;
                        Say();
                    }
                }));
            }
            if (list.Children.Count == 0)
            {
                list.Children.Add(DeltaTheme.Secondary(string.IsNullOrWhiteSpace(search.Text) ? "Nobody in your contacts has a birthday. Search for someone to share them anyway." : "Nobody by that name.", 13));
            }
        }
        search.TextChanged += (_, _) => Draw();
        who.SelectedIndexChanged += (_, _) => Draw();
        Draw();
        _content.Children.Add(DeltaTheme.Secondary("For", 13));
        _content.Children.Add(DeltaTheme.Field(who));
        _content.Children.Add(DeltaTheme.Field(search));
        _content.Children.Add(DeltaTheme.Card(list));
        _content.Children.Add(DeltaTheme.SheetButton(Icons.Check, "Save", true, async () =>
        {
            var requests = with.Zip(rows).SelectMany(x => PersonSharing.Changes(x.First.Id, x.Second.Select(r => (r.Of, r.Level)))).ToList();
            if (await PersonShareUi.SaveAsync(async () =>
                {
                    var moving = false;
                    foreach (var request in requests)
                    {
                        moving |= await _delta.SharePeopleAsync(null, request);
                    }
                    return moving;
                }))
            {
                await Navigation.PopAsync();
            }
        }));
    }
}
